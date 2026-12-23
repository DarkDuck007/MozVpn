using LiteNetLib;
using MozUtil.Net;
using MozUtil.Types;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace MozUtil.Clients
{
    // Standby, see the Standby class. Servers that can keep quiet (AdjustableKeepAlive) are asked for rare pings, and both ends
    // then put up with long silence. With older ones the phone only does less of its own.
    public partial class LiteNetMozClient
    {
        /// <summary>After standby the server has to answer within this time. MPRoam may first have to open new connections.</summary>
        private const int WakeTimeoutMs = 8000;
        private const int RoamWakeTimeoutMs = 15000;

        private readonly SemaphoreSlim _standbyWoken = new SemaphoreSlim(0, 1);
        private int _standbyNetworks;

        /// <summary>MPRoam: whether stream connections are there to carry a session in standby. Set before Start.</summary>
        internal Func<bool>? HasStreamRoutes { get; set; }
        /// <summary>MPRoam: pings every stream connection now.</summary>
        internal Action? PingStreamRoutes { get; set; }

        private void WakeStandby()
        {
            try { _standbyWoken.Release(); }
            catch (SemaphoreFullException) { } // it has not taken the last one yet
        }

        /// <summary>Costs nothing while standby is not wanted, as on a desktop.</summary>
        private async Task StandbyLoopAsync()
        {
            Standby standby = Activity.Standby;
            standby.WantedChanged += WakeStandby;
            try
            {
                while (true)
                {
                    try
                    {
                        CheckStandby(standby);
                    }
                    catch (Exception ex)
                    {
                        Logger.LogException(ex);
                    }
                    bool busy = standby.Wanted || standby.IsOn || AllLinks().Any(l => l.WakingUp);
                    await _standbyWoken.WaitAsync(busy ? standby.SampleMs / 2 : Timeout.Infinite, _stop.Token);
                }
            }
            catch (OperationCanceledException)
            {
            }
            finally
            {
                standby.WantedChanged -= WakeStandby;
            }
        }

        private IEnumerable<ReliableLink> AllLinks() => _links.Concat(DirectLinks);

        private void CheckStandby(Standby standby)
        {
            bool was = standby.IsOn;
            NetStatistics traffic = NetStats;
            bool on = standby.Update(Stopwatch.GetTimestamp() / (Stopwatch.Frequency / 1000), traffic.BytesSent + traffic.BytesReceived);
            int networks = on || standby.Wanted ? NetworkPathMonitor.Shared.Current.Version : _standbyNetworks;
            if (networks != _standbyNetworks)
            {
                _standbyNetworks = networks;
                standby.ForgetNetwork();
            }

            bool able = on && (ServerCapabilities & MozProtocolCapabilities.AdjustableKeepAlive) != 0;
            KeepAliveTimes times = able ? standby.TimesFor(HasStreamRoutes?.Invoke() == true) : KeepAliveTimes.Default;
            ReliableLink[] links = _links;
            foreach (ReliableLink link in links)
                AgreeOn(link, times);
            standby.KeepAlive = links.Length > 0 ? times : KeepAliveTimes.Default;
            if (able)
                foreach (DirectSlot slot in _directSlots)
                    LeaveDirect(slot);
            foreach (ReliableLink link in DirectLinks)
                AgreeOn(link, !able ? KeepAliveTimes.Default : link.Relay != null ? Standby.InsideAnother : standby.TimesFor(overStreams: false));
            foreach (ReliableLink link in AllLinks())
                EndWakeUp(link);

            if (on == was)
                return;
            Logger.Log(on
                ? $"Standby: {(able ? $"the server pings every {times.PingSeconds} s" : "this server keeps its own pace")}."
                : "Standby is over.");
            PauseServerStats(on);
            if (on)
                return;
            Activity.Note(); // everything looks after itself closely again, and finds out what has died meanwhile
            PingStreamRoutes?.Invoke();
        }

        /// <summary>Asks the server for these times and keeps to them at this end.</summary>
        private void AgreeOn(ReliableLink link, KeepAliveTimes times)
        {
            if (link.KeepAlive == times || !link.IsUp)
                return;
            bool ends = times.IsDefault;
            link.KeepAlive = times;
            link.Peer.Send(ClientCommandUtils.BuildSetKeepAliveCommand(times), DeliveryMethod.ReliableUnordered);
            NetManager manager = link.Socket.Manager;
            if (!ends)
            {
                link.WakingUp = false;
                manager.DisconnectTimeout = times.TimeoutSeconds * 1000;
            }
            else
            {
                // The last sign of the server may be minutes old. It gets a moment to answer what was just sent.
                link.WakingUp = true;
                manager.DisconnectTimeout = Math.Max(DisconnectTimeout, link.Peer.TimeSinceLastPacket +
                    (HasStreamRoutes != null ? RoamWakeTimeoutMs : WakeTimeoutMs));
            }
            lock (_linkLock)
                UpdatePingInterval();
        }

        private void EndWakeUp(ReliableLink link)
        {
            if (!link.WakingUp || link.Peer.TimeSinceLastPacket >= DisconnectTimeout / 2)
                return;
            link.WakingUp = false;
            link.Socket.Manager.DisconnectTimeout = DisconnectTimeout;
        }

        /// <summary>
        /// A direct UDP connection would need a ping every 25 s. Its streams, a notification service's among them, go on over the
        /// roam session.
        /// </summary>
        private void LeaveDirect(DirectSlot slot)
        {
            if (slot.Link is not { IsUp: true } link)
                return;
            if (CountStreams(link) == 0)
                LoseDirect(link.Peer, "standby", failed: false);
            else
                TryRelay(slot, link, "standby", Environment.TickCount64, failed: false);
        }

        /// <summary>A server that reports its state every second would keep the phone awake.</summary>
        private void PauseServerStats(bool pause)
        {
            if (_serverStatsInterval <= 0)
                return;
            if (!pause)
                RequestServerStats();
            else if (_statsLink is { IsUp: true } asked)
            {
                _statsLink = null;
                asked.Peer.Send(ClientCommandUtils.BuildServerStatsRequestCommand(-1), DeliveryMethod.ReliableUnordered);
            }
        }

        /// <summary>
        /// For a phone that has woken up on purpose: makes sure that the connection still works, and replaces it otherwise.
        /// Returns whether it works.
        /// </summary>
        public async Task<bool> CheckAliveAsync(TimeSpan timeout, TimeSpan heardWithin = default)
        {
            var clock = Stopwatch.StartNew();
            ReliableLink[] asked = _links;
            if (asked.Any(l => l.Peer.TimeSinceLastPacket < heardWithin.TotalMilliseconds))
                return true;
            long askedAt = RealTime.NowMs;
            foreach (ReliableLink link in asked)
                link.Peer.Send(ClientCommandUtils.BuildSetKeepAliveCommand(link.KeepAlive), DeliveryMethod.ReliableUnordered); // has to be acknowledged
            PingStreamRoutes?.Invoke();
            TimeSpan patience = TimeSpan.FromMilliseconds(Math.Min(WakeTimeoutMs, timeout.TotalMilliseconds * 0.6));
            while (clock.Elapsed < timeout && !_stop.IsCancellationRequested)
            {
                foreach (ReliableLink link in _links)
                {
                    if (!asked.Contains(link) || link.Peer.TimeSinceLastPacket < RealTime.NowMs - askedAt)
                        return true; // new, or it has answered
                    if (clock.Elapsed < patience)
                        continue;
                    Logger.Log($"[Net] No sign of the server over {link.Name} for {link.Peer.TimeSinceLastPacket / 1000} s; connecting again.");
                    LosePeer(link.Peer);
                    link.Socket.Manager.DisconnectPeerForce(link.Peer);
                }
                await Task.Delay(100);
            }
            return false;
        }
    }
}

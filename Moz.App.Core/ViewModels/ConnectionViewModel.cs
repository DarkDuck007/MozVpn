using Moz.App.Core.Hosting;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Concurrent;
using System.Text;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Moz.App.Core.Models;
using Moz.App.Core.Services;
using Moz.App.Core.Services.Vpn;
using MozUtil;
using MozUtil.NatUtils;
using MozUtil.Types;

namespace Moz.App.Core.ViewModels;

public partial class ConnectionViewModel : ViewModelBase, IAsyncDisposable
{
    private readonly Func<Task<string>> _resolveStun;
    private readonly Func<ConnectionViewModel, Task> _clearSystemProxy;
    private readonly Func<bool> _isUiVisible;
    private readonly Action<string, string> _notify;
    private readonly Func<ConnectionViewModel, Task>? _onDisconnected;
    private readonly ConcurrentQueue<string> _deferredLogs = new();
    private readonly CancellationTokenSource _lifetime = new();
    private Task? _telemetryTask;
    private MozManager? _manager;
    private VoMProxyRunner? _vomProxy;
    private readonly int _mozTunnelPort;
    public MozManager? Manager => _manager;
    private ulong _lastBytesIn;
    private ulong _lastBytesOut;
    private DateTimeOffset? _connectedAt;
    private bool _serverStatsSubscribed;
    private bool _disconnecting;

    public ConnectionViewModel(ConnectionProfile profile, int ordinal, Func<Task<string>> resolveStun,
        Func<ConnectionViewModel, Task> clearSystemProxy, Func<bool> isUiVisible,
        Action<string, string> notify, (int Socks, int Http)? reservedPorts = null,
        Func<ConnectionViewModel, Task>? onDisconnected = null)
    {
        Profile = profile;
        if (!Guid.TryParseExact(Profile.BrowserProfileId, "N", out _))
            Profile.BrowserProfileId = Guid.NewGuid().ToString("N");
        _resolveStun = resolveStun;
        _clearSystemProxy = clearSystemProxy;
        _isUiVisible = isUiVisible;
        _notify = notify;
        _onDisconnected = onDisconnected;
        Name = string.IsNullOrWhiteSpace(profile.Name) ? $"Connection {ordinal + 1}" : profile.Name;
        ConnectionTuning.Changed += OnConnectionTuningChanged;
        ConnectionTuning.AliveChecks += CheckAliveAsync;
        (SocksPort, HttpPort) = reservedPorts ?? PortAllocator.ReserveProfilePorts(ordinal);
        if (IsVoM)
            _mozTunnelPort = PortAllocator.FindAvailable(SocksPort + 1);
        RefreshVpnButtonText();
    }

    public ConnectionProfile Profile { get; }

    /// <summary>
    /// Set for easy-mode race candidates: they stay silent (no desktop notifications, no Android
    /// VPN-notification text) until one of them wins and becomes the user's connection.
    /// </summary>
    public bool IsBackgroundAttempt { get; set; }
    public string ServerAddress => Profile.ServerAddress;
    public string? ConnectedRemoteIp => _manager?.ConnectedRemoteIp?.ToString();
    public string Transport => Profile.Transport;
    public bool IsVoM => TransportNames.IsVoM(Profile.Transport);
    public bool IsMPRoam => TransportNames.IsMPRoam(Profile.Transport);
    public bool IsRoam => TransportNames.IsRoam(Profile.Transport);

    /// <summary>
    /// MPRoam = MZRoam plus TCP/WebSocket stream routes, described to MozManager as a server line
    /// (<c>address#seed=..&amp;ws=/path&amp;tcp=993&amp;tcp=123..</c>); the seed also travels separately as the roam seed.
    /// The routes come from the profile's route selection (<see cref="MozUtil.NatUtils.MPRoamRouteTypes"/>, default:
    /// wss then raw TCP ports) in rotation order, plus the profile's extra TCP port.
    /// </summary>
    private string BuildMPRoamServerLine(string server)
    {
        var parsed = MZRoamProtocol.ParseServerLine(server);
        var address = parsed?.Address ?? server;
        var parts = new List<string>();
        var seed = !string.IsNullOrWhiteSpace(Profile.RoamSeed) ? Profile.RoamSeed.Trim() : parsed?.RoamSeed;
        if (!string.IsNullOrWhiteSpace(seed)) parts.Add("seed=" + Uri.EscapeDataString(seed));
        string? ws = null;
        if (!string.IsNullOrWhiteSpace(Profile.StreamWsPath))
        {
            // A bare path rides the Moz server's own HTTP port; a full ws:// or wss:// URL (optionally with
            // @host=/@sni=/@insecure) dials somewhere else, e.g. nginx on 443 for networks that only allow TLS.
            ws = Profile.StreamWsPath.Trim();
            bool fullUrl = ws.StartsWith("ws://", StringComparison.OrdinalIgnoreCase) ||
                           ws.StartsWith("wss://", StringComparison.OrdinalIgnoreCase);
            if (!fullUrl) ws = "/" + ws.TrimStart('/');
        }
        var specs = MozUtil.NatUtils.MPRoamRouteTypes.ExpandSpecs(Profile.StreamRoutes, ws);
        if (Profile.StreamTcpPort is > 0 and <= 65535 && !specs.Contains("tcp=" + Profile.StreamTcpPort))
            specs.Add("tcp=" + Profile.StreamTcpPort);
        foreach (var spec in specs)
        {
            int eq = spec.IndexOf('=');
            parts.Add(spec[..(eq + 1)] + Uri.EscapeDataString(spec[(eq + 1)..]));
        }
        return parts.Count == 0 ? address : address + "#" + string.Join("&", parts);
    }

    /// <summary>The first entry of an MPRoam route selection that is neither a known type, "default" nor a spec; null if all are fine.</summary>
    public static string? FindInvalidStreamRoute(string? selection)
    {
        if (string.IsNullOrWhiteSpace(selection)) return null;
        foreach (var token in selection.Split([',', ';', ' ', '\t'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (token.Equals(MozUtil.NatUtils.MPRoamRouteTypes.DefaultSelection, StringComparison.OrdinalIgnoreCase)) continue;
            if (MozUtil.NatUtils.MPRoamRouteTypes.Default.Any(t => t.Name.Equals(token, StringComparison.OrdinalIgnoreCase))) continue;
            if (MozUtil.NatUtils.MPRoamRouteTypes.IsDirectionHost(token)) continue;
            if (token.Contains('=') &&
                MozUtil.NatUtils.MPRoamEndpoint.TryParse(token.Replace(MozUtil.NatUtils.MPRoamRouteTypes.WebSocketPlaceholder, "/mproam")
                    .Replace(MozUtil.NatUtils.MPRoamRouteTypes.HostPlaceholder, "localhost"), "localhost", 80, false, out _)) continue;
            return token;
        }
        return null;
    }

    private void OnConnectionTuningChanged()
    {
        var manager = _manager;
        if (manager is null) return;
        manager.HighJitterLink = Profile.HighJitterLink || ConnectionTuning.HighJitterLink;
        manager.PathPolicy = ConnectionTuning.PathPolicy;
        manager.Standby = ConnectionTuning.Standby;
    }

    private Task<bool> CheckAliveAsync(TimeSpan timeout, TimeSpan heardWithin) =>
        _manager is { } manager && (IsConnected || IsReconnecting) ? manager.CheckAliveAsync(timeout, heardWithin) : Task.FromResult(true);

    private void OnHighJitterSuggested(object? sender, MozUtil.Clients.JitterReport report)
    {
        if (IsBackgroundAttempt || Profile.HighJitterLink || ConnectionTuning.HighJitterLink) return;
        UiDispatcher.Post(() => ConnectionTuning.SuggestHighJitter(NotificationName ?? Name, report));
    }
    public VlessOutboundConfig? VlessOutbound => IsVoM ? VlessOutboundConfig.FromProfile(Profile) : null;
    public int TunUpstreamPort => IsVoM ? (_manager?.SocksPort ?? _mozTunnelPort) : (_manager?.SocksPort ?? SocksPort);
    public int SocksPort { get; }
    public int HttpPort { get; }
    public string SocksAddress => IsConnected ? $"socks5://127.0.0.1:{SocksPort}" : "—";
    public string HttpAddress => IsConnected ? $"http://127.0.0.1:{HttpPort}" : "—";
    public bool IsTunActive => AppServices.VpnManager?.IsVpnRunning == true && AppServices.VpnManager.ActiveProfileName == Name;
    public string VpnButtonText => IsTunActive ? "Stop TUN" : "TUN Mode";

    public void RefreshVpnButtonText()
    {
        OnPropertyChanged(nameof(IsTunActive));
        OnPropertyChanged(nameof(VpnButtonText));
    }
    public IReadOnlyList<double> InboundHistory { get; } = new List<double>();
    public IReadOnlyList<double> OutboundHistory { get; } = new List<double>();
    public ObservableCollection<SubTunInfo> Relays { get; } = [];
    public ObservableCollection<StatItem> ServerStats { get; } = [];

    [ObservableProperty] private string _name;

    // Live link table (easy mode: tap the graph). Rows are updated in place so the list keeps its scroll position.
    public ObservableCollection<LinkStatRow> LeftLinks { get; } = new();
    public ObservableCollection<LinkStatRow> RightLinks { get; } = new();
    [ObservableProperty] private string _leftLinksTitle = "UDP";
    [ObservableProperty] private string _rightLinksTitle = "Channels";
    private readonly LinkStatsSnapshot _linkSnapshot = new();
    private readonly System.Diagnostics.Stopwatch _linkStatsClock = new();
    private int _linkStatsRequested;

    /// <summary>Set while the link table is on screen; the table is only collected then.</summary>
    public bool LinkStatsRequested
    {
        get => Volatile.Read(ref _linkStatsRequested) != 0;
        set
        {
            if (Interlocked.Exchange(ref _linkStatsRequested, value ? 1 : 0) == (value ? 1 : 0)) return;
            if (value) UiDispatcher.Post(RefreshLinkStats);
        }
    }

    /// <summary>UI thread: collects one snapshot and updates the rows (rates use the time since the previous refresh).</summary>
    private void RefreshLinkStats()
    {
        var manager = _manager;
        if (manager is null || !IsConnected)
        {
            LeftLinks.Clear();
            RightLinks.Clear();
            return;
        }
        double seconds = _linkStatsClock.IsRunning ? _linkStatsClock.Elapsed.TotalSeconds : 0;
        _linkStatsClock.Restart();
        try { manager.CollectLinkStats(_linkSnapshot); }
        catch { return; }
        LeftLinksTitle = _linkSnapshot.LeftTitle;
        RightLinksTitle = _linkSnapshot.RightTitle;
        SyncLinkRows(LeftLinks, _linkSnapshot.Left, seconds);
        SyncLinkRows(RightLinks, _linkSnapshot.Right, seconds);
    }

    private static void SyncLinkRows(ObservableCollection<LinkStatRow> rows, List<LinkStat> stats, double seconds)
    {
        for (int i = 0; i < stats.Count; i++)
        {
            LinkStat stat = stats[i];
            int existing = -1;
            for (int j = i; j < rows.Count; j++)
            {
                if (rows[j].Key == stat.Key) { existing = j; break; }
            }
            LinkStatRow row;
            if (existing < 0)
            {
                row = new LinkStatRow(stat.Key);
                rows.Insert(i, row);
            }
            else
            {
                row = rows[existing];
                if (existing != i) rows.Move(existing, i);
            }
            row.Update(stat, seconds);
        }
        while (rows.Count > stats.Count) rows.RemoveAt(rows.Count - 1);
    }
    [ObservableProperty] private string _udpStatus = "Disconnected";
    [ObservableProperty] private string _httpStatus = "Disconnected";
    [ObservableProperty] private StatusTone _statusTone = StatusTone.Bad;
    [ObservableProperty] private bool _isConnected;
    [ObservableProperty] private bool _isBusy;
    /// <summary>The server was lost and is being reconnected. <see cref="IsConnected"/> stays true: the proxy ports stay open.</summary>
    [ObservableProperty] private bool _isReconnecting;
    [ObservableProperty] private bool _isSystemProxy;
    [ObservableProperty] private string _log = $"{AppIdentity.DisplayName} log";
    [ObservableProperty] private string _latency = "0 ms";
    [ObservableProperty] private LatencyTone _latencyTone = LatencyTone.Unknown;
    [ObservableProperty] private string _packetLoss = "0%";
    [ObservableProperty] private string _inboundRate = "0 B/s";
    [ObservableProperty] private string _outboundRate = "0 B/s";
    [ObservableProperty] private string _totalIn = "0 B";
    [ObservableProperty] private string _totalOut = "0 B";
    [ObservableProperty] private string _uptime = "00:00:00";
    [ObservableProperty] private int _activeConnections;
    [ObservableProperty] private int _channels;
    [ObservableProperty] private string _serverStatsStatus = "Not receiving";
    [ObservableProperty] private string _relayEndpoint = "engage.cloudflareclient.com:2408";
    [ObservableProperty] private string _relayListenPort = "6445";
    [ObservableProperty] private string _relayTypeSelection = "UDP";
    public List<string> RelayTypes { get; } = new List<string> { "UDP", "TCP" };
    [ObservableProperty] private string _errorMessage = string.Empty;
    [ObservableProperty] private int _graphVersion;

    partial void OnIsConnectedChanged(bool value)
    {
        OnPropertyChanged(nameof(SocksAddress));
        OnPropertyChanged(nameof(HttpAddress));
        ConnectCommand.NotifyCanExecuteChanged();
        DisconnectCommand.NotifyCanExecuteChanged();
        CreateRelayCommand.NotifyCanExecuteChanged();
        ToggleServerStatsCommand.NotifyCanExecuteChanged();
    }

    private bool CanConnect() => !IsConnected && !IsBusy;
    private bool CanDisconnect() => IsConnected || IsBusy;

    [RelayCommand(CanExecute = nameof(CanConnect))]
    private async Task ConnectAsync()
    {
        _telemetryTask ??= RunTelemetryLoopAsync(_lifetime.Token);
        IsBusy = true;
        ErrorMessage = string.Empty;
        ConnectCommand.NotifyCanExecuteChanged();
        DisconnectCommand.NotifyCanExecuteChanged();
        try
        {
            var mode = IsRoam ? TransportMode.MZRoam : Profile.Transport switch
            {
                "Unreliable" => TransportMode.Normal,
                "TCP" => TransportMode.TCP,
                "BALETUN" => TransportMode.BaleTun,
                _ => TransportMode.LiteNet
            };
            var isRoam = mode == TransportMode.MZRoam;
            var server = isRoam ? Profile.ServerAddress.Trim() : NormalizeServer(Profile.ServerAddress);
            if (IsMPRoam)
                server = BuildMPRoamServerLine(server);
            var stun = isRoam
                ? string.Empty
                : (Profile.StunServer.Equals("Auto", StringComparison.OrdinalIgnoreCase)
                    ? await _resolveStun()
                    : Profile.StunServer);
            STUN.STUNNATType? spoofNat = null;
            if (!string.IsNullOrEmpty(Profile.StunSpoofNatType) && 
                Enum.TryParse<STUN.STUNNATType>(Profile.StunSpoofNatType, out var parsedNat))
            {
                spoofNat = parsedNat;
            }

            if (isRoam)
            {
                HttpStatus = IsMPRoam ? "MPRoam (UDP + stream routes)" : "MZRoam (UDP)";
            }

            var isLocal = server.Equals("http://127.0.0.1:5209/", StringComparison.OrdinalIgnoreCase) ||
                          server.Equals("127.0.0.1", StringComparison.OrdinalIgnoreCase) ||
                          server.Equals("localhost", StringComparison.OrdinalIgnoreCase);

            var mozSocksPort = IsVoM ? _mozTunnelPort : SocksPort;
            var mozHttpPort = IsVoM ? 0 : HttpPort;
            _manager = new MozManager(server, checked((byte)Profile.MaxChannels), stun, mozSocksPort, mozHttpPort, 10000,
                isLocal, mode,
                Profile.UseHttpProxy, NullIfEmpty(Profile.HttpProxy), Profile.ForceSymmetric, Profile.SkipStun,
                Profile.StunSpoofLocalAddr, Profile.StunSpoofPublicAddr, spoofNat,
                Profile.RoamSeed, Profile.RoamPortCount, Profile.RoamIntervalSeconds,
                Profile.StreamRotateMinSeconds, Profile.StreamRotateMaxSeconds);
            _manager.symmetricConnectionClientCount = Profile.AggressivePortScan ? 3000 : 100;
            _manager.HighJitterLink = Profile.HighJitterLink || ConnectionTuning.HighJitterLink;
            _manager.PathPolicy = ConnectionTuning.PathPolicy;
            _manager.Standby = ConnectionTuning.Standby;
            if (IsMPRoam)
            {
                // For its direct UDP connection, and only asked when the Moz server cannot say how we look from outside.
                var own = Profile.StunServer.Trim();
                _manager.StunServers = (own.Length == 0 || own.Equals("Auto", StringComparison.OrdinalIgnoreCase) ? [] : new[] { own })
                    .Concat(ResourceCatalog.Load("StunList.txt")).ToArray();
            }
            _manager.HighJitterSuggested += OnHighJitterSuggested;
            _manager.NewLogArrived += OnLog;
            _manager.LatencyUpdated += OnLatency;
            _manager.StatusUpdated += OnStatus;
            _manager.SubTunCreated += OnSubTunCreated;
            var initiated = await Task.Run(_manager.InitiateConnection);
            if (!initiated)
            {
                ErrorMessage = "Connection initiation failed. See the log for details.";
                await DisconnectCoreAsync();
            }
        }
        catch (Exception ex)
        {
            ErrorMessage = ex.Message;
            AppendLog(ex.ToString());
            await DisconnectCoreAsync();
        }
        finally
        {
            IsBusy = false;
            ConnectCommand.NotifyCanExecuteChanged();
            DisconnectCommand.NotifyCanExecuteChanged();
        }
    }

    [RelayCommand(CanExecute = nameof(CanDisconnect))]
    private async Task DisconnectAsync() => await DisconnectCoreAsync();

    private async Task DisconnectCoreAsync()
    {
        if (_disconnecting) return;
        _disconnecting = true;
        try
        {
            if (IsSystemProxy)
            {
                try { await _clearSystemProxy(this); }
                catch (Exception ex) { AppendLog($"Could not clear system proxy: {ex.Message}"); }
            }
            if (_vomProxy is not null)
            {
                try { await _vomProxy.DisposeAsync(); }
                catch (Exception ex) { AppendLog($"Could not stop VoM sing-box proxy: {ex.Message}"); }
                _vomProxy = null;
            }
            if (_manager is not null)
            {
                if (_serverStatsSubscribed && _manager.MClient is not null)
                {
                    try { _manager.MClient.EnableServerStatusInformationStreamingForPeer(-1, -1); } catch { }
                    _manager.MClient.ServerStatusInformationUpdated -= OnServerStats;
                }
                _manager.Dispose();
                _manager = null;
            }
            _serverStatsSubscribed = false;
            IsConnected = false;
            IsReconnecting = false;
            IsSystemProxy = false;
            IsBusy = false;
            UdpStatus = "Disconnected";
            HttpStatus = "Disconnected";
            StatusTone = StatusTone.Bad;
            _connectedAt = null;
            _lastBytesIn = _lastBytesOut = 0;
            Latency = "0 ms";
            LatencyTone = LatencyTone.Unknown;
            InboundRate = "0 B/s";
            OutboundRate = "0 B/s";
            ActiveConnections = 0;
            Channels = 0;
            ServerStatsStatus = "Not receiving";
            _linkStatsClock.Reset();
            UiDispatcher.Post(() => { LeftLinks.Clear(); RightLinks.Clear(); });
            if (_onDisconnected is not null)
            {
                try { await _onDisconnected(this); }
                catch (Exception ex) { AppendLog($"Could not handle disconnect: {ex.Message}"); }
            }
        }
        finally { _disconnecting = false; }
    }

    [RelayCommand(CanExecute = nameof(IsConnected))]
    private void CreateRelay()
    {
        ErrorMessage = string.Empty;
        try
        {
            if (_manager?.MClient is null || !_manager.MClient.isRunning)
                throw new InvalidOperationException("An active reliable connection is required for relays.");
            if (!TrySplitEndpoint(RelayEndpoint, out var host, out var destinationPort))
                throw new FormatException("Relay endpoint must be in host:port form (IPv6 literals may use [address]:port). ");
            if (!int.TryParse(RelayListenPort, out var localPort) || localPort is < 1 or > 65535)
                throw new FormatException("The local relay port must be between 1 and 65535.");
            if (Relays.Any(x => x.LocalPort == localPort))
                throw new InvalidOperationException("A relay already uses this local port.");
            
            var type = RelayTypeSelection == "TCP" ? TunType.CustomTcpTun : TunType.CustomUdpTun;
            Relays.Add(_manager.MClient.CreateNewRelay(host, destinationPort, localPort, type));
        }
        catch (Exception ex)
        {
            ErrorMessage = ex.Message;
        }
    }

    [RelayCommand]
    private void ReconnectRelay(SubTunInfo? relay)
    {
        if (relay is null || relay.Status != TunStatus.Disconnected || _manager?.MClient is null)
            return;
        Relays.Remove(relay);
        Relays.Add(_manager.MClient.CreateNewRelay(relay.DestinationHostName, relay.DestinationPort, relay.LocalPort, relay.Type));
    }

    [RelayCommand(CanExecute = nameof(IsConnected))]
    private void ToggleServerStats()
    {
        try
        {
            if (_manager?.MClient is null)
                throw new InvalidOperationException("Server statistics require an active reliable connection.");
            if (_serverStatsSubscribed)
            {
                _manager.MClient.EnableServerStatusInformationStreamingForPeer(-1, -1);
                _manager.MClient.ServerStatusInformationUpdated -= OnServerStats;
                _serverStatsSubscribed = false;
                ServerStatsStatus = "Not receiving";
            }
            else
            {
                _manager.MClient.ServerStatusInformationUpdated += OnServerStats;
                if (!_manager.MClient.EnableServerStatusInformationStreamingForPeer())
                    throw new InvalidOperationException("The server statistics request could not be sent.");
                _serverStatsSubscribed = true;
                ServerStatsStatus = "Request sent…";
            }
        }
        catch (Exception ex)
        {
            ErrorMessage = ex.Message;
        }
    }

    private void OnStatus(object? sender, StatusResult status) => UiDispatcher.Post(() =>
    {
        AppendLog(status.ToString());
        var wasConnected = IsConnected;
        switch (status)
        {
            case StatusResult.UDPConnected:
                IsConnected = true;
                IsReconnecting = false;
                UdpStatus = "Connected";
                StatusTone = StatusTone.Good;
                _connectedAt ??= DateTimeOffset.UtcNow;
                if (!wasConnected)
                {
                    if (IsVoM && !IsBackgroundAttempt && !OperatingSystem.IsAndroid())
                    {
                        _ = EnsureVoMProxyStartedAsync();
                    }
                    Notify($"{Name} connected", "The UDP tunnel is ready.");
                    if (_manager is not null && !IsRoam)
                    {
                        var stunSrv = _manager.StunServerAddress;
                        var natT = _manager.NatType;
                        var serverAddr = ServerAddress;
                        if (!serverAddr.StartsWith("http://", StringComparison.OrdinalIgnoreCase) && 
                            !serverAddr.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                        {
                            serverAddr = "http://" + serverAddr;
                        }
                        _ = Task.Run(async () =>
                        {
                            try
                            {
                                using var client = new System.Net.Http.HttpClient();
                                client.Timeout = TimeSpan.FromMilliseconds(4000);
                                if (!string.IsNullOrWhiteSpace(stunSrv))
                                {
                                    var content = new System.Net.Http.FormUrlEncodedContent(new[]
                                    {
                                        new KeyValuePair<string, string>("stun", stunSrv)
                                    });
                                    await client.PostAsync(serverAddr.TrimEnd('/') + "/report/stunsuccess", content);
                                }
                                if (!string.IsNullOrWhiteSpace(natT))
                                {
                                    var content = new System.Net.Http.FormUrlEncodedContent(new[]
                                    {
                                        new KeyValuePair<string, string>("nat", natT)
                                    });
                                    await client.PostAsync(serverAddr.TrimEnd('/') + "/report/nattypes", content);
                                }
                            }
                            catch {}
                        });
                    }
                }
                UpdateVpnNotification(true);
                break;
            case StatusResult.UDPConnecting:
            case StatusResult.UDPReconnecting:
                UdpStatus = status == StatusResult.UDPReconnecting ? "Reconnecting…" : "Connecting…";
                StatusTone = StatusTone.Pending;
                IsReconnecting = status == StatusResult.UDPReconnecting;
                if (IsReconnecting)
                    Notify($"{Name} interrupted", "The tunnel is trying to reconnect.");
                UpdateVpnNotification(false);
                break;
            case StatusResult.SendingStun: UdpStatus = "Testing STUN…"; StatusTone = StatusTone.Pending; break;
            case StatusResult.StunSuccess: UdpStatus = "STUN succeeded"; break;
            case StatusResult.StunFailed:
                UdpStatus = "STUN failed"; StatusTone = StatusTone.Bad;
                Notify($"{Name}: STUN failed", "The public endpoint could not be discovered.");
                UpdateVpnNotification(false);
                break;
            case StatusResult.UDPError:
                UdpStatus = "Connection failed"; StatusTone = StatusTone.Bad;
                Notify($"{Name} failed", "The UDP tunnel encountered an error.");
                UpdateVpnNotification(false);
                break;
            case StatusResult.UDPDisconnected:
                UdpStatus = "Disconnected"; IsConnected = false; StatusTone = StatusTone.Bad;
                if (wasConnected) Notify($"{Name} disconnected", "The UDP tunnel is no longer connected.");
                else if (!_disconnecting && _manager is not null && ErrorMessage.Length == 0)
                    ErrorMessage = "The server did not answer. See the log for details.";
                UpdateVpnNotification(false);
                _ = DisconnectCoreAsync(); break;
            case StatusResult.HTTPConnected: HttpStatus = "Connected"; break;
            case StatusResult.HTTPConnecting: HttpStatus = "Connecting…"; break;
            case StatusResult.HTTPError: HttpStatus = "Failed"; break;
            case StatusResult.HTTPDisconnected: HttpStatus = "Disconnected"; break;
            case StatusResult.InternalServerStarted: HttpStatus = "Proxy ready"; break;
            case StatusResult.InternalServerStopped: HttpStatus = "Proxy stopped"; break;
        }
    });

    private void OnLatency(object? sender, int latency)
    {
        if (!_isUiVisible()) return;
        UiDispatcher.Post(() =>
        {
        var roundTrip = latency * 2;
        Latency = $"{roundTrip} ms";
        LatencyTone = roundTrip > 250 ? LatencyTone.Poor
            : roundTrip > 175 ? LatencyTone.Fair
            : roundTrip > 100 ? LatencyTone.Good
            : LatencyTone.Great;
        if (_manager?.LiteNetStats is not null)
            PacketLoss = $"{_manager.LiteNetStats.PacketLossPercent:0.##}%";
        });
    }

    private void Notify(string title, string message)
    {
        if (!IsBackgroundAttempt) _notify(title, message);
    }

    /// <summary>Name used in the Android VPN notification. Easy mode sets the server name; otherwise the profile name.</summary>
    public string? NotificationName { get; set; }

    public string VpnNotificationText(bool connected) =>
        connected ? $"Connected to {NotificationName ?? Name}" : "Disconnected";

    private void UpdateVpnNotification(bool connected)
    {
        if (IsBackgroundAttempt) return;
        var vpn = AppServices.VpnManager;
        // Only the connection that owns the system tunnel may change its notification.
        if (vpn is null || !string.Equals(vpn.ActiveProfileName, Name, StringComparison.Ordinal)) return;
        vpn.UpdateNotificationStatus(VpnNotificationText(connected));
    }

    private void OnLog(object? sender, string message) => AppendLog(message);
    private void OnSubTunCreated(object? sender, SubTunInfo relay) => UiDispatcher.Post(() =>
    {
        if (!Relays.Contains(relay)) Relays.Add(relay);
    });

    private void OnServerStats(object? sender, ServerStatusInformation data)
    {
        if (!_isUiVisible()) return;
        UiDispatcher.Post(() =>
        {
            ServerStatsStatus = data.Uptime == -1 ? "Rejected" : "Enabled";
            UpdateStat(nameof(data.LastTcpSocketCreationLatency), data.LastTcpSocketCreationLatency);
            UpdateStat(nameof(data.AverageTcpSocketCreationLatency), data.AverageTcpSocketCreationLatency);
            UpdateStat(nameof(data.TotalTcpSocketCreations), data.TotalTcpSocketCreations);
            UpdateStat(nameof(data.ActiveTcpSockets), data.ActiveTcpSockets);
            UpdateStat(nameof(data.TotalLNServers), data.TotalLNServers);
            UpdateStat(nameof(data.TotalThreads), data.TotalThreads);
            UpdateStat(nameof(data.GCTotalMemory), data.GCTotalMemory);
            UpdateStat(nameof(data.GCMemoryLoadBytes), data.GCMemoryLoadBytes);
            UpdateStat(nameof(data.GCHeapSizeBytes), data.GCHeapSizeBytes);
            UpdateStat(nameof(data.GCTotalCommittedBytes), data.GCTotalCommittedBytes);
            UpdateStat(nameof(data.TotalUpstreamBytes), data.TotalUpstreamBytes);
            UpdateStat(nameof(data.TotalDownstreamBytes), data.TotalDownstreamBytes);
            UpdateStat(nameof(data.Uptime), data.Uptime);
            UpdateStat(nameof(data.TotalKeepAliveHttpConnections), data.TotalKeepAliveHttpConnections);
            UpdateStat(nameof(data.CurrentClientChannelsCount), data.CurrentClientChannelsCount);
            UpdateStat(nameof(data.CurrentClientConnectionsCount), data.CurrentClientConnectionsCount);
            UpdateStat(nameof(data.CurrentClientTotalUpstream), data.CurrentClientTotalUpstream);
            UpdateStat(nameof(data.CurrentClientTotalDownstream), data.CurrentClientTotalDownstream);
            UpdateStat(nameof(data.CurrentClientPacketLossPercent), data.CurrentClientPacketLossPercent);
            UpdateStat(nameof(data.CurrentClientLatencyMiliseconds), data.CurrentClientLatencyMiliseconds);

            void UpdateStat(string name, object raw)
            {
                var value = name == nameof(data.Uptime) && raw is long ticks && ticks >= 0
                    ? TimeSpan.FromTicks(ticks).ToString()
                    : raw.ToString() ?? "null";
                var item = ServerStats.FirstOrDefault(x => x.Name == name);
                if (item is null) ServerStats.Add(new StatItem(name, value, raw));
                else item.Update(value, raw);
            }
        });
    }

    private async Task RunTelemetryLoopAsync(CancellationToken token)
    {
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
            var hidden = false;
            while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false))
            {
                if (!_isUiVisible())
                {
                    hidden = true;
                    continue;
                }
                if (!IsConnected || _manager?.LiteNetStats is not { } stats) continue;
                var bytesIn = (ulong)stats.BytesReceived;
                var bytesOut = (ulong)stats.BytesSent;
                if (hidden)
                {
                    // The traffic of all the time it was hidden is not the rate of the last second.
                    hidden = false;
                    (_lastBytesIn, _lastBytesOut) = (bytesIn, bytesOut);
                }
                var deltaIn = bytesIn >= _lastBytesIn ? bytesIn - _lastBytesIn : 0;
                var deltaOut = bytesOut >= _lastBytesOut ? bytesOut - _lastBytesOut : 0;
                _lastBytesIn = bytesIn;
                _lastBytesOut = bytesOut;
                await UiDispatcher.InvokeAsync(() =>
                {
                    InboundRate = MozStatic.HumanReadable(deltaIn) + "/s";
                    OutboundRate = MozStatic.HumanReadable(deltaOut) + "/s";
                    TotalIn = MozStatic.HumanReadable(bytesIn);
                    TotalOut = MozStatic.HumanReadable(bytesOut);
                    Uptime = (_connectedAt is null ? TimeSpan.Zero : DateTimeOffset.UtcNow - _connectedAt.Value).ToString(@"dd\.hh\:mm\:ss");
                    ActiveConnections = Safe(() => _manager.TotalConnections);
                    Channels = Safe(() => _manager.TotalChannels);
                    if (LinkStatsRequested) RefreshLinkStats();
                    AddSample((List<double>)InboundHistory, deltaIn);
                    AddSample((List<double>)OutboundHistory, deltaOut);
                    GraphVersion++;
                });
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private const int LogBatchMs = 500;
    private int _logBatchPlanned;

    /// <summary>
    /// From any thread. <see cref="Log"/> is one long text, so every change copies all of it (up to 512 KB) and the log view
    /// lays it out again; browsing through the tunnel brings dozens of lines a second. They are shown together instead.
    /// </summary>
    private void AppendLog(string message)
    {
        _deferredLogs.Enqueue(message);
        while (_deferredLogs.Count > 4096) _deferredLogs.TryDequeue(out _);
        if (!_isUiVisible() || Interlocked.Exchange(ref _logBatchPlanned, 1) != 0) return;
        _ = Task.Delay(LogBatchMs).ContinueWith(_ => UiDispatcher.Post(() =>
        {
            Volatile.Write(ref _logBatchPlanned, 0);
            if (_isUiVisible()) ShowDeferredLogs(); // otherwise when it is shown again
        }), TaskScheduler.Default);
    }

    private void ShowDeferredLogs()
    {
        if (_deferredLogs.IsEmpty) return;
        var text = new StringBuilder(Log);
        while (_deferredLogs.TryDequeue(out var message)) text.Append(Environment.NewLine).Append(message);
        if (text.Length > 256 * 1024) text.Remove(0, text.Length - 192_000);
        Log = text.ToString();
    }

    public void UpdateProfileMetadata(string name, bool autoConnectAtLaunch)
    {
        Profile.Name = name;
        Profile.AutoConnectAtLaunch = autoConnectAtLaunch;
        Name = name;
    }

    public void ResumeUiUpdates()
    {
        UiDispatcher.Post(() =>
        {
            ShowDeferredLogs();
            GraphVersion++;
        });
    }

    private static void AddSample(List<double> samples, double value)
    {
        samples.Add(value);
        if (samples.Count > 90) samples.RemoveAt(0);
    }

    private static int Safe(Func<int> getValue) { try { return getValue(); } catch { return 0; } }
    private static string? NullIfEmpty(string value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    private static string NormalizeServer(string value) => value.Trim().TrimEnd('/') + "/";

    private static bool TrySplitEndpoint(string endpoint, out string host, out ushort port)
    {
        host = string.Empty;
        port = 0;
        var trimmed = endpoint.Trim();
        var split = trimmed.LastIndexOf(':');
        if (split < 1 || !ushort.TryParse(trimmed[(split + 1)..], out port) || port == 0) return false;
        host = trimmed[..split].Trim('[', ']');
        return host.Length > 0;
    }

    public async Task EnsureVoMProxyStartedAsync()
    {
        if (!IsVoM || OperatingSystem.IsAndroid() || !IsConnected)
            return;
        if (_vomProxy is { IsRunning: true })
            return;

        try
        {
            var runner = new VoMProxyRunner();
            await runner.StartAsync(TunUpstreamPort, SocksPort, HttpPort, VlessOutbound!, _lifetime.Token);
            if (!IsConnected || _disconnecting)
            {
                await runner.DisposeAsync();
                return;
            }
            _vomProxy = runner;
            UiDispatcher.Post(() =>
            {
                HttpStatus = "sing-box VoM ready";
                AppendLog($"[VoM] sing-box inbounds active: SOCKS5 :{SocksPort}, HTTP :{HttpPort} -> VLESS :{TunUpstreamPort}");
            });
        }
        catch (Exception ex)
        {
            UiDispatcher.Post(() =>
            {
                ErrorMessage = $"VoM sing-box proxy failed: {ex.Message}";
                AppendLog($"[VoM] {ex}");
            });
        }
    }

    public async ValueTask DisposeAsync()
    {
        ConnectionTuning.Changed -= OnConnectionTuningChanged;
        ConnectionTuning.AliveChecks -= CheckAliveAsync;
        _lifetime.Cancel();
        await DisconnectCoreAsync();
        if (_telemetryTask is not null) await _telemetryTask;
        PortAllocator.Release(SocksPort);
        PortAllocator.Release(HttpPort);
        if (_mozTunnelPort > 0) PortAllocator.Release(_mozTunnelPort);
        _lifetime.Dispose();
    }
}

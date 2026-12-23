using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Threading;

namespace MozUtil.Net
{
    /// <summary>
    /// Platform-specific network discovery, socket binding, per-network DNS, and secondary-network demand
    /// (used on Android via ConnectivityManager and android_setsocknetwork).
    /// </summary>
    public interface INetworkPathPlatform
    {
        bool IsBindingSupported { get; }
        bool IsThirdPartyVpnActive { get; }
        /// <summary>It calls <see cref="NetworkPathMonitor.Invalidate"/> after every change, so there is no need to keep asking.</summary>
        bool ReportsChanges => false;
        IReadOnlyList<NetworkPath> Scan();
        void Bind(Socket socket, NetworkPath path);
        IPAddress[] ResolveHost(string host, NetworkPath path);
        IPAddress? FindSourceAddress(IPAddress server);
        void SetSecondaryNetworkDemand(bool active);
    }

    public static class NetworkPathPlatform
    {
        private static volatile INetworkPathPlatform? _current;

        public static INetworkPathPlatform? Current => _current;

        public static void Register(INetworkPathPlatform? platform)
        {
            _current = platform;
            NetworkPathMonitor.Shared.Invalidate();
            if (platform != null && NetworkPathDemand.HasDemand)
                platform.SetSecondaryNetworkDemand(true);
        }
    }

    /// <summary>
    /// Reference-counted demand for keeping secondary networks (e.g. Android cellular alongside Wi-Fi) active
    /// only while a multi-interface connection or the Network interfaces settings view needs them.
    /// </summary>
    public static class NetworkPathDemand
    {
        private static int _count;

        public static bool HasDemand => Volatile.Read(ref _count) > 0;

        public static IDisposable Acquire()
        {
            if (Interlocked.Increment(ref _count) == 1)
                NetworkPathPlatform.Current?.SetSecondaryNetworkDemand(true);
            return new Lease();
        }

        private sealed class Lease : IDisposable
        {
            private int _disposed;

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) != 0)
                    return;
                if (Interlocked.Decrement(ref _count) == 0)
                    NetworkPathPlatform.Current?.SetSecondaryNetworkDemand(false);
            }
        }
    }
}

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;

namespace MozUtil.Net
{
    public enum NetworkPathMode
    {
        /// <summary>Use every usable interface, including ones that appear later.</summary>
        All,
        /// <summary>Stay on the interface the connection started with; move only when it goes away.</summary>
        Single
    }

    /// <summary>Which interfaces connections may use. Immutable; assign a new one to change a live connection.</summary>
    public sealed class NetworkPathPolicy
    {
        public static readonly NetworkPathPolicy Default = new(NetworkPathMode.All, Array.Empty<string>());

        public NetworkPathPolicy(NetworkPathMode mode, IEnumerable<string> excluded, bool allowMeteredWithUnmetered = false)
        {
            Mode = mode;
            Excluded = new HashSet<string>(excluded.Where(n => !string.IsNullOrWhiteSpace(n)).Select(n => n.Trim()), StringComparer.Ordinal);
            AllowMeteredWithUnmetered = allowMeteredWithUnmetered;
        }

        public NetworkPathMode Mode { get; }
        /// <summary>Names of interfaces that are never used, whatever the mode.</summary>
        public HashSet<string> Excluded { get; }
        /// <summary>
        /// When false, metered interfaces (e.g. Android cellular) are not used alongside an unmetered interface (Wi-Fi),
        /// though they remain usable when no unmetered interface is available.
        /// </summary>
        public bool AllowMeteredWithUnmetered { get; }

        /// <summary><c>MOZ_PATHS=all|single</c> and <c>MOZ_PATHS_EXCLUDE=wlan1,...</c> (CLI and tests); null when neither is set.</summary>
        public static NetworkPathPolicy? FromEnvironment()
        {
            string? mode = Environment.GetEnvironmentVariable("MOZ_PATHS");
            string? exclude = Environment.GetEnvironmentVariable("MOZ_PATHS_EXCLUDE");
            if (string.IsNullOrWhiteSpace(mode) && string.IsNullOrWhiteSpace(exclude))
                return null;
            return new NetworkPathPolicy(
                string.Equals(mode, "single", StringComparison.OrdinalIgnoreCase) ? NetworkPathMode.Single : NetworkPathMode.All,
                (exclude ?? string.Empty).Split(','));
        }
    }

    /// <summary>What one connection should use right now.</summary>
    public sealed class NetworkPathSelection
    {
        public static readonly NetworkPathSelection System = new(Array.Empty<NetworkPath>(), false, false);
        public static readonly NetworkPathSelection None = new(Array.Empty<NetworkPath>(), false, true);

        public NetworkPathSelection(IReadOnlyList<NetworkPath> paths, bool bind, bool blocked = false, bool bindProbes = false)
        {
            BindProbes = bind || bindProbes;
            Paths = paths;
            Bind = bind;
            IsBlocked = blocked;
        }

        /// <summary>Interfaces to use, the system's own choice first. Empty: leave it to the system, or see <see cref="IsBlocked"/>.</summary>
        public IReadOnlyList<NetworkPath> Paths { get; }
        /// <summary>
        /// Whether sockets are bound to their path. With one interface and nothing to choose they are not, so a plain setup
        /// keeps following the system's routing exactly as before; the path is then only a label.
        /// </summary>
        public bool Bind { get; }
        /// <summary>
        /// Whether sockets that ask STUN servers are bound to their path. Also while our own tunnel is up: it leaves out the Moz
        /// server but not them, so they would see the port of the tunnel program's socket instead of ours.
        /// </summary>
        public bool BindProbes { get; }
        /// <summary>There are interfaces, but the user turned all of them off.</summary>
        public bool IsBlocked { get; }
        public bool IsSystemRouted => Paths.Count == 0 && !IsBlocked;

        public bool Contains(NetworkPath? path) => path != null && Paths.Any(p => p.Key == path.Key);
    }

    /// <summary>
    /// One connection's view of the interfaces: applies the policy to the current snapshot and remembers the interface the
    /// connection started with. Thread safe and cheap to poll.
    /// </summary>
    public sealed class NetworkPathSet
    {
        /// <summary>Our own TUN devices: traffic the system would send there is ours to route around it.</summary>
        private static readonly string[] OwnTunnels = { "moz-tun", "MozTun" };
        internal static bool IsOwnTunnel(string name) => OwnTunnels.Contains(name, StringComparer.Ordinal);

        private readonly NetworkPathMonitor _monitor;
        private readonly Func<IPAddress, IPAddress?> _sourceLookup;
        private readonly Func<bool> _bindingSupported;
        private readonly object _lock = new();
        private NetworkPathPolicy _policy;
        private IPAddress? _server;
        private string? _startedOn;
        private NetworkPathSelection? _selection;
        private int _selectionVersion = -1;
        private bool _selectionSupported;
        private string _lastLogged = string.Empty;

        public NetworkPathSet(NetworkPathPolicy? policy = null, NetworkPathMonitor? monitor = null,
            Func<IPAddress, IPAddress?>? sourceLookup = null, Func<bool>? bindingSupported = null)
        {
            _policy = policy ?? NetworkPathPolicy.Default;
            _monitor = monitor ?? NetworkPathMonitor.Shared;
            _sourceLookup = sourceLookup ?? FindSourceAddress;
            _bindingSupported = bindingSupported ?? (() => NetworkPathBinder.IsSupported);
        }

        public NetworkPathPolicy Policy
        {
            get { lock (_lock) return _policy; }
            set { lock (_lock) { _policy = value; _selection = null; } }
        }

        /// <summary>In standby metered interfaces beside unmetered ones are not used, whatever the policy says.</summary>
        public bool PowerSaving
        {
            get { lock (_lock) return _powerSaving; }
            set { lock (_lock) { if (_powerSaving == value) return; _powerSaving = value; _selection = null; } }
        }
        private bool _powerSaving;

        /// <summary>
        /// A second network has to be asked for (Android switches its mobile data off beside Wi-Fi), which keeps another radio on.
        /// </summary>
        public bool WantsSecondary
        {
            get { lock (_lock) return _policy.Mode == NetworkPathMode.All && _policy.AllowMeteredWithUnmetered && !_powerSaving; }
        }

        /// <summary>The Moz server, used to ask the system which interface it would take.</summary>
        public IPAddress? Server
        {
            get { lock (_lock) return _server; }
            set { lock (_lock) { _server = value; _selection = null; } }
        }

        /// <summary>The interface still exists with the same address (it may be turned off by the policy).</summary>
        public bool IsPresent(NetworkPath path) => _monitor.Current.Usable.Any(p => p.Key == path.Key);

        /// <summary>There is some interface to use, even if the selection leaves the choice to the system.</summary>
        public bool HasInterfaces => _monitor.Current.Usable.Count > 0;

        public NetworkPathSelection Current
        {
            get
            {
                bool supported = _bindingSupported();
                NetworkPathSnapshot snapshot = supported ? _monitor.Current : NetworkPathSnapshot.Empty;
                lock (_lock)
                {
                    if (_selection != null && _selectionVersion == snapshot.Version && _selectionSupported == supported)
                        return _selection;
                    _selection = supported ? Select(snapshot) : NetworkPathSelection.System;
                    _selectionVersion = snapshot.Version;
                    _selectionSupported = supported;
                    string text = _selection.IsBlocked ? "every interface is turned off"
                        : _selection.IsSystemRouted ? "system routing"
                        : string.Join(", ", _selection.Paths) + (_selection.Bind ? string.Empty : " (not bound)");
                    if (text != _lastLogged)
                        Logger.Log($"[Net] Interfaces for this connection: {text}.");
                    _lastLogged = text;
                    return _selection;
                }
            }
        }

        private NetworkPathSelection Select(NetworkPathSnapshot snapshot)
        {
            if (_server != null && IPAddress.IsLoopback(_server))
                return NetworkPathSelection.System;

            if (NetworkPathPlatform.Current?.IsThirdPartyVpnActive == true)
                return NetworkPathSelection.System;

            IReadOnlyList<NetworkPath> usable = snapshot.Usable;
            if (usable.Count == 0)
                return NetworkPathSelection.System;

            IPAddress? source = _server == null ? null : _sourceLookup(_server);
            NetworkPath? system = source == null ? null
                : snapshot.Interfaces.FirstOrDefault(p => source.Equals(p.Address4) || source.Equals(p.Address6));
            // Another VPN owns the way to the server: binding to a physical interface would silently leave that VPN.
            if (system is { Kind: NetworkPathKind.Tunnel } && !IsOwnTunnel(system.Name))
                return NetworkPathSelection.System;

            NetworkPath[] allowed = usable.Where(p => !_policy.Excluded.Contains(p.Name))
                .OrderBy(p => system != null && p.Key == system.Key ? 0 : 1).ToArray();
            if (allowed.Length == 0)
                return NetworkPathSelection.None;

            if ((!_policy.AllowMeteredWithUnmetered || _powerSaving) && allowed.Any(p => !p.IsMetered))
                allowed = allowed.Where(p => !p.IsMetered).ToArray();

            if (_policy.Mode == NetworkPathMode.Single)
            {
                NetworkPath chosen = allowed.FirstOrDefault(p => p.Name == _startedOn) ?? allowed[0];
                _startedOn = chosen.Name;
                return new NetworkPathSelection(new[] { chosen }, bind: true);
            }
            _startedOn ??= allowed[0].Name;
            bool aroundOwnTunnel = snapshot.Interfaces.Any(p => IsOwnTunnel(p.Name)) &&
                                   !snapshot.Interfaces.Any(p => p.Kind == NetworkPathKind.Tunnel && !IsOwnTunnel(p.Name));
            return new NetworkPathSelection(allowed, bind: usable.Count > 1, bindProbes: aroundOwnTunnel);
        }

        /// <summary>The local address the system would use towards <paramref name="server"/> (a route lookup, nothing is sent).</summary>
        private static IPAddress? FindSourceAddress(IPAddress server)
        {
            if (NetworkPathPlatform.Current is { } platform)
                return platform.FindSourceAddress(server);

            try
            {
                using var socket = new Socket(server.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
                socket.Connect(new IPEndPoint(server, 9));
                return (socket.LocalEndPoint as IPEndPoint)?.Address;
            }
            catch (SocketException)
            {
                return null;
            }
        }
    }
}

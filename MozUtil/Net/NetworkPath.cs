using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace MozUtil.Net
{
    public enum NetworkPathKind
    {
        Other,
        Ethernet,
        WiFi,
        Cellular,
        /// <summary>A phone sharing its connection over USB.</summary>
        UsbTethering,
        /// <summary>A VPN or other tunnel device: never used as a path of its own.</summary>
        Tunnel
    }

    /// <summary>One network interface as a possible way out to the server. Immutable; see <see cref="NetworkPathMonitor"/>.</summary>
    public sealed class NetworkPath
    {
        public string Name { get; init; } = string.Empty;
        /// <summary>The adapter's description (Windows); the same as <see cref="Name"/> on Linux.</summary>
        public string Description { get; init; } = string.Empty;
        public int Index4 { get; init; }
        public int Index6 { get; init; }
        public NetworkPathKind Kind { get; init; }
        public IPAddress? Address4 { get; init; }
        /// <summary>A global IPv6 address (link-local ones do not count).</summary>
        public IPAddress? Address6 { get; init; }
        public bool HasDefaultRoute4 { get; init; }
        public bool HasDefaultRoute6 { get; init; }
        /// <summary>Metric of the best default route (lower wins); <see cref="int.MaxValue"/> when unknown.</summary>
        public int Metric { get; init; } = int.MaxValue;
        /// <summary>True when the OS reports the network as metered (e.g. cellular data on Android).</summary>
        public bool IsMetered { get; init; }
        /// <summary>Platform network handle (Android <c>Network.NetworkHandle</c>); 0 when unused.</summary>
        public long PlatformHandle { get; init; }

        public bool CanReach4 => Address4 != null && HasDefaultRoute4;
        public bool CanReach6 => Address6 != null && HasDefaultRoute6;
        /// <summary>Has an address and a default route of its own, and is not a tunnel.</summary>
        public bool IsUsable => Kind != NetworkPathKind.Tunnel && (CanReach4 || CanReach6);

        public bool CanReach(AddressFamily family) => family == AddressFamily.InterNetworkV6 ? CanReach6 : CanReach4;

        /// <summary>
        /// Identifies the interface together with the network it is on: joining another network (a new IPv4 address or a
        /// new Android network handle) makes it a new path, because sockets opened on the old one are dead. IPv6 counts
        /// only without IPv4, since privacy addresses change on the same network.
        /// </summary>
        public string Key => PlatformHandle != 0
            ? $"{Name}|{PlatformHandle}|{Address4 ?? Address6}"
            : Name + "|" + (Address4 ?? Address6);

        public override string ToString() => $"{Name} ({Kind}, {Address4 ?? Address6})";
    }

    /// <summary>All interfaces at one moment, usable ones first in the system's own order of preference.</summary>
    public sealed class NetworkPathSnapshot
    {
        public static readonly NetworkPathSnapshot Empty = new(0, Array.Empty<NetworkPath>());

        public NetworkPathSnapshot(int version, IReadOnlyList<NetworkPath> interfaces)
        {
            Version = version;
            Interfaces = interfaces.OrderBy(p => p.IsUsable ? 0 : 1).ThenBy(p => p.Metric)
                .ThenBy(p => p.Name, StringComparer.Ordinal).ToArray();
            Usable = Interfaces.Where(p => p.IsUsable).ToArray();
        }

        /// <summary>Changes whenever an interface, address or default route does.</summary>
        public int Version { get; }
        public IReadOnlyList<NetworkPath> Interfaces { get; }
        public IReadOnlyList<NetworkPath> Usable { get; }
    }

    /// <summary>Reads the system's interfaces. No UI and no threads; callers go through <see cref="NetworkPathMonitor"/>.</summary>
    public static class NetworkPathScanner
    {
        public static List<NetworkPath> Scan()
        {
            if (NetworkPathPlatform.Current is { } platform)
                return new List<NetworkPath>(platform.Scan());

            var paths = new List<NetworkPath>();
            Dictionary<string, int>? routes4 = null, routes6 = null;
            bool linux = OperatingSystem.IsLinux();
            if (linux)
            {
                // .NET only lists gateways with an address, which misses point-to-point default routes (modems), and has
                // no metric. /proc/net/route is the main table, so sing-box's own table does not show up in it.
                routes4 = ParseRoutes4(ReadLines("/proc/net/route"));
                routes6 = ParseRoutes6(ReadLines("/proc/net/ipv6_route"));
            }

            foreach (NetworkInterface nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback || nic.OperationalStatus is
                        OperationalStatus.Down or OperationalStatus.NotPresent or OperationalStatus.LowerLayerDown)
                    continue;
                try
                {
                    IPInterfaceProperties properties = nic.GetIPProperties();
                    IPAddress? v4 = null, v6 = null;
                    foreach (UnicastIPAddressInformation unicast in properties.UnicastAddresses)
                    {
                        IPAddress address = unicast.Address;
                        if (address.AddressFamily == AddressFamily.InterNetwork)
                        {
                            byte[] b = address.GetAddressBytes();
                            if (v4 == null && !(b[0] == 169 && b[1] == 254))
                                v4 = address;
                        }
                        else if (v6 == null && !address.IsIPv6LinkLocal && !address.IsIPv6SiteLocal && !address.IsIPv6Multicast)
                        {
                            v6 = address;
                        }
                    }

                    int metric = int.MaxValue;
                    bool default4, default6;
                    if (linux)
                    {
                        default4 = routes4!.TryGetValue(nic.Name, out int m4);
                        default6 = routes6!.TryGetValue(nic.Name, out int m6);
                        if (default4) metric = m4;
                        else if (default6) metric = m6;
                    }
                    else
                    {
                        default4 = properties.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any));
                        default6 = properties.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetworkV6 && !g.Address.Equals(IPAddress.IPv6Any));
                    }

                    paths.Add(new NetworkPath
                    {
                        Name = nic.Name,
                        Description = nic.Description,
                        Index4 = Try(() => properties.GetIPv4Properties()?.Index ?? 0),
                        Index6 = Try(() => properties.GetIPv6Properties()?.Index ?? 0),
                        Kind = linux ? ClassifyLinux(nic.Name) : ClassifyByType(nic.NetworkInterfaceType, nic.Name, nic.Description),
                        Address4 = v4,
                        Address6 = v6,
                        HasDefaultRoute4 = default4,
                        HasDefaultRoute6 = default6,
                        Metric = metric
                    });
                }
                catch (Exception ex) when (ex is NetworkInformationException or IOException or PlatformNotSupportedException)
                {
                    // The interface went away while it was being read.
                }
            }
            return paths;
        }

        /// <summary>Interface name -> best metric of its IPv4 default routes, from /proc/net/route.</summary>
        public static Dictionary<string, int> ParseRoutes4(IEnumerable<string> lines)
        {
            var result = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (string line in lines.Skip(1))
            {
                // Iface Destination Gateway Flags RefCnt Use Metric Mask ...
                string[] f = line.Split(new[] { '\t', ' ' }, StringSplitOptions.RemoveEmptyEntries);
                if (f.Length < 8 || f[1] != "00000000" || f[7] != "00000000")
                    continue;
                if (!IsUsableRoute(f[3]) || !int.TryParse(f[6], out int metric))
                    continue;
                if (!result.TryGetValue(f[0], out int known) || metric < known)
                    result[f[0]] = metric;
            }
            return result;
        }

        /// <summary>Interface name -> best metric of its IPv6 default routes, from /proc/net/ipv6_route.</summary>
        public static Dictionary<string, int> ParseRoutes6(IEnumerable<string> lines)
        {
            var result = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (string line in lines)
            {
                // dest destlen src srclen nexthop metric refcnt use flags iface
                string[] f = line.Split(new[] { '\t', ' ' }, StringSplitOptions.RemoveEmptyEntries);
                if (f.Length < 10 || f[1] != "00" || f[0].Trim('0').Length != 0 || f[9] == "lo")
                    continue;
                if (!IsUsableRoute(f[8]) ||
                    !uint.TryParse(f[5], System.Globalization.NumberStyles.HexNumber, null, out uint raw))
                    continue;
                int metric = (int)Math.Min(raw, int.MaxValue);
                if (!result.TryGetValue(f[9], out int known) || metric < known)
                    result[f[9]] = metric;
            }
            return result;
        }

        /// <summary>RTF_UP set and RTF_REJECT ("unreachable default") not set.</summary>
        private static bool IsUsableRoute(string flagsHex) =>
            uint.TryParse(flagsHex, System.Globalization.NumberStyles.HexNumber, null, out uint flags) &&
            (flags & 0x0001) != 0 && (flags & 0x0200) == 0;

        private static NetworkPathKind ClassifyLinux(string name)
        {
            string sys = "/sys/class/net/" + name;
            string uevent = string.Join("\n", ReadLines(sys + "/uevent"));
            if (uevent.Contains("DEVTYPE=wwan", StringComparison.Ordinal) || name.StartsWith("wwan", StringComparison.Ordinal))
                return NetworkPathKind.Cellular;
            if (Directory.Exists(sys + "/wireless") || Directory.Exists(sys + "/phy80211") ||
                uevent.Contains("DEVTYPE=wlan", StringComparison.Ordinal))
                return NetworkPathKind.WiFi;

            bool hasDevice = Directory.Exists(sys + "/device");
            string type = ReadLines(sys + "/type").FirstOrDefault()?.Trim() ?? string.Empty;
            // ARPHRD_NONE (tun, WireGuard), IPIP, IP6IP6, SIT, IPGRE. A modem in raw-IP mode is ARPHRD_NONE too, but has a device.
            if (File.Exists(sys + "/tun_flags") || uevent.Contains("DEVTYPE=wireguard", StringComparison.Ordinal) ||
                (!hasDevice && type is "65534" or "768" or "769" or "776" or "778"))
                return NetworkPathKind.Tunnel;
            if (name.StartsWith("ppp", StringComparison.Ordinal))
                return NetworkPathKind.Other;
            string driver = string.Empty;
            try { driver = Path.GetFileName(new FileInfo(sys + "/device/driver").LinkTarget ?? string.Empty); } catch { }
            if (driver is "rndis_host" or "ipheth")
                return NetworkPathKind.UsbTethering;
            return type == "1" ? NetworkPathKind.Ethernet : NetworkPathKind.Other;
        }

        public static NetworkPathKind ClassifyByType(NetworkInterfaceType type, string name, string description)
        {
            string text = name + " " + description;
            foreach (string marker in new[] { "wintun", "wireguard", "tap-", "tunnel", "moztun", "sing-tun", "openvpn", "tailscale", "zerotier", " vpn" })
            {
                if (text.Contains(marker, StringComparison.OrdinalIgnoreCase))
                    return NetworkPathKind.Tunnel;
            }
            if (text.Contains("Remote NDIS", StringComparison.OrdinalIgnoreCase) ||
                text.Contains("Apple Mobile Device Ethernet", StringComparison.OrdinalIgnoreCase))
                return NetworkPathKind.UsbTethering;
            return type switch
            {
                NetworkInterfaceType.Tunnel or NetworkInterfaceType.Ppp => NetworkPathKind.Tunnel,
                NetworkInterfaceType.Wireless80211 => NetworkPathKind.WiFi,
                NetworkInterfaceType.Wwanpp or NetworkInterfaceType.Wwanpp2 or NetworkInterfaceType.Wman => NetworkPathKind.Cellular,
                NetworkInterfaceType.Ethernet or NetworkInterfaceType.GigabitEthernet or NetworkInterfaceType.FastEthernetT
                    or NetworkInterfaceType.FastEthernetFx or NetworkInterfaceType.Ethernet3Megabit => NetworkPathKind.Ethernet,
                _ => NetworkPathKind.Other
            };
        }

        private static string[] ReadLines(string path)
        {
            try { return File.ReadAllLines(path); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return Array.Empty<string>(); }
        }

        private static int Try(Func<int> read)
        {
            try { return read(); }
            catch (NetworkInformationException) { return 0; }
        }
    }
}

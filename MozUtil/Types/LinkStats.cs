using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using MozUtil.Net;

namespace MozUtil.Types
{
    /// <summary>
    /// One row of the live per-link table: a UDP peer or roaming server port, an MPRoam stream connection, or a LiteNet
    /// channel. Byte counters are cumulative; the UI derives rates from consecutive snapshots by <see cref="Key"/>.
    /// </summary>
    public struct LinkStat
    {
        /// <summary>Stable identity across snapshots (rows are updated in place by key).</summary>
        public string Key;
        public string Label;
        public string State;
        public long TxBytes;
        public long RxBytes;
        /// <summary>False for rows that are winding down or idle (dimmed in the UI).</summary>
        public bool Active;
        /// <summary>Everything known about the link, in words, for the details card; null = nothing beyond the columns.</summary>
        public (string Name, string Value)[]? Details;
        /// <summary>Not a link but a line between two groups of rows; only <see cref="Key"/> is set.</summary>
        public bool IsSeparator;

        public static LinkStat Separator(string key) => new LinkStat(key, string.Empty, string.Empty, 0, 0, false) { IsSeparator = true };

        public LinkStat(string key, string label, string state, long txBytes, long rxBytes, bool active = true,
            (string Name, string Value)[]? details = null)
        {
            Key = key;
            Label = label;
            State = state;
            TxBytes = txBytes;
            RxBytes = rxBytes;
            Active = active;
            Details = details;
            IsSeparator = false;
        }

        /// <summary>"wlan1 (Wi-Fi), 192.168.1.5"; who picks the interface when none is known.</summary>
        internal static string DescribeNetwork(NetworkPath? path, AddressFamily family = AddressFamily.InterNetwork)
        {
            if (path == null)
                return "Chosen by the system";
            string kind = path.Kind switch
            {
                NetworkPathKind.WiFi => " (Wi-Fi)",
                NetworkPathKind.Ethernet => " (Ethernet)",
                NetworkPathKind.Cellular => " (cellular)",
                NetworkPathKind.UsbTethering => " (USB tethering)",
                NetworkPathKind.Tunnel => " (tunnel)",
                _ => string.Empty
            };
            IPAddress? address = family == AddressFamily.InterNetworkV6 ? path.Address6 : path.Address4;
            return path.Name + kind + (address == null ? string.Empty : ", " + address);
        }

        /// <summary>The address without the IPv4-in-IPv6 notation of dual-mode sockets.</summary>
        internal static string DescribeEndPoint(IPEndPoint endPoint) =>
            (endPoint.Address.IsIPv4MappedToIPv6 ? new IPEndPoint(endPoint.Address.MapToIPv4(), endPoint.Port) : endPoint).ToString();
    }

    /// <summary>Left column: the UDP side. Right column: stream connections (MPRoam) or LiteNet channels.</summary>
    public sealed class LinkStatsSnapshot
    {
        public string LeftTitle = "UDP";
        public string RightTitle = "Channels";
        public readonly List<LinkStat> Left = new List<LinkStat>();
        public readonly List<LinkStat> Right = new List<LinkStat>();

        public void Clear()
        {
            LeftTitle = "UDP";
            RightTitle = "Channels";
            Left.Clear();
            Right.Clear();
        }
    }
}

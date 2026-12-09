using System.Collections.Generic;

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

        public LinkStat(string key, string label, string state, long txBytes, long rxBytes, bool active = true)
        {
            Key = key;
            Label = label;
            State = state;
            TxBytes = txBytes;
            RxBytes = rxBytes;
            Active = active;
        }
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

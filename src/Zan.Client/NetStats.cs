using System;
using System.Collections.Generic;

namespace ZAN.Client
{
    /// <summary>Numbers for the ping display and the network stats window.</summary>
    public sealed class NetStats
    {
        public const int History = 60;

        public struct Second
        {
            /// <summary>Round trip in milliseconds, -1 when the ping got lost, -2 without a connection.</summary>
            public int Ping;
            public int BytesIn, BytesOut;
        }

        public sealed class ModUse { public long BytesIn, BytesOut; public int InPerSecond, OutPerSecond; internal int In, Out; }

        /// <summary>The last minute, oldest first.</summary>
        public readonly List<Second> Seconds = new List<Second>();
        public readonly Dictionary<string, ModUse> Mods = new Dictionary<string, ModUse>();
        public int Ping { get; internal set; } = -1;
        internal int BytesIn, BytesOut;

        public int Jitter
        {
            get
            {
                int sum = 0, count = 0, last = -1;
                foreach (Second s in Seconds)
                {
                    if (s.Ping < 0) continue;
                    if (last >= 0) { sum += Math.Abs(s.Ping - last); count++; }
                    last = s.Ping;
                }
                return count == 0 ? 0 : sum / count;
            }
        }

        public int LossPercent
        {
            get
            {
                int lost = 0, all = 0;
                foreach (Second s in Seconds) if (s.Ping > -2) { all++; if (s.Ping == -1) lost++; }
                return all == 0 ? 0 : (int)Math.Round(100.0 * lost / all);
            }
        }

        internal ModUse For(string mod)
        {
            if (!Mods.TryGetValue(mod, out ModUse use)) Mods[mod] = use = new ModUse();
            return use;
        }

        internal void CloseSecond(int ping)
        {
            if (Seconds.Count >= History) Seconds.RemoveAt(0);
            Seconds.Add(new Second { Ping = ping, BytesIn = BytesIn, BytesOut = BytesOut });
            BytesIn = BytesOut = 0;
            foreach (ModUse m in Mods.Values)
            {
                m.InPerSecond = m.In; m.OutPerSecond = m.Out;
                m.BytesIn += m.In; m.BytesOut += m.Out;
                m.In = m.Out = 0;
            }
        }
    }
}

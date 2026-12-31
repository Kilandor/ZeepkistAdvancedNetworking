using System;
using System.Diagnostics;

namespace ZAN.Protocol
{
    /// <summary>Allows a number of units per second, with room for a short burst.</summary>
    public sealed class Bucket
    {
        private readonly double perSecond, most;
        private double left;
        private long last = Stopwatch.GetTimestamp();

        /// <param name="atLeast">The largest single amount that must be possible, whatever the rate.</param>
        public Bucket(double perSecond, double burstSeconds = 2, double atLeast = 0) { this.perSecond = perSecond; most = left = Math.Max(perSecond * burstSeconds, atLeast); }

        private void Refill()
        {
            long now = Stopwatch.GetTimestamp();
            if (left < most) left = Math.Min(most, left + (now - last) / (double)Stopwatch.Frequency * perSecond);
            last = now;
        }

        public bool IsHalfFull { get { Refill(); return left >= most / 2; } }

        public bool Take(double amount)
        {
            Refill();
            if (amount > left) return false;
            left -= amount;
            return true;
        }

        /// <summary>After a drop, everything the client kept arrives at once. That is not abuse.</summary>
        public void AllowBacklog(double seconds) => left = Math.Max(left, perSecond * seconds);
    }
}

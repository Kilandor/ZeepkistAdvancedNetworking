using System.Collections.Generic;

namespace ZAN.Protocol
{
    /// <summary>
    /// Numbers reliable messages per lane and keeps them until the other side has confirmed them,
    /// so nothing is lost or doubled when the connection drops or moves from UDP to WebSocket. Not thread safe.
    /// </summary>
    public sealed class LaneSet
    {
        private sealed class Lane { public uint Sent, Received; public readonly Queue<(uint number, byte[] frame)> Kept = new Queue<(uint, byte[])>(); }

        private readonly Lane[] lanes = new Lane[Wire.Lanes];
        /// <summary>Bytes sent but not confirmed yet.</summary>
        public int KeptBytes { get; private set; }

        public LaneSet() { for (int i = 0; i < lanes.Length; i++) lanes[i] = new Lane(); }

        /// <summary>Builds the frame for a message and remembers it.</summary>
        public byte[] Pack(byte lane, byte[] message)
        {
            Lane l = lanes[lane];
            byte[] frame = new ZanWriter(message.Length + 6).Byte((byte)Frame.Reliable).Byte(lane).UInt(++l.Sent).Raw(message, 0, message.Length).ToArray();
            l.Kept.Enqueue((l.Sent, frame));
            KeptBytes += frame.Length;
            return frame;
        }

        /// <summary>False when this message was already handled.</summary>
        public bool Accept(byte lane, uint number)
        {
            if (lane >= lanes.Length || number != lanes[lane].Received + 1) return false;
            lanes[lane].Received = number;
            return true;
        }

        public void WriteReceived(ZanWriter w) { foreach (Lane l in lanes) w.UInt(l.Received); }

        /// <summary>Forgets what the other side has.</summary>
        public void ReadConfirmed(ZanReader r)
        {
            foreach (Lane l in lanes)
            {
                uint has = r.UInt();
                while (l.Kept.Count > 0 && l.Kept.Peek().number <= has) KeptBytes -= l.Kept.Dequeue().frame.Length;
            }
        }

        /// <summary>Everything the other side has not confirmed, in order per lane.</summary>
        public List<byte[]> Unconfirmed()
        {
            var result = new List<byte[]>();
            foreach (Lane l in lanes) foreach (var kept in l.Kept) result.Add(kept.frame);
            return result;
        }
    }
}

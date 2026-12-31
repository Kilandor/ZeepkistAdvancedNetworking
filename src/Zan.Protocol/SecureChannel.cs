using System;
using System.Security.Cryptography;
using System.Text;

namespace ZAN.Protocol
{
    /// <summary>
    /// Encrypts and checks UDP packets with a key that was handed out over HTTPS: AES-CTR, then HMAC-SHA256 over everything.
    /// Built from what every .NET runtime has, because the game's runtime lacks AES-GCM.
    /// Packet: session id (8), packet number (8), encrypted data, check (16).
    /// </summary>
    public sealed class SecureChannel : IDisposable
    {
        public const int KeyBytes = 32, Overhead = 32;
        private const int HeaderBytes = 16, TagBytes = 16;

        public ulong SessionId { get; }
        private readonly Direction outgoing, incoming;
        private long sent;

        // The last 1024 packet numbers, so a copied packet is refused.
        private readonly ulong[] seen = new ulong[16];
        private ulong highest;

        public SecureChannel(ulong sessionId, byte[] key, bool isServer)
        {
            if (key.Length != KeyBytes) throw new ArgumentException("Wrong key length.", nameof(key));
            SessionId = sessionId;
            var toServer = new Direction(key, "zan client to server");
            var toClient = new Direction(key, "zan server to client");
            outgoing = isServer ? toClient : toServer;
            incoming = isServer ? toServer : toClient;
        }

        /// <summary>Which session a packet claims to be from. Nothing is checked yet.</summary>
        public static bool TryReadSession(byte[] packet, int length, out ulong sessionId)
        {
            sessionId = 0;
            if (length < Overhead) return false;
            sessionId = ReadULong(packet, 0);
            return true;
        }

        /// <summary>Writes the finished packet into <paramref name="output"/> and returns its length.</summary>
        public int Seal(byte[] data, int offset, int length, byte[] output)
        {
            lock (outgoing)
            {
                ulong number = (ulong)++sent;
                WriteULong(output, 0, SessionId);
                WriteULong(output, 8, number);
                outgoing.Crypt(number, data, offset, output, HeaderBytes, length);
                byte[] tag = outgoing.Mac.ComputeHash(output, 0, HeaderBytes + length);
                Buffer.BlockCopy(tag, 0, output, HeaderBytes + length, TagBytes);
                return HeaderBytes + length + TagBytes;
            }
        }

        /// <summary>Checks and decrypts a packet. Returns the data's length, or -1 when it must be ignored.</summary>
        public int Open(byte[] packet, int length, byte[] output)
        {
            if (length < Overhead) return -1;
            int size = length - Overhead;
            lock (incoming)
            {
                byte[] tag = incoming.Mac.ComputeHash(packet, 0, length - TagBytes);
                int difference = 0;
                for (int i = 0; i < TagBytes; i++) difference |= tag[i] ^ packet[length - TagBytes + i];
                if (difference != 0 || ReadULong(packet, 0) != SessionId) return -1;
                ulong number = ReadULong(packet, 8);
                if (!Unseen(number)) return -1;
                incoming.Crypt(number, packet, HeaderBytes, output, 0, size);
                return size;
            }
        }

        private bool Unseen(ulong number)
        {
            ulong window = (ulong)seen.Length * 64;
            if (number == 0) return false;
            if (number > highest)
            {
                ulong steps = Math.Min(number - highest, window);
                for (ulong i = 1; i <= steps; i++) Clear(number - steps + i);
                highest = number;
            }
            else if (highest - number >= window) return false;
            ulong slot = number / 64 % (ulong)seen.Length, bit = 1UL << (int)(number % 64);
            if ((seen[slot] & bit) != 0) return false;
            seen[slot] |= bit;
            return true;
        }

        private void Clear(ulong number) => seen[number / 64 % (ulong)seen.Length] &= ~(1UL << (int)(number % 64));

        private static ulong ReadULong(byte[] b, int at) { ulong v = 0; for (int i = 0; i < 8; i++) v |= (ulong)b[at + i] << (8 * i); return v; }
        private static void WriteULong(byte[] b, int at, ulong v) { for (int i = 0; i < 8; i++) b[at + i] = (byte)(v >> (8 * i)); }

        public void Dispose() { lock (outgoing) outgoing.Dispose(); lock (incoming) incoming.Dispose(); }

        private sealed class Direction : IDisposable
        {
            public readonly HMACSHA256 Mac;
            private readonly Aes aes;
            private readonly ICryptoTransform cipher;
            private byte[] counters = new byte[0], stream = new byte[0];

            public Direction(byte[] key, string name)
            {
                Mac = new HMACSHA256(Derive(key, name + " check"));
                aes = Aes.Create();
                aes.Mode = CipherMode.ECB; // only used to make the CTR key stream, never on data directly
                aes.Padding = PaddingMode.None;
                aes.Key = Derive(key, name + " encrypt");
                cipher = aes.CreateEncryptor();
            }

            private static byte[] Derive(byte[] key, string name) { using (var h = new HMACSHA256(key)) return h.ComputeHash(Encoding.ASCII.GetBytes(name)); }

            public void Crypt(ulong number, byte[] from, int fromAt, byte[] to, int toAt, int length)
            {
                if (length == 0) return;
                int size = (length + 15) / 16 * 16;
                if (counters.Length < size) { counters = new byte[size]; stream = new byte[size]; }
                for (int at = 0, block = 0; at < size; at += 16, block++)
                {
                    WriteULong(counters, at, number);
                    WriteULong(counters, at + 8, (ulong)block);
                }
                cipher.TransformBlock(counters, 0, size, stream, 0);
                for (int i = 0; i < length; i++) to[toAt + i] = (byte)(from[fromAt + i] ^ stream[i]);
            }

            public void Dispose() { Mac.Dispose(); cipher.Dispose(); aes.Dispose(); }
        }
    }
}

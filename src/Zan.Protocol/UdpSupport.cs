using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Net;
using LiteNetLib;
using LiteNetLib.Layers;

namespace ZAN.Protocol
{
    /// <summary>
    /// Encrypts every UDP packet. Packets without a valid session never reach LiteNetLib,
    /// so strangers can't connect, disconnect others or make the server answer.
    /// </summary>
    public sealed class SecureLayer : PacketLayerBase
    {
        private readonly Func<ulong, SecureChannel> findSession;
        private readonly ConcurrentDictionary<(long address, int port), SecureChannel> byAddress = new ConcurrentDictionary<(long, int), SecureChannel>();
        [ThreadStatic] private static byte[] sealBuffer, openBuffer;

        public SecureLayer(Func<ulong, SecureChannel> findSession) : base(SecureChannel.Overhead) { this.findSession = findSession; }

        private static (long, int) Key(IPEndPoint p)
        {
            byte[] b = p.Address.GetAddressBytes();
            return (b.Length == 4 ? BitConverter.ToInt32(b, 0) : BitConverter.ToInt64(b, 0) ^ (BitConverter.ToInt64(b, 8) * 397), p.Port);
        }

        /// <summary>The client knows its server before the first packet arrives.</summary>
        public void Bind(IPEndPoint address, SecureChannel channel) => byAddress[Key(address)] = channel;
        public void Forget(IPEndPoint address) => byAddress.TryRemove(Key(address), out _);
        /// <summary>Drops the addresses of sessions that are gone. Most are forgotten when they disconnect, but not everyone who sends a packet connects.</summary>
        public void ForgetEnded()
        {
            // Removes the pair, not the key: a new session may have taken over the address meanwhile.
            foreach (var pair in byAddress) if (findSession(pair.Value.SessionId) != pair.Value) ((ICollection<KeyValuePair<(long, int), SecureChannel>>)byAddress).Remove(pair);
        }
        public SecureChannel Find(IPEndPoint address) => byAddress.TryGetValue(Key(address), out SecureChannel channel) ? channel : null;

        public override void ProcessInboundPacket(ref IPEndPoint endPoint, ref byte[] data, ref int length)
        {
            SecureChannel channel = SecureChannel.TryReadSession(data, length, out ulong id) ? findSession(id) : null;
            if (channel == null) { length = 0; return; }
            byte[] plain = openBuffer ??= new byte[65536];
            int size = channel.Open(data, length, plain);
            if (size <= 0) { length = 0; return; }
            Buffer.BlockCopy(plain, 0, data, 0, size);
            length = size;
            (long, int) key = Key(endPoint);
            if (!byAddress.TryGetValue(key, out SecureChannel known) || known != channel) byAddress[key] = channel;
        }

        public override void ProcessOutBoundPacket(ref IPEndPoint endPoint, ref byte[] data, ref int offset, ref int length)
        {
            if (!byAddress.TryGetValue(Key(endPoint), out SecureChannel channel)) { length = 0; return; }
            byte[] packet = sealBuffer ??= new byte[65536];
            length = channel.Seal(data, offset, length, packet);
            data = packet;
            offset = 0;
        }
    }

    /// <summary>
    /// LiteNetLib counts a lost ping as a one-second round trip and then waits far too long before resending.
    /// This keeps the lowest recent round trip and sets the resend delay from that.
    /// </summary>
    public static class ResendTuning
    {
        public static void Update(NetPeer peer, int oneWayMs)
        {
            if (!(peer.Tag is Queue<int> recent)) peer.Tag = recent = new Queue<int>();
            recent.Enqueue(oneWayMs * 2);
            if (recent.Count > 10) recent.Dequeue();
            int lowest = int.MaxValue;
            foreach (int ms in recent) lowest = Math.Min(lowest, ms);
            peer.ResendRttMultiplier = 0;
            peer.ResendFixedDelay = lowest * 1.25f + 10;
        }
    }

    public static class UdpSettings
    {
        public const string ConnectKey = "zan";

        public static NetManager Create(INetEventListener listener, SecureLayer layer) => new NetManager(listener, layer)
        {
            UnsyncedEvents = true, UpdateTime = 5, ChannelsCount = Wire.Lanes, AutoRecycle = true, DisconnectTimeout = 5000, IPv6Enabled = false
        };

        /// <summary>Reliable frames keep their lane's order. Everything else may get lost or overtaken.</summary>
        public static void Send(NetPeer peer, byte[] frame)
        {
            if (frame[0] == (byte)Frame.Reliable) peer.Send(frame, frame[1], DeliveryMethod.ReliableOrdered);
            else if (frame[0] == (byte)Frame.Loose) peer.Send(frame, 0, DeliveryMethod.Unreliable);
            else peer.Send(frame, 0, DeliveryMethod.ReliableOrdered);
        }
    }
}

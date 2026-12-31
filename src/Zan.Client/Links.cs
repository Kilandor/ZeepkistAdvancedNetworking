using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Threading;
using System.Threading.Tasks;
using LiteNetLib;
using ZAN.Protocol;

namespace ZAN.Client
{
    /// <summary>A way to reach the relay. Frames and the end of the link are reported from other threads.</summary>
    internal abstract class Link
    {
        public Action<Link, byte[]> Received;
        public Action<Link> Lost;
        /// <summary>Why connecting failed, if known.</summary>
        public string Problem;
        public abstract bool IsUdp { get; }
        public abstract Task<bool> Connect(int timeoutMs);
        public abstract void Send(byte[] frame);
        public virtual void Flush() { }
        public abstract void Close();
    }

    internal sealed class UdpLink : Link, INetEventListener
    {
        private readonly string host;
        private readonly int port;
        private readonly SecureChannel channel;
        private readonly SecureLayer layer;
        private readonly NetManager net;
        private readonly TaskCompletionSource<bool> connected = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        private NetPeer peer;
        private volatile bool closing;

        public override bool IsUdp => true;

        public UdpLink(string host, int port, SecureChannel channel)
        {
            this.host = host; this.port = port; this.channel = channel;
            layer = new SecureLayer(id => id == channel.SessionId ? channel : null);
            net = UdpSettings.Create(this, layer);
        }

        public override async Task<bool> Connect(int timeoutMs)
        {
            try
            {
                IPAddress address = (await Dns.GetHostAddressesAsync(host).ConfigureAwait(false)).FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork);
                if (address == null || !net.Start()) return false;
                var target = new IPEndPoint(address, port);
                layer.Bind(target, channel);
                peer = net.Connect(target, UdpSettings.ConnectKey);
            }
            catch (SocketException e) { Problem = e.Message; return false; }
            return await Task.WhenAny(connected.Task, Task.Delay(timeoutMs)).ConfigureAwait(false) == connected.Task && connected.Task.Result;
        }

        public override void Send(byte[] frame) => UdpSettings.Send(peer, frame);
        public override void Flush() => net.TriggerUpdate();

        public override void Close()
        {
            if (closing) return;
            closing = true;
            // Stopping waits for the network threads, which the game shouldn't.
            Task.Run(() => net.Stop());
        }

        public void OnPeerConnected(NetPeer p) => connected.TrySetResult(true);
        public void OnPeerDisconnected(NetPeer p, DisconnectInfo info) { if (connected.Task.IsCompleted) Problem = info.Reason.ToString(); if (!connected.TrySetResult(false) && !closing) Lost(this); }
        public void OnNetworkReceive(NetPeer p, NetPacketReader reader, byte lane, DeliveryMethod method) => Received(this, reader.GetRemainingBytes());
        public void OnNetworkLatencyUpdate(NetPeer p, int latency) => ResendTuning.Update(p, latency);
        public void OnConnectionRequest(ConnectionRequest request) => request.RejectForce();
        public void OnNetworkError(IPEndPoint endPoint, SocketError error) { }
        public void OnNetworkReceiveUnconnected(IPEndPoint remote, NetPacketReader reader, UnconnectedMessageType type) { }
    }

    internal sealed class WebSocketLink : Link
    {
        private readonly Uri address;
        private readonly ClientWebSocket socket = new ClientWebSocket();
        private readonly BlockingCollection<byte[]> outgoing = new BlockingCollection<byte[]>();
        private readonly CancellationTokenSource stop = new CancellationTokenSource();
        private int ended;

        public override bool IsUdp => false;
        public WebSocketLink(Uri address) { this.address = address; }

        public override async Task<bool> Connect(int timeoutMs)
        {
            using (var timeout = new CancellationTokenSource(timeoutMs))
                try { await socket.ConnectAsync(address, timeout.Token).ConfigureAwait(false); }
                catch (Exception e) { Problem = e.GetBaseException().Message; return false; }
            new Thread(SendLoop) { IsBackground = true, Name = "ZAN WebSocket" }.Start();
            _ = Task.Run(ReceiveLoop);
            return true;
        }

        public override void Send(byte[] frame)
        {
            if (frame[0] == (byte)Frame.Loose && outgoing.Count > 20) return; // would be out of date by the time it is sent
            outgoing.Add(frame);
        }

        private void SendLoop()
        {
            try
            {
                foreach (byte[] frame in outgoing.GetConsumingEnumerable(stop.Token))
                    socket.SendAsync(new ArraySegment<byte>(frame), WebSocketMessageType.Binary, true, stop.Token).GetAwaiter().GetResult();
            }
            catch (Exception) { End(); }
        }

        private async Task ReceiveLoop()
        {
            var buffer = new byte[64 * 1024];
            int have = 0;
            try
            {
                while (true)
                {
                    if (have == buffer.Length)
                    {
                        if (have >= Wire.MaxFrame * 4) break;
                        Array.Resize(ref buffer, have * 2);
                    }
                    WebSocketReceiveResult part = await socket.ReceiveAsync(new ArraySegment<byte>(buffer, have, buffer.Length - have), stop.Token).ConfigureAwait(false);
                    if (part.MessageType == WebSocketMessageType.Close) { Problem = "closed by the relay"; break; }
                    have += part.Count;
                    if (!part.EndOfMessage) continue;
                    var frame = new byte[have];
                    Buffer.BlockCopy(buffer, 0, frame, 0, have);
                    have = 0;
                    Received(this, frame);
                }
            }
            catch (Exception e) { Problem = Problem ?? e.GetBaseException().Message; }
            End();
        }

        private void End()
        {
            if (Interlocked.Exchange(ref ended, 1) != 0) return;
            bool wanted = stop.IsCancellationRequested;
            stop.Cancel();
            if (!wanted) Lost(this);
        }

        public override void Close() { stop.Cancel(); try { socket.Abort(); } catch (Exception) { } }
    }
}

using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Threading.Channels;
using LiteNetLib;
using ZAN.Protocol;

namespace ZAN.Server;

/// <summary>All players on UDP, through one port.</summary>
public sealed class UdpServer : INetEventListener, IDisposable
{
    private sealed class UdpLink(UdpServer server, NetPeer peer, ulong session) : ILink
    {
        public readonly NetPeer Peer = peer;
        public ulong ProvenSession => session;
        public string Name => "UDP";
        public bool IsSlow => false;
        public void Send(byte[] frame) => UdpSettings.Send(Peer, frame);
        public void Close() => server.net.DisconnectPeer(Peer);
    }

    private readonly Relay relay;
    private readonly Func<ulong, Session> findSession;
    private readonly ILogger log;
    private readonly SecureLayer layer;
    private readonly NetManager net;
    private readonly Timer tidy;
    private readonly ConcurrentDictionary<NetPeer, (UdpLink link, Session session)> links = new();
    public int Port => net.LocalPort;

    public UdpServer(Relay relay, Func<ulong, Session> findSession, Settings settings, ILogger log)
    {
        this.relay = relay; this.findSession = findSession; this.log = log;
        layer = new SecureLayer(relay.FindChannel);
        net = UdpSettings.Create(this, layer);
        if (!net.Start(IPAddress.Parse(settings.UdpAddress), IPAddress.IPv6None, settings.UdpPort))
            throw new InvalidOperationException($"UDP port {settings.UdpPort} on {settings.UdpAddress} can't be opened. Is it in use?");
        tidy = new Timer(_ => layer.ForgetEnded(), null, 60_000, 60_000);
    }

    public void OnConnectionRequest(ConnectionRequest request)
    {
        // Encryption already proved which session this is.
        if (layer.Find(request.RemoteEndPoint) == null) request.RejectForce(); else request.AcceptIfKey(UdpSettings.ConnectKey);
    }

    public void OnPeerConnected(NetPeer peer)
    {
        Session session = layer.Find(peer) is { } channel ? findSession(channel.SessionId) : null;
        if (session == null) { net.DisconnectPeerForce(peer); return; }
        links[peer] = (new UdpLink(this, peer, session.Id), session);
    }

    public void OnPeerDisconnected(NetPeer peer, DisconnectInfo info)
    {
        if (links.TryRemove(peer, out var entry)) relay.Lost(entry.link, info.Reason.ToString());
        layer.Forget(peer);
    }

    public void OnNetworkReceive(NetPeer peer, NetPacketReader reader, byte channel, DeliveryMethod method)
    {
        if (links.TryGetValue(peer, out var entry)) relay.Received(entry.link, entry.session, reader.GetRemainingBytes());
    }

    public void OnNetworkLatencyUpdate(NetPeer peer, int latency) => ResendTuning.Update(peer, latency);
    public void OnNetworkError(IPEndPoint endPoint, SocketError error) => log.LogDebug("UDP error {Error}", error);
    public void OnNetworkReceiveUnconnected(IPEndPoint remote, NetPacketReader reader, UnconnectedMessageType type) { }

    public void Dispose() { tidy.Dispose(); net.Stop(true); }
}

/// <summary>One player on the fallback.</summary>
public sealed class WebSocketLink(WebSocket socket) : ILink
{
    private readonly Channel<byte[]> outgoing = Channel.CreateUnbounded<byte[]>();
    private readonly CancellationTokenSource stop = new();
    private volatile bool welcome;
    public ulong ProvenSession => 0;
    public string Name => "WebSocket";
    public bool IsSlow => true;

    public void Send(byte[] frame)
    {
        if (frame[0] == (byte)Frame.Welcome) welcome = true;
        // Positions that would only wait in line are worthless by the time they arrive.
        if (frame[0] == (byte)Frame.Loose && outgoing.Reader.Count > 20) return;
        outgoing.Writer.TryWrite(frame);
    }

    public void Close() => stop.CancelAfter(100);

    public async Task Run(Relay relay, Func<ulong, Session> findSession, CancellationToken serverStops)
    {
        using var both = CancellationTokenSource.CreateLinkedTokenSource(stop.Token, serverStops);
        Task sender = SendLoop(both.Token);
        var buffer = new byte[16 * 1024];
        using var message = new MemoryStream();
        Session session = null;
        string why = "bad start";
        using var helloTimer = new Timer(_ => { if (!welcome) Close(); }, null, 10_000, Timeout.Infinite);
        try
        {
            while (true)
            {
                WebSocketReceiveResult part = await socket.ReceiveAsync(buffer, both.Token);
                if (part.MessageType != WebSocketMessageType.Binary) { why = "closed by the player"; break; }
                message.Write(buffer, 0, part.Count);
                if (message.Length > (session == null ? 1024 : Wire.MaxFrame)) { why = "message too large"; break; }
                if (!part.EndOfMessage) continue;
                byte[] frame = message.ToArray();
                message.SetLength(0);
                if (session == null)
                {
                    if (frame.Length < 9 || frame[0] != (byte)Frame.Hello) break;
                    session = findSession(BitConverter.ToUInt64(frame, 1));
                    if (session == null)
                    {
                        Send([(byte)Frame.Gone, 0]);
                        await Task.Delay(200, both.Token);
                        break;
                    }
                }
                relay.Received(this, session, frame);
            }
        }
        catch (Exception e) when (e is OperationCanceledException or WebSocketException or IOException) { why = e is OperationCanceledException ? "closed by the relay" : "connection broke"; }
        relay.Lost(this, why);
        outgoing.Writer.TryComplete();
        stop.Cancel();
        await sender;
    }

    private async Task SendLoop(CancellationToken cancel)
    {
        try
        {
            await foreach (byte[] frame in outgoing.Reader.ReadAllAsync(cancel))
                await socket.SendAsync(frame, WebSocketMessageType.Binary, true, cancel);
        }
        catch (Exception e) when (e is OperationCanceledException or WebSocketException or IOException) { }
        finally { stop.Cancel(); }
    }
}

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading.Tasks;
using ZAN.Protocol;

namespace ZAN.Client
{
    public sealed class ClientOptions
    {
        /// <summary>Web address of the relay, such as https://zan.zeepkist.kilandor.com.</summary>
        public string Server;
        public string Version = "";
        /// <summary>Never tries UDP. For tests.</summary>
        public bool OnlyWebSocket;
        /// <summary>Gets a fresh Steam login ticket. Called from the main thread. Dispose gives the ticket back once the relay has checked it.</summary>
        public Func<Task<(byte[] ticket, IDisposable release)>> GetTicket;
        /// <summary>Finds the ID, version and file hash of the plugin that registers.</summary>
        public Func<object, (string id, string version, string hash)> Identify;
        public Func<string, bool> JoinLobby = _ => false;
        public Action<string> Info = _ => { };
        public Action<string> Warn = _ => { };
        /// <summary>Everything that helps to work out a problem afterwards. Too much for the game's own log.</summary>
        public Action<string> Detail = _ => { };
    }

    /// <summary>
    /// The client side of ZAN without anything from the game. All work happens in <see cref="Pump"/>, on the main thread,
    /// so mods get their events there and nothing needs locks. Network threads only fill a queue.
    /// </summary>
    public sealed class ZanCore : IZanService, IDisposable
    {
        private enum Step { Idle, Joining, Linking, Greeting, Online, Waiting, Refused }

        private const long NoLongerNeededAfterMs = 60_000;
        private const int UdpTimeoutMs = 3000, WebSocketTimeoutMs = 5000, GreetingTimeoutMs = 4000;

        private readonly ClientOptions options;
        private readonly HttpClient http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        private readonly ConcurrentQueue<Action> inbox = new ConcurrentQueue<Action>();
        private readonly Random random = new Random();
        internal readonly List<ClientMod> Mods = new List<ClientMod>();
        internal ClientOptions Options => options;

        // The session: what the relay handed out at the join.
        private ulong sessionId;
        private byte[] token;
        private SecureChannel channel;
        private string udpHost;
        private int udpPort;
        private LaneSet lanes;

        private Step step = Step.Idle;
        private Link link;
        private bool tryUdpNext;
        private int linkFailures, joinFailures;
        private long stepSince, waitUntil, neededAt = long.MinValue / 2, nextSecond, nextPingLine;
        private ZanConnection connection = ZanConnection.Idle;
        private bool enabled = true;

        private string lobbyId = "", sentLobbyId = "";
        private ulong gameHost, sentGameHost;

        private uint pingNumber;
        private readonly Dictionary<uint, long> pingsOut = new Dictionary<uint, long>();
        private int lastPing = -2;
        private readonly Queue<(int rtt, long offset)> clockSamples = new Queue<(int, long)>();
        private long clockOffset;

        public NetStats Stats { get; } = new NetStats();
        /// <summary>UDP, WebSocket, or empty.</summary>
        public string Transport => step != Step.Online ? "" : link.IsUdp ? "UDP" : "WebSocket";
        public string RefusedBecause { get; private set; }
        public ulong SteamId { get; private set; }
        public IEnumerable<IZanRoom> Rooms => Mods.SelectMany(m => m.Rooms);
        /// <summary>The ID of the mod a room belongs to.</summary>
        public string ModOf(IZanRoom room) => Mods.Find(m => m.Rooms.Contains(room))?.Id;

        public ZanConnection Connection => connection;
        public event Action<ZanConnection> ConnectionChanged;
        public int Ping => step == Step.Online ? Stats.Ping : -1;
        public long ServerTime => Now + clockOffset;
        public int ServerTimeError { get; private set; } = -1;
        internal bool IsOnline => step == Step.Online;
        internal string LobbyId => lobbyId;

        internal static long Now => Stopwatch.GetTimestamp() / (Stopwatch.Frequency / 1000);

        public ZanCore(ClientOptions options) { this.options = options; clockOffset = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - Now; }

        /// <summary>The player's own off switch.</summary>
        public bool Enabled
        {
            get => enabled;
            set
            {
                if (enabled == value) return;
                enabled = value;
                RefusedBecause = null;
                joinFailures = 0;
                Disconnect();
            }
        }

        public IZanMod Register(object plugin, string key)
        {
            (string id, string version, string hash) = options.Identify(plugin);
            ClientMod known = Mods.Find(m => m.Id == id);
            if (known != null) return known;
            if (Mods.Count >= 64) throw new InvalidOperationException("Too many mods use ZAN.");
            var mod = new ClientMod(this, (byte)Mods.Count, id, version, hash, key);
            Mods.Add(mod);
            options.Info($"{id} {version} registered.");
            return mod;
        }

        /// <summary>Tells ZAN which lobby the player is in and who hosts it. Null or empty means none.</summary>
        public void SetLobby(string id, ulong hostSteamId)
        {
            id = id ?? "";
            if (id != "" && (id != lobbyId || hostSteamId != gameHost)) options.Detail($"In lobby {id}, its host is {(hostSteamId == 0 ? "not known yet" : hostSteamId.ToString())}");
            else if (id != lobbyId) options.Detail("Not in a lobby");
            bool becameHost = hostSteamId == SteamId && hostSteamId != gameHost;
            gameHost = hostSteamId;
            if (id == lobbyId)
            {
                if (becameHost) foreach (ClientMod mod in Mods) foreach (ClientRoom room in mod.Rooms) room.HostIsHere();
                return;
            }
            lobbyId = id;
            foreach (ClientRoom room in Mods.SelectMany(m => m.Rooms).ToArray()) room.LobbyChanged();
        }

        internal void Need() => neededAt = Now;

        /// <summary>Runs a mod's code, so a mistake in one mod never stops another one or ZAN.</summary>
        internal void Safely(string mod, Action work)
        {
            try { work(); } catch (Exception e) { options.Warn($"{mod} failed while handling a ZAN event: {e}"); }
        }

        /// <summary>Call every frame.</summary>
        public void Pump()
        {
            for (int left = inbox.Count; left > 0 && inbox.TryDequeue(out Action work); left--)
                try { work(); } catch (InvalidDataException e) { options.Warn("The relay sent something unreadable: " + e.Message); }

            long now = Now;
            if (enabled && Mods.Any(m => m.NeedsRelay)) neededAt = now;
            bool needed = enabled && now - neededAt < NoLongerNeededAfterMs;

            switch (step)
            {
                case Step.Idle: if (needed) Join(); break;
                case Step.Waiting:
                    if (!needed) Disconnect();
                    else if (now >= waitUntil) { if (channel == null) Join(); else OpenLink(); }
                    break;
                case Step.Greeting: if (now - stepSince > GreetingTimeoutMs) LinkFailed(); break;
                case Step.Online: if (!needed) Disconnect(); else WhileOnline(); break;
            }
            foreach (ClientMod mod in Mods.ToArray()) mod.Tick(now);
            if (now >= nextSecond) { nextSecond = Math.Max(nextSecond + 1000, now); EverySecond(now); }
            link?.Flush();

            ZanConnection state = step == Step.Online ? ZanConnection.Connected : step == Step.Refused ? ZanConnection.Refused : step == Step.Idle ? ZanConnection.Idle
                : joinFailures > 0 || linkFailures > 1 ? ZanConnection.Offline : ZanConnection.Connecting;
            if (state == connection) return;
            connection = state;
            options.Info(state == ZanConnection.Connected ? "Connected over " + Transport + "." : state == ZanConnection.Refused ? "Refused: " + RefusedBecause : "Connection: " + state);
            if (ConnectionChanged != null) foreach (Action<ZanConnection> handler in ConnectionChanged.GetInvocationList()) Safely("A mod", () => handler(state));
        }

        // ---- Joining ----

        private void Go(Step next) { step = next; stepSince = Now; }

        private void Wait(int failures)
        {
            int seconds = Math.Min(60, 2 << Math.Min(failures, 5));
            waitUntil = Now + seconds * 1000 + random.Next(1000 * seconds / 2); // spread out, so a restarted relay isn't hit by everyone at once
            Go(Step.Waiting);
        }

        private int attempt;

        private async void Join()
        {
            Go(Step.Joining);
            int mine = ++attempt;
            IDisposable release = null;
            byte[] answer = null;
            string problem = null;
            try
            {
                byte[] ticket;
                (ticket, release) = await options.GetTicket();
                if (ticket == null) problem = "Steam gave no login ticket.";
                else
                {
                    var body = new ByteArrayContent(new ZanWriter(1024).UShort(Wire.Version).String(options.Version).Bytes(ticket).ToArray());
                    string url = options.Server.TrimEnd('/') + "/api/join";
                    answer = await Task.Run(async () =>
                    {
                        using (HttpResponseMessage response = await http.PostAsync(url, body).ConfigureAwait(false))
                        {
                            response.EnsureSuccessStatusCode();
                            return await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
                        }
                    });
                }
            }
            catch (Exception e) { problem = e.GetBaseException().Message; }
            try { release?.Dispose(); } catch (Exception) { }
            // Off the main thread or not, the result is handled in Pump.
            inbox.Enqueue(() => { if (mine == attempt && step == Step.Joining) Joined(answer, problem); });
        }

        private void Joined(byte[] answer, string problem)
        {
            if (answer != null)
            {
                var r = new ZanReader(answer);
                JoinResult result;
                try
                {
                    result = (JoinResult)r.Byte();
                    problem = r.String();
                    if (result == JoinResult.Ok) ReadSession(r);
                }
                catch (InvalidDataException) { result = JoinResult.TryLater; problem = "The answer can't be read."; }
                if (result == JoinResult.Ok)
                {
                    joinFailures = 0;
                    tryUdpNext = !options.OnlyWebSocket;
                    linkFailures = 0;
                    OpenLink();
                    return;
                }
                if (result == JoinResult.UpdateNeeded || result == JoinResult.Banned) { RefusedBecause = problem; Go(Step.Refused); return; }
            }
            if (joinFailures == 0) options.Warn("Can't join the relay: " + problem + " Trying again in the background.");
            Wait(joinFailures++);
        }

        private void ReadSession(ZanReader r)
        {
            sessionId = r.ULong();
            SteamId = r.ULong();
            token = r.Raw(16);
            channel = new SecureChannel(sessionId, r.Raw(SecureChannel.KeyBytes), false);
            udpHost = r.String() ?? new Uri(options.Server).Host;
            udpPort = r.UShort();
            lanes = new LaneSet();
            sentLobbyId = "";
            sentGameHost = 0;
            foreach (ClientMod mod in Mods.ToArray()) mod.NewSession();
        }

        // ---- Links ----

        private async void OpenLink()
        {
            Go(Step.Linking);
            int mine = ++attempt;
            bool udp = tryUdpNext && !options.OnlyWebSocket;
            var ws = new UriBuilder(options.Server.TrimEnd('/') + "/api/ws");
            ws.Scheme = ws.Scheme == "https" ? "wss" : "ws";
            Link fresh = udp ? (Link)new UdpLink(udpHost, udpPort, channel) : new WebSocketLink(ws.Uri);
            fresh.Received = (l, frame) => { long at = Now; inbox.Enqueue(() => { if (l == link) OnFrame(frame, at); }); };
            fresh.Lost = l => inbox.Enqueue(() => { if (l == link) LinkFailed(); });
            bool ok = await Task.Run(() => fresh.Connect(udp ? UdpTimeoutMs : WebSocketTimeoutMs));
            inbox.Enqueue(() =>
            {
                if (mine != attempt || step != Step.Linking) { fresh.Close(); return; }
                link = fresh;
                if (!ok)
                {
                    if (linkFailures < 2) options.Info($"No connection over {(udp ? "UDP" : "WebSocket")}: {fresh.Problem ?? "no answer"}");
                    LinkFailed();
                    return;
                }
                Go(Step.Greeting);
                var w = new ZanWriter().Byte((byte)Frame.Hello).ULong(sessionId).Raw(token, 0, 16);
                lanes.WriteReceived(w);
                fresh.Send(w.ToArray());
            });
        }

        private void LinkFailed()
        {
            bool wasOnline = step == Step.Online, wasUdp = link.IsUdp;
            if (wasOnline) options.Info($"Lost the connection over {Transport}: {link.Problem ?? "no reason given"}");
            else if (step == Step.Greeting) options.Detail($"The relay didn't answer over {(wasUdp ? "UDP" : "WebSocket")}");
            link.Close();
            link = null;
            pingsOut.Clear();
            Stats.Ping = -1;
            lastPing = -2;
            // The other way is the better bet: UDP may be blocked, or the web server down.
            tryUdpNext = !wasUdp;
            linkFailures = wasOnline ? 1 : linkFailures + 1;
            if (linkFailures <= 2) OpenLink(); else Wait(linkFailures - 3);
        }

        private void DropSession()
        {
            link?.Close();
            link = null;
            attempt++;
            channel = null;
            pingsOut.Clear();
            Stats.Ping = -1;
            lastPing = -2;
            foreach (ClientMod mod in Mods.ToArray()) mod.SessionLost();
        }

        private void Disconnect()
        {
            if (step == Step.Online)
            {
                // Leave properly, so others see it at once and not after a timeout.
                foreach (ClientRoom room in Mods.SelectMany(m => m.Rooms)) room.SendLeave();
                SendReliable(0, new ZanWriter().Byte((byte)Op.GameHost).String("").ULong(0));
                Link old = link;
                link = null;
                old.Flush();
                Task.Delay(300).ContinueWith(_ => old.Close());
            }
            DropSession();
            Go(Step.Idle);
        }

        internal void SendReliable(byte lane, ZanWriter message, string mod = null)
        {
            byte[] frame = lanes.Pack(lane, message.ToArray());
            Count(frame.Length, 0, mod);
            if (step == Step.Online) link.Send(frame);
        }

        internal void SendLoose(byte[] frame, string mod) { if (step != Step.Online) return; Count(frame.Length, 0, mod); link.Send(frame); }
        internal bool IsBackedUp => lanes == null || lanes.KeptBytes > 1_000_000;
        internal bool HasSession => channel != null;

        private void Count(int sent, int received, string mod)
        {
            Stats.BytesOut += sent;
            Stats.BytesIn += received;
            if (mod == null) return;
            NetStats.ModUse use = Stats.For(mod);
            use.Out += sent;
            use.In += received;
        }

        // ---- While connected ----

        private void WhileOnline()
        {
            if (lobbyId != sentLobbyId || (lobbyId != "" && gameHost != sentGameHost))
            {
                sentLobbyId = lobbyId;
                sentGameHost = gameHost;
                SendReliable(0, new ZanWriter().Byte((byte)Op.GameHost).String(lobbyId).ULong(gameHost));
            }
            foreach (ClientMod mod in Mods) mod.WhileOnline();
        }

        private void EverySecond(long now)
        {
            foreach (uint number in pingsOut.Where(p => now - p.Value > 2000).Select(p => p.Key).ToArray()) { pingsOut.Remove(number); lastPing = -1; }
            Stats.CloseSecond(step == Step.Online ? lastPing : -2);
            if (step != Step.Online) return;
            if (now >= nextPingLine)
            {
                nextPingLine = now + 60_000;
                int lost = Stats.Seconds.Count(s => s.Ping == -1);
                if (Stats.Ping >= 0 || lost > 0) options.Detail($"Ping {Stats.Ping} ms over {Transport}, {lost} lost in the last minute");
            }
            pingsOut[++pingNumber] = now;
            var w = new ZanWriter().Byte((byte)Frame.Loose).Byte((byte)Op.Ping).UInt(pingNumber);
            lanes.WriteReceived(w);
            Count(w.Length, 0, null);
            link.Send(w.ToArray());
        }

        private void OnFrame(byte[] frame, long at)
        {
            var r = new ZanReader(frame);
            Stats.BytesIn += frame.Length;
            switch ((Frame)r.Byte())
            {
                case Frame.Welcome:
                    if (step != Step.Greeting) return;
                    lanes.ReadConfirmed(r);
                    Go(Step.Online);
                    options.Detail("Online over " + Transport);
                    linkFailures = 0;
                    foreach (byte[] kept in lanes.Unconfirmed()) link.Send(kept);
                    sentGameHost = 0; // report the host again, the relay may have stopped counting this player
                    break;
                case Frame.Gone:
                    byte reason = r.Byte();
                    DropSession();
                    if (reason == 0) { options.Info("The relay no longer knows this connection, joining again."); Join(); return; }
                    RefusedBecause = reason == 1 ? "The same Steam account joined from somewhere else." : "You were removed from the relay.";
                    Go(Step.Refused);
                    break;
                case Frame.Reliable:
                    if (lanes.Accept(r.Byte(), r.UInt())) Handle((Op)r.Byte(), r, at, frame.Length);
                    break;
                case Frame.Loose: Handle((Op)r.Byte(), r, at, frame.Length); break;
            }
        }

        private void Handle(Op op, ZanReader r, long at, int size)
        {
            switch (op)
            {
                case Op.Pong: OnPong(r, at); return;
                case Op.ModAnswer:
                    byte slot = r.Byte();
                    if (slot < Mods.Count) Mods[slot].Answered(r);
                    return;
                case Op.HostIsHere:
                    byte of = r.Byte();
                    string name = r.String() ?? "";
                    if (of < Mods.Count) Mods[of].Rooms.Find(x => x.Name == name)?.HostIsHere();
                    return;
                case Op.Listings:
                    uint request = r.UInt();
                    foreach (ClientMod mod in Mods) if (mod.ListingsArrived(request, r)) return;
                    return;
                case Op.Dropped: options.Warn($"The relay dropped something from {r.String() ?? "this player"}: {r.String()}."); return;
            }
            ushort handle = r.UShort();
            foreach (ClientMod mod in Mods)
            {
                ClientRoom room = mod.Rooms.Find(x => x.Handle == handle);
                if (room == null) continue;
                Stats.For(mod.Id).In += size;
                room.Received(op, r, at + clockOffset);
                return;
            }
        }

        private void OnPong(ZanReader r, long at)
        {
            uint number = r.UInt();
            long serverTime = r.Long();
            lanes.ReadConfirmed(r);
            if (!pingsOut.TryGetValue(number, out long sent)) return;
            pingsOut.Remove(number);
            int rtt = (int)(at - sent);
            Stats.Ping = lastPing = rtt;
            // The quickest answer of the last twenty says most about the clock.
            clockSamples.Enqueue((rtt, serverTime + rtt / 2 - at));
            if (clockSamples.Count > 20) clockSamples.Dequeue();
            (int quickest, long offset) = clockSamples.OrderBy(s => s.rtt).First();
            clockOffset = offset;
            ServerTimeError = quickest / 2 + 1; // both clocks count whole milliseconds
        }

        private ushort lastHandle;
        internal ushort NextHandle()
        {
            do lastHandle++; while (lastHandle == 0 || Mods.Any(m => m.Rooms.Any(x => x.Handle == lastHandle)));
            return lastHandle;
        }

        private uint lastRequest;
        internal uint NextRequest() => ++lastRequest;

        public void Dispose() { enabled = false; Disconnect(); http.Dispose(); }
    }
}

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using ZAN.Protocol;

namespace ZAN.Server;

/// <summary>
/// Sessions, rooms and who gets what. Everything runs on one thread, so nothing here needs locks.
/// It never looks at what a mod's message means.
/// </summary>
public sealed partial class Relay : IDisposable
{
    private const byte GoneUnknown = 0, GoneReplaced = 1, GoneKicked = 2;

    private readonly Settings settings;
    private readonly Store store;
    private readonly Warnings warnings;
    private readonly KnownFiles files;
    private readonly PlayerLog players;
    private readonly ILogger log;
    private readonly BlockingCollection<Action> inbox = [];
    private readonly Thread thread;
    private volatile bool stopping;

    private readonly ConcurrentDictionary<ulong, Session> sessions = new();
    private readonly Dictionary<ulong, Session> bySteamId = [];
    private readonly Dictionary<string, Lobby> lobbies = [];
    private readonly Dictionary<(string mod, string lobby, string name), Room> rooms = [];
    private readonly Dictionary<ILink, Session> links = [];
    private readonly Dictionary<string, ModStats> stats = [];

    private readonly HostFile hostFile;
    /// <summary>Hosts from before the restart, of rooms nobody came back to yet.</summary>
    private readonly Dictionary<(string mod, string lobby, string name), ulong> oldHosts;
    private bool hostsChanged;

    private readonly long startedAt = Environment.TickCount64;
    private long tick;
    private double busyMs;

    public Relay(Settings settings, Store store, Warnings warnings, KnownFiles files, PlayerLog players, ILogger log)
    {
        this.settings = settings; this.store = store; this.warnings = warnings; this.files = files; this.players = players; this.log = log;
        store.Reload(p => log.LogError("{Problem}", p));
        history = new History(settings.DataFolder, log);
        hostFile = new HostFile(settings.DataFolder, log);
        oldHosts = hostFile.Read();
        players.Write("The relay started");
        thread = new Thread(Run) { IsBackground = true, Name = "relay" };
        thread.Start();
    }

    public static long Now => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    public int SessionCount => sessions.Count;
    /// <summary>Mistakes in the relay itself. Always 0 when all is well.</summary>
    public int Errors { get; private set; }

    // ---- Called from other threads ----

    public SecureChannel FindChannel(ulong sessionId) => sessions.TryGetValue(sessionId, out Session s) ? s.Channel : null;
    public Session FindSession(ulong sessionId) => sessions.TryGetValue(sessionId, out Session s) && !s.Ended ? s : null;

    public Task<T> Ask<T>(Func<T> question)
    {
        var answer = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        Post(() => { try { answer.SetResult(question()); } catch (Exception e) { answer.SetException(e); } });
        return answer.Task;
    }

    public void Received(ILink link, Session known, byte[] frame)
    {
        if (frame.Length == 0 || frame.Length > Wire.MaxFrame) return;
        if (known != null && !known.AcceptsFrame(frame.Length))
        {
            warnings.Raise("flood " + known.SteamId, $"Player {known.SteamId} ({known.Ip}) floods the relay and was disconnected.");
            link.Close();
            return;
        }
        Post(() => OnFrame(link, frame));
    }

    public void Lost(ILink link, string why) => Post(() => OnLost(link, why));

    private void Post(Action work) { if (!stopping) try { inbox.Add(work); } catch (InvalidOperationException) { } }

    /// <summary>Makes a session for a player whose Steam ID was just checked. Null when this address has too many.</summary>
    public Task<Session> CreateSession(ulong steamId, string ip, string version) => Ask(() =>
    {
        if (bySteamId.TryGetValue(steamId, out Session old)) End(old, GoneReplaced);
        if (sessions.Values.Count(s => !s.Ended && s.Ip == ip) >= settings.SessionsPerIp)
        {
            players.Write($"{steamId} was refused: too many players from this address");
            warnings.Raise("ip " + ip, $"Address {ip} already has {settings.SessionsPerIp} players, player {steamId} was refused.");
            return null;
        }
        byte[] key = RandomNumberGenerator.GetBytes(SecureChannel.KeyBytes);
        ulong id;
        do id = BitConverter.ToUInt64(RandomNumberGenerator.GetBytes(8)); while (id == 0 || sessions.ContainsKey(id));
        var session = new Session
        {
            Id = id, SteamId = steamId, Ip = ip, Token = RandomNumberGenerator.GetBytes(16),
            Channel = new SecureChannel(id, key, true), Bytes = new Bucket(settings.BytesPerSecondPerPlayer)
        };
        session.Key = key;
        sessions[id] = session;
        bySteamId[steamId] = session;
        players.Write($"{steamId} logged in with ZAN {version}");
        return session;
    });

    // ---- The relay thread ----

    private void Run()
    {
        var clock = Stopwatch.StartNew();
        double interval = 1000.0 / settings.TicksPerSecond, next = interval, nextSecond = 1000, nextStats = 5000;
        while (!stopping)
        {
            double wait = next - clock.Elapsed.TotalMilliseconds;
            if (inbox.TryTake(out Action work, wait > 0 ? (int)Math.Ceiling(wait) : 0))
            {
                double from = clock.Elapsed.TotalMilliseconds;
                Guard(work);
                busyMs += clock.Elapsed.TotalMilliseconds - from;
            }
            double now = clock.Elapsed.TotalMilliseconds;
            if (now < next) continue;
            next = Math.Max(next + interval, now);
            Guard(SendBundles);
            if (now >= nextSecond) { nextSecond = now + 1000; Guard(EverySecond); }
            if (now >= nextStats) { nextStats = now + 10_000; Guard(WriteStats); Guard(Measure); Guard(warnings.Save); }
            busyMs += clock.Elapsed.TotalMilliseconds - now;
        }
    }

    private void Guard(Action work)
    {
        try { work(); } catch (Exception e) { Errors++; log.LogError(e, "Unexpected error in the relay"); }
    }

    private void OnFrame(ILink link, byte[] frame)
    {
        var r = new ZanReader(frame);
        try
        {
            var kind = (Frame)r.Byte();
            if (kind == Frame.Hello) { OnHello(link, r); return; }
            if (!links.TryGetValue(link, out Session s) || s.Link != link) return;
            s.HeardAt = Environment.TickCount64;
            if (kind == Frame.Reliable)
            {
                if (!s.Lanes.Accept(r.Byte(), r.UInt())) return;
                Handle(s, (Op)r.Byte(), r, frame.Length);
            }
            else if (kind == Frame.Loose) Handle(s, (Op)r.Byte(), r, frame.Length);
        }
        catch (InvalidDataException)
        {
            if (links.TryGetValue(link, out Session s)) warnings.Raise("broken " + s.SteamId, $"Player {s.SteamId} sent a message that can't be read.");
        }
    }

    private void OnHello(ILink link, ZanReader r)
    {
        ulong id = r.ULong();
        byte[] token = r.Raw(16);
        if (!sessions.TryGetValue(id, out Session s) || s.Ended || !CryptographicOperations.FixedTimeEquals(token, s.Token) || (link.ProvenSession != 0 && link.ProvenSession != id))
        {
            link.Send([(byte)Frame.Gone, GoneUnknown]);
            return;
        }
        if (s.Link == link) return;
        double away = s.LostSeconds;
        ILink old = s.Link;
        players.Write($"{s.SteamId} connected over {link.Name}{(old != null ? $", instead of {old.Name}" : s.WasOnline ? $", was away for {away:0.0} s" : "")}");
        s.WasOnline = true;
        if (old != null) { links.Remove(old); old.Close(); }
        s.Lanes.ReadConfirmed(r);
        s.Link = link;
        s.HeardAt = Environment.TickCount64;
        links[link] = s;
        s.Bytes.AllowBacklog(away + 12);
        foreach (OpenMod m in s.Mods.Values) { m.Budget.Messages.AllowBacklog(away + 12); m.Budget.Bytes.AllowBacklog(away + 12); }
        var w = new ZanWriter().Byte((byte)Frame.Welcome);
        s.Lanes.WriteReceived(w);
        link.Send(w.ToArray());
        foreach (byte[] kept in s.Lanes.Unconfirmed()) link.Send(kept);
        foreach (Member m in s.Rooms.Values) m.BundledUpTo = 0;
    }

    private void OnLost(ILink link, string why)
    {
        if (!links.Remove(link, out Session s) || s.Link != link) return;
        players.Write($"{s.SteamId} disconnected from {link.Name}: {why}");
        s.Link = null;
        s.LostAt = Environment.TickCount64;
    }

    private void End(Session s, byte reason)
    {
        if (s.Ended) return;
        foreach (Member m in s.Rooms.Values.ToArray()) Remove(m);
        LeaveLobby(s);
        s.Ended = true;
        players.Write($"{s.SteamId} is gone: {reason switch { GoneReplaced => "the same account logged in again", GoneKicked => "removed from the relay", _ => "away for too long or too far behind" }}");
        if (s.Link != null)
        {
            ILink link = s.Link;
            links.Remove(link);
            s.Link = null;
            link.Send([(byte)Frame.Gone, reason]);
            // Give the message a moment to get out.
            _ = Task.Delay(500).ContinueWith(_ => { link.Close(); sessions.TryRemove(s.Id, out Session _); });
        }
        else sessions.TryRemove(s.Id, out _);
        if (bySteamId.TryGetValue(s.SteamId, out Session current) && current == s) bySteamId.Remove(s.SteamId);
    }

    // ---- Messages from clients ----

    private void Handle(Session s, Op op, ZanReader r, int size)
    {
        if (op == Op.Ping) { OnPing(s, r); return; }
        if (!s.Bytes.Take(size)) { Drop(s, null, "too many bytes for one player"); return; }

        if (op < Op.JoinRoom || op == Op.JoinRoom || op == Op.LeaveRoom)
        {
            if (!s.Control.Take(1)) { Drop(s, null, "too many requests"); if (op == Op.JoinRoom) Refuse(s, r.UShort()); return; }
            switch (op)
            {
                case Op.OpenMod: OnOpenMod(s, r); break;
                case Op.GameHost: OnGameHost(s, r.String() ?? "", r.ULong()); break;
                case Op.GetListings: OnGetListings(s, r); break;
                case Op.JoinRoom: OnJoinRoom(s, r); break;
                case Op.LeaveRoom: if (s.Rooms.TryGetValue(r.UShort(), out Member leaving)) Remove(leaving); break;
            }
            return;
        }

        if (!s.Rooms.TryGetValue(r.UShort(), out Member m)) return;
        ModStats stat = Stats(m.Mod.Record);
        stat.BytesIn += size;
        stat.MessagesIn++;
        if (op == Op.Latest)
        {
            if (!m.Mod.Budget.Latest.Take(1) || !m.Mod.Budget.Bytes.Take(size)) { stat.Dropped++; Drop(s, m, "too many position-like updates"); return; }
            OnLatest(m, r);
            return;
        }
        if (!m.Mod.Budget.Messages.Take(1) || !m.Mod.Budget.Bytes.Take(size)) { stat.Dropped++; Drop(s, m, "too many messages"); return; }
        if (size > Math.Max(m.Mod.Limits.MessageBytes, op == Op.SetState ? m.Mod.Limits.StateBytes : 0) + 256) { stat.Dropped++; Drop(s, m, "a message that is too large"); return; }
        switch (op)
        {
            case Op.Send: OnSend(m, r); break;
            case Op.SetState: OnSetState(m, r); break;
            case Op.SetGroups: OnSetGroups(m, r); break;
            case Op.SetListing: OnSetListing(m, r); break;
        }
    }

    /// <summary>The mod's own copy of ZAN already holds itself to the limits, so getting here is unusual.</summary>
    private void Drop(Session s, Member m, string why)
    {
        string mod = m == null ? "" : $" with {m.Mod.Record.Id} {m.Mod.Version}";
        warnings.Raise($"limit {s.SteamId} {m?.Mod.Record.Id} {why}", $"Player {s.SteamId}{mod} went over a limit: {why}.");
        long now = Environment.TickCount64;
        if (now - s.LastNotice < 1000) return;
        s.LastNotice = now;
        players.Write($"{s.SteamId}{mod} went over a limit: {why}");
        s.Send(0, new ZanWriter().Byte((byte)Op.Dropped).String(m?.Mod.Record.Id).String(why));
    }

    private void OnPing(Session s, ZanReader r)
    {
        uint number = r.UInt();
        s.Lanes.ReadConfirmed(r);
        var w = new ZanWriter().Byte((byte)Frame.Loose).Byte((byte)Op.Pong).UInt(number).Long(Now);
        s.Lanes.WriteReceived(w);
        s.Link.Send(w.ToArray());
    }

    private void OnOpenMod(Session s, ZanReader r)
    {
        byte slot = r.Byte();
        if (s.Mods.Count >= 64 && !s.Mods.ContainsKey(slot)) return;
        var open = new OpenMod { Key = r.String(), ClaimedId = r.String() ?? "", Version = r.String() ?? "" };
        string hash = r.String();
        // These end up in logs, warnings and files.
        string problem = open.ClaimedId.Length > 200 || open.Version.Length > 64 || hash?.Length > 128 ? "The mod's ID or version is too long." : Check(s, open, hash);
        if (s.Mods.Remove(slot, out OpenMod before))
            foreach (Member m in s.Rooms.Values.Where(m => m.Mod == before).ToArray()) Remove(m, ZanCloseReason.Refused, "The mod was registered again.");
        if (problem == null) s.Mods[slot] = open;
        players.Write($"{s.SteamId} uses {open.ClaimedId} {open.Version}{(problem == null ? "" : ", refused: " + problem)}{(string.IsNullOrEmpty(open.Key) ? " (no key set)" : "")}");
        AnswerMod(s, slot, open, problem);
    }

    private string Check(Session s, OpenMod open, string hash)
    {
        ModRecord mod = store.FindKey(open.Key);
        if (mod == null)
        {
            warnings.Raise("key " + open.ClaimedId, $"Mod {open.ClaimedId} {open.Version} uses a key that doesn't exist (player {s.SteamId}).");
            return "This key doesn't exist.";
        }
        if (!string.Equals(mod.Id, open.ClaimedId, StringComparison.OrdinalIgnoreCase))
        {
            warnings.Raise($"id {mod.Id} {open.ClaimedId}", $"Mod {open.ClaimedId} {open.Version} uses the key of {mod.Id} (player {s.SteamId}).");
            return "This key belongs to another mod.";
        }
        if (Refusal(mod, open.Version) is { } refusal) return refusal;
        Limits limits = mod.LimitsFrom(settings);
        if (sessions.Values.Count(x => x != s && !x.IsLost && x.Mods.Values.Any(m => m.Record == mod)) >= limits.TotalPlayers)
        {
            warnings.Raise("full " + mod.Id, $"Mod {mod.Id} reached its limit of {limits.TotalPlayers} players.");
            return "This mod has reached its number of players. Try again later.";
        }
        if (mod.Approved && !string.IsNullOrEmpty(hash) && !files.Matches(mod.Id, open.Version, hash))
            warnings.Raise($"file {mod.Id} {open.Version} {hash}", $"Mod {mod.Id} {open.Version} is a different file than before (player {s.SteamId}).");
        open.Record = mod;
        open.SetLimits(limits, s);
        return null;
    }

    private static string Refusal(ModRecord mod, string version)
    {
        if (mod.Disabled) return "This mod is disabled on the relay.";
        if (!mod.Approved && mod.Expires < DateTime.UtcNow) return "This dev key has expired.";
        if (mod.BlockedVersions.Contains(version)) return $"Version {version} no longer works online. Please update the mod.";
        return null;
    }

    private static void AnswerMod(Session s, byte slot, OpenMod open, string problem)
    {
        var w = new ZanWriter().Byte((byte)Op.ModAnswer).Byte(slot).String(problem);
        if (problem == null)
        {
            Limits l = open.Limits;
            w.Int(l.RoomPlayers).Int(l.MessagesPerSecond).Int(l.LatestPerSecond).Int(l.BytesPerSecond).Int(l.MessageBytes).Int(l.StateBytes).Int(l.ListingBytes);
        }
        s.Send(0, w);
    }

    // ---- Lobbies and hosts ----

    private void OnGameHost(Session s, string lobbyId, ulong host)
    {
        if (lobbyId.Length > 100) return;
        if (lobbyId != s.LobbyId)
        {
            foreach (Member m in s.Rooms.Values.ToArray()) Remove(m);
            LeaveLobby(s);
            s.LobbyId = lobbyId;
            players.Write($"{s.SteamId} {(lobbyId == "" ? "left the lobby" : $"is in lobby {lobbyId}, sees {host} as its host")}");
            if (lobbyId == "") return;
            if (!lobbies.TryGetValue(lobbyId, out Lobby joined)) lobbies[lobbyId] = joined = new Lobby();
            joined.Sessions.Add(s);
        }
        s.ReportedHost = host;
        CountHostReports(lobbyId);
    }

    private void LeaveLobby(Session s)
    {
        if (s.LobbyId == "" || !lobbies.TryGetValue(s.LobbyId, out Lobby lobby)) return;
        string id = s.LobbyId;
        lobby.Sessions.Remove(s);
        s.LobbyId = "";
        s.ReportedHost = 0;
        if (lobby.Sessions.Count == 0) lobbies.Remove(id); else CountHostReports(id);
    }

    /// <summary>What most players in the lobby see counts, so one changed client can't claim to be the host. A tie changes nothing.</summary>
    private void CountHostReports(string lobbyId)
    {
        if (!lobbies.TryGetValue(lobbyId, out Lobby lobby)) return;
        var votes = lobby.Sessions.Where(s => s.ReportedHost != 0 && !s.IsLost).GroupBy(s => s.ReportedHost).Select(g => (host: g.Key, count: g.Count())).ToList();
        if (votes.Count == 0) return;
        int most = votes.Max(v => v.count);
        var winners = votes.Where(v => v.count == most).ToList();
        if (winners.Count != 1 || winners[0].host == lobby.Host) return;
        lobby.Host = winners[0].host;
        players.Write($"Lobby {lobbyId}: host is {lobby.Host}");
        foreach (Room room in lobby.Rooms.ToArray()) if (room.HostMode == ZanHostMode.GameHost) SetHost(room, room.Members.Find(m => m.SteamId == lobby.Host));
    }

    /// <summary>Players whose room closed after a long pause come back when its host is here.</summary>
    private void TellWhoGaveUp(Room room)
    {
        if (room.HostMode != ZanHostMode.GameHost) return;
        foreach (Session s in lobbies[room.Key.lobby].Sessions)
            if (!room.Members.Any(m => m.Session == s))
                foreach (var (slot, mod) in s.Mods) if (mod.Record.Id == room.Key.mod) s.Send(0, new ZanWriter().Byte((byte)Op.HostIsHere).Byte(slot).String(room.Key.name));
    }

    private void SetHost(Room room, Member host)
    {
        if (room.Host == host) return;
        bool wasPaused = room.IsPaused;
        room.Host = host;
        if (host?.SteamId == room.FormerHost) room.FormerHost = 0;
        hostsChanged = true;
        players.Write($"{Describe(room)}: host is {host?.SteamId.ToString() ?? "nobody"}{(room.IsPaused ? ", paused" : "")}");
        if (room.IsPaused && !wasPaused) room.PausedAt = Environment.TickCount64;
        if (host != null) TellWhoGaveUp(room);
        if (host != null) foreach (Member other in room.Members) if (other != host) Introduce(other, host);
        foreach (Member m in room.Members)
        {
            m.Send(m.Start(Op.Host).ULong(host?.SteamId ?? 0).Bool(room.IsPaused));
            if (m == host) foreach (Member other in room.Members) m.Send(m.Start(Op.Groups).ULong(other.SteamId).UInt(other.Groups));
        }
    }

    // ---- Rooms ----

    private static string Describe(Room room) => $"{room.Key.mod}{(room.Key.name == "" ? "" : $" \"{room.Key.name}\"")} in {room.Key.lobby}";

    private void Refuse(Session s, ushort handle, ZanCloseReason reason = ZanCloseReason.Refused, string why = "The relay refused the room.")
    {
        players.Write($"{s.SteamId} can't be in a room: {reason}, {why}");
        s.Send(Wire.RoomLane(handle), new ZanWriter().Byte((byte)Op.RoomClosed).UShort(handle).Byte((byte)reason).String(why));
    }

    private void OnJoinRoom(Session s, ZanReader r)
    {
        ushort handle = r.UShort();
        byte slot = r.Byte();
        string lobbyId = r.String() ?? "", name = r.String() ?? "";
        byte mode = r.Byte();
        bool transfer = r.Bool();
        int pauseLimit = r.Int();
        bool restoring = r.Bool();
        r.Bool(); // whether the player says it was the host, which only the relay's own file decides
        if (s.Rooms.ContainsKey(handle)) return;
        if (!s.Mods.TryGetValue(slot, out OpenMod mod)) { Refuse(s, handle, why: "The mod is not registered."); return; }
        if (lobbyId == "" || lobbyId != s.LobbyId) { Refuse(s, handle, ZanCloseReason.LeftLobby, "The player is not in that lobby."); return; }
        if (name.Length > 64 || mode > 2 || s.Rooms.Count >= 64) { Refuse(s, handle); return; }

        Lobby lobby = lobbies[lobbyId];
        var key = (mod.Record.Id, lobbyId, name);
        // Leaving travels in another lane than joining again, so it can arrive later.
        if (rooms.TryGetValue(key, out Room open) && open.Members.Find(m => m.Session == s) is { } before)
        {
            if ((short)(handle - before.Handle) < 0) return; // an older request that was overtaken by a newer one
            Remove(before);
        }
        bool created = false;
        if (!rooms.TryGetValue(key, out Room room))
        {
            created = true;
            rooms[key] = room = new Room
            {
                Key = key, Record = mod.Record, Limits = mod.Limits, HostMode = (ZanHostMode)mode, HostTransfer = transfer,
                PauseLimitSeconds = Math.Min(pauseLimit > 0 ? pauseLimit : settings.PauseLimitSeconds, settings.MaxPauseLimitSeconds), Restored = restoring, PausedAt = Environment.TickCount64
            };
            lobby.Rooms.Add(room);
            if (oldHosts.Remove(key, out ulong former) && room.HostMode == ZanHostMode.AnyPlayer && former != s.SteamId) room.FormerHost = former;
            hostsChanged = true;
        }
        if (room.FormerHost != 0) room.Restored |= restoring;
        if (room.Members.Count >= Math.Min(room.Limits.RoomPlayers, 250)) { Refuse(s, handle, ZanCloseReason.RoomFull, "The room is full."); return; }

        // Numbers go round, so a late packet about someone who left isn't taken for a new player.
        while (room.Members.Any(m => m.Index == room.NextIndex)) room.NextIndex++;
        var member = new Member { Session = s, Mod = mod, Room = room, Handle = handle, Index = room.NextIndex++ };
        room.Members.Add(member);
        s.Rooms[handle] = member;
        // Whoever opens a room as its host reads that in the answer, and never sees a room without one.
        if (created && (room.HostMode == ZanHostMode.AnyPlayer || (room.HostMode == ZanHostMode.GameHost && lobby.Host == s.SteamId))) room.Host = member;

        var w = member.Start(Op.RoomJoined).Byte(member.Index).Byte((byte)room.HostMode).Bool(created).Packed((uint)room.Members.Count)
            .ULong(room.Host?.SteamId ?? 0).Bool(room.IsPaused).Packed((uint)room.State.Count);
        foreach (var (k, v) in room.State) w.String(k).Bytes(v);
        if (restoring)
        {
            w.Packed((uint)room.Deleted.Count);
            foreach (string k in room.Deleted) w.String(k);
        }
        member.Send(w);
        players.Write($"{s.SteamId} joined {Describe(room)}, {room.Members.Count} players, host {room.Host?.SteamId.ToString() ?? "nobody"}");
        SendCount(room, member);

        bool takesOver = restoring && room.FormerHost == s.SteamId;
        if (room.Host == member) { TellWhoGaveUp(room); return; }
        if (room.HostMode == ZanHostMode.AnyPlayer && (room.Host == null || takesOver)) SetHost(room, member);
        else if (room.HostMode == ZanHostMode.GameHost && lobby.Host == s.SteamId) SetHost(room, member);
        else if (room.Host != null)
        {
            Introduce(member, room.Host);
            room.Host.Send(room.Host.Start(Op.Groups).ULong(s.SteamId).UInt(0));
        }
    }

    /// <summary>Tells one player that another is here. Players are only introduced when it is needed.</summary>
    private static void Introduce(Member who, Member to)
    {
        if (who == to || !who.KnownTo.Add(to)) return;
        to.Send(to.Start(Op.Player).Byte(who.Index).ULong(who.SteamId));
    }

    private static void SendCount(Room room, Member except = null)
    {
        foreach (Member m in room.Members) if (m != except) m.Send(m.Start(Op.Count).Packed((uint)room.Members.Count));
    }

    private void Remove(Member member, ZanCloseReason? tell = null, string why = "")
    {
        Room room = member.Room;
        if (!room.Members.Remove(member)) return;
        member.Session.Rooms.Remove(member.Handle);
        players.Write($"{member.SteamId} left {Describe(room)}, {room.Members.Count} players remain. Sent {member.Updates} position-like updates{(member.Updates == 0 ? "" : $", the last {(Now - member.LastUpdate) / 1000.0:0.0} s ago")}");
        if (tell != null) Refuse(member.Session, member.Handle, tell.Value, why);
        foreach (Member m in room.Members)
        {
            m.KnownTo.Remove(member);
            if (member.KnownTo.Contains(m)) m.Send(m.Start(Op.PlayerLeft).Byte(member.Index));
        }
        if (room.Members.Count == 0) { Forget(room); return; }
        SendCount(room);
        if (room.Host != member) return;
        if (room.HostMode == ZanHostMode.GameHost) SetHost(room, null);
        else if (room.HostTransfer) SetHost(room, room.Members.Find(m => !m.Session.IsLost) ?? room.Members[0]);
        else Close(room, ZanCloseReason.HostLeft, "The host left.");
    }

    private void Close(Room room, ZanCloseReason reason, string why)
    {
        foreach (Member m in room.Members)
        {
            m.Session.Rooms.Remove(m.Handle);
            Refuse(m.Session, m.Handle, reason, why);
        }
        players.Write($"{Describe(room)} closed: {why}");
        room.Members.Clear();
        Forget(room);
    }

    private void Forget(Room room)
    {
        rooms.Remove(room.Key);
        hostsChanged = true;
        if (lobbies.TryGetValue(room.Key.lobby, out Lobby lobby)) lobby.Rooms.Remove(room);
    }

    // ---- What mods send ----

    private static ZanTarget ReadTarget(ZanReader r)
    {
        var kind = (ZanTarget.Kind)r.Byte();
        return kind switch
        {
            ZanTarget.Kind.Others => ZanTarget.Others,
            ZanTarget.Kind.Host => ZanTarget.Host,
            ZanTarget.Kind.Player => ZanTarget.Player(r.ULong()),
            ZanTarget.Kind.Groups => ZanTarget.Groups(r.UInt()),
            _ => throw new InvalidDataException("Unknown target.")
        };
    }

    private static bool Reaches(Member from, Member to, ZanTarget target) => from != to && target.Type switch
    {
        ZanTarget.Kind.Others => true,
        ZanTarget.Kind.Host => from.Room.Host == to,
        ZanTarget.Kind.Player => to.SteamId == target.Value,
        ZanTarget.Kind.Groups => (to.Groups & (uint)target.Value) != 0,
        _ => false
    };

    private void OnSend(Member from, ZanReader r)
    {
        ZanTarget target = ReadTarget(r);
        ushort type = r.UShort();
        byte[] data = r.Rest();
        long now = Now;
        ModStats stat = Stats(from.Mod.Record);
        foreach (Member to in from.Room.Members)
        {
            if (!Reaches(from, to, target)) continue;
            Introduce(from, to);
            ZanWriter w = to.Start(Op.Message).Byte(from.Index).UShort(type).Long(now).Raw(data, 0, data.Length);
            stat.BytesOut += w.Length;
            to.Send(w);
        }
    }

    private static void OnSetState(Member from, ZanReader r)
    {
        Room room = from.Room;
        string key = r.String();
        byte[] data = r.Bytes();
        if (!room.Controls(from) || string.IsNullOrEmpty(key) || key.Length > 64) return;
        bool restoring = r.Remaining > 0 && r.Bool(); // older versions of the mod don't send this
        int before = room.State.TryGetValue(key, out byte[] old) ? old.Length + key.Length : 0;
        int after = data == null ? 0 : data.Length + key.Length;
        bool full = data != null && (room.StateBytes - before + after > room.Limits.StateBytes || (before == 0 && room.State.Count >= 1000));
        // Someone else may have been faster with restoring it, and may have changed it since.
        if (full || (restoring && (before != 0 || room.DeletedIsCut || room.Deleted.Contains(key))))
        {
            if (restoring) from.Send(from.Start(Op.State).String(key).Bytes(old));
            return;
        }
        room.StateBytes += after - before;
        room.Deleted.Remove(key);
        if (data != null) room.State[key] = data;
        else
        {
            room.State.Remove(key);
            room.Deleted.Add(key);
            if (room.Deleted.Count > 1000) { room.Deleted.RemoveAt(0); room.DeletedIsCut = true; }
        }
        // The sender hears it back too, so everyone sees changes in the same order.
        foreach (Member m in room.Members) m.Send(m.Start(Op.State).String(key).Bytes(data));
    }

    private static void OnSetGroups(Member from, ZanReader r)
    {
        ulong steamId = r.ULong();
        uint mask = r.UInt();
        Room room = from.Room;
        if (!room.Controls(from) || (room.HostMode == ZanHostMode.None && steamId != from.SteamId)) return;
        Member member = room.Members.Find(m => m.SteamId == steamId);
        if (member == null) return;
        bool restoring = r.Remaining > 0 && r.Bool();
        if (restoring && (member.Groups != 0 || member.GroupsChosen)) return; // someone else was faster
        member.GroupsChosen |= !restoring;
        if (member.Groups == mask) return;
        member.Groups = mask;
        member.BundledUpTo = 0;
        member.Send(member.Start(Op.Groups).ULong(steamId).UInt(mask));
        if (room.Host != null && room.Host != member) room.Host.Send(room.Host.Start(Op.Groups).ULong(steamId).UInt(mask));
    }

    private void OnSetListing(Member from, ZanReader r)
    {
        Room room = from.Room;
        byte[] data = r.Bytes();
        if (room.HostMode == ZanHostMode.None || !room.Controls(from) || data?.Length > room.Limits.ListingBytes) return;
        bool restoring = r.Remaining > 0 && r.Bool();
        if (restoring && (room.Listing != null || room.ListingChosen)) return; // someone else was faster
        if (data != null && room.Listing == null && rooms.Values.Count(x => x.Listing != null && x.Record.Id == room.Record.Id) >= room.Limits.Listings)
        {
            warnings.Raise("listings " + room.Record.Id, $"Mod {room.Record.Id} reached its limit of {room.Limits.Listings} listings.");
            return;
        }
        room.Listing = data;
        room.ListingChosen |= !restoring;
    }

    private void OnGetListings(Session s, ZanReader r)
    {
        uint request = r.UInt();
        var found = new List<Room>();
        if (s.Mods.TryGetValue(r.Byte(), out OpenMod mod))
            found.AddRange(rooms.Values.Where(x => x.Listing != null && x.Record.Id == mod.Record.Id && x.Members.Any(m => m.Session.LostSeconds < settings.LostAfterSeconds)));
        var w = new ZanWriter(1024).Byte((byte)Op.Listings).UInt(request).Packed((uint)found.Count);
        foreach (Room x in found) w.String(x.Key.lobby).String(x.Key.name).ULong(x.Host?.SteamId ?? 0).Packed((uint)x.Members.Count).Bool(x.IsPaused).Bytes(x.Listing);
        s.Send(0, w);
    }

    // ---- Positions and the like ----

    private void OnLatest(Member from, ZanReader r)
    {
        byte stream = r.Byte();
        ushort number = r.UShort();
        ZanTarget target = ReadTarget(r);
        byte[] data = r.Rest();
        if (data.Length > Wire.MaxLatest) return;
        if (from.Latest.TryGetValue(stream, out LatestValue value))
        {
            if ((short)(number - value.Number) <= 0) return; // older, or a repeat of the same one
        }
        else if (from.Latest.Count >= 32) return;
        else from.Latest[stream] = value = new LatestValue();
        value.Number = number; value.Data = data; value.Target = target; value.ReceivedAt = Now;
        value.SendTick = tick + 1; value.Repeats = 0;
        from.LastUpdate = value.ReceivedAt;
        if (from.Updates++ == 0) players.Write($"{from.SteamId} sent the first position-like update to {Describe(from.Room)}");
    }

    private void SendBundles()
    {
        tick++;
        long now = Now;
        foreach (Room room in rooms.Values)
        {
            foreach (Member from in room.Members)
                foreach (LatestValue v in from.Latest.Values)
                    // A lost last update would stay wrong while a player stands still, so it is sent twice more.
                    if (v.Repeats < 2 && tick - v.SendTick >= settings.TicksPerSecond / (v.Repeats == 0 ? 5 : 1)) { v.Repeats++; v.SendTick = tick; }

            foreach (Member to in room.Members)
            {
                if (to.Session.IsLost || (to.Session.Link.IsSlow && tick % 2 != 0)) continue;
                ZanWriter w = null;
                foreach (Member from in room.Members)
                    foreach (var (stream, v) in from.Latest)
                    {
                        if (v.SendTick <= to.BundledUpTo || !Reaches(from, to, v.Target)) continue;
                        Introduce(from, to);
                        if (w != null && w.Length + v.Data.Length + 12 > Wire.MaxLoose) { SendBundle(to, w); w = null; }
                        w ??= new ZanWriter(Wire.MaxLoose).Byte((byte)Frame.Loose).Byte((byte)Op.Bundle).UShort(to.Handle).Long(now);
                        w.Byte(from.Index).Byte(stream).UShort(v.Number).Packed((uint)Math.Clamp(now - v.ReceivedAt, 0, 1_000_000)).Bytes(v.Data);
                    }
                if (w != null) SendBundle(to, w);
                to.BundledUpTo = tick;
            }
        }
    }

    private void SendBundle(Member to, ZanWriter w)
    {
        Stats(to.Mod.Record).BytesOut += w.Length;
        to.Session.Link.Send(w.ToArray());
    }

    // ---- Upkeep ----

    private void EverySecond()
    {
        players.Flush();
        if (store.Reload(p => log.LogError("{Problem}", p))) ApplyStore();
        long now = Environment.TickCount64;
        foreach (Session s in sessions.Values)
        {
            if (s.Ended) continue;
            // UDP notices a dead connection itself. A game that is busy loading may be silent for a while.
            if (s.Link is { IsSlow: true } && now - s.HeardAt > 60_000) { ILink silent = s.Link; OnLost(silent, "silent for a minute"); silent.Close(); }
            if (s.Lanes.KeptBytes > 4_000_000 || s.LostSeconds > settings.ForgetAfterSeconds) { End(s, GoneUnknown); continue; }
            if (s.LostSeconds > settings.LostAfterSeconds)
            {
                foreach (Member m in s.Rooms.Values.ToArray())
                    if (m.Room.Members.Any(x => !x.Session.IsLost)) Remove(m, ZanCloseReason.TimedOut, "The connection was gone for too long.");
                if (s.LobbyId != "" && s.ReportedHost != 0) { s.ReportedHost = 0; CountHostReports(s.LobbyId); }
            }
        }
        if (now - startedAt > 600_000 && oldHosts.Count > 0) { oldHosts.Clear(); hostsChanged = true; }
        foreach (Room room in rooms.Values.ToArray())
        {
            if (room.FormerHost != 0 && now - room.CreatedAt > settings.HostReturnSeconds * 1000)
            {
                // The host left while the relay was away, so the room goes on like after any other host who leaves.
                players.Write($"{Describe(room)}: {room.FormerHost} did not come back as its host");
                room.FormerHost = 0;
                hostsChanged = true;
                if (room.Restored && !room.HostTransfer) { Close(room, ZanCloseReason.HostLeft, "The host left."); continue; }
            }
            if (room.IsPaused && now - room.PausedAt > room.PauseLimitSeconds * 1000L)
                Close(room, ZanCloseReason.PauseLimit, "The room was paused for too long.");
        }
        SaveHosts();
    }

    private void SaveHosts()
    {
        if (!hostsChanged) return;
        hostsChanged = !hostFile.Write(rooms.Values.Where(r => r.HostMode == ZanHostMode.AnyPlayer && r.Host != null)
            .Select(r => new HostFile.Entry(r.Key.mod, r.Key.lobby, r.Key.name, r.FormerHost != 0 ? r.FormerHost : r.Host.SteamId))
            .Concat(oldHosts.Select(o => new HostFile.Entry(o.Key.mod, o.Key.lobby, o.Key.name, o.Value))));
    }

    /// <summary>Brings players who are already online in line with changed mods and bans.</summary>
    private void ApplyStore()
    {
        log.LogInformation("Loaded {Mods} mods and {Bans} bans.", store.Data.Mods.Count, store.Data.Bans.Count);
        foreach (Session s in sessions.Values)
        {
            if (s.Ended) continue;
            if (store.FindBan(s.SteamId) != null) { End(s, GoneKicked); continue; }
            foreach (var (slot, open) in s.Mods.ToArray())
            {
                ModRecord mod = store.FindKey(open.Key);
                string problem = mod == null || mod.Id != open.Record.Id ? "This key no longer works." : Refusal(mod, open.Version);
                if (problem != null)
                {
                    foreach (Member m in s.Rooms.Values.Where(m => m.Mod == open).ToArray()) Remove(m, ZanCloseReason.Refused, problem);
                    s.Mods.Remove(slot);
                }
                else
                {
                    open.Record = mod;
                    open.SetLimits(mod.LimitsFrom(settings), s);
                }
                AnswerMod(s, slot, open, problem);
            }
        }
        foreach (Room room in rooms.Values)
            if (store.FindMod(room.Record.Id) is { } mod) { room.Record = mod; room.Limits = mod.LimitsFrom(settings); }
        CountRemovedMods();
    }

    private sealed class ModStats { public long BytesIn, BytesOut, MessagesIn, Dropped; }

    private ModStats Stats(ModRecord mod)
    {
        if (!stats.TryGetValue(mod.Id, out ModStats s)) stats[mod.Id] = s = new ModStats();
        return s;
    }

    private void WriteStats()
    {
        double seconds = (Environment.TickCount64 - startedAt) / 1000.0;
        var report = new
        {
            Written = DateTime.UtcNow,
            UptimeHours = Math.Round(seconds / 3600, 2),
            BusyPercent = Math.Round(busyMs / 10 / seconds, 2),
            Players = sessions.Values.Count(s => !s.IsLost),
            OnUdp = sessions.Values.Count(s => s.Link?.Name == "UDP"),
            OnWebSocket = sessions.Values.Count(s => s.Link?.Name == "WebSocket"),
            Lobbies = lobbies.Count,
            Warnings = warnings.Total,
            Errors,
            Mods = store.Data.Mods.Select(m =>
            {
                ModStats s = Stats(m);
                return new
                {
                    m.Id, Players = sessions.Values.Count(x => !x.IsLost && x.Mods.Values.Any(o => o.Record.Id == m.Id)), Rooms = rooms.Values.Count(x => x.Record.Id == m.Id),
                    Listings = rooms.Values.Count(x => x.Record.Id == m.Id && x.Listing != null), s.MessagesIn, s.BytesIn, s.BytesOut, s.Dropped
                };
            })
        };
        try
        {
            Directory.CreateDirectory(settings.DataFolder);
            string file = Path.Combine(settings.DataFolder, "stats.json");
            File.WriteAllText(file + ".new", JsonSerializer.Serialize(report, Store.Json));
            File.Move(file + ".new", file, true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { log.LogWarning("Can't write stats.json: {Error}", e.Message); }
    }

    public void Dispose()
    {
        stopping = true;
        inbox.CompleteAdding();
        thread.Join(2000);
        SaveHosts();
        history.Save();
        warnings.Save();
        players.Write("The relay stopped");
        players.Dispose();
        foreach (Session s in sessions.Values) s.Link?.Close();
    }
}

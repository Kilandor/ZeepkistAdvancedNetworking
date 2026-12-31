using System;
using System.Collections.Generic;
using System.Linq;
using ZAN.Protocol;

namespace ZAN.Client
{
    internal sealed class ClientRoom : IZanRoom
    {
        private sealed class Outgoing { public byte[] Frame; public long SentAt; public int Repeats; public ushort Number; }

        /// <summary>The latest values of one player on one stream, for the log.</summary>
        private sealed class Flow { public long LastAt; public int Count, Gaps; public bool Quiet; }

        private const int QuietAfterMs = 3000, GapsLogged = 20;

        /// <summary>What a room looked like before the relay lost it, so it can be put back.</summary>
        private sealed class Backup
        {
            /// <summary>What the relay hasn't confirmed yet. Everything that was seen again or changed since then is taken out.</summary>
            public Dictionary<string, byte[]> State;
            /// <summary>Those that are on their way.</summary>
            public readonly HashSet<string> Sent = new HashSet<string>();
            public byte[] Listing;
            public Dictionary<ulong, uint> Groups;
            /// <summary>Players who are back without their groups.</summary>
            public readonly HashSet<ulong> Ungrouped = new HashSet<ulong>();
            public bool WasHost;
            public long Until;
        }

        private readonly ClientMod mod;
        private readonly ZanRoomOptions options;
        private ZanHostMode hostMode;
        private bool requested, created;
        private string sitsOutLobby;
        private bool sitsOutPause;

        private readonly Dictionary<byte, ulong> players = new Dictionary<byte, ulong>();
        private readonly HashSet<ulong> announced = new HashSet<ulong>();
        private readonly Dictionary<ulong, uint> groups = new Dictionary<ulong, uint>();
        private readonly Dictionary<string, byte[]> state = new Dictionary<string, byte[]>();
        private readonly Dictionary<byte, Outgoing> outgoing = new Dictionary<byte, Outgoing>();
        private readonly Dictionary<(byte player, byte stream), ushort> newest = new Dictionary<(byte, byte), ushort>();
        private readonly Dictionary<(ulong player, byte stream), Flow> flows = new Dictionary<(ulong, byte), Flow>();
        private byte[] listing;
        private Backup backup;

        public ushort Handle { get; private set; }
        public string Name { get; }
        public ZanRoomState State { get; private set; } = ZanRoomState.Waiting;
        public int PlayerCount { get; private set; }
        public ulong HostSteamId { get; private set; }
        public bool IsHost => State == ZanRoomState.Joined && HostSteamId != 0 && HostSteamId == mod.Core.SteamId;
        public bool IsPaused { get; private set; }
        public uint MyGroups => groups.TryGetValue(mod.Core.SteamId, out uint mask) ? mask : 0;
        public IReadOnlyCollection<string> StateKeys => state.Keys.ToArray();

        /// <summary>An every-lobby room that was closed waits for the next lobby.</summary>
        public bool SitsOut => sitsOutLobby != null && sitsOutLobby == mod.Core.LobbyId;

        /// <summary>A room that closed because its host was missing for too long can start again.</summary>
        public void HostIsHere() { if (sitsOutPause) sitsOutLobby = null; }

        public event Action Joined;
        public event Action<ZanCloseReason> Closed;
        public event Action PlayerCountChanged;
        public event Action<ulong> PlayerJoined;
        public event Action<ulong> PlayerLeft;
        public event Action HostChanged;
        public event Action Paused;
        public event Action Resumed;
        public event Action GroupsChanged;
        public event Action<ZanMessage> MessageReceived;
        public event Action<ZanMessage> LatestReceived;
        public event Action<string> StateChanged;

        public ClientRoom(ClientMod mod, string name, ZanRoomOptions options)
        {
            this.mod = mod;
            Name = name;
            // Copied, so later changes to the mod's object do nothing.
            this.options = new ZanRoomOptions { Name = name, HostMode = options.HostMode, HostTransfer = options.HostTransfer, PauseLimitSeconds = options.PauseLimitSeconds, EveryLobby = options.EveryLobby };
        }

        private ZanWriter Start(Op op) => new ZanWriter().Byte((byte)op).UShort(Handle);
        private void Send(ZanWriter message) => mod.Core.SendReliable(Wire.RoomLane(Handle), message, mod.Id);

        private void Log(string text) => mod.Core.Options.Detail($"{mod.Id}{(Name == "" ? "" : $" \"{Name}\"")}: {text}");

        private void LogFlowEnds(ulong player = 0)
        {
            foreach (var pair in flows.Where(f => player == 0 || f.Key.player == player).ToArray())
            {
                Log($"got {pair.Value.Count} updates from {pair.Key.player} on stream {pair.Key.stream}, the last one {(ZanCore.Now - pair.Value.LastAt) / 1000.0:0.0} s ago");
                flows.Remove(pair.Key);
            }
        }

        // ---- Joining and leaving ----

        public void WhileOnline()
        {
            string lobby = mod.Core.LobbyId;
            if (State != ZanRoomState.Waiting || requested || lobby == "" || SitsOut) return;
            requested = true;
            Handle = mod.Core.NextHandle();
            Send(Start(Op.JoinRoom).Byte(mod.Slot).String(lobby).String(Name).Byte((byte)options.HostMode).Bool(options.HostTransfer).Int(options.PauseLimitSeconds)
                .Bool(backup != null).Bool(backup?.WasHost == true));
        }

        public void LobbyChanged()
        {
            backup = null;
            sitsOutLobby = null;
            requested = false;
            Handle = 0; // late answers about the old lobby are ignored. The relay takes the player out by itself
            if (State == ZanRoomState.Joined) Finish(ZanCloseReason.LeftLobby, !options.EveryLobby);
        }

        /// <summary>The relay restarted or forgot this player. Remember everything and join again.</summary>
        public void SessionLost()
        {
            requested = false;
            Handle = 0;
            HostIsHere(); // it may have come while this player was away
            if (State == ZanRoomState.Joined) Rejoin();
        }

        private void Rejoin()
        {
            Backup unfinished = Controls ? backup : null;
            backup = new Backup { State = new Dictionary<string, byte[]>(state), Listing = Controls ? listing : null, Groups = new Dictionary<ulong, uint>(groups), WasHost = IsHost, Until = ZanCore.Now + 120_000 };
            if (unfinished != null)
            {
                // Lost again before everything was back. The state already has what was missing.
                foreach (var pair in unfinished.Groups) if (!backup.Groups.TryGetValue(pair.Key, out uint mask) || mask == 0) backup.Groups[pair.Key] = pair.Value;
                backup.Listing = backup.Listing ?? unfinished.Listing;
            }
            ulong[] known = announced.ToArray();
            Clear();
            State = ZanRoomState.Waiting;
            requested = false;
            Handle = 0;
            foreach (ulong player in known) mod.Raise(PlayerLeft, player);
        }

        private void Clear()
        {
            LogFlowEnds();
            players.Clear(); announced.Clear(); groups.Clear(); state.Clear(); outgoing.Clear(); newest.Clear();
            listing = null;
            PlayerCount = 0;
            HostSteamId = 0;
            IsPaused = false;
        }

        private void Finish(ZanCloseReason reason, bool forGood)
        {
            if (State == ZanRoomState.Joined || reason != ZanCloseReason.LeftLobby) Log("out of the room: " + reason);
            Clear();
            State = forGood ? ZanRoomState.Closed : ZanRoomState.Waiting;
            if (forGood) mod.Rooms.Remove(this);
            mod.Raise(Closed, reason);
        }

        public void SendLeave() { if (Handle != 0) Send(Start(Op.LeaveRoom)); }

        public void Leave()
        {
            if (State == ZanRoomState.Closed) return;
            if (mod.Core.HasSession && requested) SendLeave();
            requested = false;
            Finish(ZanCloseReason.Left, true);
        }

        // ---- From the relay ----

        public void Received(Op op, ZanReader r, long at)
        {
            switch (op)
            {
                case Op.RoomJoined: OnJoined(r); break;
                case Op.RoomClosed: OnClosed((ZanCloseReason)r.Byte(), r.String()); break;
                case Op.Count:
                    PlayerCount = (int)r.Packed();
                    Log($"{PlayerCount} players in the room");
                    mod.Raise(PlayerCountChanged);
                    break;
                case Op.Player:
                    byte index = r.Byte();
                    ulong id = r.ULong();
                    players[index] = id;
                    Log($"player {id} is here");
                    foreach (var key in newest.Keys.Where(k => k.player == index).ToArray()) newest.Remove(key);
                    Announce(id);
                    break;
                case Op.PlayerLeft:
                    if (!players.TryGetValue(r.Byte(), out ulong gone)) break;
                    foreach (byte i in players.Where(p => p.Value == gone).Select(p => p.Key).ToArray()) players.Remove(i);
                    groups.Remove(gone);
                    Log($"player {gone} left");
                    LogFlowEnds(gone);
                    if (announced.Remove(gone)) mod.Raise(PlayerLeft, gone);
                    break;
                case Op.Host: OnHost(r.ULong(), r.Bool()); break;
                case Op.Groups: OnGroups(r.ULong(), r.UInt()); break;
                case Op.State:
                    string name = r.String();
                    byte[] data = r.Bytes();
                    if (data == null) state.Remove(name); else state[name] = data;
                    Forget(name);
                    mod.Raise(StateChanged, name);
                    break;
                case Op.Message:
                    if (!players.TryGetValue(r.Byte(), out ulong sender)) break;
                    ushort type = r.UShort();
                    long time = r.Long(); // the relay passes these on at once
                    mod.Raise(MessageReceived, new ZanMessage { SenderSteamId = sender, Type = type, ServerTime = time, ServerSentTime = time, ReceivedTime = at, Data = r.Rest() });
                    break;
                case Op.Bundle: OnBundle(r, at); break;
            }
        }

        private void OnJoined(ZanReader r)
        {
            r.Byte(); // this player's own number
            hostMode = (ZanHostMode)r.Byte();
            created = r.Bool();
            PlayerCount = (int)r.Packed();
            HostSteamId = r.ULong();
            IsPaused = r.Bool();
            state.Clear();
            for (uint left = r.Packed(); left > 0; left--) state[r.String()] = r.Bytes();
            // Older relays don't send which keys were taken out.
            if (r.Remaining > 0) for (uint left = r.Packed(); left > 0; left--) Forget(r.String());
            State = ZanRoomState.Joined;
            Log($"joined the room, {PlayerCount} players, host {HostSteamId}{(IsHost ? " (me)" : "")}{(IsPaused ? ", paused" : "")}");
            if (hostMode != options.HostMode) mod.Core.Options.Warn($"{mod.Id}: room \"{Name}\" was opened with host mode {hostMode}, not {options.HostMode}. Another version of the mod probably started it.");
            if (backup != null)
            {
                // Everyone keeps what is still missing, in case whoever restores it goes away.
                foreach (string key in state.Keys) backup.State.Remove(key);
                if (created || hostMode == ZanHostMode.None) backup.Ungrouped.Add(mod.Core.SteamId);
                ShowBackup();
                Restore();
            }
            mod.Raise(Joined);
            if (HostSteamId != 0 && State == ZanRoomState.Joined) mod.Raise(HostChanged);
            foreach (string key in state.Keys.ToArray()) if (State == ZanRoomState.Joined) mod.Raise(StateChanged, key);
        }

        private void OnClosed(ZanCloseReason reason, string why)
        {
            if (reason == ZanCloseReason.TimedOut) { if (State == ZanRoomState.Joined) Rejoin(); else { requested = false; Handle = 0; } return; }
            Handle = 0;
            requested = false;
            // The lobby changed while the request was on its way: just ask again.
            if (reason == ZanCloseReason.LeftLobby) { if (State == ZanRoomState.Joined) Rejoin(); return; }
            if (reason == ZanCloseReason.Refused || reason == ZanCloseReason.RoomFull) mod.Core.Options.Warn($"{mod.Id}: can't be in room \"{Name}\": {why}");
            sitsOutLobby = mod.Core.LobbyId;
            sitsOutPause = reason == ZanCloseReason.PauseLimit;
            backup = null;
            Finish(reason, !options.EveryLobby);
        }

        private void Announce(ulong id)
        {
            if (id == mod.Core.SteamId || !announced.Add(id)) return;
            if (IsHost) mod.Raise(PlayerJoined, id);
        }

        private void OnHost(ulong host, bool paused)
        {
            bool changed = host != HostSteamId, wasPaused = IsPaused;
            HostSteamId = host;
            IsPaused = paused;
            if (host != 0 && !Controls) listing = null; // the new host chooses it from now on
            Log($"host is {(host == 0 ? "nobody" : host.ToString())}{(IsHost ? " (me)" : "")}{(paused ? ", paused" : "")}");
            ShowBackup();
            if (changed) mod.Raise(HostChanged);
            if (paused && !wasPaused) mod.Raise(Paused);
            if (!paused && wasPaused) mod.Raise(Resumed);
            // A new host learns about everyone, also players it already knew from their messages.
            if (changed) foreach (ulong known in announced.ToArray()) if (IsHost) mod.Raise(PlayerJoined, known);
        }

        private void OnGroups(ulong player, uint mask)
        {
            bool changed = (groups.TryGetValue(player, out uint before) ? before : 0) != mask;
            groups[player] = mask;
            // After a relay restart players come back one by one, without their groups.
            if (mask != 0) backup?.Groups.Remove(player);
            else if (IsHost && backup != null && backup.Groups.ContainsKey(player)) backup.Ungrouped.Add(player);
            if (changed && player == mod.Core.SteamId) mod.Raise(GroupsChanged);
        }

        /// <summary>Whoever restores the state can read it at once, so a mod never takes a room for new that is only being put back.</summary>
        private void ShowBackup()
        {
            if (backup == null) return;
            foreach (var pair in backup.State)
            {
                if (!Controls) state.Remove(pair.Key); // someone else restores it now
                else if (!state.ContainsKey(pair.Key)) state[pair.Key] = pair.Value;
            }
            if (!Controls) backup.Sent.Clear();
        }

        /// <summary>Puts groups, listing and state back after the relay lost them, as fast as the mod's limits allow. The rest follows in the next frames.</summary>
        private void Restore()
        {
            if (backup == null || !Controls) return;
            foreach (ulong player in backup.Ungrouped.ToArray())
            {
                bool here = player == mod.Core.SteamId || groups.ContainsKey(player);
                if (here && backup.Groups.TryGetValue(player, out uint mask) && mask != 0 && SetGroups(player, mask, true) == ZanSendResult.TooFast) return;
                backup.Ungrouped.Remove(player);
            }
            if (backup.Listing != null && SetListing(backup.Listing, true) == ZanSendResult.TooFast) return;
            backup.Listing = null;
            while (backup.Sent.Count < backup.State.Count)
            {
                if (!mod.Messages.IsHalfFull) return; // the mod itself wants to send too
                string key = backup.State.Keys.First(k => !backup.Sent.Contains(k));
                ZanSendResult result = SetState(key, backup.State[key], true);
                if (result == ZanSendResult.TooFast) return;
                if (result == ZanSendResult.Sent) backup.Sent.Add(key);
                else { backup.State.Remove(key); state.Remove(key); }
            }
        }

        private void OnBundle(ZanReader r, long at)
        {
            long time = r.Long();
            while (r.Remaining > 0 && State == ZanRoomState.Joined)
            {
                byte player = r.Byte(), stream = r.Byte();
                ushort number = r.UShort();
                uint age = r.Packed();
                byte[] data = r.Bytes();
                if (!players.TryGetValue(player, out ulong sender)) continue; // the introduction is still on its way
                if (newest.TryGetValue((player, stream), out ushort last) && (short)(number - last) <= 0) continue;
                newest[(player, stream)] = number;
                Follow(sender, stream);
                mod.Raise(LatestReceived, new ZanMessage { SenderSteamId = sender, Type = stream, ServerTime = time - age, ServerSentTime = time, ReceivedTime = at, Data = data });
            }
        }

        private void Follow(ulong sender, byte stream)
        {
            long now = ZanCore.Now;
            if (!flows.TryGetValue((sender, stream), out Flow flow))
            {
                flows[(sender, stream)] = flow = new Flow();
                Log($"first update from {sender} on stream {stream}");
            }
            else if (flow.Quiet && flow.Gaps <= GapsLogged) Log($"updates from {sender} on stream {stream} are back after {(now - flow.LastAt) / 1000.0:0.0} s");
            flow.Quiet = false;
            flow.LastAt = now;
            flow.Count++;
        }

        public void Tick(long now)
        {
            if (backup != null && now > backup.Until && !(State == ZanRoomState.Joined && Controls && backup.State.Count > 0)) backup = null;
            if (State != ZanRoomState.Joined) return;
            Restore();
            foreach (var pair in flows)
            {
                if (pair.Value.Quiet || now - pair.Value.LastAt < QuietAfterMs) continue;
                pair.Value.Quiet = true;
                if (++pair.Value.Gaps <= GapsLogged) Log($"no updates from {pair.Key.player} on stream {pair.Key.stream} for {QuietAfterMs / 1000} s{(pair.Value.Gaps == GapsLogged ? ", more gaps are not logged" : "")}");
            }
            // The last value before a pause may have been lost, so it goes out twice more.
            foreach (Outgoing o in outgoing.Values)
            {
                if (o.Repeats >= 2 || now - o.SentAt < (o.Repeats == 0 ? 200 : 1000)) continue;
                o.Repeats++;
                o.SentAt = now;
                mod.Core.SendLoose(o.Frame, mod.Id);
            }
        }

        // ---- From the mod ----

        private bool Controls => hostMode == ZanHostMode.None || IsHost;

        private ZanSendResult Allowed(int bytes, int most, bool needsControl, int sending = -1)
        {
            if (State != ZanRoomState.Joined) return ZanSendResult.NotJoined;
            if (bytes > most) return ZanSendResult.TooLarge;
            if (needsControl && !Controls) return ZanSendResult.NotHost;
            if (mod.Core.IsBackedUp || !mod.Messages.Take(1) || !mod.Bytes.Take((sending < 0 ? bytes : sending) + 20)) return ZanSendResult.TooFast;
            return ZanSendResult.Sent;
        }

        private static ZanWriter Target(ZanWriter w, ZanTarget target)
        {
            w.Byte((byte)target.Type);
            if (target.Type == ZanTarget.Kind.Player) w.ULong(target.Value);
            else if (target.Type == ZanTarget.Kind.Groups) w.UInt((uint)target.Value);
            return w;
        }

        public ZanSendResult Send(ushort type, byte[] data, ZanTarget target = default)
        {
            data = data ?? Array.Empty<byte>();
            ZanSendResult result = Allowed(data.Length, mod.Limits?.MessageBytes ?? 0, false);
            if (result == ZanSendResult.Sent) Send(Target(Start(Op.Send), target).UShort(type).Raw(data, 0, data.Length));
            return result;
        }

        public ZanSendResult SendLatest(byte stream, byte[] data, ZanTarget target = default)
        {
            data = data ?? Array.Empty<byte>();
            if (State != ZanRoomState.Joined) return ZanSendResult.NotJoined;
            if (data.Length > Wire.MaxLatest) return ZanSendResult.TooLarge;
            if (!outgoing.TryGetValue(stream, out Outgoing o))
            {
                if (outgoing.Count >= 32) return ZanSendResult.TooLarge;
                o = new Outgoing();
            }
            if (!mod.Latest.Take(1) || !mod.Bytes.Take(data.Length + 12)) return ZanSendResult.TooFast;
            outgoing[stream] = o;
            o.Number++;
            o.Frame = Target(new ZanWriter(data.Length + 24).Byte((byte)Frame.Loose).Byte((byte)Op.Latest).UShort(Handle).Byte(stream).UShort(o.Number), target).Raw(data, 0, data.Length).ToArray();
            o.SentAt = ZanCore.Now;
            o.Repeats = 0;
            mod.Core.SendLoose(o.Frame, mod.Id);
            return ZanSendResult.Sent;
        }

        private void Forget(string key)
        {
            if (backup == null) return;
            backup.State.Remove(key);
            backup.Sent.Remove(key);
        }

        public ZanSendResult SetState(string key, byte[] data) => SetState(key, data, false);

        private ZanSendResult SetState(string key, byte[] data, bool restoring)
        {
            if (string.IsNullOrEmpty(key) || key.Length > 64) throw new ArgumentException("State names have 1 to 64 characters.", nameof(key));
            int others = state.Where(s => s.Key != key).Sum(s => s.Key.Length + s.Value.Length), size = data == null ? 0 : key.Length + data.Length;
            ZanSendResult result = Allowed(others + size, mod.Limits?.StateBytes ?? 0, true, size);
            if (result != ZanSendResult.Sent) return result;
            if (!restoring) Forget(key);
            Send(Start(Op.SetState).String(key).Bytes(data).Bool(restoring));
            return result;
        }

        public byte[] GetState(string key) => state.TryGetValue(key, out byte[] data) ? data : null;

        public ZanSendResult SetGroups(ulong steamId, uint mask) => SetGroups(steamId, mask, false);

        private ZanSendResult SetGroups(ulong steamId, uint mask, bool restoring)
        {
            if (hostMode == ZanHostMode.None && steamId != mod.Core.SteamId) return ZanSendResult.NotHost;
            ZanSendResult result = Allowed(12, 100, true);
            if (result != ZanSendResult.Sent) return result;
            if (!restoring) backup?.Groups.Remove(steamId); // otherwise when the relay confirms it
            Send(Start(Op.SetGroups).ULong(steamId).UInt(mask).Bool(restoring));
            return result;
        }

        public ZanSendResult SetListing(byte[] data) => SetListing(data, false);

        private ZanSendResult SetListing(byte[] data, bool restoring)
        {
            if (hostMode == ZanHostMode.None) return ZanSendResult.NotHost;
            ZanSendResult result = Allowed(data?.Length ?? 0, mod.Limits?.ListingBytes ?? 0, true);
            if (result != ZanSendResult.Sent) return result;
            listing = data;
            if (backup != null) backup.Listing = null;
            Send(Start(Op.SetListing).Bytes(data).Bool(restoring));
            return result;
        }
    }
}

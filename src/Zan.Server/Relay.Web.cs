namespace ZAN.Server;

/// <summary>What the web page reads and changes. Everything here runs on the relay thread too, through <see cref="Ask{T}"/>.</summary>
public sealed partial class Relay
{
    public sealed record LivePoint(DateTime Time, int Players, long InPerSecond, long OutPerSecond);

    private readonly History history;
    private readonly Queue<LivePoint> live = new();
    private readonly Dictionary<string, ModStats> measured = [];
    private long measuredAt = Environment.TickCount64;
    private double measuredBusy;
    private double busyNow;

    /// <summary>Every 10 seconds: adds to the history and looks for unusual use.</summary>
    private void Measure()
    {
        long at = Environment.TickCount64;
        double seconds = Math.Max(1, (at - measuredAt) / 1000.0);
        measuredAt = at;
        busyNow = (busyMs - measuredBusy) / 10 / seconds;
        measuredBusy = busyMs;
        long allIn = 0, allOut = 0, allMessages = 0, allDropped = 0;
        foreach (ModRecord mod in store.Data.Mods)
        {
            ModStats used = NewUse(mod.Id);
            allIn += used.BytesIn; allOut += used.BytesOut; allMessages += used.MessagesIn; allDropped += used.Dropped;
            int players = PlayersOf(mod.Id);
            UsageHour hour = history.Add(mod.Id, players, used.MessagesIn, used.BytesIn, used.BytesOut, used.Dropped);
            if (hour == null) continue;

            int most = mod.LimitsFrom(settings).TotalPlayers;
            if (most >= 10 && players >= most * 0.8) warnings.Raise("nearly full " + mod.Id, $"Mod {mod.Id} is close to its limit of {most} players.");
            // Below this nothing is worth a warning, however quiet the mod usually is.
            long traffic = hour.In + hour.Out;
            if (traffic > 200_000_000 && history.UsualTraffic(mod.Id) is { } usual && traffic > usual * 5)
                warnings.Raise("spike " + mod.Id, $"Mod {mod.Id} used {traffic / 1_000_000} MB this hour. An hour is usually {Math.Round(usual / 1_000_000)} MB.");
        }
        int online = sessions.Values.Count(s => !s.IsLost);
        history.Add(History.Everything, online, allMessages, allIn, allOut, allDropped);
        live.Enqueue(new LivePoint(DateTime.UtcNow, online, (long)(allIn / seconds), (long)(allOut / seconds)));
        while (live.Count > 360) live.Dequeue();
        double mbit = allOut * 8 / seconds / 1_000_000;
        if (mbit > settings.HighTrafficMbit) warnings.Raise("traffic", $"The relay sends {Math.Round(mbit)} Mbit/s, above the warning level of {settings.HighTrafficMbit}.");
    }

    /// <summary>What a mod used since the last call.</summary>
    private ModStats NewUse(string modId)
    {
        ModStats before = measured.GetValueOrDefault(modId) ?? new ModStats(), now = stats.GetValueOrDefault(modId) ?? new ModStats();
        measured[modId] = new ModStats { BytesIn = now.BytesIn, BytesOut = now.BytesOut, MessagesIn = now.MessagesIn, Dropped = now.Dropped };
        return new ModStats { BytesIn = now.BytesIn - before.BytesIn, BytesOut = now.BytesOut - before.BytesOut, MessagesIn = now.MessagesIn - before.MessagesIn, Dropped = now.Dropped - before.Dropped };
    }

    /// <summary>Adds what removed mods used since the last measurement, which only looks at the ones that exist.</summary>
    private void CountRemovedMods()
    {
        foreach (string id in stats.Keys.Where(id => store.FindMod(id) == null).ToArray())
        {
            ModStats used = NewUse(id);
            history.Add(id, 0, used.MessagesIn, used.BytesIn, used.BytesOut, used.Dropped);
            history.Add(History.Everything, 0, used.MessagesIn, used.BytesIn, used.BytesOut, used.Dropped);
            stats.Remove(id);
            measured.Remove(id);
        }
    }

    private int PlayersOf(string modId) => sessions.Values.Count(s => !s.IsLost && s.Mods.Values.Any(o => o.Record.Id == modId));

    /// <summary>Changes mods or bans. Players who are online notice right away. Returns what is wrong, or null.</summary>
    public Task<string> Change(Func<StoreData, string> change) => Ask(() =>
    {
        StoreData before = store.Data;
        string problem = store.Change(change);
        // Also when this change failed: the file may have had others.
        if (store.Data != before) ApplyStore();
        return problem;
    });

    /// <summary>Removes a player who is online. They can come back by restarting the game.</summary>
    public Task<bool> Kick(ulong steamId) => Ask(() =>
    {
        if (!bySteamId.TryGetValue(steamId, out Session s)) return false;
        End(s, GoneKicked);
        return true;
    });

    public Task<List<UsageHour>> Usage(string mod, int days) => Ask(() => history.Read(mod, days));

    public Task<object> Overview() => Ask<object>(() => new
    {
        Players = sessions.Values.Count(s => !s.IsLost),
        OnUdp = sessions.Values.Count(s => s.Link is { IsSlow: false }),
        OnWebSocket = sessions.Values.Count(s => s.Link is { IsSlow: true }),
        Lobbies = lobbies.Count, Rooms = rooms.Count,
        BusyPercent = Math.Round(busyNow, 2),
        UptimeSeconds = (Environment.TickCount64 - startedAt) / 1000,
        Errors, Live = live.ToArray()
    });

    public sealed record ModLive(string Id, int Players, int Rooms, int Listings, Dictionary<string, int> Versions);

    /// <summary>What each mod does right now.</summary>
    public Task<Dictionary<string, ModLive>> ModsLive(Func<ModRecord, bool> which) => Ask(() => store.Data.Mods.Where(which).ToDictionary(m => m.Id, m => new ModLive(
        m.Id, PlayersOf(m.Id), rooms.Values.Count(r => r.Record.Id == m.Id), rooms.Values.Count(r => r.Record.Id == m.Id && r.Listing != null),
        sessions.Values.Where(s => !s.IsLost).SelectMany(s => s.Mods.Values).Where(o => o.Record.Id == m.Id).GroupBy(o => o.Version).ToDictionary(g => g.Key, g => g.Count()))));

    public sealed record PlayerLive(string SteamId, string Transport, double LostSeconds, string Lobby, string[] Mods, int Rooms);

    public Task<List<PlayerLive>> Players() => Ask(() => sessions.Values.Where(s => !s.Ended).Select(s => new PlayerLive(
        s.SteamId.ToString(), s.Link?.Name, Math.Round(s.LostSeconds), s.LobbyId, s.Mods.Values.Select(m => m.Record.Id + " " + m.Version).Order().ToArray(), s.Rooms.Count)).ToList());

    public sealed record RoomLive(string Mod, string Name, string[] Players, string Host, bool Paused, bool Listed, int StateBytes, long Seconds);
    public sealed record LobbyLive(string Id, string Host, int Players, RoomLive[] Rooms);

    public Task<List<LobbyLive>> Lobbies() => Ask(() => lobbies.Select(l => new LobbyLive(l.Key, l.Value.Host == 0 ? null : l.Value.Host.ToString(), l.Value.Sessions.Count,
        l.Value.Rooms.Select(r => new RoomLive(r.Record.Id, r.Key.name, r.Members.Select(m => m.SteamId.ToString()).ToArray(), r.Host?.SteamId.ToString(), r.IsPaused,
            r.Listing != null, r.StateBytes, (Environment.TickCount64 - r.CreatedAt) / 1000)).ToArray())).ToList());
}

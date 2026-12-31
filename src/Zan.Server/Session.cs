using ZAN.Protocol;

namespace ZAN.Server;

/// <summary>One way to reach a client: UDP or WebSocket.</summary>
public interface ILink
{
    /// <summary>The session this link proved to be, or 0 when only the token in the first message can tell.</summary>
    ulong ProvenSession { get; }
    string Name { get; }
    /// <summary>Gets position bundles at half the rate.</summary>
    bool IsSlow { get; }
    void Send(byte[] frame);
    void Close();
}

/// <summary>A mod this player registered.</summary>
public sealed class OpenMod
{
    public ModRecord Record;
    public string Version, Key, ClaimedId;
    public Limits Limits;
    public Budget Budget;

    public void SetLimits(Limits limits, Session session)
    {
        Limits = limits;
        if (!session.Budgets.TryGetValue(Record.Id, out Budget budget) || !budget.Fits(limits)) session.Budgets[Record.Id] = budget = new Budget(limits);
        Budget = budget;
    }
}

/// <summary>What a player may still send with one mod. Registering the mod again doesn't fill it up.</summary>
public sealed class Budget(Limits limits)
{
    // The client holds itself to the limits, so the server leaves some room for timing.
    public readonly Bucket Messages = new(limits.MessagesPerSecond * 1.5), Latest = new(limits.LatestPerSecond * 1.5),
        Bytes = new(limits.BytesPerSecond * 1.5, atLeast: Math.Max(limits.StateBytes, limits.MessageBytes) + 1024);

    public bool Fits(Limits l) => (l.MessagesPerSecond, l.LatestPerSecond, l.BytesPerSecond, l.StateBytes, l.MessageBytes)
        == (limits.MessagesPerSecond, limits.LatestPerSecond, limits.BytesPerSecond, limits.StateBytes, limits.MessageBytes);
}

/// <summary>A player with a checked Steam ID. Survives short drops and the switch between UDP and WebSocket.</summary>
public sealed class Session
{
    public ulong Id, SteamId;
    public byte[] Token, Key;
    public string Ip;
    public SecureChannel Channel;
    public ILink Link;
    public long LostAt = Environment.TickCount64, HeardAt = Environment.TickCount64, LastNotice;
    public bool Ended, WasOnline;
    public LaneSet Lanes = new();

    public readonly Dictionary<byte, OpenMod> Mods = [];
    public readonly Dictionary<string, Budget> Budgets = [];
    public readonly Dictionary<ushort, Member> Rooms = [];
    public string LobbyId = "";
    public ulong ReportedHost;

    /// <summary>Someone with many mods registers all of them and joins their rooms at once.</summary>
    public readonly Bucket Control = new(10, 20);
    public Bucket Bytes;

    public bool IsLost => Link == null;
    public double LostSeconds => Link != null ? 0 : (Environment.TickCount64 - LostAt) / 1000.0;

    /// <summary>Sends now, or after the next reconnect.</summary>
    public void Send(byte lane, ZanWriter message)
    {
        if (Ended) return;
        byte[] frame = Lanes.Pack(lane, message.ToArray());
        Link?.Send(frame);
    }

    // Counted on the network threads, so a flood never fills the relay's queue.
    private long windowStart;
    private int windowFrames, windowBytes;
    public bool AcceptsFrame(int bytes)
    {
        long now = Environment.TickCount64;
        if (now - Interlocked.Read(ref windowStart) >= 1000)
        {
            Interlocked.Exchange(ref windowStart, now);
            Interlocked.Exchange(ref windowFrames, 0);
            Interlocked.Exchange(ref windowBytes, 0);
        }
        return Interlocked.Increment(ref windowFrames) <= 5000 && Interlocked.Add(ref windowBytes, bytes) <= 6_000_000;
    }
}

public sealed class LatestValue
{
    public ushort Number;
    public byte[] Data;
    public ZanTarget Target;
    public long ReceivedAt;
    /// <summary>The tick this value should next go out in, and how often it was repeated.</summary>
    public long SendTick;
    public int Repeats;
}

/// <summary>A player in a room.</summary>
public sealed class Member
{
    public Session Session;
    public OpenMod Mod;
    public Room Room;
    /// <summary>The number the client uses for this room.</summary>
    public ushort Handle;
    /// <summary>Short number for the player within the room.</summary>
    public byte Index;
    public uint Groups;
    /// <summary>Whether the groups were chosen, also to have none, instead of restored.</summary>
    public bool GroupsChosen;
    /// <summary>Who has been told that this player is here.</summary>
    public readonly HashSet<Member> KnownTo = [];
    public readonly Dictionary<byte, LatestValue> Latest = [];
    public long BundledUpTo;
    /// <summary>For the log: position-like updates from this player, and when the last came.</summary>
    public long Updates, LastUpdate;

    public ulong SteamId => Session.SteamId;
    public void Send(ZanWriter message) => Session.Send(Wire.RoomLane(Handle), message);
    public ZanWriter Start(Op op) => new ZanWriter().Byte((byte)op).UShort(Handle);
}

public sealed class Room
{
    public (string mod, string lobby, string name) Key;
    public ModRecord Record;
    public Limits Limits;
    public ZanHostMode HostMode;
    public bool HostTransfer;
    public int PauseLimitSeconds;
    /// <summary>Made by players coming back after a relay restart.</summary>
    public bool Restored;
    public long CreatedAt = Environment.TickCount64, PausedAt;
    public Member Host;
    /// <summary>The host from before a relay restart, who gets the room back when returning soon enough. Otherwise 0.</summary>
    public ulong FormerHost;
    public readonly List<Member> Members = [];
    public readonly SortedDictionary<string, byte[]> State = new(StringComparer.Ordinal);
    /// <summary>Keys that were taken out, so nobody who comes back later restores them.</summary>
    public readonly List<string> Deleted = [];
    /// <summary>The list above got too long. From then on nothing is restored, since it could be something old.</summary>
    public bool DeletedIsCut;
    public int StateBytes;
    public byte[] Listing;
    /// <summary>Whether a player chose the listing, or to have none, instead of restoring it.</summary>
    public bool ListingChosen;
    public byte NextIndex;

    public bool IsPaused => HostMode == ZanHostMode.GameHost && Host == null;
    /// <summary>Whether this player may change state, groups and the listing.</summary>
    public bool Controls(Member m) => HostMode == ZanHostMode.None || Host == m;
}

public sealed class Lobby
{
    public ulong Host;
    public readonly HashSet<Session> Sessions = [];
    public readonly HashSet<Room> Rooms = [];
}

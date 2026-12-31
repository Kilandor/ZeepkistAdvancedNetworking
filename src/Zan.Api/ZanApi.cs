using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace ZAN
{
    /// <summary>
    /// The way into Zeepkist Advanced Networking. Everything here is called, and calls back, on Unity's main thread.
    /// Nothing throws or waits when the relay is down: rooms simply join once it is back.
    /// </summary>
    public static class Zan
    {
        /// <summary>Set by the ZAN mod itself.</summary>
        public static IZanService Service { get; set; }

        /// <summary>False when the ZAN mod is missing or has not started yet.</summary>
        public static bool IsAvailable => Service != null;

        /// <summary>Registers your mod. Call it once, from Awake or Start.</summary>
        /// <param name="plugin">Your BepInEx plugin, normally <c>this</c>. Your mod needs a BepInDependency on "com.kilandor.zan".</param>
        /// <param name="key">The key you were given for this mod.</param>
        public static IZanMod Register(object plugin, string key)
        {
            if (Service == null) throw new InvalidOperationException("ZAN is not loaded. Add [BepInDependency(\"com.kilandor.zan\")] to your plugin.");
            return Service.Register(plugin, key);
        }
    }

    public interface IZanService
    {
        IZanMod Register(object plugin, string key);
        ZanConnection Connection { get; }
        event Action<ZanConnection> ConnectionChanged;
        /// <summary>Round trip between this player and the relay in milliseconds, or -1 when not connected.</summary>
        int Ping { get; }
        /// <summary>A clock in milliseconds that is the same for every player, give or take a few milliseconds.</summary>
        long ServerTime { get; }
        /// <summary>
        /// The most milliseconds <see cref="ServerTime"/> can be off, or -1 while it isn't known. It is half of the quickest round trip,
        /// because nobody can measure how much of that was the way there. Normally it is off by much less.
        /// </summary>
        int ServerTimeError { get; }
    }

    public enum ZanConnection
    {
        /// <summary>No mod needs a connection, or the player turned ZAN off.</summary>
        Idle,
        Connecting,
        Connected,
        /// <summary>The relay can't be reached. ZAN keeps trying.</summary>
        Offline,
        /// <summary>The relay refused this player or this version of ZAN. The log says why.</summary>
        Refused
    }

    public enum ZanModStatus
    {
        /// <summary>Not checked by the relay yet.</summary>
        Unknown,
        Accepted,
        /// <summary>The key is wrong, has expired or was disabled, or this version of the mod is blocked.</summary>
        Refused
    }

    /// <summary>What the relay allows this mod, per player.</summary>
    public sealed class ZanLimits
    {
        public int RoomPlayers { get; set; }
        public int MessagesPerSecond { get; set; }
        public int LatestPerSecond { get; set; }
        public int BytesPerSecond { get; set; }
        public int MessageBytes { get; set; }
        public int StateBytes { get; set; }
        public int ListingBytes { get; set; }
        /// <summary>The most bytes in one <see cref="IZanRoom.SendLatest"/>.</summary>
        public int LatestBytes { get; set; }
    }

    public interface IZanMod
    {
        string Id { get; }
        ZanModStatus Status { get; }
        /// <summary>Why the mod was refused, in words for a log.</summary>
        string StatusMessage { get; }
        /// <summary>Null until the relay has accepted the mod.</summary>
        ZanLimits Limits { get; }
        event Action StatusChanged;

        /// <summary>Writes a line to BepInEx/ZAN.log, between ZAN's own lines about the connection.</summary>
        void Log(string text);

        /// <summary>
        /// Joins this mod's room in the current lobby. Only players who joined the same room of the same mod can reach each other.
        /// Returns at once: <see cref="IZanRoom.Joined"/> fires when the relay has let the player in.
        /// </summary>
        IZanRoom JoinRoom(ZanRoomOptions options = null);

        /// <summary>The sessions players of this mod have announced. Works outside a lobby too. Empty when the relay can't be reached.</summary>
        Task<IReadOnlyList<ZanListing>> GetListingsAsync();

        /// <summary>Sends the player to the lobby of a listing. Only possible from the lobby menu: returns false anywhere else.</summary>
        bool JoinLobby(ZanListing listing);
    }

    public enum ZanHostMode : byte
    {
        /// <summary>Everyone is equal. The room exists while anyone is in it.</summary>
        None = 0,
        /// <summary>The relay picks one player in the room as host.</summary>
        AnyPlayer = 1,
        /// <summary>The lobby's own host is the host. While that player is not in the room, the room is paused.</summary>
        GameHost = 2
    }

    /// <summary>The first player to join a room decides its options. Later players get those, whatever they ask for.</summary>
    public sealed class ZanRoomOptions
    {
        /// <summary>Only needed when a mod wants more than one room in a lobby.</summary>
        public string Name { get; set; } = "";
        public ZanHostMode HostMode { get; set; } = ZanHostMode.None;
        /// <summary>For <see cref="ZanHostMode.AnyPlayer"/>: when the host leaves, another player takes over instead of the room closing.</summary>
        public bool HostTransfer { get; set; }
        /// <summary>For <see cref="ZanHostMode.GameHost"/>: closes the room when it has been paused this long. 0 for the relay's default of 10 minutes. The most is 60 minutes.</summary>
        public int PauseLimitSeconds { get; set; }
        /// <summary>Join again in every lobby the player enters, until <see cref="IZanRoom.Leave"/>. Meant for mods that are always on. When the room closes because it was paused for too long, it starts again once the lobby's host is there with the mod.</summary>
        public bool EveryLobby { get; set; }
    }

    public enum ZanRoomState
    {
        /// <summary>Waiting for a lobby, the relay, or the answer.</summary>
        Waiting,
        Joined,
        Closed
    }

    public enum ZanCloseReason : byte
    {
        Left = 0,
        LeftLobby = 1,
        /// <summary>The host left a room without host transfer.</summary>
        HostLeft = 2,
        PauseLimit = 3,
        RoomFull = 4,
        /// <summary>The relay refused the mod or the room.</summary>
        Refused = 5,
        /// <summary>The connection was gone for too long. ZAN joins again by itself, so mods never see this one.</summary>
        TimedOut = 6
    }

    public enum ZanSendResult
    {
        /// <summary>On its way. During a short drop it is kept and sent afterwards.</summary>
        Sent,
        NotJoined,
        TooLarge,
        /// <summary>More than the mod's limits allow. Nothing was sent.</summary>
        TooFast,
        /// <summary>Only the host may do this.</summary>
        NotHost
    }

    /// <summary>Who gets a message. The relay filters: nobody else receives any of it.</summary>
    public readonly struct ZanTarget
    {
        public enum Kind : byte { Others = 0, Host = 1, Player = 2, Groups = 3 }

        public Kind Type { get; }
        public ulong Value { get; }
        private ZanTarget(Kind type, ulong value) { Type = type; Value = value; }

        /// <summary>Everyone else in the room.</summary>
        public static ZanTarget Others => default;
        /// <summary>Only the room's host. Goes nowhere while there is none.</summary>
        public static ZanTarget Host => new ZanTarget(Kind.Host, 0);
        /// <summary>One player, by Steam ID.</summary>
        public static ZanTarget Player(ulong steamId) => new ZanTarget(Kind.Player, steamId);
        /// <summary>Everyone else in this group, 0 to 31. The sender doesn't have to be in it.</summary>
        public static ZanTarget Group(int group) => Groups(GroupMask(group));
        /// <summary>Everyone else in at least one of these groups.</summary>
        public static ZanTarget Groups(uint mask) => new ZanTarget(Kind.Groups, mask);

        public static uint GroupMask(params int[] groups)
        {
            uint mask = 0;
            foreach (int group in groups)
            {
                if (group < 0 || group > 31) throw new ArgumentOutOfRangeException(nameof(groups), "Groups go from 0 to 31.");
                mask |= 1u << group;
            }
            return mask;
        }
    }

    public sealed class ZanMessage
    {
        /// <summary>Checked by the relay with Steam, so it can be trusted.</summary>
        public ulong SenderSteamId { get; set; }
        /// <summary>The message type for <see cref="IZanRoom.Send"/>, the stream for <see cref="IZanRoom.SendLatest"/>.</summary>
        public ushort Type { get; set; }
        /// <summary>Comes from another player's PC: check it before you use it.</summary>
        public byte[] Data { get; set; }
        /// <summary>When the relay got it, on the <see cref="IZanService.ServerTime"/> clock.</summary>
        public long ServerTime { get; set; }
        /// <summary>When the relay sent it on, on the same clock. Values from <see cref="IZanRoom.SendLatest"/> wait there for the next bundle.</summary>
        public long ServerSentTime { get; set; }
        /// <summary>When it reached this PC, on the same clock. Your mod gets it in the next frame.</summary>
        public long ReceivedTime { get; set; }
        public ZanReader Reader() => new ZanReader(Data);
    }

    public interface IZanRoom
    {
        string Name { get; }
        ZanRoomState State { get; }
        /// <summary>Players in the room, this one included. 1 means nobody else is there.</summary>
        int PlayerCount { get; }
        bool IsHost { get; }
        /// <summary>0 while there is no host.</summary>
        ulong HostSteamId { get; }
        /// <summary>A <see cref="ZanHostMode.GameHost"/> room whose lobby host is not in it. Messages still work.</summary>
        bool IsPaused { get; }
        /// <summary>The groups this player is in, one bit each.</summary>
        uint MyGroups { get; }

        event Action Joined;
        event Action<ZanCloseReason> Closed;
        event Action PlayerCountChanged;
        /// <summary>Only the host is told who joins.</summary>
        event Action<ulong> PlayerJoined;
        /// <summary>For players this one knows about: those who sent something, and for the host everyone.</summary>
        event Action<ulong> PlayerLeft;
        /// <summary>Also fires right after <see cref="Joined"/> when there is a host.</summary>
        event Action HostChanged;
        event Action Paused;
        event Action Resumed;
        event Action GroupsChanged;
        event Action<ZanMessage> MessageReceived;
        event Action<ZanMessage> LatestReceived;
        /// <summary>The key that changed. Also fires for each stored key right after <see cref="Joined"/>.</summary>
        event Action<string> StateChanged;

        /// <summary>Sends a message that always arrives, in order.</summary>
        ZanSendResult Send(ushort type, byte[] data, ZanTarget target = default);

        /// <summary>
        /// Sends something that is soon out of date, such as a position. It may get lost, and only the newest value per stream counts.
        /// The relay bundles these, so everyone's values arrive in one packet.
        /// </summary>
        ZanSendResult SendLatest(byte stream, byte[] data, ZanTarget target = default);

        /// <summary>Stores a value in the room for everyone, also for players who join later. Null removes it. With a host, only the host may do this.</summary>
        ZanSendResult SetState(string key, byte[] data);
        byte[] GetState(string key);
        IReadOnlyCollection<string> StateKeys { get; }

        /// <summary>Puts a player in exactly these groups. With a host, only the host may do this. Without one, players set their own.</summary>
        ZanSendResult SetGroups(ulong steamId, uint mask);

        /// <summary>
        /// Announces this room to players outside the lobby, with your own details in <paramref name="data"/>. Send it again only when the details change.
        /// It goes away with the room. Only the host may do this, so a room without a host can't be announced. Null removes it.
        /// </summary>
        ZanSendResult SetListing(byte[] data);

        void Leave();
    }

    /// <summary>One announced session.</summary>
    public sealed class ZanListing
    {
        public string LobbyId { get; set; }
        public string RoomName { get; set; }
        public ulong HostSteamId { get; set; }
        public int PlayerCount { get; set; }
        public bool IsPaused { get; set; }
        /// <summary>Comes from another player's PC: check it before you use it.</summary>
        public byte[] Data { get; set; }
        public ZanReader Reader() => new ZanReader(Data);
    }
}

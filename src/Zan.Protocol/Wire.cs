namespace ZAN.Protocol
{
    public static class Wire
    {
        /// <summary>Raise this when messages change. The server accepts a range, so older clients can keep working.</summary>
        public const ushort Version = 1;

        /// <summary>Messages in different lanes never wait for each other. Lane 0 is for the connection itself, the rest are shared by the rooms.</summary>
        public const int Lanes = 8;

        /// <summary>The largest unreliable frame. Stays below the smallest packet LiteNetLib starts with, minus encryption.</summary>
        public const int MaxLoose = 900;

        /// <summary>The most bytes in one position-like value.</summary>
        public const int MaxLatest = 512;

        public const int MaxFrame = 256 * 1024;

        public static byte RoomLane(ushort room) => (byte)(1 + room % (Lanes - 1));
    }

    /// <summary>First byte of everything that travels between client and server.</summary>
    public enum Frame : byte
    {
        /// <summary>Client: session, token, last received number per lane.</summary>
        Hello = 0,
        /// <summary>Server: last received number per lane.</summary>
        Welcome = 1,
        /// <summary>Lane, number, <see cref="Op"/>, contents. Arrives once and in order, also when the connection changes.</summary>
        Reliable = 2,
        /// <summary><see cref="Op"/>, contents. May get lost.</summary>
        Loose = 3,
        /// <summary>Server: this session is gone, join again.</summary>
        Gone = 4
    }

    public enum Op : byte
    {
        // Client to server
        OpenMod = 1, GameHost = 2, GetListings = 3,
        JoinRoom = 10, LeaveRoom = 11, Send = 12, SetState = 13, SetGroups = 14, SetListing = 15,
        Ping = 20, Latest = 21,

        // Server to client
        ModAnswer = 101, Listings = 103,
        RoomJoined = 110, RoomClosed = 111, Message = 112, State = 113, Groups = 114, Player = 115, PlayerLeft = 116, Count = 117, Host = 118,
        /// <summary>For players who are not in a room: it has its host now. Mod slot and room name.</summary>
        HostIsHere = 119,
        Pong = 120, Bundle = 121,
        /// <summary>The server dropped something because of a limit.</summary>
        Dropped = 130
    }

    public enum JoinResult : byte { Ok = 0, UpdateNeeded = 1, SteamRefused = 2, Banned = 3, TooMany = 4, TryLater = 5, BadRequest = 6 }
}

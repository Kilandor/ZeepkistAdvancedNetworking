namespace ZAN.Server;

/// <summary>The "Zan" section of appsettings.json. Every value can also be set as an environment variable, such as Zan__UdpPort.</summary>
public sealed class Settings
{
    /// <summary>Where the join page and the WebSocket listen. Meant to sit behind a web server that adds HTTPS.</summary>
    public string HttpUrl { get; set; } = "http://127.0.0.1:5080";
    /// <summary>Web servers whose X-Forwarded-For is believed, next to this machine itself.</summary>
    public string[] TrustedProxies { get; set; } = [];

    public string UdpAddress { get; set; } = "0.0.0.0";
    public int UdpPort { get; set; } = 443;
    /// <summary>Only when players must reach UDP under another name or port than the web address.</summary>
    public string PublicUdpHost { get; set; }
    public int PublicUdpPort { get; set; }

    /// <summary>The address people open in their browser, such as https://zan.example.com. The web page is off without it.</summary>
    public string PublicUrl { get; set; }
    /// <summary>Steam IDs that manage the relay on the web page, separated by commas. Can only be set here, never on the page itself.</summary>
    public string Admins { get; set; }
    /// <summary>Where the web page sends people to sign in, and checks that they did.</summary>
    public string SteamLoginUrl { get; set; } = "https://steamcommunity.com/openid/login";
    /// <summary>Where names, pictures and custom URL names of Steam accounts are looked up.</summary>
    public string SteamApiUrl { get; set; } = "https://api.steampowered.com";
    /// <summary>Mods without approval that one author can have.</summary>
    public int DevModsPerAuthor { get; set; } = 3;
    /// <summary>Raises a warning when the whole relay sends more than this.</summary>
    public int HighTrafficMbit { get; set; } = 250;

    public string DataFolder { get; set; } = "data";
    public uint SteamAppId { get; set; } = 1440670;
    /// <summary>Lets programs on this machine join without Steam, for tests. Only works with the Development environment.</summary>
    public bool TestLogins { get; set; }

    /// <summary>How many days the logs of who connected and joined are kept. 0 writes none.</summary>
    public int LogDays { get; set; } = 7;

    public int TicksPerSecond { get; set; } = 30;
    /// <summary>A dropped player leaves the room after this long, and a listing without a connected player is hidden.</summary>
    public double LostAfterSeconds { get; set; } = 30;
    /// <summary>After this long a dropped player's session is gone, and an empty room with it.</summary>
    public double ForgetAfterSeconds { get; set; } = 120;

    /// <summary>After a restart of the relay, a room's host gets it back when returning within this time.</summary>
    public double HostReturnSeconds { get; set; } = 60;

    /// <summary>A room whose game host is missing closes after this long, unless the mod asks for another time.</summary>
    public int PauseLimitSeconds { get; set; } = 600;
    /// <summary>The longest a mod can ask for.</summary>
    public int MaxPauseLimitSeconds { get; set; } = 3600;

    public int JoinsPerMinutePerIp { get; set; } = 20;
    public int SessionsPerIp { get; set; } = 10;
    public int BytesPerSecondPerPlayer { get; set; } = 256 * 1024;

    public Limits DevLimits { get; set; } = new()
    {
        RoomPlayers = 8, TotalPlayers = 32, MessagesPerSecond = 20, LatestPerSecond = 30, BytesPerSecond = 16 * 1024,
        MessageBytes = 4 * 1024, StateBytes = 16 * 1024, ListingBytes = 512, Listings = 5
    };
    public Limits ApprovedLimits { get; set; } = new()
    {
        RoomPlayers = 64, TotalPlayers = 2000, MessagesPerSecond = 60, LatestPerSecond = 60, BytesPerSecond = 64 * 1024,
        MessageBytes = 16 * 1024, StateBytes = 128 * 1024, ListingBytes = 1024, Listings = 200
    };
}

public sealed class Limits
{
    public int RoomPlayers { get; set; }
    public int TotalPlayers { get; set; }
    public int MessagesPerSecond { get; set; }
    public int LatestPerSecond { get; set; }
    public int BytesPerSecond { get; set; }
    public int MessageBytes { get; set; }
    public int StateBytes { get; set; }
    public int ListingBytes { get; set; }
    public int Listings { get; set; }

    public static readonly string[] Names = typeof(Limits).GetProperties().Select(p => p.Name).ToArray();

    /// <summary>A copy with some values replaced.</summary>
    public Limits With(Dictionary<string, int> changes)
    {
        var copy = (Limits)MemberwiseClone();
        foreach (var (name, value) in changes ?? [])
            typeof(Limits).GetProperty(name)?.SetValue(copy, value);
        return copy;
    }
}

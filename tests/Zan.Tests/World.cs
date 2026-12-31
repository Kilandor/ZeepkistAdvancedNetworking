using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using ZAN;
using ZAN.Client;
using ZAN.Server;

[assembly: Xunit.CollectionBehavior(DisableTestParallelization = true)]

namespace Zan.Tests;

/// <summary>A real server and any number of real clients in one process, without Steam or the game.</summary>
public sealed class World : IAsyncDisposable
{
    public const string ModId = "test.mod", Lobby = "lobby-1";
    public readonly Settings Settings;
    public ZanServer Server;
    public BadUdp Udp;
    public readonly Store Store;
    public readonly List<Player> Players = [];
    public string Key;
    private string url;

    private World(Action<Settings> change)
    {
        Settings = new Settings
        {
            HttpUrl = "http://127.0.0.1:0", UdpAddress = "127.0.0.1", UdpPort = 0, TestLogins = true, SessionsPerIp = 100, JoinsPerMinutePerIp = 1000,
            DataFolder = Path.Combine(Path.GetTempPath(), "zan-tests", Guid.NewGuid().ToString("N"))
        };
        change?.Invoke(Settings);
        Store = new Store(Settings.DataFolder);
        Key = Store.NewKey();
        Store.Data.Mods.Add(new ModRecord { Id = ModId, Name = "Test", Approved = true, Keys = [Key] });
        Store.Save();
    }

    public static async Task<World> Start(Action<Settings> change = null, bool badUdp = false)
    {
        var w = new World(change);
        if (badUdp) { w.Udp = new BadUdp(); w.Settings.PublicUdpPort = w.Udp.Port; }
        await w.StartServer();
        return w;
    }

    public async Task StartServer()
    {
        Server = new ZanServer([], Settings);
        await Server.StartAsync();
        url = Server.HttpUrl;
        Settings.HttpUrl = url; // a restart comes back on the same address
        if (Udp != null) Udp.Target = Server.UdpPort;
    }

    public async Task RestartServer()
    {
        await Server.DisposeAsync();
        Xunit.Assert.Equal(0, Server.Errors);
        await StartServer();
    }

    public Player Add(ulong steamId, string lobby = Lobby, ulong gameHost = 1, bool onlyWebSocket = false, string id = ModId, string version = "1.0.0", string key = null, string hash = "aa")
    {
        var p = new Player(url, steamId, onlyWebSocket, id, version, key ?? Key, hash);
        if (lobby != null) p.Core.SetLobby(lobby, gameHost);
        Players.Add(p);
        return p;
    }

    public void Pump() { foreach (Player p in Players) p.Core.Pump(); }

    public async Task Until(Func<bool> done, string what, double seconds = 10)
    {
        var clock = Stopwatch.StartNew();
        while (true)
        {
            Pump();
            if (done()) return;
            if (clock.Elapsed.TotalSeconds > seconds) throw new TimeoutException("Never happened: " + what + "\n" + string.Join("\n", Players.SelectMany(p => p.Log.Select(l => p.SteamId + " " + l))));
            await Task.Delay(5);
        }
    }

    public async Task For(double seconds) { var clock = Stopwatch.StartNew(); while (clock.Elapsed.TotalSeconds < seconds) { Pump(); await Task.Delay(5); } }

    /// <summary>The server's own log of players, once it has these lines.</summary>
    public async Task<string> PlayerLog(params string[] lines)
    {
        string text = "";
        await Until(() =>
        {
            text = string.Join("\n", Directory.GetFiles(Path.Combine(Settings.DataFolder, "logs")).Select(Read));
            return lines.All(text.Contains);
        }, "the lines in the server's log");
        return text;
    }

    /// <summary>Also while the server writes it.</summary>
    private static string Read(string file)
    {
        using var reader = new StreamReader(new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
        return reader.ReadToEnd();
    }

    public async Task Together(params Player[] players) => await Until(() => players.All(p => p.Room.State == ZanRoomState.Joined && p.Room.PlayerCount == players.Length), "everyone in the room");

    public async ValueTask DisposeAsync() { try { await Stop(); } finally { Xunit.Assert.Equal(0, Server.Errors); } }

    private async Task Stop()
    {
        foreach (Player p in Players) p.Core.Dispose();
        await Server.DisposeAsync();
        Udp?.Dispose();
        try { Directory.Delete(Settings.DataFolder, true); } catch (IOException) { }
    }
}

public sealed class Player
{
    public readonly ulong SteamId;
    public readonly ZanCore Core;
    public readonly IZanMod Mod;
    public IZanRoom Room;
    public readonly List<string> Log = [];
    public readonly List<string> Events = [];
    public readonly List<ZanMessage> Messages = [], Latest = [];
    public string AskedLobby;

    public Player(string url, ulong steamId, bool onlyWebSocket, string id, string version, string key, string hash)
    {
        SteamId = steamId;
        Core = new ZanCore(new ClientOptions
        {
            Server = url, OnlyWebSocket = onlyWebSocket, Info = Log.Add, Warn = Log.Add, Detail = Log.Add,
            GetTicket = () => Task.FromResult((System.Text.Encoding.ASCII.GetBytes("test:" + steamId), (IDisposable)null)),
            Identify = _ => (id, version, hash), JoinLobby = l => { AskedLobby = l; return true; }
        });
        Mod = Core.Register(this, key);
    }

    public Player Join(ZanHostMode mode = ZanHostMode.None, bool transfer = false, int pauseLimit = 0, bool every = false, string name = "")
    {
        IZanRoom room = Mod.JoinRoom(new ZanRoomOptions { HostMode = mode, HostTransfer = transfer, PauseLimitSeconds = pauseLimit, EveryLobby = every, Name = name });
        Room = room;
        room.Joined += () => Events.Add("joined");
        room.Closed += r => Events.Add("closed " + r);
        room.PlayerJoined += p => Events.Add("in " + p);
        room.PlayerLeft += p => Events.Add("out " + p);
        room.HostChanged += () => Events.Add("host " + room.HostSteamId);
        room.Paused += () => Events.Add("paused");
        room.Resumed += () => Events.Add("resumed");
        room.MessageReceived += Messages.Add;
        room.LatestReceived += Latest.Add;
        return this;
    }

    public string Got => string.Join(",", Messages.Select(m => m.SenderSteamId + ":" + System.Text.Encoding.UTF8.GetString(m.Data)));
    public ZanSendResult Say(string text, ZanTarget to = default) => Room.Send(1, System.Text.Encoding.UTF8.GetBytes(text), to);
}

/// <summary>Sits between client and server, and can lose packets or stop.</summary>
public sealed class BadUdp : IDisposable
{
    private readonly Socket front = Open();
    private readonly Dictionary<string, Socket> backs = [];
    private readonly Random random = new(1);
    public volatile int Target, LossPercent, DelayToServer, DelayToClient;
    public volatile bool Blocked;
    private volatile bool stopped;
    public int Port => ((IPEndPoint)front.LocalEndPoint).Port;

    public BadUdp() => Listen(front, (data, from) =>
    {
        Socket back;
        lock (backs)
            if (!backs.TryGetValue(from.ToString(), out back))
            {
                backs[from.ToString()] = back = Open();
                Listen(back, (answer, _) => Later(DelayToClient, () => front.SendTo(answer, from)));
            }
        Later(DelayToServer, () => back.SendTo(data, new IPEndPoint(IPAddress.Loopback, Target)));
    });

    private static void Later(int ms, Action send)
    {
        if (ms == 0) { send(); return; }
        _ = Task.Delay(ms).ContinueWith(_ => { try { send(); } catch (ObjectDisposedException) { } });
    }

    private static Socket Open()
    {
        var s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        if (OperatingSystem.IsWindows()) s.IOControl(-1744830452, new byte[4], null); // no "connection reset" errors
        s.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        return s;
    }

    private void Listen(Socket socket, Action<byte[], EndPoint> pass) => new Thread(() =>
    {
        var buffer = new byte[65536];
        while (!stopped)
            try
            {
                EndPoint from = new IPEndPoint(IPAddress.Any, 0);
                int n = socket.ReceiveFrom(buffer, ref from);
                bool lose;
                lock (random) lose = random.Next(100) < LossPercent;
                if (!Blocked && !lose) pass(buffer.AsSpan(0, n).ToArray(), from);
            }
            catch (Exception e) when (e is SocketException or ObjectDisposedException) { }
    }) { IsBackground = true }.Start();

    public void Dispose() { stopped = true; front.Dispose(); lock (backs) foreach (Socket s in backs.Values) s.Dispose(); }
}

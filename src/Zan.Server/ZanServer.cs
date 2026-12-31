using System.Collections.Concurrent;
using System.Net;
using Microsoft.AspNetCore.HttpOverrides;

using ZAN.Protocol;

namespace ZAN.Server;

/// <summary>The whole server: join page, WebSocket, UDP and relay.</summary>
public sealed class ZanServer : IAsyncDisposable
{
    private readonly Settings settings;
    private readonly WebApplication app;
    private readonly Relay relay;
    /// <summary>For tests: mistakes in the relay itself.</summary>
    public int Errors => relay.Errors;
    private readonly UdpServer udp;
    private readonly Store store;
    private readonly SteamCheck steam;
    private readonly Warnings warnings;
    private readonly WebPanel panel;
    private readonly PlayerLog players;
    private readonly ConcurrentDictionary<string, (long minute, int count)> joins = new();
    private readonly SemaphoreSlim steamCalls = new(20);

    public string HttpUrl => app.Urls.First();
    public int UdpPort => udp.Port;

    public ZanServer(string[] args, Settings given = null)
    {
        WebApplicationBuilder builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = args, ContentRootPath = given == null ? Directory.GetCurrentDirectory() : AppContext.BaseDirectory });
        settings = given ?? builder.Configuration.GetSection("Zan").Get<Settings>() ?? new Settings();
        builder.WebHost.UseUrls(settings.HttpUrl);
        builder.WebHost.ConfigureKestrel(k => k.Limits.MaxRequestBodySize = 16 * 1024);
        builder.Services.Configure<ForwardedHeadersOptions>(o =>
        {
            o.ForwardedHeaders = ForwardedHeaders.XForwardedFor;
            foreach (string proxy in settings.TrustedProxies) o.KnownProxies.Add(IPAddress.Parse(proxy));
        });
        app = builder.Build();
        ILogger log = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("ZAN");

        bool testLogins = settings.TestLogins && (given != null || app.Environment.IsDevelopment());
        if (testLogins) log.LogWarning("Test logins are on: programs on this machine can join as any player. Never use this on a public server.");
        store = new Store(settings.DataFolder);
        warnings = new Warnings(settings.DataFolder, log);
        steam = new SteamCheck(settings, testLogins, log);
        if (!steam.HasKey && !testLogins) log.LogError("ZAN_STEAM_KEY is not set, so nobody can join.");
        players = new PlayerLog(settings.DataFolder, settings.LogDays, log);
        relay = new Relay(settings, store, warnings, new KnownFiles(settings.DataFolder), players, log);
        try { udp = new UdpServer(relay, relay.FindSession, settings, log); }
        catch { relay.Dispose(); throw; }

        // Remembered before the header is processed: a request that came through a web server is never local.
        app.Use((c, next) => { c.Items["local"] = !c.Request.Headers.ContainsKey("X-Forwarded-For") && c.Connection.RemoteIpAddress is { } a && IPAddress.IsLoopback(a); return next(c); });
        app.UseForwardedHeaders();
        app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(20) });
        panel = new WebPanel(app, settings, relay, store, warnings, steam, log);
        DateTime started = DateTime.UtcNow;
        app.MapGet("/api/health", () => Results.Json(new { ok = true, protocol = Wire.Version, players = relay.SessionCount, started }));
        app.MapPost("/api/join", (Delegate)Join);
        app.Map("/api/ws", async c =>
        {
            if (!c.WebSockets.IsWebSocketRequest) { c.Response.StatusCode = 400; return; }
            using var socket = await c.WebSockets.AcceptWebSocketAsync();
            await new WebSocketLink(socket).Run(relay, relay.FindSession, app.Lifetime.ApplicationStopping);
        });
        log.LogInformation("UDP on {Address} port {Port}.", settings.UdpAddress, udp.Port);
    }

    private bool JoinsTooOften(string ip)
    {
        long minute = Environment.TickCount64 / 60_000;
        if (joins.Count > 10_000) joins.Clear();
        return joins.AddOrUpdate(ip, (minute, 1), (_, old) => old.minute == minute ? (minute, old.count + 1) : (minute, 1)).count > settings.JoinsPerMinutePerIp;
    }

    private static IResult Answer(JoinResult result, string text = null) => Results.Bytes(new ZanWriter().Byte((byte)result).String(text).ToArray());

    private async Task<IResult> Join(HttpContext c)
    {
        string ip = c.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        if (JoinsTooOften(ip))
        {
            warnings.Raise("joins " + ip, $"Address {ip} joins too often.");
            return Answer(JoinResult.TooMany, "Too many attempts from this address. ZAN tries again in a minute.");
        }
        using var body = new MemoryStream();
        await c.Request.Body.CopyToAsync(body, c.RequestAborted);
        byte[] ticket;
        string version;
        try
        {
            var r = new ZanReader(body.ToArray());
            int protocol = r.UShort();
            if (protocol != Wire.Version)
            {
                players.Write($"A login was refused: it uses protocol {protocol}, not {Wire.Version}");
                return Answer(JoinResult.UpdateNeeded, "This version of ZAN no longer works online. Please update Zeepkist Advanced Networking.");
            }
            version = r.String();
            ticket = r.Bytes();
        }
        catch (InvalidDataException) { return Answer(JoinResult.BadRequest, "The request can't be read."); }

        if (!await steamCalls.WaitAsync(5000, c.RequestAborted)) return Answer(JoinResult.TryLater, "The relay is busy.");
        SteamAnswer answer;
        ulong steamId;
        try { (answer, steamId) = await steam.Check(ticket, c.Items["local"] is true); }
        finally { steamCalls.Release(); }
        if (answer != SteamAnswer.Ok) players.Write($"A login with ZAN {version} was refused: Steam check says {answer}");
        if (answer == SteamAnswer.Unavailable) return Answer(JoinResult.TryLater, "Steam logins can't be checked right now.");
        if (answer == SteamAnswer.Refused) return Answer(JoinResult.SteamRefused, "Steam didn't accept the login.");
        if (store.FindBan(steamId) is { } ban)
        {
            players.Write($"{steamId} was refused: banned");
            return Answer(JoinResult.Banned, "You are banned from this relay." + (string.IsNullOrEmpty(ban.Reason) ? "" : " Reason: " + ban.Reason));
        }

        Session session = await relay.CreateSession(steamId, ip, version);
        if (session == null) return Answer(JoinResult.TooMany, "Too many players from this address.");
        int port = settings.PublicUdpPort > 0 ? settings.PublicUdpPort : udp.Port;
        return Results.Bytes(new ZanWriter(128).Byte((byte)JoinResult.Ok).String(null).ULong(session.Id).ULong(steamId)
            .Raw(session.Token, 0, 16).Raw(session.Key, 0, SecureChannel.KeyBytes).String(settings.PublicUdpHost).UShort((ushort)port).ToArray());
    }

    public Task StartAsync() => app.StartAsync();
    public Task WaitAsync() => app.WaitForShutdownAsync();

    public async ValueTask DisposeAsync()
    {
        udp.Dispose();
        await app.StopAsync(TimeSpan.FromSeconds(2));
        relay.Dispose();
        await app.DisposeAsync();
    }
}

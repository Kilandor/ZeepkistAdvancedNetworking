using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using System.Web;
using Xunit;
using ZAN;
using ZAN.Server;

namespace Zan.Tests;

/// <summary>Stands in for Steam's sign-in: says yes only to what it signed itself, and only once.</summary>
public sealed class FakeSteam : IAsyncDisposable
{
    private readonly HttpListener listener = new();
    private readonly HashSet<string> issued = [];
    public readonly string Url;
    public bool Down;
    /// <summary>Who a real browser is signed in as when it comes here.</summary>
    public ulong BrowserIs;

    public FakeSteam(int port = 0)
    {
        if (port == 0) port = FreePort();
        Url = $"http://127.0.0.1:{port}/openid/login";
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();
        _ = Run();
    }

    public static int FreePort() { var l = new TcpListener(IPAddress.Loopback, 0); l.Start(); int p = ((IPEndPoint)l.LocalEndpoint).Port; l.Stop(); return p; }

    private async Task Run()
    {
        while (listener.IsListening)
            try
            {
                HttpListenerContext c = await listener.GetContextAsync();
                if (c.Request.Url.AbsolutePath == "/openid/login" && c.Request.HttpMethod == "GET" && BrowserIs != 0)
                {
                    var fields = Sign(c.Request.Url.ToString(), BrowserIs);
                    c.Response.Redirect(fields["openid.return_to"] + "&" + string.Join('&', fields.Select(f => f.Key + "=" + Uri.EscapeDataString(f.Value))));
                    c.Response.Close();
                    continue;
                }
                if (c.Request.Url.AbsolutePath.StartsWith("/ISteamUser/"))
                {
                    if (Down) c.Response.StatusCode = 503;
                    else c.Response.OutputStream.Write(JsonSerializer.SerializeToUtf8Bytes(ApiAnswer(c.Request)));
                    c.Response.Close();
                    continue;
                }
                string body = await new StreamReader(c.Request.InputStream).ReadToEndAsync();
                var form = HttpUtility.ParseQueryString(body);
                bool ok; lock (issued) ok = form["openid.mode"] == "check_authentication" && issued.Remove(form["openid.sig"] + form["openid.claimed_id"] + form["openid.return_to"]);
                if (Down) c.Response.StatusCode = 503;
                byte[] answer = System.Text.Encoding.ASCII.GetBytes($"ns:http://specs.openid.net/auth/2.0\nis_valid:{(ok ? "true" : "false")}\n");
                c.Response.OutputStream.Write(answer);
                c.Response.Close();
            }
            catch (Exception e) when (e is HttpListenerException or ObjectDisposedException) { return; }
    }

    /// <summary>Accounts that exist: name, custom URL name and picture.</summary>
    public readonly Dictionary<ulong, (string name, string custom, string avatar)> Accounts = [];
    public string Api => Url.Replace("/openid/login", "");

    private object ApiAnswer(HttpListenerRequest r)
    {
        if (r.Url.AbsolutePath.Contains("ResolveVanityURL"))
        {
            ulong id = Accounts.FirstOrDefault(a => string.Equals(a.Value.custom, r.QueryString["vanityurl"], StringComparison.OrdinalIgnoreCase)).Key;
            return new { response = id == 0 ? (object)new { success = 42, message = "No match" } : new { success = 1, steamid = id.ToString() } };
        }
        var asked = r.QueryString["steamids"].Split(',').Select(ulong.Parse).Where(Accounts.ContainsKey);
        return new { response = new { players = asked.Select(i => new { steamid = i.ToString(), personaname = Accounts[i].name, avatarmedium = Accounts[i].avatar }) } };
    }

    /// <summary>What Steam adds to the return address after someone signed in.</summary>
    public Dictionary<string, string> Sign(string startUrl, ulong steamId)
    {
        var asked = HttpUtility.ParseQueryString(new Uri(startUrl).Query);
        string who = "https://steamcommunity.com/openid/id/" + steamId, sig = Guid.NewGuid().ToString("N");
        lock (issued) issued.Add(sig + who + asked["openid.return_to"]);
        return new()
        {
            ["openid.ns"] = "http://specs.openid.net/auth/2.0", ["openid.mode"] = "id_res", ["openid.op_endpoint"] = Url, ["openid.claimed_id"] = who, ["openid.identity"] = who,
            ["openid.return_to"] = asked["openid.return_to"], ["openid.response_nonce"] = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ") + sig, ["openid.assoc_handle"] = "1",
            ["openid.signed"] = "signed,op_endpoint,claimed_id,identity,return_to,response_nonce,assoc_handle", ["openid.sig"] = sig
        };
    }

    public ValueTask DisposeAsync() { listener.Close(); return ValueTask.CompletedTask; }
}

/// <summary>One browser with its own cookies.</summary>
public sealed class Browser(string url, FakeSteam steam)
{
    public readonly CookieContainer Cookies = new();
    private HttpClient http;
    private HttpClient Http => http ??= new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, CookieContainer = Cookies });

    public async Task<string> Start() => (await Http.GetAsync(url + "/api/web/login")).Headers.Location.ToString();

    public async Task<string> Return(string startUrl, Dictionary<string, string> fields)
    {
        string to = HttpUtility.ParseQueryString(new Uri(startUrl).Query)["openid.return_to"];
        return (await Http.GetAsync(to + "&" + string.Join('&', fields.Select(f => f.Key + "=" + Uri.EscapeDataString(f.Value))))).Headers.Location?.ToString();
    }

    public async Task<Browser> SignIn(ulong steamId)
    {
        string start = await Start();
        Assert.Equal("/panel/", await Return(start, steam.Sign(start, steamId)));
        return this;
    }

    public Task<HttpResponseMessage> Raw(string path) => Http.GetAsync(url + path);
    public async Task<JsonElement> Get(string path)
    {
        var r = await Raw("/api/web/" + path);
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        return await r.Content.ReadFromJsonAsync<JsonElement>();
    }

    public Task<HttpResponseMessage> PostRaw(string path, object body, string origin)
    {
        var m = new HttpRequestMessage(HttpMethod.Post, url + "/api/web/" + path) { Content = JsonContent.Create(body) };
        if (origin != null) m.Headers.Add("Origin", origin);
        return Http.SendAsync(m);
    }

    /// <summary>The problem, or null when it worked.</summary>
    public async Task<string> Post(string path, object body)
    {
        var r = await PostRaw(path, body, url);
        var json = await r.Content.ReadFromJsonAsync<JsonElement>();
        return r.IsSuccessStatusCode ? null : json.GetProperty("error").GetString();
    }
}

public class WebTests
{
    private const ulong Admin = 76561198000000001, Author = 76561198000000002, Other = 76561198000000003;

    private static async Task<(World w, FakeSteam steam)> Start()
    {
        Environment.SetEnvironmentVariable("ZAN_STEAM_KEY", "test"); // never the real one
        var steam = new FakeSteam();
        string url = $"http://127.0.0.1:{FakeSteam.FreePort()}";
        World w = await World.Start(s => { s.HttpUrl = s.PublicUrl = url; s.Admins = Admin.ToString(); s.SteamLoginUrl = steam.Url; s.SteamApiUrl = steam.Api; });
        return (w, steam);
    }

    [Fact]
    public async Task OnlyARealSteamLoginSignsIn()
    {
        var (w, steam) = await Start();
        await using var _ = w; await using var __ = steam;
        string url = w.Settings.PublicUrl;
        Browser b = await new Browser(url, steam).SignIn(Author);
        JsonElement me = await b.Get("me");
        Assert.True(me.GetProperty("signedIn").GetBoolean());
        Assert.False(me.GetProperty("admin").GetBoolean());
        Assert.Equal(Author.ToString(), me.GetProperty("steamId").GetString());

        // Each of these changes one thing about a login that is otherwise fine.
        var bad = new Dictionary<string, Action<Dictionary<string, string>>>
        {
            ["another account"] = f => f["openid.claimed_id"] = f["openid.identity"] = "https://steamcommunity.com/openid/id/" + Admin,
            ["only claimed_id"] = f => f["openid.claimed_id"] = "https://steamcommunity.com/openid/id/" + Admin,
            ["another site's identity"] = f => f["openid.claimed_id"] = f["openid.identity"] = "https://evil.example/openid/id/" + Admin,
            ["another website"] = f => f["openid.return_to"] = "https://evil.example/api/web/login/return",
            ["another provider"] = f => f["openid.op_endpoint"] = "https://evil.example/openid/login",
            ["return_to not signed"] = f => f["openid.signed"] = "signed,op_endpoint,claimed_id,identity,response_nonce,assoc_handle",
            ["claimed_id not signed"] = f => f["openid.signed"] = "signed,op_endpoint,identity,return_to,response_nonce,assoc_handle",
            ["old"] = f => f["openid.response_nonce"] = "2020-01-01T00:00:00Zabc",
            ["cancelled"] = f => f["openid.mode"] = "cancel",
            ["not from Steam"] = f => f["openid.sig"] = "made up"
        };
        foreach (var (what, change) in bad)
        {
            var x = new Browser(url, steam);
            string start = await x.Start();
            var fields = steam.Sign(start, Other);
            change(fields);
            Assert.True("/panel/#error=login" == await x.Return(start, fields), what);
            Assert.False((await x.Get("me")).GetProperty("signedIn").GetBoolean(), what);
            await ResetLimits(w);
        }

        // Someone else's finished login, opened in this browser, and the same login used twice.
        Browser victim = new(url, steam), attacker = new(url, steam);
        string theirs = await attacker.Start();
        var signed = steam.Sign(theirs, Other);
        Assert.Equal("/panel/#error=login", await victim.Return(theirs, signed));
        await victim.Start();
        Assert.Equal("/panel/#error=login", await victim.Return(theirs, signed));
        Assert.Equal("/panel/", await attacker.Return(theirs, signed));
        Assert.Equal("/panel/#error=login", await attacker.Return(theirs, signed));

        await ResetLimits(w);
        steam.Down = true;
        var late = new Browser(url, steam);
        string s = await late.Start();
        Assert.Equal("/panel/#error=steam", await late.Return(s, steam.Sign(s, Other)));
    }

    /// <summary>The limits count per address and minute, and all tests come from one address.</summary>
    private static Task ResetLimits(World w)
    {
        object panel = typeof(ZanServer).GetField("panel", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance).GetValue(w.Server);
        ((System.Collections.IDictionary)typeof(WebPanel).GetField("asked", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance).GetValue(panel)).Clear();
        return Task.CompletedTask;
    }

    [Fact]
    public async Task StrangersAndAuthorsCantReachMoreThanTheirOwn()
    {
        var (w, steam) = await Start();
        await using var _ = w; await using var __ = steam;
        string url = w.Settings.PublicUrl;
        Browser stranger = new(url, steam), author = await new Browser(url, steam).SignIn(Author), other = await new Browser(url, steam).SignIn(Other);
        string[] admin = ["admin/overview", "admin/mods", "admin/players", "admin/lobbies", "admin/warnings", "admin/bans", "admin/people", "admin/find?who=" + Author];
        foreach (string path in admin)
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await stranger.Raw("/api/web/" + path)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await author.Raw("/api/web/" + path)).StatusCode);
        }
        Assert.Equal(HttpStatusCode.Unauthorized, (await stranger.Raw("/api/web/mods")).StatusCode);
        Assert.Equal("Only for admins.", await author.Post("admin", new { action = "approve", id = World.ModId }));
        Assert.Equal("Please sign in.", await stranger.Post("mods", new { action = "add", id = "a.b.c" }));

        Assert.Null(await author.Post("mods", new { action = "add", id = "author.mod", name = "Mine" }));
        // The mod from the command line has no owner, and nobody may take it.
        foreach (string id in new[] { "author.mod", World.ModId, "nothing.here" })
        {
            foreach (string action in new[] { "newkey", "removekey", "remove", "request", "rename" })
                Assert.Equal("This mod doesn't exist.", await other.Post("mods", new { action, id, value = "x" }));
            Assert.Equal(HttpStatusCode.NotFound, (await other.Raw("/api/web/usage?days=7&mod=" + id)).StatusCode);
        }
        Assert.Equal(HttpStatusCode.NotFound, (await other.Raw("/api/web/usage?days=7&mod=*")).StatusCode);
        Assert.Equal(0, (await other.Get("mods")).GetProperty("mods").GetArrayLength());
        foreach (string action in new[] { "approve", "extend", "limit", "owner", "enable", "unblock", "decline" })
            Assert.Equal("Unknown action.", await author.Post("mods", new { action, id = "author.mod", value = "5", extra = "5" }));
        Assert.StartsWith("This mod ID is already taken", await other.Post("mods", new { action = "add", id = "AUTHOR.mod" }));
        foreach (string id in new[] { "", "a", "*", "a b c", "<b>x</b>", new string('a', 101), null })
            Assert.StartsWith("The mod ID has to be", await author.Post("mods", new { action = "add", id }));

        // Requests that another website could cause.
        Assert.Equal(HttpStatusCode.Forbidden, (await author.PostRaw("mods", new { action = "newkey", id = "author.mod" }, "https://evil.example")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await author.PostRaw("mods", new { action = "newkey", id = "author.mod" }, null)).StatusCode);

        foreach (string path in new[] { "/", "/panel" }) Assert.Equal("/panel/", (await stranger.Raw(path)).Headers.Location.ToString());
        var page = await stranger.Raw("/panel/");
        Assert.Contains("frame-ancestors 'none'", page.Headers.GetValues("Content-Security-Policy").Single());
        foreach (string file in new[] { "/panel/panel.js", "/panel/panel.css" }) Assert.Equal(HttpStatusCode.OK, (await stranger.Raw(file)).StatusCode);
    }

    [Fact]
    public async Task AKeyFromThePageWorksAndApprovalLiftsItsLimits()
    {
        var (w, steam) = await Start();
        await using var _ = w; await using var __ = steam;
        string url = w.Settings.PublicUrl;
        Browser author = await new Browser(url, steam).SignIn(Author), admin = await new Browser(url, steam).SignIn(Admin);
        Assert.True((await admin.Get("me")).GetProperty("admin").GetBoolean());
        Assert.Null(await author.Post("mods", new { action = "add", id = "new.mod", name = "New <b>mod</b>", ask = true, value = "It races" }));
        JsonElement mod = (await author.Get("mods")).GetProperty("mods")[0];
        string key = mod.GetProperty("keys")[0].GetString();
        Assert.False(mod.GetProperty("approved").GetBoolean());
        Player p = w.Add(Other, id: "new.mod", key: key).Join();
        await w.Until(() => p.Room.State == ZanRoomState.Joined, "joined with a dev key");
        Assert.Equal(8, p.Mod.Limits.RoomPlayers);

        Assert.Equal(1, (await admin.Get("me")).GetProperty("requests").GetInt32());
        Assert.Null(await admin.Post("admin", new { action = "approve", id = "new.mod" }));
        await w.Until(() => p.Mod.Limits.RoomPlayers == 64, "limits lifted for someone who is online");
        Assert.Equal(0, (await admin.Get("me")).GetProperty("requests").GetInt32());
        Assert.Null(await admin.Post("admin", new { action = "limit", id = "new.mod", value = "RoomPlayers", extra = "12" }));
        await w.Until(() => p.Mod.Limits.RoomPlayers == 12, "one limit changed");
        Assert.Equal(ZanRoomState.Joined, p.Room.State);
        mod = (await author.Get("mods")).GetProperty("mods")[0];
        Assert.Equal(key, mod.GetProperty("keys")[0].GetString());
        Assert.Equal("This is the only key. Add a new one first.", await author.Post("mods", new { action = "removekey", id = "new.mod", value = key }));
        Assert.StartsWith("An approved mod", await author.Post("mods", new { action = "remove", id = "new.mod" }));

        // Everything an admin looks at, with someone online.
        await w.For(0.2);
        Assert.Equal(1, (await admin.Get("admin/overview")).GetProperty("players").GetInt32());
        Assert.Equal(Other.ToString(), (await admin.Get("admin/players")).GetProperty("players")[0].GetProperty("steamId").GetString());
        Assert.Equal("new.mod", (await admin.Get("admin/lobbies")).GetProperty("lobbies")[0].GetProperty("rooms")[0].GetProperty("mod").GetString());
        Assert.Equal(168, (await admin.Get("usage?mod=*&days=7")).GetArrayLength());
        Assert.Contains((await admin.Get("admin/warnings")).EnumerateArray(), f => f.GetProperty("text").GetString().Contains("asks for approval"));
        Assert.Null(await admin.Post("admin", new { action = "seen" }));
        Assert.Equal(0, (await admin.Get("me")).GetProperty("warnings").GetInt32());

        Assert.Null(await admin.Post("admin", new { action = "kick", id = Other.ToString() }));
        await w.Until(() => p.Core.Connection == ZanConnection.Refused, "kicked");
        Assert.Equal("This player is no longer online.", await admin.Post("admin", new { action = "kick", id = Other.ToString() }));
        Assert.Null(await admin.Post("admin", new { action = "disable", id = "new.mod" }));
        Assert.Equal("This mod was disabled by the admin.", await author.Post("mods", new { action = "newkey", id = "new.mod" }));
    }

    [Fact]
    public async Task BansLimitsAndRestarts()
    {
        var (w, steam) = await Start();
        await using var _ = w; await using var __ = steam;
        string url = w.Settings.PublicUrl;
        Browser author = await new Browser(url, steam).SignIn(Author), admin = await new Browser(url, steam).SignIn(Admin);
        for (int i = 0; i < 3; i++) Assert.Null(await author.Post("mods", new { action = "add", id = "mod." + i, name = "x" }));
        Assert.StartsWith("You can have 3", await author.Post("mods", new { action = "add", id = "mod.3" }));
        for (int i = 0; i < 4; i++) Assert.Null(await author.Post("mods", new { action = "newkey", id = "mod.0" }));
        Assert.StartsWith("A mod can have 5", await author.Post("mods", new { action = "newkey", id = "mod.0" }));

        Player p = w.Add(Author, id: World.ModId).Join();
        await w.Until(() => p.Room.State == ZanRoomState.Joined, "joined");
        for (int i = 0; ; i++) // until it was measured with the player in it
        {
            if ((await admin.Get("usage?mod=*&days=1")).EnumerateArray().Last().GetProperty("players").GetInt32() == 1) break;
            Assert.True(i < 40, "never measured");
            await w.For(0.5);
        }
        await w.RestartServer();
        Assert.True((await author.Get("me")).GetProperty("signedIn").GetBoolean());
        Assert.Equal(3, (await author.Get("mods")).GetProperty("mods").GetArrayLength());
        Assert.Equal(1, (await admin.Get("usage?mod=*&days=1")).EnumerateArray().Last().GetProperty("players").GetInt32());

        await w.Until(() => p.Room.State == ZanRoomState.Joined && p.Events.Count(e => e == "joined") == 2, "back", 40);
        Assert.Equal("An admin can't be banned.", await admin.Post("admin", new { action = "ban", id = Admin.ToString() }));
        Assert.Null(await admin.Post("admin", new { action = "ban", id = Author.ToString(), value = "spam" }));
        await w.Until(() => p.Core.Connection == ZanConnection.Refused, "banned from the relay");
        Assert.False((await author.Get("me")).GetProperty("signedIn").GetBoolean());
        string start = await author.Start();
        Assert.Equal("/panel/#error=banned", await author.Return(start, steam.Sign(start, Author)));
        Assert.Null(await admin.Post("admin", new { action = "unban", id = Author.ToString() }));
        await author.SignIn(Author);

        string token = author.Cookies.GetCookies(new Uri(url))["zan"].Value;
        Assert.DoesNotContain(token, File.ReadAllText(Path.Combine(w.Settings.DataFolder, "web-sessions.json")));
        Assert.Null(await author.Post("logout", new { }));
        author.Cookies.Add(new Uri(url), new Cookie("zan", token)); // a copied cookie is worthless after signing out
        Assert.False((await author.Get("me")).GetProperty("signedIn").GetBoolean());
        Assert.Contains("ban " + Author, File.ReadAllText(Path.Combine(w.Settings.DataFolder, "admin.log")));
    }

    [Fact]
    public async Task AnAdminFindsPeople()
    {
        var (w, steam) = await Start();
        await using var _ = w; await using var __ = steam;
        string url = w.Settings.PublicUrl;
        steam.Accounts[Author] = ("Some One", "SomeOne_1", "https://avatars.steamstatic.com/a_medium.jpg");
        steam.Accounts[Other] = ("SomeOne_1", "76561198000000002", "https://evil.example/a.jpg"); // looks like Author in two ways
        Browser author = await new Browser(url, steam).SignIn(Author), admin = await new Browser(url, steam).SignIn(Admin);
        async Task<JsonElement> Find(string who, HttpStatusCode expected)
        {
            var r = await admin.Raw("/api/web/admin/find?who=" + Uri.EscapeDataString(who));
            Assert.True(expected == r.StatusCode, who);
            return await r.Content.ReadFromJsonAsync<JsonElement>();
        }
        foreach (string who in new[] { Author.ToString(), $" {Author} ", "https://steamcommunity.com/profiles/" + Author, $"steamcommunity.com/profiles/{Author}/?l=x", "https://steamcommunity.com/id/SomeOne_1/", "http://www.steamcommunity.com/id/someone_1/games?tab=all", "SomeOne_1" })
        {
            JsonElement found = await Find(who, HttpStatusCode.OK);
            Assert.Equal(Author.ToString(), found.GetProperty("steamId").GetString());
            Assert.Equal("Some One", found.GetProperty("name").GetString());
            Assert.StartsWith("https://avatars.", found.GetProperty("avatar").GetString());
        }
        // In an /id/ link it is a custom name, even when it looks like a Steam ID.
        JsonElement tricky = await Find("https://steamcommunity.com/id/" + Author, HttpStatusCode.OK);
        Assert.Equal(Other.ToString(), tricky.GetProperty("steamId").GetString());
        Assert.Equal(JsonValueKind.Null, tricky.GetProperty("avatar").ValueKind);
        foreach (string who in new[] { "", "x", "nobody-has-this", "76561198000000099", "103582791429521412", "Some One", "https://evil.example/id/SomeOne_1", "https://steamcommunity.com.evil.example/id/SomeOne_1", "https://steamcommunity.com/profiles/SomeOne_1", "a&steamid=1" })
            Assert.False(string.IsNullOrEmpty((await Find(who, HttpStatusCode.NotFound)).GetProperty("error").GetString()));

        // Known people: whoever signed in, also after signing out and a restart, with their mods.
        Assert.Null(await author.Post("mods", new { action = "add", id = "author.mod", name = "Mine" }));
        Assert.Null(await author.Post("logout", new { }));
        await w.RestartServer();
        JsonElement known = (await admin.Get("admin/people")).EnumerateArray().Single(p => p.GetProperty("steamId").GetString() == Author.ToString());
        Assert.Equal("Mine", known.GetProperty("mods")[0].GetString());

        foreach (string bad in new[] { "SomeOne_1", "0", "5", "" }) Assert.Equal("That is not a Steam ID.", await admin.Post("admin", new { action = "owner", id = "author.mod", value = bad }));
        Assert.Null(await admin.Post("admin", new { action = "owner", id = "author.mod", value = Other.ToString() }));
        await author.SignIn(Author);
        Assert.Equal(0, (await author.Get("mods")).GetProperty("mods").GetArrayLength());

        // Without Steam an ID still works, but shows no old or made up name. A custom name can't be looked up.
        steam.Down = true;
        Assert.Equal(JsonValueKind.Null, (await Find("76561198000000050", HttpStatusCode.OK)).GetProperty("name").ValueKind);
        Assert.StartsWith("Steam can't be reached", (await Find("SomeOne_1", HttpStatusCode.NotFound)).GetProperty("error").GetString());
    }

    private sealed class Failures : Microsoft.Extensions.Logging.ILogger
    {
        private int count;
        public int Count => Volatile.Read(ref count);
        public IDisposable BeginScope<T>(T state) => null;
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel level) => true;
        public void Log<T>(Microsoft.Extensions.Logging.LogLevel level, Microsoft.Extensions.Logging.EventId id, T state, Exception e, Func<T, Exception, string> text) => Interlocked.Increment(ref count);
    }

    [Fact]
    public async Task SigningOutIsSavedOnceThatWorksAgain()
    {
        string folder = Path.Combine(Path.GetTempPath(), "zan-tests", Guid.NewGuid().ToString("N"));
        var log = Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;
        var failures = new Failures();
        var sessions = new WebSessions(folder, failures, 0.2);
        string token = sessions.Create(Author);
        Assert.Equal(Author, new WebSessions(folder, log).Find(token));
        string block = Path.Combine(folder, "web-sessions.json.new");
        Directory.CreateDirectory(block); // can't be written
        sessions.Remove(token);
        for (int i = 0; i < 100 && failures.Count < 3; i++) await Task.Delay(100);
        Assert.InRange(failures.Count, 3, 100); // trying again failed too, more than once
        Assert.Equal(Author, new WebSessions(folder, log).Find(token));
        Directory.Delete(block);
        for (int i = 0; i < 50 && new WebSessions(folder, log).Find(token) != 0; i++) await Task.Delay(100);
        Assert.Equal(0UL, new WebSessions(folder, log).Find(token));
        Directory.Delete(folder, true);
    }

    [Fact]
    public void HistoryAddsUp()
    {
        string folder = Path.Combine(Path.GetTempPath(), "zan-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        var log = Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;
        DateTime now = DateTime.UtcNow, hour = new(now.Year, now.Month, now.Day, now.Hour, 0, 0, DateTimeKind.Utc);
        UsageHour U(int ago, int players) => new() { Hour = hour.AddHours(-ago), Mod = "m", Players = players, In = 10, Out = 90 };
        File.WriteAllLines(Path.Combine(folder, "usage.jsonl"), new[] { U(24 * 100, 9), U(167, 2), U(168, 7), U(3, 5) }.Select(u => JsonSerializer.Serialize(u)).Append("{\"Hour\":\"20"));
        File.WriteAllText(Path.Combine(folder, "usage-now.json"), JsonSerializer.Serialize(new[] { U(1, 4) }));
        var h = new History(folder, log);
        h.Add("m", 3, 1, 5, 5, 0); // finishes the hour from before the restart
        h.Add("m", 1, 1, 5, 5, 0);
        List<UsageHour> week = h.Read("m", 7), month = h.Read("m", 30);
        Assert.Equal(168, week.Count);
        Assert.Equal([2, 5, 4, 3], week.Where(u => u.Players > 0).Select(u => u.Players));
        Assert.Equal(2, week[^1].Messages);
        Assert.Equal(120, month.Count);
        Assert.Equal(420, month.Sum(u => u.In + u.Out));
        h.Save();

        // A finished hour that couldn't be written is not lost.
        string other = Path.Combine(folder, "other");
        Directory.CreateDirectory(other);
        File.WriteAllText(Path.Combine(other, "usage-now.json"), JsonSerializer.Serialize(new[] { U(1, 4) }));
        var stuck = new History(other, log);
        Directory.CreateDirectory(Path.Combine(other, "usage.jsonl")); // can't be written
        stuck.Add("m", 3, 1, 5, 5, 0);
        Directory.Delete(Path.Combine(other, "usage.jsonl"));
        File.WriteAllText(Path.Combine(other, "usage.jsonl"), "");
        stuck.Save();
        stuck.Save();
        Assert.Single(File.ReadAllLines(Path.Combine(other, "usage.jsonl")));
        Assert.Equal([4, 3], new History(other, log).Read("m", 7).Where(u => u.Players > 0).Select(u => u.Players));

        Assert.Equal([2, 5, 4, 3], new History(folder, log).Read("m", 7).Where(u => u.Players > 0).Select(u => u.Players));
        Directory.Delete(folder, true);
    }
}

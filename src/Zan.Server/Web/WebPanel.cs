using System.Collections.Concurrent;
using System.Text.Json;

namespace ZAN.Server;

/// <summary>The web page: mod authors manage their own mods, admins everything. Pages are under /panel/, data under /api/web/.</summary>
public sealed class WebPanel
{
    /// <summary>Everything the page can ask for. Fields that an action doesn't use stay empty.</summary>
    public sealed record Request(string Action, string Id, string Name, string Value, string Extra, bool Ask, DateTime? Until);

    private const int DevDays = 30, MostDevMods = 300;
    private readonly Settings settings;
    private readonly Relay relay;
    private readonly Store store;
    private readonly Warnings warnings;
    private readonly ILogger log;
    private readonly string publicUrl;
    private readonly HashSet<ulong> admins = [];
    private readonly WebLogin login;
    private readonly WebSessions sessions;
    private readonly SteamNames names;
    private readonly WebPeople people;
    private readonly bool secure;
    private readonly string sessionCookie, stateCookie;
    private readonly ConcurrentDictionary<string, (long minute, int count)> asked = new();

    public WebPanel(WebApplication app, Settings settings, Relay relay, Store store, Warnings warnings, SteamCheck steam, ILogger log)
    {
        this.settings = settings; this.relay = relay; this.store = store; this.warnings = warnings; this.log = log;
        foreach (string id in (settings.Admins ?? "").Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries))
            if (ulong.TryParse(id, out ulong admin) && ModActions.IsPerson(admin)) admins.Add(admin); else log.LogError("Admins has something that is not a Steam ID.");

        if (string.IsNullOrWhiteSpace(settings.PublicUrl)) { log.LogInformation("The web page is off, because PublicUrl is not set."); return; }
        if (!Uri.TryCreate(settings.PublicUrl, UriKind.Absolute, out Uri url) || !(url.Scheme == "https" || (url.Scheme == "http" && url.IsLoopback)))
        {
            log.LogError("The web page is off, because PublicUrl is not an address that starts with https://.");
            return;
        }
        publicUrl = url.GetLeftPart(UriPartial.Authority);
        secure = url.Scheme == "https";
        sessionCookie = secure ? "__Host-zan" : "zan";
        stateCookie = secure ? "__Host-zan-login" : "zan-login";
        login = new WebLogin(settings, publicUrl, log);
        sessions = new WebSessions(settings.DataFolder, log);
        names = new SteamNames(steam.Key, settings.SteamApiUrl, log);
        people = new WebPeople(settings.DataFolder, sessions.SignedIn(), log);
        if (admins.Count == 0) log.LogWarning("The web page has no admin yet. Set Zan__Admins to your Steam ID.");

        app.MapGet("/", () => Results.Redirect("/panel/"));
        Page(app, "/panel/", "panel.html", "text/html; charset=utf-8");
        Page(app, "/panel/panel.css", "panel.css", "text/css; charset=utf-8");
        Page(app, "/panel/panel.js", "panel.js", "text/javascript; charset=utf-8");

        app.MapGet("/api/web/login", (Delegate)StartLogin);
        app.MapGet("/api/web/login/return", (Delegate)FinishLogin);
        Get(app, "me", false, Me);
        Get(app, "mods", false, (_, me) => Mods(m => m.Owner == me, false));
        Get(app, "usage", false, Usage);
        Get(app, "admin/overview", true, async (_, _) => await relay.Overview());
        Get(app, "admin/mods", true, (_, _) => Mods(_ => true, true));
        Get(app, "admin/players", true, async (_, _) =>
        {
            var players = await relay.Players();
            return new { players, names = await names.Get(players.Select(p => ulong.Parse(p.SteamId))) };
        });
        Get(app, "admin/lobbies", true, async (_, _) =>
        {
            var lobbies = await relay.Lobbies();
            return new { lobbies, names = await names.Get(lobbies.SelectMany(l => l.Rooms).SelectMany(r => r.Players).Concat(lobbies.Select(l => l.Host)).Where(i => i != null).Select(ulong.Parse)) };
        });
        Get(app, "admin/warnings", true, (_, _) => Task.FromResult<object>(warnings.List()));
        Get(app, "admin/bans", true, async (_, _) =>
        {
            var bans = store.Data.Bans;
            return new { bans = bans.Select(b => new { steamId = b.SteamId.ToString(), b.Reason }), names = await names.Get(bans.Select(b => b.SteamId)) };
        });
        Get(app, "admin/people", true, async (_, _) =>
        {
            var mods = store.Data.Mods.Where(m => m.Owner != 0).ToLookup(m => m.Owner.ToString(), m => m.Name ?? m.Id);
            var found = await names.People(mods.Select(m => ulong.Parse(m.Key)).Concat(admins).Concat(people.Latest(300)));
            return found.Select(p => new { p.SteamId, p.Name, p.Avatar, mods = mods[p.SteamId] });
        });
        Get(app, "admin/find", true, async (c, _) =>
        {
            var (person, problem) = await names.Find(c.Request.Query["who"]);
            return person ?? (object)Problem(404, problem);
        });
        Post(app, "logout", false, (c, _, _) => { sessions.Remove(c.Request.Cookies[sessionCookie]); c.Response.Cookies.Delete(sessionCookie, Cookie(null)); return Task.FromResult<string>(null); });
        Post(app, "mods", false, AuthorAction);
        Post(app, "admin", true, AdminAction);
    }

    // ---- Around every request ----

    private static void Headers(HttpContext c)
    {
        IHeaderDictionary h = c.Response.Headers;
        h.ContentSecurityPolicy = "default-src 'none'; script-src 'self'; style-src 'self'; connect-src 'self'; img-src 'self' data: https://*.steamstatic.com; base-uri 'none'; form-action 'none'; frame-ancestors 'none'";
        h.XContentTypeOptions = "nosniff";
        h.XFrameOptions = "DENY";
        h["Referrer-Policy"] = "same-origin";
        h["Cross-Origin-Opener-Policy"] = "same-origin";
    }

    private static void Page(WebApplication app, string path, string name, string type)
    {
        using Stream stream = typeof(WebPanel).Assembly.GetManifestResourceStream(name);
        var copy = new MemoryStream();
        stream.CopyTo(copy);
        byte[] bytes = copy.ToArray();
        app.MapGet(path, c =>
        {
            // Routes ignore a missing slash at the end, but the page's own links need it.
            if (c.Request.Path != path) { c.Response.Redirect(path); return Task.CompletedTask; }
            Headers(c);
            c.Response.Headers.CacheControl = "no-cache";
            c.Response.ContentType = type;
            c.Response.ContentLength = bytes.Length;
            return c.Response.Body.WriteAsync(bytes).AsTask();
        });
    }

    /// <summary>Checked again for every request, so a ban or a changed setting counts right away.</summary>
    private ulong WhoIs(HttpContext c)
    {
        ulong id = sessions.Find(c.Request.Cookies[sessionCookie]);
        return id != 0 && (admins.Contains(id) || store.FindBan(id) == null) ? id : 0;
    }

    private bool TooOften(HttpContext c, string what, int most)
    {
        long minute = Environment.TickCount64 / 60_000;
        if (asked.Count > 10_000) asked.Clear();
        return asked.AddOrUpdate(what + " " + c.Connection.RemoteIpAddress, (minute, 1), (_, old) => old.minute == minute ? (minute, old.count + 1) : (minute, 1)).count > most;
    }

    private static IResult Problem(int status, string error) => Results.Json(new { error }, statusCode: status);

    private void Get(WebApplication app, string path, bool admin, Func<HttpContext, ulong, Task<object>> answer) => app.MapGet("/api/web/" + path, (Delegate)(async Task<IResult> (HttpContext c) =>
    {
        Headers(c);
        c.Response.Headers.CacheControl = "no-store";
        if (TooOften(c, "read", 300)) return Problem(429, "Too many requests. Try again in a minute.");
        ulong me = WhoIs(c);
        if (me == 0 && path != "me") return Problem(401, "Please sign in.");
        if (admin && !admins.Contains(me)) return Problem(403, "Only for admins.");
        object result = await answer(c, me);
        return result as IResult ?? Results.Json(result);
    }));

    private void Post(WebApplication app, string path, bool admin, Func<HttpContext, ulong, Request, Task<string>> act) => app.MapPost("/api/web/" + path, (Delegate)(async Task<IResult> (HttpContext c) =>
    {
        Headers(c);
        c.Response.Headers.CacheControl = "no-store";
        // Only our own page can send this: other websites can't fake the origin, and can't send JSON without asking first.
        if (c.Request.Headers.Origin != publicUrl || !c.Request.HasJsonContentType()) return Problem(403, "This request didn't come from the ZAN page.");
        if (TooOften(c, "change", 60)) return Problem(429, "Too many changes. Try again in a minute.");
        ulong me = WhoIs(c);
        if (me == 0) return Problem(401, "Please sign in.");
        if (admin && !admins.Contains(me)) return Problem(403, "Only for admins.");
        Request request;
        try { request = await c.Request.ReadFromJsonAsync<Request>(c.RequestAborted); }
        catch (Exception e) when (e is JsonException or BadHttpRequestException) { return Problem(400, "The request can't be read."); }
        if (request == null) return Problem(400, "The request can't be read.");
        string problem = await act(c, me, request);
        return problem == null ? Results.Json(new { ok = true }) : Problem(400, problem);
    }));

    // ---- Signing in ----

    private CookieOptions Cookie(TimeSpan? age) => new() { HttpOnly = true, Secure = secure, SameSite = SameSiteMode.Lax, Path = "/", MaxAge = age, IsEssential = true };

    private IResult StartLogin(HttpContext c)
    {
        Headers(c);
        c.Response.Headers.CacheControl = "no-store";
        if (TooOften(c, "login", 20)) return Results.Redirect("/panel/#error=busy");
        string state = Convert.ToHexStringLower(System.Security.Cryptography.RandomNumberGenerator.GetBytes(24));
        c.Response.Cookies.Append(stateCookie, state, Cookie(TimeSpan.FromMinutes(15)));
        return Results.Redirect(login.Start(state));
    }

    private async Task<IResult> FinishLogin(HttpContext c)
    {
        Headers(c);
        c.Response.Headers.CacheControl = "no-store";
        if (TooOften(c, "login", 20)) return Results.Redirect("/panel/#error=busy");
        string state = c.Request.Cookies[stateCookie];
        c.Response.Cookies.Delete(stateCookie, Cookie(null));
        var (answer, steamId) = await login.Finish(c.Request.Query, state);
        if (answer != SteamAnswer.Ok) return Results.Redirect(answer == SteamAnswer.Unavailable ? "/panel/#error=steam" : "/panel/#error=login");
        if (!admins.Contains(steamId) && store.FindBan(steamId) != null) return Results.Redirect("/panel/#error=banned");
        sessions.Remove(c.Request.Cookies[sessionCookie]);
        c.Response.Cookies.Append(sessionCookie, sessions.Create(steamId), Cookie(WebSessions.Lifetime));
        people.Add(steamId);
        if (admins.Contains(steamId)) Audit(steamId, "signed in as admin");
        return Results.Redirect("/panel/");
    }

    // ---- Reading ----

    private async Task<object> Me(HttpContext c, ulong me)
    {
        if (me == 0) return new { signedIn = false };
        bool admin = admins.Contains(me);
        var found = await names.Get([me]);
        return new
        {
            signedIn = true, steamId = me.ToString(), name = found.GetValueOrDefault(me.ToString()), admin,
            requests = admin ? store.Data.Mods.Count(m => m.Requested != null) : 0, warnings = admin ? warnings.Unseen : 0
        };
    }

    private async Task<object> Mods(Func<ModRecord, bool> which, bool admin)
    {
        var live = await relay.ModsLive(which);
        var mods = store.Data.Mods.Where(which).ToList();
        return new
        {
            mods = mods.Select(m => new
            {
                m.Id, m.Name, m.Keys, m.Approved, m.Disabled, m.Expires, m.Requested, m.Note, m.Declined, m.BlockedVersions,
                owner = admin && m.Owner != 0 ? m.Owner.ToString() : null, limits = m.LimitsFrom(settings), limitChanges = admin ? m.LimitChanges : null, live = live.GetValueOrDefault(m.Id)
            }),
            names = admin ? await names.Get(mods.Select(m => m.Owner)) : null
        };
    }

    private async Task<object> Usage(HttpContext c, ulong me)
    {
        string mod = c.Request.Query["mod"];
        if (!int.TryParse(c.Request.Query["days"], out int days) || days is not (1 or 7 or 30 or 90)) return Problem(400, "Unknown range.");
        bool admin = admins.Contains(me);
        if (admin && mod == History.Everything) return await relay.Usage(mod, days);
        ModRecord record = store.FindMod(mod);
        if (record == null || (!admin && record.Owner != me)) return Problem(404, "This mod doesn't exist.");
        return await relay.Usage(record.Id, days);
    }

    // ---- Changing ----

    private async Task<string> AuthorAction(HttpContext c, ulong me, Request r)
    {
        string problem = await relay.Change(data =>
        {
            ModRecord mod = data.Mods.Find(m => string.Equals(m.Id, r.Id, StringComparison.OrdinalIgnoreCase));
            if (r.Action == "add")
            {
                if (!ModActions.IsValidId(r.Id)) return "The mod ID has to be your plugin's GUID: letters, numbers, dots, dashes and underscores.";
                if (mod != null) return mod.Owner == me ? "You already added this mod." : "This mod ID is already taken. Contact the admin if it is yours.";
                if (!admins.Contains(me) && data.Mods.Count(m => m.Owner == me && !m.Approved) >= settings.DevModsPerAuthor) return $"You can have {settings.DevModsPerAuthor} mods without approval. Ask for approval or remove one first.";
                if (data.Mods.Count(m => !m.Approved) >= MostDevMods) return "No new mods can be added right now. Contact the admin.";
                mod = new ModRecord { Id = r.Id, Name = ModActions.Text(r.Name, 60) ?? r.Id, Owner = me, Keys = [Store.NewKey()], Expires = DateTime.UtcNow.AddDays(DevDays) };
                data.Mods.Add(mod);
                return r.Ask ? ModActions.Do(mod, "request", r.Value, null) : null;
            }
            // The same answer for a mod of someone else and one that doesn't exist.
            if (mod == null || mod.Owner != me) return "This mod doesn't exist.";
            if (mod.Disabled) return "This mod was disabled by the admin.";
            switch (r.Action)
            {
                case "remove":
                    if (mod.Approved) return "An approved mod can only be removed by the admin.";
                    data.Mods.Remove(mod);
                    return null;
                case "removekey" when mod.Keys.Count < 2: return "This is the only key. Add a new one first.";
                case "request" or "rename" or "newkey" or "removekey": return ModActions.Do(mod, r.Action, r.Value, null);
                default: return "Unknown action.";
            }
        });
        if (problem == null)
        {
            log.LogInformation("Web: author {Author} did {Action} on mod {Mod}.", me, r.Action, r.Id);
            if (r.Action == "request" || (r.Action == "add" && r.Ask)) warnings.Raise("request " + r.Id, $"Player {me} asks for approval of mod {r.Id}.");
        }
        return problem;
    }

    private async Task<string> AdminAction(HttpContext c, ulong me, Request r)
    {
        string problem;
        switch (r.Action)
        {
            case "seen": warnings.MarkSeen(r.Id, r.Until ?? DateTime.UtcNow); return null;
            case "kick":
                problem = !ulong.TryParse(r.Id, out ulong kicked) ? "That is not a Steam ID." : await relay.Kick(kicked) ? null : "This player is no longer online.";
                break;
            case "ban" or "unban":
                if (!ulong.TryParse(r.Id?.Trim(), out ulong id) || !ModActions.IsPerson(id)) return "That is not a Steam ID. It has 17 digits.";
                if (r.Action == "ban" && admins.Contains(id)) return "An admin can't be banned.";
                problem = await relay.Change(data =>
                {
                    data.Bans.RemoveAll(b => b.SteamId == id);
                    if (r.Action == "ban") data.Bans.Add(new BanRecord { SteamId = id, Reason = ModActions.Text(r.Value, 200) });
                    return null;
                });
                break;
            default:
                problem = await relay.Change(data =>
                {
                    ModRecord mod = data.Mods.Find(m => string.Equals(m.Id, r.Id, StringComparison.OrdinalIgnoreCase));
                    if (mod == null) return "This mod doesn't exist.";
                    if (r.Action != "remove") return ModActions.Do(mod, r.Action, r.Value, r.Extra);
                    data.Mods.Remove(mod);
                    return null;
                });
                break;
        }
        // Keys stay out of the log.
        if (problem == null) Audit(me, $"{r.Action} {r.Id}" + (r.Action == "removekey" || string.IsNullOrEmpty(r.Value) ? "" : $" {r.Value} {r.Extra}"));
        return problem;
    }

    private void Audit(ulong admin, string what)
    {
        string line = ModActions.Text(what, 700);
        log.LogInformation("Web: admin {Admin}: {What}", admin, line);
        try { lock (admins) File.AppendAllText(Path.Combine(settings.DataFolder, "admin.log"), $"{DateTime.UtcNow:yyyy-MM-dd HH:mm:ss} {admin} {line}{Environment.NewLine}"); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { log.LogWarning("Can't write admin.log: {Error}", e.Message); }
    }
}

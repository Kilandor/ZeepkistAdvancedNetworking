using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.WebUtilities;

namespace ZAN.Server;

/// <summary>"Sign in through Steam". Steam only tells us who somebody is, we never see a password.</summary>
public sealed partial class WebLogin(Settings settings, string publicUrl, ILogger log)
{
    private const string Ns = "http://specs.openid.net/auth/2.0", Select = Ns + "/identifier_select";
    /// <summary>Fields that have to be covered by Steam's signature. Without this check, someone could add their own.</summary>
    private static readonly string[] MustBeSigned = ["op_endpoint", "claimed_id", "identity", "return_to", "response_nonce"];
    private readonly HttpClient http = new(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(10) };
    private readonly ConcurrentDictionary<string, DateTime> used = new();
    private readonly SemaphoreSlim calls = new(5);

    [GeneratedRegex(@"\Ahttps?://steamcommunity\.com/openid/id/([0-9]{17})\z")]
    private static partial Regex SteamIdentity();

    private string ReturnTo(string state) => $"{publicUrl}/api/web/login/return?state={state}";

    public string Start(string state) => QueryHelpers.AddQueryString(settings.SteamLoginUrl, new Dictionary<string, string>
    {
        ["openid.ns"] = Ns, ["openid.mode"] = "checkid_setup", ["openid.identity"] = Select, ["openid.claimed_id"] = Select,
        ["openid.return_to"] = ReturnTo(state), ["openid.realm"] = publicUrl
    });

    /// <param name="state">What this browser was given when it started to sign in.</param>
    public async Task<(SteamAnswer answer, ulong steamId)> Finish(IQueryCollection query, string state)
    {
        var refused = (SteamAnswer.Refused, 0UL);
        if (string.IsNullOrEmpty(state) || query["state"].Count != 1 || !Same(query["state"], state)) return refused;
        var fields = new Dictionary<string, string>();
        foreach (var (name, values) in query)
        {
            if (!name.StartsWith("openid.", StringComparison.Ordinal)) continue;
            if (values.Count != 1) return refused;
            fields[name] = values[0];
        }
        string Field(string name) => fields.GetValueOrDefault("openid." + name) ?? "";

        string[] signed = Field("signed").Split(',');
        // The return address has to be ours: a login meant for another website must not work here.
        if (Field("ns") != Ns || Field("mode") != "id_res" || Field("op_endpoint") != settings.SteamLoginUrl || Field("return_to") != ReturnTo(state)
            || Field("claimed_id") != Field("identity") || MustBeSigned.Any(f => !signed.Contains(f))) return refused;
        Match who = SteamIdentity().Match(Field("claimed_id"));
        if (!who.Success || !ModActions.IsPerson(ulong.Parse(who.Groups[1].Value))) return refused;

        string nonce = Field("response_nonce");
        DateTime now = DateTime.UtcNow;
        if (nonce.Length is < 20 or > 255 || !DateTime.TryParseExact(nonce[..20], "yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out DateTime made) || Math.Abs((now - made).TotalMinutes) > 10) return refused;

        fields["openid.mode"] = "check_authentication";
        if (!await calls.WaitAsync(5000)) return (SteamAnswer.Unavailable, 0);
        try
        {
            using var response = await http.PostAsync(settings.SteamLoginUrl, new FormUrlEncodedContent(fields));
            if (!response.IsSuccessStatusCode) { log.LogWarning("Steam's login answered {Status}.", (int)response.StatusCode); return (SteamAnswer.Unavailable, 0); }
            if (!(await response.Content.ReadAsStringAsync()).Split('\n').Any(l => l.Trim() == "is_valid:true")) return refused;
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException) { log.LogWarning("Steam's login can't be reached: {Error}", e.GetType().Name); return (SteamAnswer.Unavailable, 0); }
        finally { calls.Release(); }

        foreach (var old in used) if (now - old.Value > TimeSpan.FromHours(1)) used.TryRemove(old);
        return used.TryAdd(nonce, now) ? (SteamAnswer.Ok, ulong.Parse(who.Groups[1].Value)) : refused;
    }

    public static bool Same(string a, string b) => CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(a ?? ""), Encoding.UTF8.GetBytes(b ?? ""));
}

/// <summary>Who is signed in on the web page. Survives updates of the server. The file only has hashes, which are useless as a cookie.</summary>
public sealed class WebSessions
{
    private sealed class Entry
    {
        public string Hash { get; set; }
        public ulong SteamId { get; set; }
        public DateTime Expires { get; set; }
    }

    public static readonly TimeSpan Lifetime = TimeSpan.FromDays(7);
    private readonly string folder, file;
    private readonly ILogger log;
    private readonly Dictionary<string, Entry> entries = [];
    private readonly Timer retry;
    private readonly TimeSpan retryAfter;

    public WebSessions(string folder, ILogger log, double retrySeconds = 60)
    {
        this.folder = folder; this.log = log;
        retryAfter = TimeSpan.FromSeconds(retrySeconds);
        retry = new Timer(_ => { lock (entries) Save(); });
        file = Path.Combine(folder, "web-sessions.json");
        try { if (File.Exists(file)) foreach (Entry e in JsonSerializer.Deserialize<List<Entry>>(File.ReadAllText(file))) entries[e.Hash] = e; }
        catch (Exception e) when (e is IOException or JsonException or ArgumentException) { log.LogWarning("web-sessions.json can't be read, so everyone has to sign in again."); }
    }

    private static string Hash(string token) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    public string Create(ulong steamId)
    {
        string token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        lock (entries)
        {
            foreach (Entry old in entries.Values.Where(e => e.Expires < DateTime.UtcNow).ToArray()) entries.Remove(old.Hash);
            foreach (Entry old in entries.Values.Where(e => e.SteamId == steamId).OrderByDescending(e => e.Expires).Skip(9).ToArray()) entries.Remove(old.Hash);
            var entry = new Entry { Hash = Hash(token), SteamId = steamId, Expires = DateTime.UtcNow + Lifetime };
            entries[entry.Hash] = entry;
            Save();
        }
        return token;
    }

    /// <summary>0 when nobody is signed in with this.</summary>
    public ulong Find(string token)
    {
        if (string.IsNullOrEmpty(token) || token.Length > 100) return 0;
        lock (entries) return entries.TryGetValue(Hash(token), out Entry e) && e.Expires > DateTime.UtcNow ? e.SteamId : 0;
    }

    public ulong[] SignedIn() { lock (entries) return entries.Values.Select(e => e.SteamId).Distinct().ToArray(); }

    public void Remove(string token)
    {
        if (string.IsNullOrEmpty(token) || token.Length > 100) return;
        lock (entries) if (entries.Remove(Hash(token))) Save();
    }

    private void Save()
    {
        try
        {
            Directory.CreateDirectory(folder);
            File.WriteAllText(file + ".new", JsonSerializer.Serialize(entries.Values));
            File.Move(file + ".new", file, true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) 
        {
            // Until it is written, a restart would bring back someone who signed out.
            log.LogWarning("Can't write web-sessions.json, trying again: {Error}", e.Message);
            retry.Change(retryAfter, Timeout.InfiniteTimeSpan);
        }
    }
}

/// <summary>Everyone who ever signed in, so an admin can pick them from a list.</summary>
public sealed class WebPeople
{
    private const int Most = 5000;
    private readonly string file;
    private readonly ILogger log;
    private readonly Dictionary<ulong, DateTime> people = [];

    /// <param name="signedIn">People from before this list existed.</param>
    public WebPeople(string folder, IEnumerable<ulong> signedIn, ILogger log)
    {
        this.log = log;
        file = Path.Combine(folder, "web-people.json");
        try { if (File.Exists(file)) people = JsonSerializer.Deserialize<Dictionary<ulong, DateTime>>(File.ReadAllText(file)) ?? []; }
        catch (Exception e) when (e is IOException or JsonException) { log.LogWarning("web-people.json can't be read."); }
        foreach (ulong id in signedIn) people.TryAdd(id, DateTime.UtcNow);
    }

    public void Add(ulong steamId)
    {
        lock (people)
        {
            people[steamId] = DateTime.UtcNow;
            if (people.Count > Most) people.Remove(people.MinBy(p => p.Value).Key);
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(file));
                File.WriteAllText(file + ".new", JsonSerializer.Serialize(people));
                File.Move(file + ".new", file, true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { log.LogWarning("Can't write web-people.json: {Error}", e.Message); }
        }
    }

    /// <summary>The ones who signed in last come first.</summary>
    public ulong[] Latest(int most) { lock (people) return people.OrderByDescending(p => p.Value).Take(most).Select(p => p.Key).ToArray(); }
}

public sealed record SteamPerson(string SteamId, string Name, string Avatar);

/// <summary>Looks up Steam accounts, so the page doesn't only show numbers.</summary>
public sealed partial class SteamNames(string key, string api, ILogger log)
{
    private readonly HttpClient http = new() { Timeout = TimeSpan.FromSeconds(5) };
    private readonly ConcurrentDictionary<ulong, (string name, string avatar, DateTime until)> known = new();

    [GeneratedRegex(@"\A(?:https?://)?(?:www\.)?steamcommunity\.com/(profiles|id)/([^/?#\s]+)(?:[/?#]\S*)?\z", RegexOptions.IgnoreCase)]
    private static partial Regex Link();
    [GeneratedRegex(@"\A[A-Za-z0-9_-]{2,32}\z")]
    private static partial Regex CustomName();

    public async Task<Dictionary<string, string>> Get(IEnumerable<ulong> ids) => (await People(ids)).Where(p => p.Name != null).ToDictionary(p => p.SteamId, p => p.Name);

    /// <summary>In the same order. The name is null when it isn't known.</summary>
    public async Task<List<SteamPerson>> People(IEnumerable<ulong> ids)
    {
        ulong[] all = ids.Where(ModActions.IsPerson).Distinct().ToArray();
        DateTime now = DateTime.UtcNow;
        if (known.Count > 20_000) known.Clear();
        ulong[] missing = all.Where(i => !known.TryGetValue(i, out var k) || k.until < now).Take(500).ToArray();
        foreach (ulong[] part in missing.Chunk(100)) if (!await Load(part)) break;
        return all.Select(Known).ToList();
    }

    private SteamPerson Known(ulong id) { known.TryGetValue(id, out var k); return new SteamPerson(id.ToString(), k.name, k.avatar); }

    /// <summary>False when Steam didn't answer.</summary>
    private async Task<bool> Load(ulong[] part)
    {
        DateTime now = DateTime.UtcNow;
        foreach (ulong id in part) known[id] = known.TryGetValue(id, out var old) ? (old.name, old.avatar, now.AddMinutes(5)) : (null, null, now.AddMinutes(5)); // not again right away when it fails
        using JsonDocument json = await Ask($"GetPlayerSummaries/v2/?steamids={string.Join(',', part)}");
        if (json == null) return false;
        try
        {
            foreach (JsonElement p in json.RootElement.GetProperty("response").GetProperty("players").EnumerateArray())
                if (ulong.TryParse(p.GetProperty("steamid").GetString(), out ulong id))
                    known[id] = (p.GetProperty("personaname").GetString(), p.TryGetProperty("avatarmedium", out JsonElement a) ? Picture(a.GetString()) : null, now.AddHours(12));
            return true;
        }
        catch (Exception e) when (e is KeyNotFoundException or InvalidOperationException) { log.LogWarning("Steam's answer about names can't be read."); return false; }
    }

    /// <summary>Only pictures from Steam, the page's security policy blocks everything else as well.</summary>
    private static string Picture(string url) => Uri.TryCreate(url, UriKind.Absolute, out Uri u) && u.Scheme == "https" && u.Host.EndsWith(".steamstatic.com", StringComparison.OrdinalIgnoreCase) ? url : null;

    private async Task<JsonDocument> Ask(string what)
    {
        if (string.IsNullOrEmpty(key)) return null;
        try { return JsonDocument.Parse(await http.GetStringAsync($"{api}/ISteamUser/{what}&key={key}")); }
        // The message could hold the address with the key.
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException) { log.LogWarning("Steam accounts can't be looked up: {Error}", e.GetType().Name); return null; }
    }

    /// <summary>Finds one account from a Steam ID, a profile link or a custom URL name.</summary>
    public async Task<(SteamPerson person, string problem)> Find(string text)
    {
        text = text?.Trim() ?? "";
        const string down = "Steam can't be reached right now. Use the 17-digit Steam ID, or try again later.";
        Match link = Link().Match(text);
        bool custom = link.Success && link.Groups[1].Value.Equals("id", StringComparison.OrdinalIgnoreCase);
        if (link.Success) text = link.Groups[2].Value;
        if (!custom && ulong.TryParse(text, out ulong id) && ModActions.IsPerson(id))
        {
            // Without Steam the ID can still be used, and the page says that the name is missing.
            bool answered = await Load([id]);
            SteamPerson person = Known(id);
            return answered && person.Name == null ? (null, "Steam has no account with this ID.") : (person, null);
        }
        if ((link.Success && !custom) || !CustomName().IsMatch(text)) return (null, "Enter a Steam ID with 17 digits, a link to a Steam profile, or the custom name from such a link.");
        using JsonDocument json = await Ask($"ResolveVanityURL/v1/?vanityurl={Uri.EscapeDataString(text)}");
        if (json == null) return (null, down);
        if (!json.RootElement.TryGetProperty("response", out JsonElement r) || !r.TryGetProperty("steamid", out JsonElement found) || !ulong.TryParse(found.GetString(), out id) || !ModActions.IsPerson(id))
            return (null, $"No Steam profile has the custom URL name \"{text}\". That name can differ from the one shown in game, so a link to the profile works best.");
        return await Load([id]) ? (Known(id), null) : (null, down);
    }
}

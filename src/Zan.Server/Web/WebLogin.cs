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

    [GeneratedRegex(@"\Ahttps?://steamcommunity\.com/openid/id/(7656119[0-9]{10})\z")]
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
        if (!who.Success) return refused;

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

    public WebSessions(string folder, ILogger log)
    {
        this.folder = folder; this.log = log;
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
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { log.LogWarning("Can't write web-sessions.json: {Error}", e.Message); }
    }
}

/// <summary>Looks up the names of Steam accounts, so the page doesn't only show numbers.</summary>
public sealed class SteamNames(string key, ILogger log)
{
    private readonly HttpClient http = new() { Timeout = TimeSpan.FromSeconds(5) };
    private readonly ConcurrentDictionary<ulong, (string name, DateTime until)> known = new();

    public async Task<Dictionary<string, string>> Get(IEnumerable<ulong> ids)
    {
        ulong[] all = ids.Where(i => i >= 76561190000000000).Distinct().ToArray();
        DateTime now = DateTime.UtcNow;
        if (known.Count > 20_000) known.Clear();
        ulong[] missing = all.Where(i => !known.TryGetValue(i, out var k) || k.until < now).Take(500).ToArray();
        if (!string.IsNullOrEmpty(key))
            foreach (ulong[] part in missing.Chunk(100))
            {
                foreach (ulong id in part) known[id] = (known.TryGetValue(id, out var old) ? old.name : null, now.AddMinutes(5)); // not again right away when it fails
                try
                {
                    using JsonDocument json = JsonDocument.Parse(await http.GetStringAsync($"https://api.steampowered.com/ISteamUser/GetPlayerSummaries/v2/?key={key}&steamids={string.Join(',', part)}"));
                    foreach (JsonElement p in json.RootElement.GetProperty("response").GetProperty("players").EnumerateArray())
                        if (ulong.TryParse(p.GetProperty("steamid").GetString(), out ulong id)) known[id] = (p.GetProperty("personaname").GetString(), now.AddHours(12));
                }
                // The message could hold the address with the key.
                catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException or KeyNotFoundException or InvalidOperationException) { log.LogWarning("Steam names can't be read: {Error}", e.GetType().Name); break; }
            }
        return all.Where(i => known.TryGetValue(i, out var k) && k.name != null).ToDictionary(i => i.ToString(), i => known[i].name);
    }
}

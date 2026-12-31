using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;

namespace ZAN.Server;

public enum SteamAnswer { Ok, Refused, Unavailable }

/// <summary>Asks Steam who a login ticket belongs to. The ticket and the key never appear in a log.</summary>
public sealed class SteamCheck(Settings settings, bool allowTestLogins, ILogger log)
{
    private readonly HttpClient http = new() { Timeout = TimeSpan.FromSeconds(10) };
    private readonly ConcurrentDictionary<string, DateTime> used = new();
    // The user variable is read too, because programs that were already open don't get new ones.
    private readonly string key = (Environment.GetEnvironmentVariable("ZAN_STEAM_KEY")
        ?? (OperatingSystem.IsWindows() ? Environment.GetEnvironmentVariable("ZAN_STEAM_KEY", EnvironmentVariableTarget.User) : null))?.Trim();

    internal string Key => key;
    public bool HasKey => !string.IsNullOrEmpty(key);

    /// <param name="isLocal">The request came straight from this machine, not through a web server.</param>
    public async Task<(SteamAnswer answer, ulong steamId)> Check(byte[] ticket, bool isLocal)
    {
        if (ticket == null || ticket.Length is < 5 or > 4096) return (SteamAnswer.Refused, 0);
        if (allowTestLogins && isLocal && ticket.AsSpan(0, 5).SequenceEqual("test:"u8))
            return ulong.TryParse(ticket.AsSpan(5), out ulong testId) ? (SteamAnswer.Ok, testId) : (SteamAnswer.Refused, 0);
        if (!HasKey) { log.LogError("ZAN_STEAM_KEY is not set, so nobody can join."); return (SteamAnswer.Unavailable, 0); }

        // Steam accepts the same ticket again, so a copied one is stopped here.
        string print = Convert.ToHexString(SHA256.HashData(ticket));
        DateTime now = DateTime.UtcNow;
        foreach (var old in used) if (now - old.Value > TimeSpan.FromHours(1)) used.TryRemove(old);
        if (!used.TryAdd(print, now)) return (SteamAnswer.Refused, 0);

        string url = $"https://api.steampowered.com/ISteamUserAuth/AuthenticateUserTicket/v1/?key={key}&appid={settings.SteamAppId}&identity=zan&ticket={Convert.ToHexString(ticket)}";
        try
        {
            using HttpResponseMessage response = await http.GetAsync(url);
            if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized)
            {
                log.LogError("Steam refused the Web API key.");
                used.TryRemove(print, out _);
                return (SteamAnswer.Unavailable, 0);
            }
            if (!response.IsSuccessStatusCode)
            {
                log.LogWarning("Steam answered {Status}.", (int)response.StatusCode);
                used.TryRemove(print, out _);
                return (SteamAnswer.Unavailable, 0);
            }
            using JsonDocument json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            if (json.RootElement.TryGetProperty("response", out JsonElement r) && r.TryGetProperty("params", out JsonElement p)
                && p.TryGetProperty("result", out JsonElement result) && result.GetString() == "OK"
                && ulong.TryParse(p.GetProperty("steamid").GetString(), out ulong id))
                return (SteamAnswer.Ok, id);
            return (SteamAnswer.Refused, 0);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException)
        {
            log.LogWarning("Steam can't be reached: {Error}", e.GetType().Name); // the message could hold the address with the key
            used.TryRemove(print, out _);
            return (SteamAnswer.Unavailable, 0);
        }
    }
}

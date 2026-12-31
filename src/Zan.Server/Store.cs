using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ZAN.Server;

public sealed class ModRecord
{
    /// <summary>The mod's BepInEx ID.</summary>
    public string Id { get; set; }
    public string Name { get; set; }
    public ulong Owner { get; set; }
    public List<string> Keys { get; set; } = [];
    public bool Approved { get; set; }
    public bool Disabled { get; set; }
    /// <summary>When a dev key stops working. Approval removes it.</summary>
    public DateTime? Expires { get; set; }
    public List<string> BlockedVersions { get; set; } = [];
    public Dictionary<string, int> LimitChanges { get; set; } = [];

    public Limits LimitsFrom(Settings s) => (Approved ? s.ApprovedLimits : s.DevLimits).With(LimitChanges);
}

public sealed class BanRecord
{
    public ulong SteamId { get; set; }
    public string Reason { get; set; }
}

public sealed class StoreData
{
    public List<ModRecord> Mods { get; set; } = [];
    public List<BanRecord> Bans { get; set; } = [];
}

/// <summary>Mods, keys and bans, in one JSON file. The command line changes it, and a running server picks that up within a second or two.</summary>
public sealed class Store(string folder)
{
    public static readonly JsonSerializerOptions Json = new() { WriteIndented = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };
    private readonly string file = Path.Combine(folder, "mods.json");
    private DateTime loadedStamp;

    public StoreData Data { get; private set; } = new();

    /// <summary>True when the file changed since the last call. A broken file is reported and the last good one stays in use.</summary>
    public bool Reload(Action<string> problem = null)
    {
        DateTime stamp = File.Exists(file) ? File.GetLastWriteTimeUtc(file) : default;
        if (stamp == loadedStamp) return false;
        try
        {
            Data = stamp == default ? new StoreData() : JsonSerializer.Deserialize<StoreData>(File.ReadAllText(file), Json);
            loadedStamp = stamp;
            return true;
        }
        catch (JsonException e) { loadedStamp = stamp; problem?.Invoke("mods.json can't be read, the previous settings stay in use: " + e.Message); }
        catch (IOException) { } // being written right now, the next check gets it
        return false;
    }

    public void Save()
    {
        Directory.CreateDirectory(folder);
        string temp = file + ".new";
        File.WriteAllText(temp, JsonSerializer.Serialize(Data, Json));
        File.Move(temp, file, true);
    }

    public ModRecord FindKey(string key) => string.IsNullOrEmpty(key) ? null : Data.Mods.Find(m => m.Keys.Contains(key));
    public ModRecord FindMod(string id) => Data.Mods.Find(m => string.Equals(m.Id, id, StringComparison.OrdinalIgnoreCase));
    public BanRecord FindBan(ulong steamId) => Data.Bans.Find(b => b.SteamId == steamId);

    public static string NewKey() => "zan_" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
}

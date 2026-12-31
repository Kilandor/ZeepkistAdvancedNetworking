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
    /// <summary>When the author asked for approval. Empty again once that is answered.</summary>
    public DateTime? Requested { get; set; }
    /// <summary>What the author wrote with the request.</summary>
    public string Note { get; set; }
    /// <summary>Why the last request was declined.</summary>
    public string Declined { get; set; }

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
    private string unreadable;
    private volatile StoreData data = new();

    public StoreData Data { get => data; private set => data = value; }

    /// <summary>True when the file changed since the last call. A broken file is reported and the last good one stays in use.</summary>
    public bool Reload(Action<string> problem = null)
    {
        DateTime stamp = File.Exists(file) ? File.GetLastWriteTimeUtc(file) : default;
        if (stamp == loadedStamp) return false;
        try
        {
            Data = stamp == default ? new StoreData() : JsonSerializer.Deserialize<StoreData>(File.ReadAllText(file), Json) ?? throw new JsonException("it is empty.");
            loadedStamp = stamp;
            unreadable = null;
            return true;
        }
        catch (JsonException e)
        {
            loadedStamp = stamp;
            unreadable = "mods.json can't be read, the previous settings stay in use: " + e.Message;
            problem?.Invoke(unreadable);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { unreadable = "mods.json can't be opened: " + e.Message; } // maybe being written right now, the next check gets it
        return false;
    }

    public void Save() => Write(Data);

    private void Write(StoreData what)
    {
        Directory.CreateDirectory(folder);
        string temp = file + ".new";
        File.WriteAllText(temp, JsonSerializer.Serialize(what, Json));
        File.Move(temp, file, true);
    }

    /// <summary>The server and the command line are separate programs, and each writes the whole file. Null when the other one doesn't let go.</summary>
    private FileStream Lock()
    {
        Directory.CreateDirectory(folder);
        for (int i = 0; i < 40; i++)
            try { return new FileStream(file + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException) { Thread.Sleep(25); }
        return null;
    }

    /// <summary>
    /// Changes a copy, saves it and then switches to it, so other threads never see a half-made change.
    /// Nothing is changed when it returns a problem.
    /// </summary>
    public string Change(Func<StoreData, string> change)
    {
        try
        {
            using FileStream mine = Lock();
            if (mine == null) return "Something else is changing the mods right now. Try again.";
            Reload();
            // Saving now would replace a file someone may still want to repair.
            if (unreadable != null) return unreadable;
            var copy = JsonSerializer.Deserialize<StoreData>(JsonSerializer.Serialize(Data, Json), Json);
            if (change(copy) is { } problem) return problem;
            Write(copy);
            Data = copy;
            loadedStamp = File.GetLastWriteTimeUtc(file);
            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return "The change can't be saved: " + e.Message; }
    }

    public ModRecord FindKey(string key) => string.IsNullOrEmpty(key) ? null : Data.Mods.Find(m => m.Keys.Contains(key));
    public ModRecord FindMod(string id) => Data.Mods.Find(m => string.Equals(m.Id, id, StringComparison.OrdinalIgnoreCase));
    public BanRecord FindBan(ulong steamId) => Data.Bans.Find(b => b.SteamId == steamId);

    public static string NewKey() => "zan_" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
}

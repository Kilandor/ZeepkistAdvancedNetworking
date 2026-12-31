using System.Text.Json;

namespace ZAN.Server;

/// <summary>Collects things worth a look, in the log and in data/warnings.log. The same warning is written at most once an hour.</summary>
public sealed class Warnings(string folder, ILogger log)
{
    private readonly Dictionary<string, DateTime> last = [];
    public int Total { get; private set; }

    public void Raise(string subject, string text)
    {
        lock (last)
        {
            DateTime now = DateTime.UtcNow;
            if (last.TryGetValue(subject, out DateTime before) && now - before < TimeSpan.FromHours(1)) return;
            if (last.Count > 10_000) last.Clear();
            last[subject] = now;
            Total++;
            string line = Clean(text);
            log.LogWarning("{Warning}", line);
            try
            {
                Directory.CreateDirectory(folder);
                string file = Path.Combine(folder, "warnings.log");
                if (File.Exists(file) && new FileInfo(file).Length > 5_000_000) File.Move(file, file + ".old", true);
                File.AppendAllText(file, $"{now:yyyy-MM-dd HH:mm:ss} {line}{Environment.NewLine}");
            }
            catch (IOException e) { log.LogError("Can't write warnings.log: {Error}", e.Message); }
        }
    }

    /// <summary>Names and versions come from players, so they must not be able to add lines of their own.</summary>
    private static string Clean(string text) => new(text.Select(c => char.IsControl(c) ? ' ' : c).Take(500).ToArray());
}

/// <summary>Remembers the file hash of each released mod version, to notice changed copies.</summary>
public sealed class KnownFiles(string folder)
{
    private readonly string file = Path.Combine(folder, "known-files.json");
    private Dictionary<string, string> hashes;

    /// <summary>False when this version was seen before with another file.</summary>
    public bool Matches(string modId, string version, string hash)
    {
        if (hashes == null)
        {
            try { hashes = File.Exists(file) ? JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(file)) : []; }
            catch (Exception e) when (e is IOException or JsonException) { hashes = []; }
        }
        string name = modId + " " + version;
        if (hashes.TryGetValue(name, out string known)) return known == hash;
        if (hashes.Count >= 5000) return true;
        hashes[name] = hash;
        try { Directory.CreateDirectory(folder); File.WriteAllText(file, JsonSerializer.Serialize(hashes, Store.Json)); } catch (IOException) { }
        return true;
    }
}

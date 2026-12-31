using System.Text.Json;

namespace ZAN.Server;

/// <summary>Something worth a look, shown on the web page until someone marks it as seen.</summary>
public sealed class Flag
{
    public string Subject { get; set; }
    public string Text { get; set; }
    public DateTime First { get; set; }
    public DateTime Last { get; set; }
    public long Count { get; set; }
    public bool Seen { get; set; }
}

/// <summary>Collects things worth a look, in the log and in data/warnings.log. The same warning is written at most once an hour.</summary>
public sealed class Warnings(string folder, ILogger log)
{
    private const int MostFlags = 500;
    private readonly Dictionary<string, DateTime> last = [];
    private readonly string flagsFile = Path.Combine(folder, "flags.json");
    private Dictionary<string, Flag> flags;
    private bool changed;
    public int Total { get; private set; }

    public void Raise(string subject, string text)
    {
        if (subject.Length > 200) subject = subject[..200];
        lock (last)
        {
            DateTime now = DateTime.UtcNow;
            bool known = Flags.TryGetValue(subject, out Flag flag);
            if (known) { flag.Count++; flag.Last = now; changed = true; }
            if (last.TryGetValue(subject, out DateTime before) && now - before < TimeSpan.FromHours(1)) return;
            if (last.Count > 10_000) last.Clear();
            last[subject] = now;
            Total++;
            string line = Clean(text);
            if (!known)
            {
                // Seen ones make room first, so a flood of new ones can't push out something nobody read.
                if (Flags.Count >= MostFlags) Flags.Remove(Flags.Values.OrderBy(f => !f.Seen).ThenBy(f => f.Last).First().Subject);
                Flags[subject] = flag = new Flag { Subject = subject, First = now, Last = now, Count = 1 };
            }
            flag.Text = line;
            flag.Seen = false;
            changed = true;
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

    private Dictionary<string, Flag> Flags
    {
        get
        {
            if (flags != null) return flags;
            try { flags = File.Exists(flagsFile) ? JsonSerializer.Deserialize<List<Flag>>(File.ReadAllText(flagsFile)).ToDictionary(f => f.Subject) : []; }
            catch (Exception e) when (e is IOException or JsonException or ArgumentException) { flags = []; }
            return flags;
        }
    }

    public int Unseen { get { lock (last) return Flags.Values.Count(f => !f.Seen); } }

    /// <summary>Copies, newest first.</summary>
    public List<Flag> List()
    {
        lock (last) return Flags.Values.OrderByDescending(f => f.Last)
            .Select(f => new Flag { Subject = f.Subject, Text = f.Text, First = f.First, Last = f.Last, Count = f.Count, Seen = f.Seen }).ToList();
    }

    /// <summary>Marks one as seen, or all of them that already existed at that time.</summary>
    public void MarkSeen(string subject, DateTime until)
    {
        lock (last)
            foreach (Flag f in Flags.Values)
                if ((subject == null || f.Subject == subject) && f.Last <= until) { f.Seen = true; changed = true; }
    }

    public void Save()
    {
        lock (last)
        {
            if (!changed) return;
            changed = false;
            try
            {
                Directory.CreateDirectory(folder);
                File.WriteAllText(flagsFile + ".new", JsonSerializer.Serialize(Flags.Values, Store.Json));
                File.Move(flagsFile + ".new", flagsFile, true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { log.LogWarning("Can't write flags.json: {Error}", e.Message); }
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

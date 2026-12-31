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
            try
            {
                Directory.CreateDirectory(folder);
                File.WriteAllText(flagsFile + ".new", JsonSerializer.Serialize(Flags.Values, Store.Json));
                File.Move(flagsFile + ".new", flagsFile, true);
                changed = false;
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

/// <summary>Who connects, joins rooms and leaves, and why. One file per day in data/logs, kept for a few days. No addresses, only Steam IDs.</summary>
public sealed class PlayerLog(string dataFolder, int keepDays, ILogger log) : IDisposable
{
    private const int LinesPerSecond = 300;

    private readonly string folder = Path.Combine(dataFolder, "logs");
    private readonly System.Text.StringBuilder waiting = new();
    private int lines;
    private DateTime cleaned;

    public void Write(string text)
    {
        if (keepDays <= 0) return;
        lock (waiting)
        {
            if (++lines > LinesPerSecond) return;
            // Mod versions and lobby names come from players, so they must not be able to add lines of their own.
            waiting.Append($"{DateTime.UtcNow:yyyy-MM-dd HH:mm:ss.fff} ").Append(text.Select(c => char.IsControl(c) ? ' ' : c).Take(400).ToArray()).Append('\n');
        }
    }

    /// <summary>Called every second, so a busy moment is one write.</summary>
    public void Flush()
    {
        if (keepDays <= 0) return;
        DateTime now = DateTime.UtcNow;
        string text;
        lock (waiting)
        {
            if (lines > LinesPerSecond) waiting.Append($"{now:yyyy-MM-dd HH:mm:ss.fff} {lines - LinesPerSecond} more lines left out\n");
            text = waiting.ToString();
            waiting.Clear();
            lines = 0;
        }
        try
        {
            if (text != "")
            {
                Directory.CreateDirectory(folder);
                File.AppendAllText(Path.Combine(folder, $"players-{now:yyyy-MM-dd}.log"), text);
            }
            if (cleaned == now.Date) return;
            cleaned = now.Date;
            if (!Directory.Exists(folder)) return;
            foreach (string file in Directory.GetFiles(folder, "players-*.log"))
                if (DateTime.TryParseExact(Path.GetFileNameWithoutExtension(file)["players-".Length..], "yyyy-MM-dd", null, System.Globalization.DateTimeStyles.None, out DateTime day) && day <= now.Date.AddDays(-keepDays))
                    File.Delete(file);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { log.LogWarning("Can't write the player log: {Error}", e.Message); }
    }

    public void Dispose() => Flush();
}

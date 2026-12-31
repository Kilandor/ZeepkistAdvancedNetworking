using System.Text.Json;

namespace ZAN.Server;

/// <summary>What one mod did in one hour.</summary>
public sealed class UsageHour
{
    public DateTime Hour { get; set; }
    public string Mod { get; set; }
    /// <summary>The most players at the same time.</summary>
    public int Players { get; set; }
    public long Messages { get; set; }
    public long In { get; set; }
    public long Out { get; set; }
    public long Dropped { get; set; }
}

/// <summary>Usage per mod and hour for 90 days. Finished hours are only ever added to usage.jsonl. Used from the relay thread.</summary>
public sealed class History
{
    /// <summary>The name under which the whole relay is counted. Not a valid mod ID.</summary>
    public const string Everything = "*";
    private const int Days = 90;
    private readonly string file, nowFile;
    private readonly ILogger log;
    private readonly List<UsageHour> hours = [];
    private Dictionary<string, UsageHour> current = [];
    /// <summary>Finished hours that are not in the file yet.</summary>
    private readonly List<UsageHour> unwritten = [];
    /// <summary>Where the file ended before a write that failed. What is behind it is incomplete.</summary>
    private long? goodUpTo;
    private DateTime hour = HourOf(DateTime.UtcNow), savedAt;

    public History(string folder, ILogger log)
    {
        this.log = log;
        file = Path.Combine(folder, "usage.jsonl");
        nowFile = Path.Combine(folder, "usage-now.json");
        try
        {
            Directory.CreateDirectory(folder);
            DateTime oldest = DateTime.UtcNow.AddDays(-Days);
            int read = 0;
            if (File.Exists(file))
                foreach (string line in File.ReadLines(file))
                {
                    read++;
                    try { if (JsonSerializer.Deserialize<UsageHour>(line) is { Mod: not null } u && u.Hour >= oldest) hours.Add(u); }
                    catch (JsonException) { } // the last line of a crash
                }
            if (hours.Count < read)
            {
                File.WriteAllLines(file + ".new", hours.Select(h => JsonSerializer.Serialize(h)));
                File.Move(file + ".new", file, true);
            }
            if (File.Exists(nowFile))
            {
                var kept = JsonSerializer.Deserialize<List<UsageHour>>(File.ReadAllText(nowFile)).Where(u => u.Mod != null).ToList();
                // A crash between adding an hour and starting the next one must not count it twice.
                foreach (var u in kept) if (!hours.Any(h => h.Hour == u.Hour && h.Mod == u.Mod)) current[u.Mod] = u;
                if (current.Count > 0) hour = current.Values.First().Hour;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { log.LogWarning("Can't read the usage history: {Error}", e.Message); }
    }

    private static DateTime HourOf(DateTime t) => new(t.Year, t.Month, t.Day, t.Hour, 0, 0, DateTimeKind.Utc);

    public UsageHour Add(string mod, int players, long messages, long bytesIn, long bytesOut, long dropped)
    {
        DateTime now = HourOf(DateTime.UtcNow);
        if (now != hour) FinishHour(now);
        if (!current.TryGetValue(mod, out UsageHour u))
        {
            if (players == 0 && messages == 0 && bytesOut == 0) return null;
            current[mod] = u = new UsageHour { Hour = hour, Mod = mod };
        }
        u.Players = Math.Max(u.Players, players);
        u.Messages += messages; u.In += bytesIn; u.Out += bytesOut; u.Dropped += dropped;
        if (DateTime.UtcNow - savedAt > TimeSpan.FromMinutes(1)) Save();
        return u;
    }

    private void FinishHour(DateTime next)
    {
        unwritten.AddRange(current.Values);
        hours.AddRange(current.Values);
        hours.RemoveAll(u => u.Hour < next.AddDays(-Days));
        // Written before the new hour is saved, so a crash in between loses nothing.
        WriteFinished();
        current = [];
        hour = next;
        Save();
    }

    private void WriteFinished()
    {
        if (unwritten.Count == 0) return;
        try
        {
            using (var to = new FileStream(file, FileMode.OpenOrCreate, FileAccess.Write, FileShare.Read))
            {
                if (goodUpTo < to.Length) to.SetLength(goodUpTo.Value);
                goodUpTo = to.Length;
                to.Seek(0, SeekOrigin.End);
                foreach (UsageHour u in unwritten) { JsonSerializer.Serialize(to, u); to.WriteByte((byte)'\n'); }
                to.Flush(true);
            }
            goodUpTo = null;
            unwritten.Clear();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { log.LogWarning("Can't write usage.jsonl, trying again in a minute: {Error}", e.Message); }
    }

    public void Save()
    {
        savedAt = DateTime.UtcNow;
        WriteFinished();
        try
        {
            File.WriteAllText(nowFile + ".new", JsonSerializer.Serialize(current.Values));
            File.Move(nowFile + ".new", nowFile, true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { log.LogWarning("Can't write usage-now.json: {Error}", e.Message); }
    }

    /// <summary>Average traffic of the hours a mod was used in during the last week, or null when there are too few to tell.</summary>
    public double? UsualTraffic(string mod)
    {
        DateTime from = DateTime.UtcNow.AddDays(-7);
        var used = hours.Where(u => u.Mod == mod && u.Hour >= from && u.Players > 0).ToList();
        return used.Count < 12 ? null : used.Average(u => (double)(u.In + u.Out));
    }

    /// <summary>One entry per step, also for times in which nothing happened. Players is the peak, the rest are sums.</summary>
    public List<UsageHour> Read(string mod, int days)
    {
        int step = days <= 7 ? 1 : 6;
        DateTime end = HourOf(DateTime.UtcNow), start = end.AddHours(-days * 24 + 1);
        var result = new List<UsageHour>();
        for (DateTime t = start; t <= end; t = t.AddHours(step)) result.Add(new UsageHour { Hour = t, Mod = mod });
        foreach (UsageHour u in hours.Concat(current.Values))
        {
            if (u.Mod != mod || u.Hour < start || u.Hour > end) continue;
            UsageHour to = result[(int)((u.Hour - start).TotalHours / step)];
            to.Players = Math.Max(to.Players, u.Players);
            to.Messages += u.Messages; to.In += u.In; to.Out += u.Out; to.Dropped += u.Dropped;
        }
        return result;
    }
}

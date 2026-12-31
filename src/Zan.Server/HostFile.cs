using System.Text.Json;

namespace ZAN.Server;

/// <summary>Who hosts each room, kept in a file so that only that player gets it back after a restart of the relay. Players can't be believed about it.</summary>
public sealed class HostFile(string folder, ILogger log)
{
    public sealed record Entry(string Mod, string Lobby, string Room, ulong Host);

    private readonly string file = Path.Combine(folder, "hosts.json");

    public Dictionary<(string mod, string lobby, string name), ulong> Read()
    {
        var hosts = new Dictionary<(string, string, string), ulong>();
        try { if (File.Exists(file)) foreach (Entry e in JsonSerializer.Deserialize<List<Entry>>(File.ReadAllText(file)) ?? []) hosts[(e.Mod, e.Lobby, e.Room)] = e.Host; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or NullReferenceException) { log.LogWarning("Can't read hosts.json: {Error}", e.Message); }
        return hosts;
    }

    /// <summary>False when it has to be tried again.</summary>
    public bool Write(IEnumerable<Entry> hosts)
    {
        try
        {
            Directory.CreateDirectory(folder);
            File.WriteAllText(file + ".new", JsonSerializer.Serialize(hosts));
            File.Move(file + ".new", file, true);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { log.LogWarning("Can't write hosts.json: {Error}", e.Message); return false; }
    }
}

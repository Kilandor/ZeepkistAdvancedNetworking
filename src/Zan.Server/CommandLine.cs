using System.Globalization;

namespace ZAN.Server;

/// <summary>Manages mods, keys and bans. Works while the server runs.</summary>
public static class CommandLine
{
    private const string Help = """
        zan-server                                    Start the server
        zan-server stats                              Show usage
        zan-server mods                               List mods
        zan-server mods add <id> [name] [steamid]     Add a mod with a dev key: low limits, works for 30 days
        zan-server mods approve <id>                  Full limits, no end date, same key
        zan-server mods extend <id> <days>            Let a dev key work this many days from now
        zan-server mods newkey <id>                   Add a new key. The old ones keep working until removed
        zan-server mods removekey <id> <key>
        zan-server mods disable|enable <id>
        zan-server mods block|unblock <id> <version>  Block one version of a mod
        zan-server mods limit <id> <name> <number>    Change one limit, or "default" to undo
        zan-server bans                               List bans
        zan-server bans add <steamid> [reason]
        zan-server bans remove <steamid>
        """;

    public static int Run(string[] args)
    {
        IConfigurationSection section = new ConfigurationBuilder().AddJsonFile(Path.GetFullPath("appsettings.json"), true).AddEnvironmentVariables().Build().GetSection("Zan");
        Settings settings = section.Get<Settings>() ?? new Settings();
        var store = new Store(settings.DataFolder);
        string problem = null;
        store.Reload(p => problem = p);
        if (problem != null) { Console.Error.WriteLine(problem); return 1; }
        try
        {
            string error = Do(args, store, settings);
            if (error == null) return 0;
            Console.Error.WriteLine(error);
            return 1;
        }
        catch (IndexOutOfRangeException) { Console.Error.WriteLine("Something is missing.\n\n" + Help); return 1; }
    }

    private static string Do(string[] a, Store store, Settings settings)
    {
        switch (a[0])
        {
            case "stats":
                string file = Path.Combine(settings.DataFolder, "stats.json");
                if (!File.Exists(file)) return "No stats yet. The server writes them every 10 seconds while it runs.";
                Console.WriteLine(File.ReadAllText(file));
                return null;
            case "bans": return Bans(a, store);
            case "mods" when a.Length == 1:
                if (store.Data.Mods.Count == 0) Console.WriteLine("No mods yet.");
                foreach (ModRecord m in store.Data.Mods) Show(m);
                return null;
            case "mods": return Mods(a, store);
            default: Console.WriteLine(Help); return a[0] == "help" ? null : "Unknown command.";
        }
    }

    private static string Mods(string[] a, Store store)
    {
        string id = a[2];
        ModRecord mod = store.FindMod(id);
        if (a[1] == "add")
        {
            if (mod != null) return "This mod already exists.";
            ulong owner = 0;
            if (a.Length > 4 && !ulong.TryParse(a[4], out owner)) return "That is not a Steam ID.";
            mod = new ModRecord { Id = id, Name = a.Length > 3 ? a[3] : id, Owner = owner, Keys = [Store.NewKey()], Expires = DateTime.UtcNow.AddDays(30) };
            store.Data.Mods.Add(mod);
        }
        else
        {
            if (mod == null) return "This mod doesn't exist.";
            switch (a[1])
            {
                case "approve": mod.Approved = true; mod.Expires = null; break;
                case "extend":
                    if (mod.Approved) return "This mod is approved, so its keys have no end date.";
                    if (!int.TryParse(a[3], out int days) || days < 1) return "That is not a number of days.";
                    mod.Expires = DateTime.UtcNow.AddDays(days);
                    break;
                case "newkey": mod.Keys.Add(Store.NewKey()); break;
                case "removekey": if (!mod.Keys.Remove(a[3])) return "This mod doesn't have that key."; break;
                case "disable": mod.Disabled = true; break;
                case "enable": mod.Disabled = false; break;
                case "block": if (!mod.BlockedVersions.Contains(a[3])) mod.BlockedVersions.Add(a[3]); break;
                case "unblock": mod.BlockedVersions.Remove(a[3]); break;
                case "limit":
                    string name = Limits.Names.FirstOrDefault(n => n.Equals(a[3], StringComparison.OrdinalIgnoreCase));
                    if (name == null) return "Limits: " + string.Join(", ", Limits.Names);
                    if (a[4] == "default") mod.LimitChanges.Remove(name);
                    else if (int.TryParse(a[4], out int value) && value >= 0) mod.LimitChanges[name] = value;
                    else return "That is not a number.";
                    break;
                default: return "Unknown command.\n\n" + Help;
            }
        }
        store.Save();
        Show(mod);
        return null;
    }

    private static string Bans(string[] a, Store store)
    {
        if (a.Length == 1)
        {
            if (store.Data.Bans.Count == 0) Console.WriteLine("No bans.");
            foreach (BanRecord b in store.Data.Bans) Console.WriteLine($"{b.SteamId}  {b.Reason}");
            return null;
        }
        if (!ulong.TryParse(a[2], out ulong id)) return "That is not a Steam ID.";
        store.Data.Bans.RemoveAll(b => b.SteamId == id);
        if (a[1] == "add") store.Data.Bans.Add(new BanRecord { SteamId = id, Reason = string.Join(' ', a.Skip(3)) });
        else if (a[1] != "remove") return "Unknown command.\n\n" + Help;
        store.Save();
        Console.WriteLine("Done.");
        return null;
    }

    private static void Show(ModRecord m)
    {
        string status = m.Disabled ? "disabled" : m.Approved ? "approved" : "dev key until " + m.Expires?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        Console.WriteLine($"{m.Id}  {m.Name}  {status}");
        foreach (string key in m.Keys) Console.WriteLine($"  key {key}");
        if (m.BlockedVersions.Count > 0) Console.WriteLine("  blocked versions: " + string.Join(", ", m.BlockedVersions));
        foreach (var (name, value) in m.LimitChanges) Console.WriteLine($"  {name} = {value}");
    }
}

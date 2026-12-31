namespace ZAN.Server;

/// <summary>Everything that can be done to a mod, for the command line and the web page.</summary>
public static class ModActions
{
    public const int MostKeys = 5;
    public static readonly string[] Names = ["approve", "decline", "extend", "newkey", "removekey", "disable", "enable", "block", "unblock", "limit", "owner", "rename", "request"];

    /// <summary>Returns what is wrong, or null when it worked.</summary>
    public static string Do(ModRecord mod, string action, string first, string second)
    {
        first = first?.Trim();
        switch (action)
        {
            case "approve": mod.Approved = true; mod.Expires = null; mod.Requested = null; mod.Declined = null; return null;
            case "decline": mod.Requested = null; mod.Declined = Text(first, 500) ?? "No reason given."; return null;
            case "request":
                if (mod.Approved) return "This mod is already approved.";
                mod.Requested = DateTime.UtcNow; mod.Note = Text(first, 500); mod.Declined = null;
                return null;
            case "extend":
                if (mod.Approved) return "This mod is approved, so its keys have no end date.";
                if (!int.TryParse(first, out int days) || days is < 1 or > 3650) return "That is not a number of days.";
                mod.Expires = DateTime.UtcNow.AddDays(days);
                return null;
            case "newkey":
                if (mod.Keys.Count >= MostKeys) return $"A mod can have {MostKeys} keys. Remove an old one first.";
                mod.Keys.Add(Store.NewKey());
                return null;
            case "removekey": return first != null && mod.Keys.Remove(first) ? null : "This mod doesn't have that key.";
            case "disable": mod.Disabled = true; return null;
            case "enable": mod.Disabled = false; return null;
            case "block":
                if (Text(first, 50) is not { } version) return "Which version?";
                if (!mod.BlockedVersions.Contains(version)) mod.BlockedVersions.Add(version);
                return null;
            case "unblock": mod.BlockedVersions.Remove(first ?? ""); return null;
            case "limit":
                string name = Limits.Names.FirstOrDefault(n => n.Equals(first, StringComparison.OrdinalIgnoreCase));
                if (name == null) return "Limits: " + string.Join(", ", Limits.Names);
                if (second == "default") mod.LimitChanges.Remove(name);
                else if (int.TryParse(second, out int value) && value >= 0) mod.LimitChanges[name] = value;
                else return "That is not a number.";
                return null;
            case "owner":
                if (!ulong.TryParse(first, out ulong owner) || !IsPerson(owner)) return "That is not a Steam ID.";
                mod.Owner = owner;
                return null;
            case "rename":
                if (Text(first, 60) is not { } title) return "The name is missing.";
                mod.Name = title;
                return null;
            default: return "Unknown action.";
        }
    }

    /// <summary>The same characters BepInEx allows in a plugin's GUID.</summary>
    public static bool IsValidId(string id) => id is { Length: >= 3 and <= 100 } && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-');

    /// <summary>The range Steam uses for people. Groups and game servers have other numbers.</summary>
    public static bool IsPerson(ulong steamId) => steamId is > 76561197960265728 and <= 76561202255233023;

    /// <summary>One line without control characters, or null when nothing is left.</summary>
    public static string Text(string text, int most)
    {
        if (text == null) return null;
        text = new string(text.Select(c => char.IsControl(c) ? ' ' : c).Take(most).ToArray()).Trim();
        return text == "" ? null : text;
    }
}

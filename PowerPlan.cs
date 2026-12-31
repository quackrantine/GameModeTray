using System.Text.RegularExpressions;

namespace GameModeTray;

public sealed record PowerPlanInfo(string Guid, string Name)
{
    public override string ToString() => Name;
}

/// <summary>Thin wrapper around powercfg.exe (switching plans works without elevation).</summary>
internal static class PowerPlan
{
    private static readonly Regex GuidLineRx = new(@"GUID:\s*([0-9a-fA-F\-]{36})\s*\((.*)\)", RegexOptions.Compiled);
    private static readonly Regex GuidRx = new(@"[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}", RegexOptions.Compiled);

    public static List<PowerPlanInfo> List()
    {
        var result = new List<PowerPlanInfo>();
        var (exit, stdout, _) = Proc.RunCapture("powercfg", "/list", 5000);
        if (exit != 0) return result;
        foreach (var raw in stdout.Split('\n'))
        {
            var line = raw.Trim();
            var m = GuidLineRx.Match(line);
            if (!m.Success) continue;
            var name = m.Groups[2].Value.Trim().TrimEnd('*').Trim();
            if (name.Length == 0) continue;
            result.Add(new PowerPlanInfo(m.Groups[1].Value.ToLowerInvariant(), name));
        }
        return result;
    }

    public static string? GetActiveGuid()
    {
        var (exit, stdout, _) = Proc.RunCapture("powercfg", "/getactivescheme", 5000);
        if (exit != 0) return null;
        var m = GuidRx.Match(stdout);
        return m.Success ? m.Value.ToLowerInvariant() : null;
    }

    public static bool SetActive(string guid)
    {
        if (!GuidRx.IsMatch(guid)) return false;
        var (exit, _, _) = Proc.RunCapture("powercfg", "/setactive " + guid, 5000);
        return exit == 0;
    }

    public static string? NameOf(List<PowerPlanInfo> plans, string? guid)
    {
        if (string.IsNullOrWhiteSpace(guid)) return null;
        return plans.FirstOrDefault(p => p.Guid.Equals(guid, StringComparison.OrdinalIgnoreCase))?.Name;
    }

    public static string? GetActiveName(out string? guid)
    {
        guid = GetActiveGuid();
        if (guid == null) return null;
        var plans = List();
        return NameOf(plans, guid) ?? guid;
    }
}

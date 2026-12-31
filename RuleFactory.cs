using System.Diagnostics;

namespace GameModeTray;

internal static class RuleFactory
{
    private static readonly string[] FirefoxExes = { "zen.exe", "firefox.exe", "firefox developer edition.exe", "firefox nightly.exe", "librewolf.exe", "waterfox.exe", "floorp.exe" };
    private static readonly string[] ChromiumExes = { "chrome.exe", "msedge.exe", "brave.exe", "opera.exe", "vivaldi.exe", "chromium.exe" };

    /// <summary>Builds a sensible default rule for an executable (used by the pickers).</summary>
    public static AppRule CreateRuleForExe(string exePath, string? name = null)
    {
        string fileName = Path.GetFileName(exePath);
        string proc = Path.GetFileNameWithoutExtension(exePath);
        string lower = fileName.ToLowerInvariant();

        var rule = new AppRule
        {
            Name = string.IsNullOrWhiteSpace(name) ? FriendlyName(exePath) : name!,
            ProcessNames = new List<string> { proc },
            LaunchPath = exePath,
            LaunchArgs = "",
            CanLaunch = true,
            CloseMethod = CloseMethods.Graceful,
            BrowserKind = BrowserKinds.None,
        };

        if (FirefoxExes.Contains(lower)) rule.BrowserKind = BrowserKinds.Firefox;
        else if (ChromiumExes.Contains(lower)) rule.BrowserKind = BrowserKinds.Chromium;

        // Tray apps ignore the window-close button / are Electron trees: force-close is the reliable default.
        // qBittorrent gets a grace period first so active downloads can stop cleanly.
        if (lower == "qbittorrent.exe")
            rule.CloseMethod = CloseMethods.GracefulThenKill;
        else if (lower is "telegram.exe" or "discord.exe" or "discordptb.exe" or "discordcanary.exe" or "nvidia broadcast.exe" or "microsoft teams.exe")
            rule.CloseMethod = CloseMethods.Kill;

        return rule;
    }

    public static string FriendlyName(string exePath)
    {
        try
        {
            var desc = FileVersionInfo.GetVersionInfo(exePath).FileDescription;
            if (!string.IsNullOrWhiteSpace(desc) && desc.Length <= 40) return desc.Trim();
        }
        catch { /* ignore */ }
        string proc = Path.GetFileNameWithoutExtension(exePath);
        return proc.Length > 0 ? char.ToUpperInvariant(proc[0]) + proc[1..] : "App";
    }
}

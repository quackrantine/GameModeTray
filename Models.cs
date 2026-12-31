using System.Text.Json.Serialization;

namespace GameModeTray;

public static class ModeIds
{
    /// <summary>Reserved id for Work mode (everything reopened).</summary>
    public const string Work = "work";

    /// <summary>Power-plan sentinel meaning "don't change the active plan".</summary>
    public const string NoPowerPlanChange = "-";
}

public static class CloseMethods
{
    public const string Graceful = "graceful";
    public const string GracefulThenKill = "graceful-kill";
    public const string Kill = "kill";
}

public static class BrowserKinds
{
    public const string None = "none";
    public const string Firefox = "firefox";
    public const string Chromium = "chromium";
}

/// <summary>A performance preset: a named set of apps to close, plus its own cleanup options.</summary>
public sealed class GameMode
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "New mode";

    /// <summary>Key into IconFactory.Glyphs (Gamepad, People, Bolt, ...).</summary>
    public string Glyph { get; set; } = "Gamepad";

    /// <summary>Key into IconFactory.Palette (Green, Orange, Red, ...).</summary>
    public string Color { get; set; } = "Green";

    public bool TrimMemory { get; set; } = true;

    /// <summary>
    /// "" = use the default gaming power plan, "-" = don't change the plan,
    /// otherwise a powercfg scheme GUID (PowerPlanName is kept for display/fallback).
    /// </summary>
    public string PowerPlanGuid { get; set; } = "";
    public string PowerPlanName { get; set; } = "";

    public override string ToString() => Name;
}

/// <summary>One managed application: how to recognise it, close it and (optionally) reopen it.</summary>
public sealed class AppRule
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "";

    /// <summary>Process names without ".exe" (e.g. "Telegram", "zen").</summary>
    public List<string> ProcessNames { get; set; } = new();

    /// <summary>Executable (or launcher) used to reopen the app. Environment variables are allowed.</summary>
    public string LaunchPath { get; set; } = "";
    public string LaunchArgs { get; set; } = "";

    /// <summary>
    /// "graceful" = ask windows to close and wait (never force-kills), "graceful-kill" = ask windows to close,
    /// then terminate what is left after the grace period, "kill" = terminate the process tree immediately.
    /// </summary>
    public string CloseMethod { get; set; } = CloseMethods.Graceful;

    /// <summary>"none", "firefox" or "chromium" — browsers get their tabs restored.</summary>
    public string BrowserKind { get; set; } = BrowserKinds.None;

    public bool CanLaunch { get; set; } = true;

    /// <summary>Ids of the modes in which this app is closed.</summary>
    public List<string> CloseInModes { get; set; } = new();

    [JsonIgnore]
    public bool IsBrowser => !string.IsNullOrEmpty(BrowserKind) && !string.Equals(BrowserKind, BrowserKinds.None, StringComparison.OrdinalIgnoreCase);

    public bool ClosesIn(string? modeId) =>
        !string.IsNullOrEmpty(modeId) && CloseInModes.Contains(modeId, StringComparer.OrdinalIgnoreCase);
}

public sealed class PowerPlanOptions
{
    /// <summary>Power scheme used by modes that don't pick their own ("-" = don't change).</summary>
    public string DefaultGamingPlanGuid { get; set; } = "";
    public string DefaultGamingPlanName { get; set; } = "";
}

public sealed class Config
{
    public int Version { get; set; } = 2;
    public bool StartWithWindows { get; set; } = true;
    public bool ShowNotifications { get; set; } = true;

    /// <summary>
    /// When false (default), VRAM is only queried on demand (startup, menu open, mode switch, CLI status).
    /// When true ("Turbo mode"), polls nvidia-smi every 8 seconds in the background to keep the tooltip live.
    /// </summary>
    public bool LiveVramPolling { get; set; } = false;

    /// <summary>Mode used when left-clicking the tray icon from Work mode.</summary>
    public string DefaultModeId { get; set; } = "";

    public PowerPlanOptions PowerPlan { get; set; } = new();
    public List<GameMode> Modes { get; set; } = new();
    public List<AppRule> Apps { get; set; } = new();

    public GameMode? FindMode(string? id) =>
        string.IsNullOrEmpty(id) ? null : Modes.FirstOrDefault(m => string.Equals(m.Id, id, StringComparison.OrdinalIgnoreCase));

    public GameMode? DefaultMode => FindMode(DefaultModeId) ?? Modes.FirstOrDefault();
}

/// <summary>Tells Work mode (and the next mode) what was closed and how to reopen it.</summary>
public sealed class RestoreEntry
{
    public string RuleId { get; set; } = "";
    public string Name { get; set; } = "";
    public bool WasRunning { get; set; }
    public List<string> ProcessNames { get; set; } = new();
    public string LaunchPath { get; set; } = "";
    public string LaunchArgs { get; set; } = "";
    public bool CanLaunch { get; set; }
    public string CloseMethod { get; set; } = CloseMethods.Graceful;
    public string BrowserKind { get; set; } = BrowserKinds.None;

    /// <summary>Open browser tabs captured when the browser was closed (Firefox-family browsers).</summary>
    public List<string>? BrowserUrls { get; set; }
}

public sealed class AppState
{
    /// <summary>"work" or the id of the active GameMode.</summary>
    public string Mode { get; set; } = ModeIds.Work;
    public string? PreviousPowerPlanGuid { get; set; }
    public string? PreviousPowerPlanName { get; set; }
    public DateTime SavedAtLocal { get; set; }
    public List<RestoreEntry> Restore { get; set; } = new();
}

/// <summary>Outcome of one switch, used for the tray balloon and the CLI.</summary>
public sealed class SwitchResult
{
    public bool AlreadyInMode { get; set; }
    public bool Busy { get; set; }
    public string Mode { get; set; } = ModeIds.Work;
    public string Title { get; set; } = "";
    public string Summary { get; set; } = "";
    public List<string> ClosedApps { get; } = new();
    public List<string> ReopenedApps { get; } = new();
    public List<string> Skipped { get; } = new();
    public List<string> Errors { get; } = new();
    public MemoryInfo MemoryBefore { get; set; }
    public MemoryInfo MemoryAfter { get; set; }
    public VramInfo? VramBefore { get; set; }
    public VramInfo? VramAfter { get; set; }
    public string? PowerPlanNote { get; set; }

    public string ToCliText()
    {
        var text = Title;
        if (!string.IsNullOrWhiteSpace(Summary)) text += Environment.NewLine + Summary;
        return text;
    }
}

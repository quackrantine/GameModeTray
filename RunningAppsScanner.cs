using System.Diagnostics;
using System.Text;

namespace GameModeTray;

public sealed class ScannedApp
{
    public string Name { get; set; } = "";           // process name
    public string DisplayName { get; set; } = "";    // friendly name
    public string ExePath { get; set; } = "";
    public int ProcessCount { get; set; }
    public List<int> Pids { get; } = new();
    public long RamBytes { get; set; }
    public long GpuDedicatedBytes { get; set; }
    public double GpuPercent { get; set; }
    public bool HasWindow { get; set; }
    public List<string> WindowTitles { get; } = new();
    public AppRule? Rule { get; set; }
    public bool ClosedByMode { get; set; }
    public bool IsHeavy { get; set; }
    public bool InTheWay { get; set; }
    public string Status { get; set; } = "";
    public double ImpactScore { get; set; }

    public string Details
    {
        get
        {
            var sb = new StringBuilder();
            if (WindowTitles.Count > 0) sb.Append(WindowTitles[0]);
            if (ProcessCount > 1) sb.Append(sb.Length > 0 ? "  ·  " : "").Append(ProcessCount).Append(" processes");
            return sb.ToString();
        }
    }
}

public sealed class ScanReport
{
    public string ModeId { get; set; } = "";
    public string ModeName { get; set; } = "";
    public bool GpuAvailable { get; set; }
    public List<ScannedApp> Apps { get; set; } = new();
    public int InTheWayCount { get; set; }
    public long InTheWayRamBytes { get; set; }
    public long InTheWayGpuBytes { get; set; }
    public double InTheWayGpuPercent { get; set; }
    public long TotalRamBytes { get; set; }
    public long TotalGpuBytes { get; set; }
    public double TotalGpuPercent { get; set; }
    public string Summary { get; set; } = "";
}

/// <summary>
/// Scans running user programs and works out which ones are "in the way" for a mode:
/// heavy background apps (lots of RAM, dedicated VRAM or GPU time) that the mode does not close.
/// </summary>
public static class RunningAppsScanner
{
    public const long HeavyRamBytes = 150L * 1024 * 1024;
    public const long HeavyGpuBytes = 100L * 1024 * 1024;
    public const double HeavyGpuPercent = 3.0;

    public static ScanReport Scan(Config cfg, string? modeId, int gpuSampleMs = 600)
    {
        GameMode? mode = cfg.FindMode(modeId) ?? cfg.DefaultMode;
        string targetId = mode?.Id ?? "";
        var gpu = GpuCounters.Query(gpuSampleMs);

        var report = new ScanReport
        {
            ModeId = targetId,
            ModeName = mode?.Name ?? "(no mode)",
            GpuAvailable = gpu != null,
        };

        int self = Environment.ProcessId;
        string winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows).TrimEnd('\\') + "\\";
        var groups = new Dictionary<string, ScannedApp>(StringComparer.OrdinalIgnoreCase);

        foreach (var p in Process.GetProcesses())
        {
            using (p)
            {
                try
                {
                    int pid = p.Id;
                    if (pid <= 4 || pid == self || p.SessionId == 0) continue;
                    string name = p.ProcessName;
                    if (name.StartsWith("GameModeTray", StringComparison.OrdinalIgnoreCase)) continue;

                    string? path = null;
                    try { path = p.MainModule?.FileName; } catch { /* protected process */ }
                    if (string.IsNullOrEmpty(path)) continue;
                    if (path.StartsWith(winDir, StringComparison.OrdinalIgnoreCase)) continue;

                    if (!groups.TryGetValue(path, out var app))
                    {
                        app = new ScannedApp { Name = name, DisplayName = RuleFactory.FriendlyName(path), ExePath = path };
                        groups[path] = app;
                    }

                    app.ProcessCount++;
                    app.Pids.Add(pid);
                    // Private bytes rather than working set: trimming working sets makes apps look tiny even
                    // though they still hold (and will page back in) the same amount of memory.
                    try { app.RamBytes += p.PrivateMemorySize64; } catch { /* ignore */ }

                    string title = "";
                    try { if (p.MainWindowHandle != IntPtr.Zero) title = p.MainWindowTitle ?? ""; } catch { /* ignore */ }
                    if (title.Length > 0)
                    {
                        app.HasWindow = true;
                        if (!app.WindowTitles.Contains(title)) app.WindowTitles.Add(title);
                    }

                    if (gpu != null && gpu.TryGetValue(pid, out var g))
                    {
                        app.GpuDedicatedBytes += g.DedicatedBytes;
                        app.GpuPercent += g.UtilizationPercent;
                    }
                }
                catch { /* process vanished */ }
            }
        }

        foreach (var app in groups.Values)
        {
            app.Rule = cfg.Apps.FirstOrDefault(r => r.ProcessNames.Contains(app.Name, StringComparer.OrdinalIgnoreCase));
            app.ClosedByMode = app.Rule != null && app.Rule.ClosesIn(targetId);
            app.IsHeavy = app.RamBytes >= HeavyRamBytes || app.GpuDedicatedBytes >= HeavyGpuBytes || app.GpuPercent >= HeavyGpuPercent;
            app.InTheWay = app.IsHeavy && !app.ClosedByMode;

            if (app.ClosedByMode) app.Status = "Closes in this mode";
            else if (app.Rule != null) app.Status = app.InTheWay ? "Kept by this mode — in the way" : "Kept by this mode (light)";
            else app.Status = app.InTheWay ? "Not managed — in the way" : "Not managed (light)";

            app.ImpactScore = app.RamBytes + app.GpuDedicatedBytes * 2.0 + app.GpuPercent * 25.0 * 1024 * 1024;
            report.Apps.Add(app);
        }

        report.Apps = report.Apps.OrderByDescending(a => a.InTheWay).ThenByDescending(a => a.ImpactScore).ToList();
        var inTheWay = report.Apps.Where(a => a.InTheWay).ToList();
        report.InTheWayCount = inTheWay.Count;
        report.InTheWayRamBytes = inTheWay.Sum(a => a.RamBytes);
        report.InTheWayGpuBytes = inTheWay.Sum(a => a.GpuDedicatedBytes);
        report.InTheWayGpuPercent = inTheWay.Sum(a => a.GpuPercent);
        report.TotalRamBytes = report.Apps.Sum(a => a.RamBytes);
        report.TotalGpuBytes = report.Apps.Sum(a => a.GpuDedicatedBytes);
        report.TotalGpuPercent = report.Apps.Sum(a => a.GpuPercent);
        report.Summary = BuildSummary(report);
        return report;
    }

    public static string FormatGb(long bytes) => $"{bytes / 1073741824.0:0.0} GB";
    public static string FormatMb(long bytes) => $"{bytes / 1048576.0:0} MB";

    private static string BuildSummary(ScanReport report)
    {
        if (report.InTheWayCount == 0)
            return $"Nothing heavy is in the way for {report.ModeName} mode — every app over the threshold is set to close.";

        var top = report.Apps.Where(a => a.InTheWay).Take(4).Select(a => a.DisplayName).ToList();
        string more = report.InTheWayCount > top.Count ? $" (+{report.InTheWayCount - top.Count} more)" : "";
        string gpu = report.GpuAvailable
            ? $", {FormatGb(report.InTheWayGpuBytes)} VRAM and {report.InTheWayGpuPercent:0.0}% GPU time"
            : "";
        return $"{report.InTheWayCount} app{(report.InTheWayCount == 1 ? " is" : "s are")} still in the way for {report.ModeName} mode: " +
               $"{string.Join(", ", top)}{more} — holding {FormatGb(report.InTheWayRamBytes)} RAM{gpu}.";
    }

    /// <summary>Plain-text report for the CLI ("GameModeTray.exe scan [mode]").</summary>
    public static string FormatReport(ScanReport report, int maxRows = 25)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Scan for mode: {report.ModeName}{(report.GpuAvailable ? "" : "  (GPU counters unavailable — RAM only)")}");
        sb.AppendLine(report.Summary);
        sb.AppendLine();
        sb.AppendLine($"{"App",-26} {"RAM",8} {"VRAM",8} {"GPU",7}  Status");
        foreach (var a in report.Apps.Take(maxRows))
        {
            string ram = FormatMb(a.RamBytes);
            string vram = report.GpuAvailable ? FormatMb(a.GpuDedicatedBytes) : "n/a";
            string gpu = report.GpuAvailable ? $"{a.GpuPercent:0.0}%" : "n/a";
            sb.AppendLine($"{Truncate(a.DisplayName, 26),-26} {ram,8} {vram,8} {gpu,7}  {a.Status}");
        }
        if (report.Apps.Count > maxRows) sb.AppendLine($"... and {report.Apps.Count - maxRows} more lighter apps");
        return sb.ToString().TrimEnd();
    }

    private static string Truncate(string text, int max) => text.Length <= max ? text : text[..(max - 1)] + "…";
}

using System.Text;

namespace GameModeTray;

/// <summary>
/// Mode engine. A "mode" is a preset: it closes the apps ticked for it and remembers how to reopen them.
/// Work mode reopens everything that is closed. Switching between two modes closes/opens only the difference.
/// All mutating calls are serialized.
/// </summary>
public sealed class ModeController
{
    private readonly ConfigStore _store;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private volatile Config _config;
    private AppState _state;

    public ModeController(ConfigStore store, Config config)
    {
        _store = store;
        _config = config;
        var loaded = store.LoadState();
        FirstRun = loaded == null;
        _state = loaded ?? new AppState { Mode = ModeIds.Work };

        if (!IsWorkId(_state.Mode) && _config.FindMode(_state.Mode) == null)
        {
            _store.Log($"Saved mode '{_state.Mode}' no longer exists; starting in Work mode.");
            _state.Mode = ModeIds.Work;
            _state.Restore = new List<RestoreEntry>();
            _state.PreviousPowerPlanGuid = null;
            _state.PreviousPowerPlanName = null;
        }

        if (loaded == null)
        {
            _state.SavedAtLocal = DateTime.Now;
            store.SaveState(_state);
        }
    }

    public bool FirstRun { get; }

    public Config Config => _config;

    public AppState State => _state;

    public bool IsWork => IsWorkId(_state.Mode);

    public string ActiveModeId => _state.Mode;

    /// <summary>Name of the active mode ("Work" or the preset name).</summary>
    public string ModeWord => IsWork ? "Work" : _config.FindMode(_state.Mode)?.Name ?? "Work";

    public GameMode? ActiveGameMode => IsWork ? null : _config.FindMode(_state.Mode);

    public GameMode? DefaultGameMode => _config.DefaultMode;

    /// <summary>True while a switch is in progress.</summary>
    public bool IsSwitching => _gate.CurrentCount == 0;

    public static bool IsWorkId(string? id) => string.IsNullOrEmpty(id) || string.Equals(id, ModeIds.Work, StringComparison.OrdinalIgnoreCase);

    public void UpdateConfig(Config config)
    {
        _config = config;
        if (!IsWork && config.FindMode(_state.Mode) == null)
        {
            // The active mode was deleted while it was running: fall back to Work.
            _state.Mode = ModeIds.Work;
            _state.Restore = new List<RestoreEntry>();
            _state.PreviousPowerPlanGuid = null;
            _state.PreviousPowerPlanName = null;
            _state.SavedAtLocal = DateTime.Now;
            _store.SaveState(_state);
        }
    }

    /// <summary>Left-click behaviour: Work -> default mode, any mode -> Work.</summary>
    public string ToggleTargetId()
    {
        if (!IsWork) return ModeIds.Work;
        return _config.DefaultMode?.Id ?? _config.Modes.FirstOrDefault()?.Id ?? ModeIds.Work;
    }

    public Task<SwitchResult> ToggleAsync() => SwitchAsync(ToggleTargetId());

    /// <summary>Resolves "work", a mode id, or a (unique part of a) mode name to a mode id. Null when no match.</summary>
    public string? ResolveModeId(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        text = text.Trim();
        if (IsWorkId(text)) return ModeIds.Work;

        var cfg = _config;
        var byId = cfg.FindMode(text);
        if (byId != null) return byId.Id;

        var exact = cfg.Modes.FirstOrDefault(m => m.Name.Equals(text, StringComparison.OrdinalIgnoreCase));
        if (exact != null) return exact.Id;

        var matches = cfg.Modes.Where(m => m.Name.Contains(text, StringComparison.OrdinalIgnoreCase)).ToList();
        return matches.Count == 1 ? matches[0].Id : null;
    }

    /// <summary>Plain-text list of the configured modes (CLI: "modes").</summary>
    public string GetModesText()
    {
        var cfg = _config;
        var sb = new StringBuilder();
        sb.AppendLine("Modes (switch with: GameModeTray.exe mode <id or name>):");
        sb.AppendLine($"  {(IsWork ? "*" : " ")} work — Work (everything open)");
        foreach (var m in cfg.Modes)
        {
            bool active = !IsWork && string.Equals(m.Id, _state.Mode, StringComparison.OrdinalIgnoreCase);
            string closed = string.Join(", ", cfg.Apps.Where(a => a.ClosesIn(m.Id)).Select(a => a.Name));
            sb.AppendLine($"  {(active ? "*" : " ")} {m.Id} — {m.Name} (closes: {(closed.Length > 0 ? closed : "nothing")}; power plan: {PlanText(m, cfg)})");
        }
        sb.AppendLine($"Left-click from Work goes to: {cfg.DefaultMode?.Name ?? "(none)"}");
        return sb.ToString().TrimEnd();
    }

    private static string PlanText(GameMode mode, Config cfg)
    {
        if (string.Equals(mode.PowerPlanGuid, ModeIds.NoPowerPlanChange, StringComparison.OrdinalIgnoreCase)) return "don't change";
        if (string.IsNullOrWhiteSpace(mode.PowerPlanGuid))
            return "default (" + (string.IsNullOrWhiteSpace(cfg.PowerPlan.DefaultGamingPlanName) ? "auto" : cfg.PowerPlan.DefaultGamingPlanName) + ")";
        return string.IsNullOrWhiteSpace(mode.PowerPlanName) ? mode.PowerPlanGuid : mode.PowerPlanName;
    }

    /// <summary>Switches to a mode id ("work" or a GameMode id).</summary>
    public async Task<SwitchResult> SwitchAsync(string targetId)
    {
        if (!await _gate.WaitAsync(0).ConfigureAwait(false))
        {
            return new SwitchResult
            {
                Busy = true,
                Mode = ActiveModeId,
                Title = "A switch is already in progress",
                Summary = "Hang on, the previous switch is still finishing.",
            };
        }

        try
        {
            if (IsWorkId(targetId)) return await SwitchToWorkAsync().ConfigureAwait(false);

            var mode = _config.FindMode(targetId);
            if (mode == null)
            {
                return new SwitchResult
                {
                    Mode = ActiveModeId,
                    Title = "Unknown mode",
                    Summary = $"There is no mode with id '{targetId}'. Use 'modes' to list them.",
                };
            }
            return await SwitchToGameModeAsync(mode).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    // ------------------------------------------------------------- game modes

    private async Task<SwitchResult> SwitchToGameModeAsync(GameMode mode)
    {
        var cfg = _config;
        var res = new SwitchResult { Mode = mode.Id, Title = $"{mode.Name} mode ON" };

        if (!IsWork && string.Equals(_state.Mode, mode.Id, StringComparison.OrdinalIgnoreCase))
        {
            res.AlreadyInMode = true;
            res.Title = $"Already in {mode.Name} mode";
            res.Summary = "Nothing was changed. Switch to Work mode to bring closed apps back.";
            res.MemoryBefore = res.MemoryAfter = SystemInfo.GetMemory();
            res.VramBefore = res.VramAfter = SystemInfo.QueryVram();
            return res;
        }

        res.MemoryBefore = SystemInfo.GetMemory();
        res.VramBefore = SystemInfo.QueryVram(force: true);

        // Entries from a previously active mode stay pending; we only add to / remove from this list.
        var restore = _state.Restore.ToList();
        var reopenChecks = new List<ReopenCheck>();

        foreach (var rule in cfg.Apps.ToList())
        {
            if (rule.CloseInModes.Count == 0) continue; // never closed by any mode -> not our business
            bool wantClosed = rule.ClosesIn(mode.Id);
            var entry = restore.FirstOrDefault(e => string.Equals(e.RuleId, rule.Id, StringComparison.OrdinalIgnoreCase));

            if (wantClosed)
            {
                if (entry != null) continue; // already closed by the previous mode
                if (ProcessHelper.CountRunning(rule.ProcessNames) == 0) continue;

                // Keep a copy of browser session files in case the browser loses its tabs.
                if (string.Equals(rule.BrowserKind, BrowserKinds.Firefox, StringComparison.OrdinalIgnoreCase))
                    BrowserSession.BackupSession(rule, Path.Combine(_store.DataDir, "session-backup", rule.Id));

                int timeout = rule.IsBrowser ? 10000 : 4000;
                int remaining = ProcessHelper.CloseProcesses(rule.ProcessNames, rule.CloseMethod, timeout);
                if (remaining < 0) continue;

                if (remaining > 0)
                {
                    string how;
                    if (string.Equals(rule.CloseMethod, CloseMethods.Kill, StringComparison.OrdinalIgnoreCase))
                        how = "could not be closed";
                    else if (string.Equals(rule.CloseMethod, CloseMethods.GracefulThenKill, StringComparison.OrdinalIgnoreCase))
                        how = "is still open even after force-closing";
                    else
                        how = "is still open (it refused to close — close it yourself or change 'How to close it' in Settings)";
                    res.Errors.Add($"{rule.Name} {how}");
                    _store.Log($"{mode.Name}: {rule.Name} still has {remaining} process(es) after closing ({rule.CloseMethod})");
                    continue;
                }

                res.ClosedApps.Add(rule.Name);
                restore.Add(CaptureRestoreEntry(rule, res));
                _store.Log($"{mode.Name}: closed {rule.Name} ({rule.CloseMethod})");
            }
            else if (entry != null)
            {
                // The previous mode closed this app, but this mode keeps it open -> bring it back now.
                if (RelaunchEntry(entry, rule, res, reopenChecks)) restore.Remove(entry);
                else _store.Log($"{mode.Name}: could not reopen {entry.Name} for this mode (will retry on Work)");
            }
        }

        // Persist the reopen list right away so a crash never loses it.
        _state.Mode = mode.Id;
        _state.Restore = restore;
        _state.SavedAtLocal = DateTime.Now;
        _store.SaveState(_state);

        // Power plan (only touched when the resolved plan differs from the active one).
        var plans = PowerPlan.List();
        var desired = ResolveModePlan(mode, cfg, plans);
        string? activeGuid = PowerPlan.GetActiveGuid();
        if (desired != null && activeGuid != null)
        {
            if (!desired.Guid.Equals(activeGuid, StringComparison.OrdinalIgnoreCase))
            {
                if (PowerPlan.SetActive(desired.Guid))
                {
                    res.PowerPlanNote = $"Power plan: {desired.Name}";
                    if (string.IsNullOrEmpty(_state.PreviousPowerPlanGuid))
                    {
                        _state.PreviousPowerPlanGuid = activeGuid;
                        _state.PreviousPowerPlanName = PowerPlan.NameOf(plans, activeGuid);
                    }
                    _store.Log($"{mode.Name}: power plan {activeGuid} -> {desired.Guid} ({desired.Name})");
                }
                else
                {
                    res.Errors.Add("Could not change the power plan");
                }
            }

            // Back on the plan Work mode had? Then there is nothing left to restore later.
            if (!string.IsNullOrEmpty(_state.PreviousPowerPlanGuid) &&
                _state.PreviousPowerPlanGuid.Equals(desired.Guid, StringComparison.OrdinalIgnoreCase))
            {
                _state.PreviousPowerPlanGuid = null;
                _state.PreviousPowerPlanName = null;
            }
        }

        if (mode.TrimMemory)
        {
            int trimmed = ProcessHelper.TrimWorkingSets();
            _store.Log($"{mode.Name}: trimmed working sets of {trimmed} processes");
        }

        // Wait for relaunched apps to prove they stay up, and give Windows a moment to release GPU memory.
        await Task.WhenAll(VerifyReopensAsync(reopenChecks, res), Task.Delay(900)).ConfigureAwait(false);

        _state.SavedAtLocal = DateTime.Now;
        _store.SaveState(_state);

        res.MemoryAfter = SystemInfo.GetMemory();
        res.VramAfter = SystemInfo.QueryVram(force: true);
        res.Summary = BuildGameModeSummary(res);
        _store.Log($"{mode.Name} mode on: closed [{string.Join(", ", res.ClosedApps)}]; opened [{string.Join(", ", res.ReopenedApps)}]; " +
                   $"RAM free {res.MemoryBefore.AvailGB:0.00} -> {res.MemoryAfter.AvailGB:0.00} GB; " +
                   $"VRAM {FormatVram(res.VramBefore)} -> {FormatVram(res.VramAfter)}");
        return res;
    }

    private RestoreEntry CaptureRestoreEntry(AppRule rule, SwitchResult res)
    {
        var entry = new RestoreEntry
        {
            RuleId = rule.Id,
            Name = rule.Name,
            WasRunning = true,
            ProcessNames = rule.ProcessNames.ToList(),
            LaunchPath = rule.LaunchPath,
            LaunchArgs = rule.LaunchArgs,
            CanLaunch = rule.CanLaunch,
            CloseMethod = rule.CloseMethod,
            BrowserKind = rule.BrowserKind,
        };

        if (rule.CanLaunch && string.Equals(rule.BrowserKind, BrowserKinds.Firefox, StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                entry.BrowserUrls = BrowserSession.GetOpenTabUrls(rule, out bool truncated);
                _store.Log($"Captured {entry.BrowserUrls.Count} {rule.Name} tab(s)" +
                           (truncated ? $" (capture limit {BrowserSession.MaxCapturedTabs}; more tabs were open)" : ""));
                if (truncated)
                    res.Errors.Add($"{rule.Name}: more than {BrowserSession.MaxCapturedTabs} tabs were open, so only the first {entry.BrowserUrls.Count} were captured for reopening");
            }
            catch (Exception ex)
            {
                _store.Log($"Tab capture failed for {rule.Name}: {ex.Message}");
            }
        }
        return entry;
    }

    private sealed record ReopenCheck(string Name, string[] ProcessNames, long StartedAt);

    /// <summary>
    /// Reopens one app from a restore entry. Returns true when the app is open (or already was) so the entry
    /// can be dropped; returns false (entry stays for a later retry) when it could not be launched.
    /// Successful launches are added to <paramref name="checks"/> so a health check can confirm they stay up.
    /// </summary>
    private bool RelaunchEntry(RestoreEntry entry, AppRule? rule, SwitchResult res, List<ReopenCheck> checks)
    {
        var processNames = rule != null && rule.ProcessNames.Count > 0 ? rule.ProcessNames : entry.ProcessNames;
        if (processNames.Count > 0 && ProcessHelper.CountRunning(processNames) > 0)
            return true; // already reopened by the user or by Windows autostart

        string launchPath = rule != null && !string.IsNullOrWhiteSpace(rule.LaunchPath) ? rule.LaunchPath : entry.LaunchPath;
        bool canLaunch = rule?.CanLaunch ?? entry.CanLaunch;
        if (!canLaunch || string.IsNullOrWhiteSpace(launchPath))
        {
            res.Errors.Add($"{entry.Name} has no launch path, so it cannot be reopened automatically");
            _store.Log($"Cannot reopen {entry.Name}: no launch path (or reopening is turned off)");
            return false;
        }

        string args = rule != null ? rule.LaunchArgs : entry.LaunchArgs;
        string browserKind = rule != null ? rule.BrowserKind : entry.BrowserKind;

        // Firefox-family browsers: if the browser is not set to restore the previous session on startup,
        // hand it the tab URLs captured when it was closed.
        if (string.Equals(browserKind, BrowserKinds.Firefox, StringComparison.OrdinalIgnoreCase) && entry.BrowserUrls is { Count: > 0 })
        {
            try
            {
                var prefRule = rule ?? new AppRule { LaunchPath = launchPath };
                if (BrowserSession.GetStartupPage(prefRule) != 3)
                {
                    string urls = string.Join(" ", entry.BrowserUrls.Select(Quote));
                    args = string.IsNullOrWhiteSpace(args) ? urls : args + " " + urls;
                }
            }
            catch { /* fall back to a plain launch */ }
        }

        try
        {
            ProcessHelper.Launch(launchPath, args);
            res.ReopenedApps.Add(entry.Name);
            _store.Log($"Reopened {entry.Name} -> {launchPath} {args}");
            var names = processNames.Where(n => !string.IsNullOrWhiteSpace(n)).ToArray();
            if (names.Length > 0) checks.Add(new ReopenCheck(entry.Name, names, Environment.TickCount64));
            return true;
        }
        catch (Exception ex)
        {
            res.Errors.Add($"Could not reopen {entry.Name}: {ex.Message}");
            _store.Log($"Failed to reopen {entry.Name}: {ex.Message}");
            return false;
        }
    }

    private async Task VerifyReopensAsync(List<ReopenCheck> checks, SwitchResult res)
    {
        if (checks.Count == 0) return;
        var results = await Task.WhenAll(checks.Select(CheckReopenAsync)).ConfigureAwait(false);
        foreach (var r in results)
        {
            if (r == null) continue;
            res.Errors.Add(r.Value.Error);
            _store.Log(r.Value.Log);
        }
    }

    /// <summary>
    /// A launch that reports success can still die straight away (bad arguments, missing files, a launcher that
    /// fails). Wait for the app's process to appear and stay up for a moment; null means healthy.
    /// </summary>
    private static async Task<(string Error, string Log)?> CheckReopenAsync(ReopenCheck check)
    {
        const int StartTimeoutMs = 10000;
        const int SettleMs = 1500;
        long hardDeadline = check.StartedAt + StartTimeoutMs;
        long? firstSeen = null;
        while (true)
        {
            long now = Environment.TickCount64;
            if (ProcessHelper.CountRunning(check.ProcessNames) > 0)
            {
                firstSeen ??= now;
                if (now - firstSeen.Value >= SettleMs) return null; // running and stayed up
            }
            long deadline = firstSeen.HasValue ? Math.Max(hardDeadline, firstSeen.Value + SettleMs) : hardDeadline;
            if (now >= deadline) break;
            await Task.Delay(200).ConfigureAwait(false);
        }

        string problem = firstSeen.HasValue ? "exited right after relaunch" : $"did not start within {StartTimeoutMs / 1000} s";
        return (
            $"{check.Name} {problem} — check its launch path and arguments in Settings",
            $"Health check failed for {check.Name}: {problem}");
    }

    private static string BuildGameModeSummary(SwitchResult res)
    {
        var sb = new StringBuilder();

        var closed = res.ClosedApps.ToList();
        var opened = res.ReopenedApps.ToList();

        if (closed.Count > 0) sb.Append("Closed: ").Append(string.Join(", ", closed)).Append('.');
        else if (opened.Count == 0) sb.Append("No apps needed closing for this mode.");
        else sb.Append("Closed: nothing (kept apps from the previous mode are open).");

        if (opened.Count > 0) sb.Append('\n').Append("Opened for this mode: ").Append(string.Join(", ", opened)).Append('.');

        long freed = (long)res.MemoryAfter.AvailPhys - (long)res.MemoryBefore.AvailPhys;
        sb.Append('\n');
        if (freed > 20L * 1024 * 1024) sb.Append($"RAM: {freed / 1073741824.0:0.0} GB freed ({res.MemoryAfter.AvailGB:0.0} GB free).");
        else sb.Append($"RAM: {res.MemoryAfter.AvailGB:0.0} GB free.");

        if (res.VramBefore is { } vb && res.VramAfter is { } va)
            sb.Append($" VRAM: {vb.UsedGB:0.0} → {va.UsedGB:0.0} GB.");

        if (!string.IsNullOrEmpty(res.PowerPlanNote)) sb.Append('\n').Append(res.PowerPlanNote).Append('.');
        if (res.Errors.Count > 0) sb.Append('\n').Append("Note: ").Append(string.Join("; ", res.Errors)).Append('.');
        return sb.ToString();
    }

    // --------------------------------------------------------------- Work mode

    private async Task<SwitchResult> SwitchToWorkAsync()
    {
        var cfg = _config;
        var res = new SwitchResult { Mode = ModeIds.Work, Title = "Work mode ON" };

        if (IsWork)
        {
            res.AlreadyInMode = true;
            res.Title = "Already in Work mode";
            res.Summary = "Nothing was changed. Pick a mode to close background apps.";
            res.MemoryBefore = res.MemoryAfter = SystemInfo.GetMemory();
            res.VramBefore = res.VramAfter = SystemInfo.QueryVram();
            return res;
        }

        res.MemoryBefore = SystemInfo.GetMemory();
        res.VramBefore = SystemInfo.QueryVram();
        var reopenChecks = new List<ReopenCheck>();

        foreach (var entry in _state.Restore.ToList())
        {
            if (!entry.WasRunning) continue;
            var rule = cfg.Apps.FirstOrDefault(a => string.Equals(a.Id, entry.RuleId, StringComparison.OrdinalIgnoreCase));
            RelaunchEntry(entry, rule, res, reopenChecks);
        }

        // Restore the power plan that was active before any mode was switched on.
        string? prevGuid = _state.PreviousPowerPlanGuid;
        if (!string.IsNullOrEmpty(prevGuid))
        {
            var plans = PowerPlan.List();
            string? name = PowerPlan.NameOf(plans, prevGuid) ?? _state.PreviousPowerPlanName;
            if (plans.Any(p => p.Guid.Equals(prevGuid, StringComparison.OrdinalIgnoreCase)) && PowerPlan.SetActive(prevGuid))
            {
                res.PowerPlanNote = $"Power plan restored: {name ?? prevGuid}";
                _store.Log($"Work: power plan restored to {prevGuid} ({name})");
            }
            else
            {
                res.Errors.Add("Could not restore the previous power plan");
            }
        }

        _state.Mode = ModeIds.Work;
        _state.Restore = new List<RestoreEntry>();
        _state.PreviousPowerPlanGuid = null;
        _state.PreviousPowerPlanName = null;
        _state.SavedAtLocal = DateTime.Now;
        _store.SaveState(_state);

        // Let freshly started apps prove they stay up (and settle a little) before reporting back.
        await VerifyReopensAsync(reopenChecks, res).ConfigureAwait(false);
        await Task.Delay(250).ConfigureAwait(false);

        res.MemoryAfter = SystemInfo.GetMemory();
        res.VramAfter = SystemInfo.QueryVram();
        res.Summary = BuildWorkSummary(res);

        _store.Log($"Work mode on: reopened [{string.Join(", ", res.ReopenedApps)}]");
        return res;
    }

    private static string BuildWorkSummary(SwitchResult res)
    {
        var sb = new StringBuilder();
        sb.Append(res.ReopenedApps.Count > 0
            ? "Reopened: " + string.Join(", ", res.ReopenedApps) + "."
            : "Nothing needed reopening.");
        if (!string.IsNullOrEmpty(res.PowerPlanNote)) sb.Append('\n').Append(res.PowerPlanNote).Append('.');
        if (res.Errors.Count > 0) sb.Append('\n').Append("Note: ").Append(string.Join("; ", res.Errors)).Append('.');
        return sb.ToString();
    }

    // -------------------------------------------------------------- power plan

    public static PowerPlanInfo? ResolveModePlan(GameMode mode, Config cfg, List<PowerPlanInfo> plans)
    {
        if (string.Equals(mode.PowerPlanGuid, ModeIds.NoPowerPlanChange, StringComparison.OrdinalIgnoreCase)) return null;

        if (!string.IsNullOrWhiteSpace(mode.PowerPlanGuid))
        {
            var byGuid = plans.FirstOrDefault(p => p.Guid.Equals(mode.PowerPlanGuid, StringComparison.OrdinalIgnoreCase));
            if (byGuid != null) return byGuid;
            if (!string.IsNullOrWhiteSpace(mode.PowerPlanName))
            {
                var byName = plans.FirstOrDefault(p => p.Name.Equals(mode.PowerPlanName, StringComparison.OrdinalIgnoreCase));
                if (byName != null) return byName;
            }
            // Saved plan vanished -> fall through to the default gaming plan.
        }
        return ResolveDefaultPlan(cfg.PowerPlan, plans);
    }

    public static PowerPlanInfo? ResolveDefaultPlan(PowerPlanOptions options, List<PowerPlanInfo> plans)
    {
        if (string.Equals(options.DefaultGamingPlanGuid, ModeIds.NoPowerPlanChange, StringComparison.OrdinalIgnoreCase)) return null;

        if (!string.IsNullOrWhiteSpace(options.DefaultGamingPlanGuid))
        {
            var byGuid = plans.FirstOrDefault(p => p.Guid.Equals(options.DefaultGamingPlanGuid, StringComparison.OrdinalIgnoreCase));
            if (byGuid != null) return byGuid;
            if (!string.IsNullOrWhiteSpace(options.DefaultGamingPlanName))
            {
                var byName = plans.FirstOrDefault(p => p.Name.Equals(options.DefaultGamingPlanName, StringComparison.OrdinalIgnoreCase));
                if (byName != null) return byName;
            }
        }
        return plans.FirstOrDefault(p => p.Name.Contains("Ultimate Performance", StringComparison.OrdinalIgnoreCase))
            ?? plans.FirstOrDefault(p => p.Name.Contains("High performance", StringComparison.OrdinalIgnoreCase));
    }

    // ----------------------------------------------------------------- status

    private static string Quote(string value) => "\"" + value.Replace("\"", "\\\"") + "\"";
    private static string FormatVram(VramInfo? v) => v is { } x ? $"{x.UsedGB:0.00} GB" : "n/a";

    public string GetStatusText()
    {
        var cfg = _config;
        var mem = SystemInfo.GetMemory();
        var vram = SystemInfo.QueryVram(force: true);
        string? planName = PowerPlan.GetActiveName(out _);

        var sb = new StringBuilder();
        sb.AppendLine($"{ModeWord} mode" + (IsWork ? "" : $"  (id: {_state.Mode})"));
        sb.AppendLine($"RAM: {mem.AvailGB:0.0} GB free of {mem.TotalGB:0.0} GB");
        if (vram is { } v) sb.AppendLine($"VRAM: {v.UsedGB:0.0} GB used of {v.TotalGB:0.0} GB");
        if (planName != null) sb.AppendLine($"Power plan: {planName}");
        sb.AppendLine($"Left-click target from Work: {cfg.DefaultMode?.Name ?? "(none)"}");

        sb.AppendLine("Modes:");
        foreach (var mode in cfg.Modes)
        {
            string closed = string.Join(", ", cfg.Apps.Where(a => a.ClosesIn(mode.Id)).Select(a => a.Name));
            bool active = !IsWork && string.Equals(mode.Id, _state.Mode, StringComparison.OrdinalIgnoreCase);
            sb.AppendLine($"  {(active ? "*" : " ")} {mode.Name}: closes {(closed.Length > 0 ? closed : "(nothing)")}; power plan: {PlanText(mode, cfg)}; trim memory: {(mode.TrimMemory ? "on" : "off")}");
        }

        sb.AppendLine("Apps:");
        foreach (var rule in cfg.Apps)
        {
            bool running = ProcessHelper.CountRunning(rule.ProcessNames) > 0;
            string modes = rule.CloseInModes.Count == 0
                ? "no modes"
                : string.Join(", ", rule.CloseInModes.Select(id => cfg.FindMode(id)?.Name ?? id));
            sb.AppendLine($"  - {rule.Name}: {(running ? "running" : "not running")}; closed in: {modes}");
        }

        if (!IsWork)
        {
            var pending = _state.Restore.Where(r => r.WasRunning).Select(r => r.Name).ToList();
            sb.AppendLine("Will reopen on Work: " + (pending.Count > 0 ? string.Join(", ", pending) : "(nothing)"));
        }
        return sb.ToString().TrimEnd();
    }
}

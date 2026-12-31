using System.IO.Pipes;
using System.Text;
using Microsoft.Win32;

namespace GameModeTray;

/// <summary>
/// The tray icon (like HDRTray): left-click toggles Work &lt;-&gt; default mode, right-click opens the menu
/// (switch to any mode, stats, Settings, Start with Windows, Exit). Also hosts the named-pipe server used
/// by the command line (GameModeTray.exe gaming|work|toggle|mode ...|status|scan|...).
/// </summary>
public sealed class TrayApplication : ApplicationContext
{
    public const string PipeName = "GameModeTray.Pipe";
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValueName = "GameModeTray";

    private readonly ConfigStore _store;
    private readonly ModeController _controller;
    private readonly NotifyIcon _tray;
    private readonly ContextMenuStrip _menu = new();
    private readonly ToolStripMenuItem _miMode = new() { Enabled = false };
    private readonly ToolStripMenuItem _miSwitch = new();
    private readonly ToolStripMenuItem _miModes = new() { Text = "Switch to" };
    private readonly ToolStripMenuItem _miStats = new() { Enabled = false };
    private readonly ToolStripMenuItem _miCovers = new() { Enabled = false };
    private readonly ToolStripMenuItem _miSettings = new() { Text = "Settings..." };
    private readonly ToolStripMenuItem _miAutostart = new() { Text = "Start with Windows" };
    private readonly ToolStripMenuItem _miExit = new() { Text = "Exit" };
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 4000 };
    private readonly Control _invoker = new();
    private readonly CancellationTokenSource _pipeCts = new();

    private string _shownIconKey = "";
    private Icon? _currentIcon;
    private MemoryInfo _cachedMem;
    private VramInfo? _cachedVram;
    private DateTime _lastVramRefreshUtc = DateTime.MinValue;
    private int _uiBusy;       // 1 while a UI-initiated switch runs
    private int _settingsOpen; // 1 while the Settings dialog is open
    private int _vramQuerying; // 1 while nvidia-smi is being queried in the background
    private bool _disposed;

    public TrayApplication(ConfigStore store, ModeController controller)
    {
        _store = store;
        _controller = controller;
        _ = _invoker.Handle; // creates the handle used for cross-thread marshaling

        _miMode.Font = new Font(_menu.Font, FontStyle.Bold);
        _miSwitch.Font = new Font(_menu.Font, FontStyle.Bold);
        _miSwitch.Click += (_, _) => RequestToggleFromUi();
        _miSettings.Click += (_, _) => ShowSettings();
        _miAutostart.Click += (_, _) => ToggleAutostart();
        _miExit.Click += (_, _) => ExitApp();
        _menu.Items.AddRange(new ToolStripItem[]
        {
            _miMode, _miSwitch, new ToolStripSeparator(), _miModes, new ToolStripSeparator(), _miStats, _miCovers,
            new ToolStripSeparator(), _miSettings, _miAutostart, new ToolStripSeparator(), _miExit,
        });
        _menu.Opening += (_, _) => OnMenuOpening();

        _tray = new NotifyIcon { ContextMenuStrip = _menu, Visible = false };
        _tray.MouseClick += (_, e) => { if (e.Button == MouseButtons.Left) RequestToggleFromUi(); };

        _cachedMem = SystemInfo.GetMemory();
        _cachedVram = SystemInfo.QueryVram();
        _lastVramRefreshUtc = DateTime.UtcNow;
        UpdateVisuals();
        _tray.Visible = true;

        _timer.Tick += (_, _) => OnTimerTick();
        _timer.Start();

        SyncAutostart(_controller.Config.StartWithWindows);
        StartPipeServer();

        if (_controller.FirstRun)
        {
            _store.Log("Started (first run)");
            string defaultName = _controller.Config.DefaultMode?.Name ?? "Gaming";
            Task.Run(async () =>
            {
                await Task.Delay(800).ConfigureAwait(false);
                PostUi(() => ShowBalloon("GameModeTray is ready",
                    $"Left-click the tray icon to switch between Work and {defaultName} mode. Right-click it to pick another mode, scan running apps or open Settings.",
                    ToolTipIcon.Info));
            });
        }
        else
        {
            _store.Log($"Started in {_controller.ModeWord} mode");
        }
    }

    // ------------------------------------------------------------ mode switch

    private void RequestToggleFromUi() => RequestSwitch(_controller.ToggleTargetId());

    private void RequestSwitch(string targetId)
    {
        if (_disposed) return;
        if (Interlocked.Exchange(ref _uiBusy, 1) == 1) return; // a switch is already running
        ApplyTooltip();
        Task.Run(async () =>
        {
            SwitchResult res;
            try
            {
                res = await _controller.SwitchAsync(targetId).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                res = new SwitchResult { Title = "Switch failed", Summary = ex.Message, Mode = _controller.ActiveModeId };
            }
            Interlocked.Exchange(ref _uiBusy, 0);
            PostUi(() => OnSwitchFinished(res, fromUi: true));
        });
    }

    private void OnModeItemClick(object? sender, EventArgs e)
    {
        if (sender is ToolStripMenuItem { Tag: string id } && !string.Equals(id, _controller.ActiveModeId, StringComparison.OrdinalIgnoreCase))
            RequestSwitch(id);
    }

    private void OnSwitchFinished(SwitchResult res, bool fromUi)
    {
        if (_disposed) return;

        if (res.Busy)
        {
            UpdateVisuals();
            if (fromUi) ShowBalloon(res.Title, res.Summary, ToolTipIcon.Info);
            return;
        }

        if (res.MemoryAfter.TotalPhys != 0) _cachedMem = res.MemoryAfter;
        else _cachedMem = SystemInfo.GetMemory();
        if (res.VramAfter is { } v) _cachedVram = v;
        _lastVramRefreshUtc = DateTime.UtcNow;
        UpdateVisuals();

        if (res.AlreadyInMode)
        {
            if (fromUi) ShowBalloon(res.Title, res.Summary, ToolTipIcon.None);
            return;
        }

        if (_controller.Config.ShowNotifications || res.Errors.Count > 0)
            ShowBalloon(res.Title, res.Summary, res.Errors.Count > 0 ? ToolTipIcon.Warning : ToolTipIcon.Info);
    }

    // -------------------------------------------------------------- tray state

    private void UpdateVisuals()
    {
        if (_disposed) return;
        var gm = _controller.ActiveGameMode;
        string key = gm == null ? "work" : gm.Id + "|" + gm.Glyph + "|" + gm.Color;
        if (key != _shownIconKey)
        {
            var old = _currentIcon;
            _currentIcon = gm == null ? IconFactory.CreateWorkIcon() : IconFactory.CreateModeIcon(gm);
            _tray.Icon = _currentIcon;
            old?.Dispose();
            _shownIconKey = key;
        }
        ApplyTexts();
        ApplyTooltip();
    }

    private void ApplyTexts()
    {
        var cfg = _controller.Config;
        var active = _controller.ActiveGameMode;
        var target = active ?? cfg.DefaultMode;

        _miMode.Text = $"{_controller.ModeWord} mode";
        _miSwitch.Text = _controller.IsWork
            ? $"Switch to {cfg.DefaultMode?.Name ?? "mode"} mode"
            : "Switch to Work mode";
        _miSwitch.Enabled = !_controller.IsSwitching;

        // "Switch to" submenu: Work + every configured mode (checked = active).
        _miModes.DropDownItems.Clear();
        var workItem = new ToolStripMenuItem("Work") { Tag = ModeIds.Work, Checked = _controller.IsWork };
        workItem.Click += OnModeItemClick;
        _miModes.DropDownItems.Add(workItem);
        _miModes.DropDownItems.Add(new ToolStripSeparator());
        foreach (var m in cfg.Modes)
        {
            bool isActive = !_controller.IsWork && string.Equals(m.Id, _controller.ActiveModeId, StringComparison.OrdinalIgnoreCase);
            var item = new ToolStripMenuItem(m.Name) { Tag = m.Id, Checked = isActive };
            item.Click += OnModeItemClick;
            _miModes.DropDownItems.Add(item);
        }
        _miModes.Enabled = !_controller.IsSwitching;

        var names = target == null
            ? new List<string>()
            : cfg.Apps.Where(a => a.ClosesIn(target.Id)).Select(a => a.Name).ToList();
        string covers = target == null
            ? "No modes configured — open Settings"
            : names.Count > 0
                ? $"Closes in {target.Name}: " + string.Join(", ", names)
                : $"{target.Name} closes nothing yet — open Settings";
        if (covers.Length > 72) covers = covers[..71] + "…";
        _miCovers.Text = covers;
        _miAutostart.Checked = cfg.StartWithWindows;
        UpdateStatsText();
    }

    private void UpdateStatsText()
    {
        string stats = $"RAM {_cachedMem.AvailGB:0.0} GB free";
        if (_cachedVram is { } v) stats += $" · VRAM {v.UsedGB:0.0} of {v.TotalGB:0.0} GB used";
        _miStats.Text = stats;
    }

    private void ApplyTooltip()
    {
        if (_disposed) return;
        string text;
        if (_controller.IsSwitching || Volatile.Read(ref _uiBusy) == 1)
        {
            text = "Switching mode…";
        }
        else
        {
            text = $"{_controller.ModeWord} mode · RAM {_cachedMem.AvailGB:0.0} GB free";
            if (_cachedVram is { } v) text += $" · VRAM {v.UsedGB:0.0}/{v.TotalGB:0.0} GB";
            string nextId = _controller.ToggleTargetId();
            string next = ModeController.IsWorkId(nextId) ? "Work" : _controller.Config.FindMode(nextId)?.Name ?? "Work";
            text += $" · Click for {next}";
        }
        if (text.Length > 120) text = text[..120];
        try { _tray.Text = text; } catch { /* NotifyIcon is picky about length / handle state */ }
    }

    private void OnMenuOpening()
    {
        _cachedMem = SystemInfo.GetMemory();
        ApplyTexts();
        TryRefreshVramInBackground();
    }

    private void OnTimerTick()
    {
        _cachedMem = SystemInfo.GetMemory();
        if (_controller.Config.LiveVramPolling)
            TryRefreshVramInBackground();
        ApplyTooltip();
    }

    private void TryRefreshVramInBackground()
    {
        if (DateTime.UtcNow - _lastVramRefreshUtc < TimeSpan.FromSeconds(8)) return;
        if (Interlocked.Exchange(ref _vramQuerying, 1) == 1) return;
        _lastVramRefreshUtc = DateTime.UtcNow;
        Task.Run(() =>
        {
            VramInfo? v = null;
            try { v = SystemInfo.QueryVram(force: true); } catch { /* ignore */ }
            Interlocked.Exchange(ref _vramQuerying, 0);
            PostUi(() =>
            {
                _cachedVram = v;
                UpdateStatsText();
                ApplyTooltip();
            });
        });
    }

    private void ShowBalloon(string title, string body, ToolTipIcon icon)
    {
        try
        {
            if (title.Length > 60) title = title[..60];
            if (body.Length > 250) body = body[..247] + "...";
            _tray.ShowBalloonTip(5000, title, body, icon);
        }
        catch { /* notifications can fail while the shell is busy */ }
    }

    // ---------------------------------------------------------------- settings

    private void ShowSettings()
    {
        if (_disposed) return;
        if (Interlocked.Exchange(ref _settingsOpen, 1) == 1) return; // Settings is already open
        try
        {
            using var dlg = new MainForm(_controller.Config, _store, _controller.ActiveModeId);
            if (dlg.ShowDialog() == DialogResult.OK)
            {
                var cfg = dlg.ResultConfig;
                ConfigStore.Normalize(cfg);
                _store.SaveConfig(cfg);
                _controller.UpdateConfig(cfg);
                SyncAutostart(cfg.StartWithWindows);
                _store.Log("Settings saved");
            }
        }
        finally
        {
            Interlocked.Exchange(ref _settingsOpen, 0);
            if (!_disposed)
            {
                UpdateVisuals();
            }
        }
    }

    private void ToggleAutostart()
    {
        var cfg = _store.CloneConfig(_controller.Config);
        cfg.StartWithWindows = !cfg.StartWithWindows;
        _store.SaveConfig(cfg);
        _controller.UpdateConfig(cfg);
        SyncAutostart(cfg.StartWithWindows);
        _store.Log("Start with Windows: " + (cfg.StartWithWindows ? "on" : "off"));
        UpdateVisuals();
    }

    private void SyncAutostart(bool enable)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true) ?? Registry.CurrentUser.CreateSubKey(RunKeyPath);
            if (key == null) return;
            if (enable)
            {
                string? exe = Environment.ProcessPath;
                if (!string.IsNullOrEmpty(exe)) key.SetValue(RunValueName, "\"" + exe + "\"");
            }
            else
            {
                key.DeleteValue(RunValueName, throwOnMissingValue: false);
            }
        }
        catch (Exception ex)
        {
            _store.Log("Autostart update failed: " + ex.Message);
        }
    }

    // ------------------------------------------------------------- pipe server

    private void StartPipeServer() => _ = Task.Run(() => PipeLoopAsync(_pipeCts.Token));

    private async Task PipeLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            NamedPipeServerStream? server = null;
            try
            {
                server = new NamedPipeServerStream(PipeName, PipeDirection.InOut, 4, PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await server.WaitForConnectionAsync(ct).ConfigureAwait(false);
                var connected = server;
                server = null;
                _ = Task.Run(() => HandlePipeConnectionAsync(connected), CancellationToken.None);
            }
            catch (OperationCanceledException)
            {
                server?.Dispose();
                break;
            }
            catch (Exception ex)
            {
                server?.Dispose();
                if (ct.IsCancellationRequested) break;
                _store.Log("Pipe server error: " + ex.Message);
                try { await Task.Delay(400, ct).ConfigureAwait(false); } catch { break; }
            }
        }
    }

    private async Task HandlePipeConnectionAsync(NamedPipeServerStream server)
    {
        try
        {
            using (server)
            {
                using var reader = new StreamReader(server, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, 1024, leaveOpen: true);
                using var writer = new StreamWriter(server, new UTF8Encoding(false), 1024, leaveOpen: true) { AutoFlush = true };
                string? line = await reader.ReadLineAsync().ConfigureAwait(false);
                string response = await ProcessPipeCommandAsync(line ?? "").ConfigureAwait(false);
                await writer.WriteLineAsync(response).ConfigureAwait(false);
                await writer.FlushAsync().ConfigureAwait(false);
                try { server.WaitForPipeDrain(); } catch { /* client may have gone away */ }
            }
        }
        catch (Exception ex)
        {
            _store.Log("Pipe handler error: " + ex.Message);
        }
    }

    private async Task<string> ProcessPipeCommandAsync(string raw)
    {
        string line = raw.Trim();
        if (line.Length == 0) return "Unknown command: (empty)";
        int space = line.IndexOf(' ');
        string verb = (space < 0 ? line : line[..space]).ToLowerInvariant();
        string arg = space < 0 ? "" : line[(space + 1)..].Trim();

        switch (verb)
        {
            case "ping":
                return "pong";
            case "status":
                return _controller.GetStatusText();
            case "modes":
                return _controller.GetModesText();
            case "gaming":
            case "game":
                return await PipeGamingAsync().ConfigureAwait(false);
            case "work":
                return await PipeSwitchAsync(ModeIds.Work).ConfigureAwait(false);
            case "toggle":
                return await PipeSwitchAsync(_controller.ToggleTargetId()).ConfigureAwait(false);
            case "mode":
            {
                string? id = _controller.ResolveModeId(arg);
                if (id == null) return string.IsNullOrEmpty(arg)
                    ? "Which mode? Use: GameModeTray.exe mode <id or name>" + Environment.NewLine + _controller.GetModesText()
                    : $"Unknown mode: {arg}" + Environment.NewLine + _controller.GetModesText();
                return await PipeSwitchAsync(id).ConfigureAwait(false);
            }
            case "scan":
                return PipeScan(arg);
            case "settings":
                PostUi(ShowSettings);
                return "Settings opened.";
            case "exit":
                PostUi(ExitApp);
                return "Exiting GameModeTray.";
            default:
                return "Unknown command: " + verb;
        }
    }

    private Task<string> PipeGamingAsync()
    {
        var mode = _controller.DefaultGameMode;
        return mode == null
            ? Task.FromResult("No modes are configured. Open Settings to create one.")
            : PipeSwitchAsync(mode.Id);
    }

    private string PipeScan(string arg)
    {
        string? modeId;
        if (arg.Length == 0)
            modeId = _controller.IsWork ? _controller.DefaultGameMode?.Id : _controller.ActiveModeId;
        else
            modeId = _controller.ResolveModeId(arg);

        if (arg.Length > 0 && modeId == null)
            return $"Unknown mode: {arg}" + Environment.NewLine + _controller.GetModesText();
        if (modeId == null)
            return "No modes are configured. Open Settings to create one.";

        var report = RunningAppsScanner.Scan(_controller.Config, modeId);
        return RunningAppsScanner.FormatReport(report);
    }

    private async Task<string> PipeSwitchAsync(string targetId)
    {
        SwitchResult res;
        try
        {
            res = await _controller.SwitchAsync(targetId).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            res = new SwitchResult { Title = "Switch failed", Summary = ex.Message, Mode = _controller.ActiveModeId };
        }
        if (!res.Busy) PostUi(() => OnSwitchFinished(res, fromUi: false));
        return res.ToCliText();
    }

    // ------------------------------------------------------------------- misc

    private void PostUi(Action action)
    {
        try
        {
            if (_disposed || _invoker.IsDisposed || !_invoker.IsHandleCreated) return;
            _invoker.BeginInvoke(action);
        }
        catch { /* shutting down */ }
    }

    private void ExitApp()
    {
        if (_disposed) return;
        _store.Log("Exiting");
        try { _pipeCts.Cancel(); } catch { /* ignore */ }
        _timer.Stop();
        _tray.Visible = false;
        ExitThread();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !_disposed)
        {
            _disposed = true;
            try { _pipeCts.Cancel(); } catch { /* ignore */ }
            _timer.Stop();
            _timer.Dispose();
            _tray.Visible = false;
            _tray.Dispose();
            _menu.Dispose();
            _currentIcon?.Dispose();
            _invoker.Dispose();
            _pipeCts.Dispose();
        }
        base.Dispose(disposing);
    }
}

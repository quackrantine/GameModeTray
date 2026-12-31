using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace GameModeTray;

/// <summary>Loads and saves config.json / state.json under %LOCALAPPDATA%\GameModeTray.</summary>
public sealed class ConfigStore
{
    public const int CurrentVersion = 2;

    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public string DataDir { get; }
    public string ConfigPath => Path.Combine(DataDir, "config.json");
    public string StatePath => Path.Combine(DataDir, "state.json");
    public string LogPath => Path.Combine(DataDir, "log.txt");

    public ConfigStore(string? dataDir = null)
    {
        DataDir = dataDir ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GameModeTray");
        Directory.CreateDirectory(DataDir);
    }

    // ---------------------------------------------------------------- config

    public Config LoadConfig()
    {
        if (File.Exists(ConfigPath))
        {
            try
            {
                var cfg = JsonSerializer.Deserialize<Config>(File.ReadAllText(ConfigPath), JsonOptions);
                if (cfg != null && cfg.Version == CurrentVersion)
                {
                    Normalize(cfg);
                    return cfg;
                }
                if (cfg != null)
                {
                    Log($"Config is version {cfg.Version}, expected {CurrentVersion}; keeping a backup and creating a fresh one.");
                    try { File.Copy(ConfigPath, Path.Combine(DataDir, $"config.v{cfg.Version}.bak"), overwrite: true); } catch { /* ignore */ }
                }
            }
            catch (Exception ex)
            {
                Log("Config load failed, creating a fresh one: " + ex.Message);
                try { File.Copy(ConfigPath, ConfigPath + ".bad", overwrite: true); } catch { /* ignore */ }
            }
        }

        var fresh = CreateDefaultConfig();
        SaveConfig(fresh);
        return fresh;
    }

    public void SaveConfig(Config cfg) => WriteAtomic(ConfigPath, JsonSerializer.Serialize(cfg, JsonOptions));

    public static void Normalize(Config cfg)
    {
        cfg.PowerPlan ??= new PowerPlanOptions();
        cfg.Modes ??= new List<GameMode>();
        cfg.Apps ??= new List<AppRule>();

        var modeIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var cleanedModes = new List<GameMode>();
        foreach (var mode in cfg.Modes)
        {
            if (mode == null) continue;
            if (string.IsNullOrWhiteSpace(mode.Id) || mode.Id.Equals(ModeIds.Work, StringComparison.OrdinalIgnoreCase) || !modeIds.Add(mode.Id))
                mode.Id = Guid.NewGuid().ToString("N");
            mode.Name = string.IsNullOrWhiteSpace(mode.Name) ? "Mode" : mode.Name.Trim();
            if (string.IsNullOrWhiteSpace(mode.Glyph)) mode.Glyph = "Gamepad";
            if (string.IsNullOrWhiteSpace(mode.Color)) mode.Color = "Green";
            mode.PowerPlanGuid ??= "";
            mode.PowerPlanName ??= "";
            cleanedModes.Add(mode);
        }
        cfg.Modes = cleanedModes;
        if (cfg.Modes.Count == 0) cfg.Modes.Add(NewMode(cfg, "Gaming"));

        if (string.IsNullOrEmpty(cfg.DefaultModeId) || cfg.FindMode(cfg.DefaultModeId) == null)
            cfg.DefaultModeId = cfg.Modes[0].Id;

        var appIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var cleanedApps = new List<AppRule>();
        foreach (var rule in cfg.Apps)
        {
            if (rule == null) continue;
            if (string.IsNullOrWhiteSpace(rule.Id) || !appIds.Add(rule.Id)) rule.Id = Guid.NewGuid().ToString("N");
            rule.Name = string.IsNullOrWhiteSpace(rule.Name) ? "App" : rule.Name.Trim();
            rule.ProcessNames = (rule.ProcessNames ?? new List<string>())
                .Where(n => !string.IsNullOrWhiteSpace(n))
                .Select(ProcessHelper.CleanName)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (rule.ProcessNames.Count == 0) continue;
            rule.LaunchPath ??= "";
            rule.LaunchArgs ??= "";
            rule.CloseMethod = (rule.CloseMethod ?? "").Trim().ToLowerInvariant() switch
            {
                CloseMethods.Kill => CloseMethods.Kill,
                CloseMethods.GracefulThenKill => CloseMethods.GracefulThenKill,
                _ => CloseMethods.Graceful,
            };
            if (rule.BrowserKind != BrowserKinds.Firefox && rule.BrowserKind != BrowserKinds.Chromium) rule.BrowserKind = BrowserKinds.None;
            rule.CloseInModes = (rule.CloseInModes ?? new List<string>())
                .Where(m => cfg.FindMode(m) != null)
                .Select(m => cfg.FindMode(m)!.Id)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            cleanedApps.Add(rule);
        }
        cfg.Apps = cleanedApps;
    }

    /// <summary>Creates a new mode with the next unused icon glyph and colour so it is recognisable in the tray.</summary>
    public static GameMode NewMode(Config cfg, string name)
    {
        var usedGlyphs = new HashSet<string>(cfg.Modes.Select(m => m.Glyph), StringComparer.OrdinalIgnoreCase);
        var usedColors = new HashSet<string>(cfg.Modes.Select(m => m.Color), StringComparer.OrdinalIgnoreCase);
        string glyph = IconFactory.Glyphs.Select(g => g.Key).FirstOrDefault(k => !usedGlyphs.Contains(k))
                       ?? IconFactory.Glyphs[cfg.Modes.Count % IconFactory.Glyphs.Count].Key;
        string color = IconFactory.Palette.Select(p => p.Key).FirstOrDefault(k => !usedColors.Contains(k))
                       ?? IconFactory.Palette[cfg.Modes.Count % IconFactory.Palette.Count].Key;
        return new GameMode { Id = Guid.NewGuid().ToString("N"), Name = name, Glyph = glyph, Color = color, TrimMemory = true, PowerPlanGuid = "" };
    }

    /// <summary>First-run defaults detected from what is installed on this PC.</summary>
    public static Config CreateDefaultConfig()
    {
        var cfg = new Config
        {
            Version = CurrentVersion,
            StartWithWindows = true,
            ShowNotifications = true,
            DefaultModeId = "multiplayer",
            PowerPlan = new PowerPlanOptions(),
        };

        // Default gaming power plan: Ultimate Performance if Windows offers it, else High performance.
        try
        {
            var plans = PowerPlan.List();
            var pick = plans.FirstOrDefault(p => p.Name.Contains("Ultimate Performance", StringComparison.OrdinalIgnoreCase))
                       ?? plans.FirstOrDefault(p => p.Name.Contains("High performance", StringComparison.OrdinalIgnoreCase));
            if (pick != null)
            {
                cfg.PowerPlan.DefaultGamingPlanGuid = pick.Guid;
                cfg.PowerPlan.DefaultGamingPlanName = pick.Name;
            }
        }
        catch { /* powercfg unavailable -> modes simply won't change the plan */ }

        // Two ready-made presets. Everything can be changed in Settings.
        var multiplayer = new GameMode { Id = "multiplayer", Name = "Multiplayer", Glyph = "Gamepad", Color = "Green", TrimMemory = true, PowerPlanGuid = "" };
        var ultra = new GameMode { Id = "ultra", Name = "Ultra Performance", Glyph = "Bolt", Color = "Red", TrimMemory = true, PowerPlanGuid = "" };
        cfg.Modes.Add(multiplayer);
        cfg.Modes.Add(ultra);

        string[] closeMultiplayerAndUltra = { multiplayer.Id, ultra.Id };
        string[] closeUltraOnly = { ultra.Id };

        // Telegram Desktop (closing the window only hides it to the tray, so it gets force-closed).
        string telegram = @"%APPDATA%\Telegram Desktop\Telegram.exe";
        if (Exists(telegram))
        {
            cfg.Apps.Add(new AppRule
            {
                Name = "Telegram",
                ProcessNames = new List<string> { "Telegram" },
                LaunchPath = telegram,
                CloseMethod = CloseMethods.Kill,
                CloseInModes = new List<string>(closeMultiplayerAndUltra),
            });
        }

        // Discord: kept in Multiplayer, closed in Ultra Performance.
        string? discordExe = FindDiscordExe(out bool viaUpdate);
        if (discordExe != null)
        {
            cfg.Apps.Add(new AppRule
            {
                Name = "Discord",
                ProcessNames = new List<string> { "Discord" },
                LaunchPath = discordExe,
                LaunchArgs = viaUpdate ? "--processStart Discord.exe --process-start-args \"--start-minimized\"" : "",
                CloseMethod = CloseMethods.Kill,
                CloseInModes = new List<string>(closeUltraOnly),
            });
        }

        // Browsers: closed gracefully (window close) so the session is saved; reopening restores the tabs.
        string? zen = FirstExisting(@"%ProgramFiles%\Zen Browser\zen.exe");
        if (zen != null) cfg.Apps.Add(BrowserRule("Zen Browser", "zen", zen, BrowserKinds.Firefox, multiplayer.Id, ultra.Id));

        string? firefox = FirstExisting(@"%ProgramFiles%\Mozilla Firefox\firefox.exe", @"%ProgramFiles(x86)%\Mozilla Firefox\firefox.exe");
        if (firefox != null) cfg.Apps.Add(BrowserRule("Firefox", "firefox", firefox, BrowserKinds.Firefox, multiplayer.Id, ultra.Id));

        string? chrome = FirstExisting(
            @"%ProgramFiles%\Google\Chrome\Application\chrome.exe",
            @"%ProgramFiles(x86)%\Google\Chrome\Application\chrome.exe",
            @"%LOCALAPPDATA%\Google\Chrome\Application\chrome.exe");
        if (chrome != null) cfg.Apps.Add(BrowserRule("Google Chrome", "chrome", chrome, BrowserKinds.Chromium, multiplayer.Id, ultra.Id));

        // NVIDIA Broadcast: kept in Multiplayer (mic noise removal for voice chat), closed in Ultra Performance.
        string? broadcast = FirstExisting(@"%ProgramFiles%\NVIDIA Corporation\NVIDIA Broadcast\NVIDIA Broadcast.exe");
        if (broadcast != null)
        {
            cfg.Apps.Add(new AppRule
            {
                Name = "NVIDIA Broadcast",
                ProcessNames = new List<string> { "NVIDIA Broadcast" },
                LaunchPath = broadcast,
                LaunchArgs = "--process-start-args --launch-hidden",
                CloseMethod = CloseMethods.Kill,
                CloseInModes = new List<string>(closeUltraOnly),
            });
        }

        // qBittorrent: only closed in Ultra Performance. Give it a chance to shut down cleanly (active downloads);
        // if it is minimized to the tray and ignores the close request, force-close it after the grace period.
        string? qbit = FirstExisting(@"%ProgramFiles%\qBittorrent\qbittorrent.exe", @"%ProgramFiles(x86)%\qBittorrent\qbittorrent.exe");
        if (qbit != null)
        {
            cfg.Apps.Add(new AppRule
            {
                Name = "qBittorrent",
                ProcessNames = new List<string> { "qbittorrent" },
                LaunchPath = qbit,
                CloseMethod = CloseMethods.GracefulThenKill,
                CloseInModes = new List<string>(closeUltraOnly),
            });
        }

        return cfg;
    }

    private static AppRule BrowserRule(string name, string processName, string exePath, string browserKind, params string[] modes) => new()
    {
        Name = name,
        ProcessNames = new List<string> { processName },
        LaunchPath = exePath,
        CloseMethod = CloseMethods.Graceful,
        BrowserKind = browserKind,
        CloseInModes = modes.ToList(),
    };

    private static bool Exists(string path) => File.Exists(Environment.ExpandEnvironmentVariables(path));

    private static string? FirstExisting(params string[] candidates)
    {
        foreach (var c in candidates)
            if (Exists(c)) return c;
        return null;
    }

    private static string? FindDiscordExe(out bool viaUpdate)
    {
        viaUpdate = false;
        try
        {
            string update = Environment.ExpandEnvironmentVariables(@"%LOCALAPPDATA%\Discord\Update.exe");
            if (File.Exists(update))
            {
                viaUpdate = true;
                return update;
            }
            string root = Environment.ExpandEnvironmentVariables(@"%LOCALAPPDATA%\Discord");
            if (!Directory.Exists(root)) return null;
            return Directory.GetFiles(root, "Discord.exe", SearchOption.AllDirectories)
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .FirstOrDefault();
        }
        catch { return null; }
    }

    public Config CloneConfig(Config cfg) =>
        JsonSerializer.Deserialize<Config>(JsonSerializer.Serialize(cfg, JsonOptions), JsonOptions) ?? new Config();

    public AppRule CloneRule(AppRule rule) =>
        JsonSerializer.Deserialize<AppRule>(JsonSerializer.Serialize(rule, JsonOptions), JsonOptions) ?? new AppRule();

    // ----------------------------------------------------------------- state

    public AppState? LoadState()
    {
        if (!File.Exists(StatePath)) return null;
        try
        {
            var state = JsonSerializer.Deserialize<AppState>(File.ReadAllText(StatePath), JsonOptions);
            if (state == null) return null;
            state.Mode ??= ModeIds.Work;
            state.Restore ??= new List<RestoreEntry>();
            foreach (var e in state.Restore)
            {
                if (e == null) continue;
                e.ProcessNames ??= new List<string>();
                e.RuleId ??= "";
                e.Name ??= "";
                e.LaunchPath ??= "";
                e.LaunchArgs ??= "";
            }
            return state;
        }
        catch (Exception ex)
        {
            Log("State load failed, starting in Work mode: " + ex.Message);
            return null;
        }
    }

    public void SaveState(AppState state) => WriteAtomic(StatePath, JsonSerializer.Serialize(state, JsonOptions));

    // -------------------------------------------------------------------- log

    public void Log(string message)
    {
        try
        {
            var fi = new FileInfo(LogPath);
            if (fi.Exists && fi.Length > 256 * 1024)
                File.Move(LogPath, LogPath + ".old", overwrite: true);
            File.AppendAllText(LogPath, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {message}{Environment.NewLine}", Encoding.UTF8);
        }
        catch { /* logging must never break anything */ }
    }

    private static void WriteAtomic(string path, string content)
    {
        string tmp = path + ".tmp";
        File.WriteAllText(tmp, content, new UTF8Encoding(false));
        File.Move(tmp, path, overwrite: true);
    }
}

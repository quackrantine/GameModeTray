using System.IO.Pipes;
using System.Text;

namespace GameModeTray;

/// <summary>
/// Command line front-end (like HDRCmd for HDRTray): talks to the running tray app over a named pipe.
///   GameModeTray.exe gaming | mode &lt;id|name&gt; | modes | work | toggle | status | scan [mode] | settings | exit
/// </summary>
internal static class CliCommands
{
    private static readonly HashSet<string> Known = new(StringComparer.OrdinalIgnoreCase)
    {
        "status", "gaming", "game", "work", "toggle", "mode", "modes", "scan", "settings", "exit",
        "ping", "tabs", "installed", "help", "--help", "-h", "-?", "icon-preview", "make-ico",
    };

    public static bool IsCommand(string arg) => Known.Contains(arg);

    public static int Run(string[] args)
    {
        string cmd = args[0].ToLowerInvariant();

        switch (cmd)
        {
            case "help":
            case "--help":
            case "-h":
            case "-?":
                Write(HelpText);
                return 0;
            case "tabs":
                return DumpTabs(args);
            case "installed":
                return DumpInstalled(args);
            case "icon-preview":
            {
                string path = Path.GetFullPath(args.Length > 1 ? args[1] : "icon-preview.png");
                IconFactory.SavePreview(path);
                Write("Saved " + path);
                return 0;
            }
            case "make-ico":
            {
                string path = Path.GetFullPath(args.Length > 1 ? args[1] : "app.ico");
                IconFactory.SaveIco(path);
                Write("Saved " + path);
                return 0;
            }
        }

        string request = BuildRequest(cmd, args);
        string? response = Send(request, out string error);
        if (response == null)
        {
            Write(error);
            return 1;
        }
        Write(response.TrimEnd());
        bool badRequest = response.StartsWith("Unknown", StringComparison.OrdinalIgnoreCase) || response.StartsWith("Which mode", StringComparison.OrdinalIgnoreCase);
        return badRequest ? 2 : 0;
    }

    private static string BuildRequest(string cmd, string[] args)
    {
        string rest = args.Length > 1 ? string.Join(" ", args.Skip(1)).Trim() : "";
        return cmd switch
        {
            "game" => "gaming",
            "mode" => rest.Length > 0 ? "mode " + rest : "mode",
            "scan" => rest.Length > 0 ? "scan " + rest : "scan",
            _ => cmd,
        };
    }

    /// <summary>Sends one command line to the tray app and returns its reply; null on failure (error is set).</summary>
    public static string? Send(string command, out string error)
    {
        error = "";
        NamedPipeClientStream? client = null;
        StreamWriter? writer = null;
        StreamReader? reader = null;
        try
        {
            client = new NamedPipeClientStream(".", TrayApplication.PipeName, PipeDirection.InOut, PipeOptions.CurrentUserOnly);
            try
            {
                client.Connect(2500);
            }
            catch (Exception ex) when (ex is TimeoutException or IOException or UnauthorizedAccessException)
            {
                error = "GameModeTray is not running. Start GameModeTray.exe (tray icon) and try again.";
                return null;
            }

            writer = new StreamWriter(client, new UTF8Encoding(false), 1024, leaveOpen: true) { AutoFlush = true };
            reader = new StreamReader(client, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, 1024, leaveOpen: true);
            writer.WriteLine(command);

            var readTask = reader.ReadToEndAsync();
            if (!readTask.Wait(180000))
            {
                error = "Timed out waiting for GameModeTray to finish.";
                return null;
            }
            return readTask.Result;
        }
        catch (Exception ex)
        {
            Exception inner = ex is AggregateException { InnerException: { } ie } ? ie : ex;
            error = "Could not talk to GameModeTray: " + inner.Message;
            return null;
        }
        finally
        {
            // The server closes its end once it has answered; flushing on dispose can throw "pipe is broken" — expected, ignore.
            try { writer?.Dispose(); } catch { /* ignore */ }
            try { reader?.Dispose(); } catch { /* ignore */ }
            try { client?.Dispose(); } catch { /* ignore */ }
        }
    }

    public static void SendQuiet(string command)
    {
        try { Send(command, out _); } catch { /* ignore */ }
    }

    private static int DumpTabs(string[] args)
    {
        var store = new ConfigStore();
        var cfg = store.LoadConfig();
        string filter = args.Length > 1 ? args[1] : "";
        var rules = cfg.Apps.Where(a => string.Equals(a.BrowserKind, BrowserKinds.Firefox, StringComparison.OrdinalIgnoreCase)
                                        && (filter.Length == 0 || a.Name.Contains(filter, StringComparison.OrdinalIgnoreCase))).ToList();
        if (rules.Count == 0)
        {
            Write("No Firefox-based browsers are configured.");
            return 1;
        }

        var sb = new StringBuilder();
        foreach (var rule in rules)
        {
            string? dir = BrowserSession.FindProfileDir(rule);
            if (dir == null) continue;
            sb.AppendLine($"{rule.Name}: profile={dir} startupPage={BrowserSession.GetStartupPage(rule)}");
            var urls = BrowserSession.GetOpenTabUrls(rule, out bool truncated);
            sb.AppendLine(truncated
                ? $"  first {urls.Count} tab(s) only — more were open (capture limit {BrowserSession.MaxCapturedTabs}):"
                : $"  {urls.Count} open tab(s):");
            foreach (var url in urls) sb.AppendLine("    " + url);
        }
        if (sb.Length == 0)
        {
            Write("No browser profile was found for: " + string.Join(", ", rules.Select(r => r.Name)));
            return 1;
        }
        Write(sb.ToString().TrimEnd());
        return 0;
    }

    private static int DumpInstalled(string[] args)
    {
        string filter = args.Length > 1 ? args[1] : "";
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var apps = InstalledApps.Scan();
        sw.Stop();
        var shown = apps.Where(a => filter.Length == 0
                                    || a.Name.Contains(filter, StringComparison.OrdinalIgnoreCase)
                                    || a.ExePath.Contains(filter, StringComparison.OrdinalIgnoreCase)).ToList();
        var sb = new StringBuilder();
        sb.AppendLine($"{shown.Count} installed program(s) ({apps.Count} total) found in {sw.ElapsedMilliseconds} ms:");
        foreach (var a in shown) sb.AppendLine($"  {a.Name,-38} {a.ExePath}");
        Write(sb.ToString().TrimEnd());
        return 0;
    }

    private static void Write(string text)
    {
        try
        {
            Console.WriteLine(text);
            Console.Out.Flush();
        }
        catch { /* nothing sensible to do */ }
    }

    private const string HelpText =
        """
        GameModeTray - tray app that switches between Work mode and performance presets (modes).

        Left-click the tray icon: Work -> default mode, or any mode -> Work.
        Right-click it: switch to any mode, see RAM/VRAM stats, Settings, Start with Windows, Exit.

        Command line (talks to the running tray app):
          GameModeTray.exe gaming          Switch to the default mode (the left-click target)
          GameModeTray.exe mode <id|name>  Switch to a specific mode (see 'modes')
          GameModeTray.exe modes           List the configured modes
          GameModeTray.exe work            Reopen everything and restore the power plan
          GameModeTray.exe toggle          Toggle Work <-> default mode
          GameModeTray.exe status          Show mode, RAM, VRAM, modes and managed apps
          GameModeTray.exe scan [mode]     Show which running apps are in the way for a mode
          GameModeTray.exe settings        Open the Settings window of the running instance
          GameModeTray.exe exit            Quit the tray app
          GameModeTray.exe tabs [filter]   List tabs captured from a Firefox/Zen session
          GameModeTray.exe installed [text] List installed programs found by the app scanner
          GameModeTray.exe help            Show this help

        Files (%LOCALAPPDATA%\GameModeTray):
          config.json   modes, apps and options (edit in Settings; a preset can also be added here)
          state.json    active mode + what to reopen in Work mode
          log.txt       switch log
        """;
}

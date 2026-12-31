using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace GameModeTray;

public sealed record InstalledApp(string Name, string ExePath);

/// <summary>Scans for installed / running programs so they can be picked for a mode.</summary>
internal static class InstalledApps
{
    private static readonly Regex BadExeRx = new(
        @"(unins|uninst|update|updater|setup|install|crash|reporter|helper|telemetry|repair|service|sdxhelper|msiexec|vcredist|dxsetup|dotnet|nuget|notification|bootstrap|installer|javacpl|oemdrv|nefconw)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex BadNameRx = new(
        @"(^uninstall|^remove |update for|redistributable|runtime|sdk|documentation|language pack|visual studio installer|^driver|driver \(|python 3\.\d+ \(|pip bootstrap|tcl/tk|development libraries|core interpreter|executables \(|launcher|add to path|reset preferences|about java|module docs|language preferences|clicktorun|private browsing)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static List<InstalledApp> Scan()
    {
        var found = new Dictionary<string, InstalledApp>(StringComparer.OrdinalIgnoreCase); // exe path -> app
        string winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows).TrimEnd('\\') + "\\";

        try { ScanStartMenu(found, winDir); } catch { /* best effort */ }
        try { ScanRegistry(found, winDir); } catch { /* best effort */ }
        try { ScanRunning(found, winDir); } catch { /* best effort */ }

        // Rules match by process name, so keep only one entry per process name (the first one found).
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        return found.Values
            .Where(a => seen.Add(Path.GetFileNameWithoutExtension(a.ExePath)))
            .OrderBy(a => a.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    // ------------------------------------------------------------- Start Menu

    private static void ScanStartMenu(Dictionary<string, InstalledApp> found, string winDir)
    {
        var folders = new[]
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.StartMenu), "Programs"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu), "Programs"),
        };

        var links = new List<string>();
        foreach (var dir in folders)
        {
            if (!Directory.Exists(dir)) continue;
            try { links.AddRange(Directory.GetFiles(dir, "*.lnk", SearchOption.AllDirectories)); } catch { /* ignore */ }
        }
        if (links.Count == 0) return;

        Type? shellType = Type.GetTypeFromProgID("WScript.Shell");
        object? shell = null;
        if (shellType != null)
        {
            try { shell = Activator.CreateInstance(shellType); } catch { shell = null; }
        }

        try
        {
            foreach (var lnk in links)
            {
                try
                {
                    string name = Path.GetFileNameWithoutExtension(lnk).Trim();
                    if (name.Length == 0) continue;
                    if (name.StartsWith("Uninstall", StringComparison.OrdinalIgnoreCase) || name.StartsWith("Remove ", StringComparison.OrdinalIgnoreCase)) continue;
                    if (BadNameRx.IsMatch(name)) continue;

                    string? target = null;
                    if (shell != null && shellType != null)
                    {
                        object? sc = null;
                        try
                        {
                            sc = shellType.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell, new object[] { lnk });
                            if (sc != null)
                                target = sc.GetType().InvokeMember("TargetPath", BindingFlags.GetProperty, null, sc, null) as string;
                        }
                        finally
                        {
                            if (sc != null) Marshal.FinalReleaseComObject(sc);
                        }
                    }
                    else
                    {
                        target = FallbackLnkTarget(lnk);
                    }

                    if (string.IsNullOrWhiteSpace(target)) continue;
                    Add(found, name, target!, winDir);
                }
                catch { /* broken shortcut */ }
            }
        }
        finally
        {
            if (shell != null) Marshal.FinalReleaseComObject(shell);
        }
    }

    /// <summary>Crude fallback if WScript.Shell COM is unavailable: look for an absolute .exe path inside the .lnk.</summary>
    private static string? FallbackLnkTarget(string lnk)
    {
        try
        {
            string text = System.Text.Encoding.Default.GetString(File.ReadAllBytes(lnk));
            var m = Regex.Match(text, @"[A-Za-z]:\\[^""\x00-\x1F]+?\.exe", RegexOptions.IgnoreCase);
            return m.Success ? m.Value : null;
        }
        catch { return null; }
    }

    // --------------------------------------------------------------- registry

    private static void ScanRegistry(Dictionary<string, InstalledApp> found, string winDir)
    {
        string[] roots =
        {
            @"Software\Microsoft\Windows\CurrentVersion\Uninstall",
            @"Software\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall",
        };

        foreach (var hive in new[] { Registry.CurrentUser, Registry.LocalMachine })
        {
            foreach (var root in roots)
            {
                try
                {
                    using var baseKey = hive.OpenSubKey(root);
                    if (baseKey == null) continue;
                    foreach (var sub in baseKey.GetSubKeyNames())
                    {
                        try
                        {
                            using var key = baseKey.OpenSubKey(sub);
                            if (key == null) continue;
                            string? displayName = key.GetValue("DisplayName") as string;
                            if (string.IsNullOrWhiteSpace(displayName)) continue;
                            displayName = displayName!.Trim();
                            if (BadNameRx.IsMatch(displayName)) continue;
                            if (key.GetValue("SystemComponent") is int sc && sc == 1) continue;
                            if (key.GetValue("ParentKeyName") is string pk && pk.Length > 0) continue;

                            string? exe = ExeFromIcon(key.GetValue("DisplayIcon") as string)
                                          ?? ExeFromLocation(displayName, key.GetValue("InstallLocation") as string);
                            if (exe != null) Add(found, displayName, exe, winDir);
                        }
                        catch { /* skip broken entry */ }
                    }
                }
                catch { /* ignore */ }
            }
        }
    }

    private static string? ExeFromIcon(string? icon)
    {
        if (string.IsNullOrWhiteSpace(icon)) return null;
        string s = Environment.ExpandEnvironmentVariables(icon.Trim());
        if (s.StartsWith('"'))
        {
            int q = s.IndexOf('"', 1);
            if (q > 0) s = s[1..q];
        }
        else
        {
            int comma = s.IndexOf(',');
            if (comma > 0) s = s[..comma];
        }
        s = s.Trim().Trim('"');
        return s.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && File.Exists(s) ? s : null;
    }

    private static string? ExeFromLocation(string displayName, string? location)
    {
        if (string.IsNullOrWhiteSpace(location)) return null;
        string dir = Environment.ExpandEnvironmentVariables(location.Trim().Trim('"'));
        if (!Directory.Exists(dir)) return null;
        try
        {
            var exes = Directory.GetFiles(dir, "*.exe", SearchOption.TopDirectoryOnly)
                .Where(f => !BadExeRx.IsMatch(Path.GetFileName(f)))
                .ToList();
            if (exes.Count == 0) return null;

            string norm = Normalize(displayName);
            var match = exes.FirstOrDefault(f =>
            {
                string n = Normalize(Path.GetFileNameWithoutExtension(f));
                return n.Length >= 3 && norm.Length >= 3 && (norm.Contains(n) || n.Contains(norm));
            });
            if (match != null) return match;
            return exes.Count == 1 ? exes[0] : null;
        }
        catch { return null; }
    }

    private static string Normalize(string s) => new(s.ToLowerInvariant().Where(char.IsLetterOrDigit).ToArray());

    // ---------------------------------------------------------------- running

    private static void ScanRunning(Dictionary<string, InstalledApp> found, string winDir)
    {
        int self = Environment.ProcessId;
        foreach (var p in Process.GetProcesses())
        {
            using (p)
            {
                try
                {
                    if (p.Id <= 4 || p.Id == self || p.SessionId == 0) continue;
                    if (p.ProcessName.StartsWith("GameModeTray", StringComparison.OrdinalIgnoreCase)) continue;
                    string path = p.MainModule?.FileName ?? "";
                    if (path.Length == 0) continue;
                    Add(found, RuleFactory.FriendlyName(path), path, winDir);
                }
                catch { /* ignore */ }
            }
        }
    }

    // ------------------------------------------------------------------ helper

    private static void Add(Dictionary<string, InstalledApp> found, string name, string exePath, string winDir)
    {
        try
        {
            string path = Environment.ExpandEnvironmentVariables(exePath.Trim().Trim('"'));
            if (!path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || !File.Exists(path)) return;
            if (path.StartsWith(winDir, StringComparison.OrdinalIgnoreCase)) return;
            if (path.Contains(@"\Package Cache\", StringComparison.OrdinalIgnoreCase)) return;
            string file = Path.GetFileName(path);
            if (BadExeRx.IsMatch(file)) return;

            name = Regex.Replace(name, @"\s+", " ").Trim();
            if (name.Length == 0) return;
            if (found.ContainsKey(path)) return; // first hit wins (Start Menu names are the nicest)
            found[path] = new InstalledApp(name, path);
        }
        catch { /* ignore */ }
    }
}

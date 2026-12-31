using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace GameModeTray;

/// <summary>
/// Firefox/Zen helpers: find the profile, read browser.startup.page, capture the open tab URLs from the
/// session store (mozLz4) and back the session files up before a browser is closed.
/// </summary>
internal static class BrowserSession
{
    /// <summary>Upper bound for captured tab URLs so the command line / restore entry cannot grow without limit.</summary>
    public const int MaxCapturedTabs = 50;

    private static readonly Regex StartupPageRx = new(@"user_pref\(\s*""browser\.startup\.page""\s*,\s*(\d+)\s*\)", RegexOptions.Compiled);

    public static string? GetProfilesRoot(AppRule rule)
    {
        string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        string exe = Path.GetFileName((rule.LaunchPath ?? "").Trim().Trim('"')).ToLowerInvariant();
        if (exe.Contains("zen")) return Path.Combine(appData, "zen", "Profiles");
        if (exe.Contains("firefox") || exe.Contains("librewolf") || exe.Contains("waterfox") || exe.Contains("floorp"))
            return Path.Combine(appData, "Mozilla", "Firefox", "Profiles");

        // Unknown Firefox-based build: fall back to a Zen profile if one exists.
        string zen = Path.Combine(appData, "zen", "Profiles");
        return Directory.Exists(zen) ? zen : null;
    }

    public static string? FindProfileDir(AppRule rule)
    {
        string? root = GetProfilesRoot(rule);
        if (root == null || !Directory.Exists(root)) return null;

        string? best = null;
        DateTime bestTime = DateTime.MinValue;
        foreach (var dir in Directory.GetDirectories(root))
        {
            DateTime t = NewestActivity(dir);
            if (t > bestTime) { bestTime = t; best = dir; }
        }
        return best;
    }

    private static DateTime NewestActivity(string profileDir)
    {
        DateTime newest = DateTime.MinValue;
        foreach (var rel in new[] { "prefs.js", "sessionstore.jsonlz4", Path.Combine("sessionstore-backups", "recovery.jsonlz4"), Path.Combine("sessionstore-backups", "previous.jsonlz4") })
        {
            try
            {
                var fi = new FileInfo(Path.Combine(profileDir, rel));
                if (fi.Exists && fi.LastWriteTimeUtc > newest) newest = fi.LastWriteTimeUtc;
            }
            catch { /* ignore */ }
        }
        return newest;
    }

    /// <summary>browser.startup.page: 3 = restore previous session, 1 = home page. Zen defaults to 3, Firefox to 1.</summary>
    public static int GetStartupPage(AppRule rule)
    {
        try
        {
            string? dir = FindProfileDir(rule);
            if (dir != null)
            {
                string prefs = Path.Combine(dir, "prefs.js");
                if (File.Exists(prefs))
                {
                    foreach (var line in File.ReadLines(prefs))
                    {
                        if (!line.Contains("browser.startup.page", StringComparison.Ordinal)) continue;
                        var m = StartupPageRx.Match(line);
                        if (m.Success && int.TryParse(m.Groups[1].Value, out int page)) return page;
                    }
                }
            }
        }
        catch { /* fall through to the default */ }

        string exe = Path.GetFileName((rule.LaunchPath ?? "").Trim().Trim('"')).ToLowerInvariant();
        return exe.Contains("zen") ? 3 : 1;
    }

    /// <summary>
    /// Open tab URLs of the last/current session (capped at <see cref="MaxCapturedTabs"/>).
    /// Works while the browser runs and after a clean exit. <paramref name="truncated"/> is true when more
    /// tabs were open than could be captured.
    /// </summary>
    public static List<string> GetOpenTabUrls(AppRule rule, out bool truncated)
    {
        truncated = false;
        var urls = new List<string>();
        try
        {
            string? dir = FindProfileDir(rule);
            if (dir == null) return urls;

            string[] candidates =
            {
                Path.Combine(dir, "sessionstore.jsonlz4"),
                Path.Combine(dir, "sessionstore-backups", "recovery.jsonlz4"),
                Path.Combine(dir, "sessionstore-backups", "recovery.baklz4"),
                Path.Combine(dir, "sessionstore-backups", "previous.jsonlz4"),
            };

            foreach (var file in candidates)
            {
                if (!File.Exists(file)) continue;
                var tabs = ParseSessionTabs(File.ReadAllBytes(file), out truncated);
                if (tabs.Count > 0) return tabs;
            }
        }
        catch { /* ignore — capturing tabs is best effort */ }
        return urls;
    }

    public static List<string> ParseSessionTabs(byte[] raw, out bool truncated)
    {
        truncated = false;
        var result = new List<string>();
        byte[] json = MozLz4Decompress(raw);
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("windows", out var windows) || windows.ValueKind != JsonValueKind.Array)
            return result;

        foreach (var win in windows.EnumerateArray())
        {
            if (!win.TryGetProperty("tabs", out var tabs) || tabs.ValueKind != JsonValueKind.Array) continue;
            foreach (var tab in tabs.EnumerateArray())
            {
                if (!tab.TryGetProperty("entries", out var entries) || entries.ValueKind != JsonValueKind.Array) continue;
                string? url = null;
                foreach (var entry in entries.EnumerateArray())
                {
                    if (entry.TryGetProperty("url", out var u) && u.ValueKind == JsonValueKind.String)
                        url = u.GetString();
                }
                if (url == null) continue;
                if (!IsInterestingUrl(url)) continue;
                if (result.Contains(url, StringComparer.Ordinal)) continue;
                if (result.Count >= MaxCapturedTabs)
                {
                    truncated = true; // there is at least one more tab than we keep
                    return result;
                }
                result.Add(url);
            }
        }
        return result;
    }

    private static bool IsInterestingUrl(string url)
    {
        if (string.IsNullOrWhiteSpace(url)) return false;
        string lower = url.ToLowerInvariant();
        if (lower.StartsWith("about:") || lower.StartsWith("chrome:") || lower.StartsWith("resource:")
            || lower.StartsWith("data:") || lower.StartsWith("javascript:") || lower.StartsWith("blob:")
            || lower.StartsWith("wyciwyg:") || lower.StartsWith("view-source:"))
            return false;
        return true;
    }

    /// <summary>Decompresses Firefox's "mozLz40\0" container (4-byte size + raw LZ4 block). Plain JSON passes through.</summary>
    public static byte[] MozLz4Decompress(byte[] data)
    {
        if (data.Length < 12 || data[0] != (byte)'m' || data[1] != (byte)'o' || data[2] != (byte)'z' || data[3] != (byte)'L'
            || data[4] != (byte)'z' || data[5] != (byte)'4' || data[6] != (byte)'0' || data[7] != 0)
            return data;

        int outLen = (int)BitConverter.ToUInt32(data, 8);
        var output = new byte[outLen];
        int src = 12, dst = 0, n = data.Length;

        while (src < n && dst < outLen)
        {
            int token = data[src++];
            int litLen = token >> 4;
            if (litLen == 15)
            {
                int b;
                do
                {
                    if (src >= n) throw new InvalidDataException("Truncated LZ4 literals");
                    b = data[src++];
                    litLen += b;
                } while (b == 255);
            }
            if (litLen > 0)
            {
                if (src + litLen > n || dst + litLen > outLen) throw new InvalidDataException("LZ4 literal overflow");
                Buffer.BlockCopy(data, src, output, dst, litLen);
                src += litLen;
                dst += litLen;
            }
            if (src >= n || dst >= outLen) break;

            if (src + 2 > n) throw new InvalidDataException("Truncated LZ4 offset");
            int offset = data[src] | (data[src + 1] << 8);
            src += 2;
            if (offset == 0 || offset > dst) throw new InvalidDataException("Bad LZ4 offset");

            int matchLen = token & 15;
            if (matchLen == 15)
            {
                int b;
                do
                {
                    if (src >= n) throw new InvalidDataException("Truncated LZ4 match");
                    b = data[src++];
                    matchLen += b;
                } while (b == 255);
            }
            matchLen += 4;
            for (int i = 0; i < matchLen && dst < outLen; i++)
            {
                output[dst] = output[dst - offset];
                dst++;
            }
        }

        if (dst != outLen) Array.Resize(ref output, dst);
        return output;
    }

    /// <summary>Copies the session files to the app's data folder before the browser is closed.</summary>
    public static void BackupSession(AppRule rule, string backupDir)
    {
        try
        {
            string? dir = FindProfileDir(rule);
            if (dir == null) return;
            Directory.CreateDirectory(backupDir);

            string[] files =
            {
                Path.Combine(dir, "sessionstore.jsonlz4"),
                Path.Combine(dir, "sessionstore-backups", "recovery.jsonlz4"),
                Path.Combine(dir, "sessionstore-backups", "recovery.baklz4"),
            };
            foreach (var f in files)
            {
                if (!File.Exists(f)) continue;
                string target = Path.Combine(backupDir, Path.GetFileName(f));
                try { File.Copy(f, target, overwrite: true); } catch { /* file may be locked */ }
            }
            File.WriteAllText(Path.Combine(backupDir, "backup.txt"),
                $"{rule.Name} session backup{Environment.NewLine}{DateTime.Now:yyyy-MM-dd HH:mm:ss}{Environment.NewLine}Profile: {dir}{Environment.NewLine}", Encoding.UTF8);
        }
        catch { /* best effort */ }
    }
}

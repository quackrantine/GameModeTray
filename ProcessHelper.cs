using System.Diagnostics;
using System.Runtime.InteropServices;

namespace GameModeTray;

internal static class ProcessHelper
{
    private static readonly HashSet<string> SkipTrimNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Idle", "System", "Registry", "Memory Compression", "Secure System", "vmmem", "vmmemWSL", "SystemSettings",
    };

    /// <summary>Returns live Process objects whose name matches one of <paramref name="processNames"/>.</summary>
    public static List<Process> FindProcesses(IEnumerable<string> processNames)
    {
        var names = new HashSet<string>(processNames.Where(n => !string.IsNullOrWhiteSpace(n)).Select(CleanName), StringComparer.OrdinalIgnoreCase);
        var result = new List<Process>();
        if (names.Count == 0) return result;

        foreach (var p in Process.GetProcesses())
        {
            bool match;
            try { match = names.Contains(p.ProcessName); }
            catch { match = false; }

            if (match) result.Add(p);
            else p.Dispose();
        }
        return result;
    }

    /// <summary>Accepts "zen" as well as "zen.exe".</summary>
    public static string CleanName(string name)
    {
        name = name.Trim();
        if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) name = name[..^4];
        return name;
    }

    public static int CountRunning(IEnumerable<string> processNames)
    {
        var list = FindProcesses(processNames);
        int count = list.Count;
        foreach (var p in list) p.Dispose();
        return count;
    }

    private static Dictionary<int, int> GetParentMap()
    {
        var map = new Dictionary<int, int>();
        IntPtr snap = NativeMethods.CreateToolhelp32Snapshot(NativeMethods.TH32CS_SNAPPROCESS, 0);
        if (snap == IntPtr.Zero || snap == new IntPtr(-1)) return map;
        try
        {
            var entry = new NativeMethods.PROCESSENTRY32W { dwSize = (uint)Marshal.SizeOf<NativeMethods.PROCESSENTRY32W>() };
            if (NativeMethods.Process32FirstW(snap, ref entry))
            {
                do
                {
                    map[(int)entry.th32ProcessID] = (int)entry.th32ParentProcessID;
                    entry.dwSize = (uint)Marshal.SizeOf<NativeMethods.PROCESSENTRY32W>();
                }
                while (NativeMethods.Process32NextW(snap, ref entry));
            }
        }
        finally
        {
            NativeMethods.CloseHandle(snap);
        }
        return map;
    }

    /// <summary>
    /// Closes every process matching <paramref name="processNames"/>.
    /// Returns -1 when nothing was running, 0 when everything closed, or the number of processes still alive.
    /// "graceful" asks visible windows to close and waits — it never force-kills.
    /// "graceful-kill" asks windows to close, waits up to the grace period, then terminates whatever is left.
    /// "kill" terminates the process trees immediately.
    /// </summary>
    public static int CloseProcesses(IReadOnlyList<string> processNames, string closeMethod, int gracefulTimeoutMs)
    {
        var procs = FindProcesses(processNames);
        if (procs.Count == 0) return -1;

        try
        {
            var pids = procs.Select(p => p.Id).ToHashSet();
            var parentMap = GetParentMap();
            var roots = procs.Where(p => !(parentMap.TryGetValue(p.Id, out int ppid) && pids.Contains(ppid))).ToList();
            if (roots.Count == 0) roots = procs.ToList();

            bool killFirst = string.Equals(closeMethod, CloseMethods.Kill, StringComparison.OrdinalIgnoreCase);
            if (killFirst) return KillAll(procs, roots, processNames);

            int posted = PostCloseToWindows(pids);
            bool thenKill = string.Equals(closeMethod, CloseMethods.GracefulThenKill, StringComparison.OrdinalIgnoreCase);
            // No visible window to ask (e.g. a tray-only app): don't sit out the grace period, nothing will answer WM_CLOSE.
            if (thenKill && posted == 0) return KillAll(procs, roots, processNames);

            int remaining = WaitUntilGone(processNames, gracefulTimeoutMs);
            if (remaining == 0 || !thenKill) return remaining;

            // Graceful-then-kill: the grace period is over and something is still running -> force-close it now.
            return KillAll(procs, roots, processNames);
        }
        finally
        {
            foreach (var p in procs) p.Dispose();
        }
    }

    private static int KillAll(List<Process> procs, List<Process> roots, IReadOnlyList<string> processNames)
    {
        foreach (var r in roots) KillTree(r);
        // Children whose parent already died are not reached by Kill(entireProcessTree) in every case.
        foreach (var p in procs)
        {
            try { if (!p.HasExited) p.Kill(); } catch { /* best effort */ }
        }
        int remaining = WaitUntilGone(processNames, 1800);
        if (remaining == 0) return 0;

        // A process that (re)spawned while we were killing was not in the snapshot -> second pass.
        var fresh = FindProcesses(processNames);
        try
        {
            foreach (var p in fresh) KillTree(p);
        }
        finally
        {
            foreach (var p in fresh) p.Dispose();
        }
        return WaitUntilGone(processNames, 1200);
    }

    private static int WaitUntilGone(IEnumerable<string> processNames, int timeoutMs)
    {
        var names = processNames.ToList();
        long deadline = Environment.TickCount64 + timeoutMs;
        while (true)
        {
            int remaining = CountRunning(names);
            if (remaining == 0) return 0;
            if (Environment.TickCount64 >= deadline) return remaining;
            Thread.Sleep(120);
        }
    }

    private static void KillTree(Process p)
    {
        try
        {
            if (p.HasExited) return;
            p.Kill(entireProcessTree: true);
        }
        catch
        {
            try { if (!p.HasExited) p.Kill(); } catch { /* best effort */ }
        }
    }

    /// <summary>Posts WM_CLOSE to every visible top-level window of the given processes; returns how many windows were asked.</summary>
    private static int PostCloseToWindows(HashSet<int> pids)
    {
        int posted = 0;
        NativeMethods.EnumWindows((hWnd, _) =>
        {
            NativeMethods.GetWindowThreadProcessId(hWnd, out uint pid);
            if (pids.Contains((int)pid) && NativeMethods.IsWindowVisible(hWnd))
            {
                NativeMethods.PostMessage(hWnd, NativeMethods.WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
                posted++;
            }
            return true;
        }, IntPtr.Zero);
        return posted;
    }

    /// <summary>Starts an application the normal (non-elevated, shell) way. Throws when the exe is missing.</summary>
    public static void Launch(string exePath, string args)
    {
        var path = Environment.ExpandEnvironmentVariables((exePath ?? "").Trim().Trim('"'));
        if (path.Length == 0) throw new ArgumentException("No launch path configured.");
        if (!File.Exists(path)) throw new FileNotFoundException("Program not found: " + path, path);

        var psi = new ProcessStartInfo
        {
            FileName = path,
            Arguments = args ?? "",
            WorkingDirectory = Path.GetDirectoryName(path) ?? "",
            UseShellExecute = true,
        };
        Process.Start(psi);
    }

    /// <summary>Asks Windows to trim the working set of every accessible process of the current user.</summary>
    public static int TrimWorkingSets()
    {
        int trimmed = 0;
        int self = Environment.ProcessId;
        foreach (var p in Process.GetProcesses())
        {
            using (p)
            {
                try
                {
                    if (p.Id <= 4 || p.Id == self) continue;
                    if (SkipTrimNames.Contains(p.ProcessName)) continue;
                    IntPtr h = NativeMethods.OpenProcess(NativeMethods.PROCESS_SET_QUOTA | NativeMethods.PROCESS_QUERY_LIMITED_INFORMATION, false, p.Id);
                    if (h == IntPtr.Zero) h = NativeMethods.OpenProcess(NativeMethods.PROCESS_SET_QUOTA, false, p.Id);
                    if (h == IntPtr.Zero) continue;
                    try
                    {
                        if (NativeMethods.SetProcessWorkingSetSize(h, new IntPtr(-1), new IntPtr(-1))) trimmed++;
                    }
                    finally
                    {
                        NativeMethods.CloseHandle(h);
                    }
                }
                catch { /* process vanished or is protected */ }
            }
        }
        return trimmed;
    }

}

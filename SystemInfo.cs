using System.Globalization;
using System.Runtime.InteropServices;

namespace GameModeTray;

public readonly record struct MemoryInfo(ulong TotalPhys, ulong AvailPhys)
{
    public double AvailGB => AvailPhys / 1073741824.0;
    public double TotalGB => TotalPhys / 1073741824.0;
    public double UsedGB => (TotalPhys - AvailPhys) / 1073741824.0;
}

public readonly record struct VramInfo(int UsedMb, int TotalMb)
{
    public double UsedGB => UsedMb / 1024.0;
    public double TotalGB => TotalMb / 1024.0;
}

internal static class SystemInfo
{
    private static readonly object VramLock = new();
    private static VramInfo? _vramCache;
    private static DateTime _vramAtUtc = DateTime.MinValue;
    private static bool _smiResolved;
    private static string? _smiPath;

    public static MemoryInfo GetMemory()
    {
        var status = new NativeMethods.MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<NativeMethods.MEMORYSTATUSEX>() };
        if (NativeMethods.GlobalMemoryStatusEx(ref status))
            return new MemoryInfo(status.ullTotalPhys, status.ullAvailPhys);
        return new MemoryInfo(0, 0);
    }

    /// <summary>GPU memory usage via nvidia-smi (cached for a few seconds). Returns null when unavailable.</summary>
    public static VramInfo? QueryVram(bool force = false)
    {
        lock (VramLock)
        {
            if (!force && DateTime.UtcNow - _vramAtUtc < TimeSpan.FromSeconds(5))
                return _vramCache;

            if (!_smiResolved)
            {
                _smiResolved = true;
                var candidate = Path.Combine(Environment.SystemDirectory, "nvidia-smi.exe");
                if (File.Exists(candidate)) _smiPath = candidate;
            }

            _vramAtUtc = DateTime.UtcNow;
            if (_smiPath == null)
            {
                _vramCache = null;
                return null;
            }

            var (exit, stdout, _) = Proc.RunCapture(_smiPath, "--query-gpu=memory.used,memory.total --format=csv,noheader,nounits", 2500);
            if (exit == 0)
            {
                var line = stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault();
                if (line != null)
                {
                    var parts = line.Split(',', StringSplitOptions.TrimEntries);
                    if (parts.Length >= 2
                        && int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int used)
                        && int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int total)
                        && total > 0)
                    {
                        _vramCache = new VramInfo(used, total);
                        return _vramCache;
                    }
                }
            }
            _vramCache = null;
            return null;
        }
    }
}

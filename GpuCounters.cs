using System.Runtime.InteropServices;

namespace GameModeTray;

internal readonly record struct GpuProcessSample(int Pid, long DedicatedBytes, double UtilizationPercent);

/// <summary>
/// Per-process GPU usage from the Windows PDH counters "GPU Process Memory" (dedicated VRAM)
/// and "GPU Engine" (utilization). Works for any WDDM 2.x GPU, no vendor SDK needed.
/// </summary>
internal static class GpuCounters
{
    private const uint PDH_FMT_DOUBLE = 0x00000200;
    private const uint PDH_FMT_NOCAP100 = 0x00008000;
    private const uint PDH_MORE_DATA = 0x800007D2;

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhOpenQueryW(string? dataSource, IntPtr userData, out IntPtr query);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhAddEnglishCounterW(IntPtr query, string fullCounterPath, IntPtr userData, out IntPtr counter);

    [DllImport("pdh.dll")]
    private static extern uint PdhCollectQueryData(IntPtr query);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhGetFormattedCounterArrayW(IntPtr counter, uint format, ref uint bufferSize, ref uint itemCount, IntPtr itemBuffer);

    [DllImport("pdh.dll")]
    private static extern uint PdhCloseQuery(IntPtr query);

    /// <summary>Returns per-PID GPU usage, or null when the GPU counters are unavailable.</summary>
    public static Dictionary<int, GpuProcessSample>? Query(int sampleDelayMs = 600)
    {
        if (IntPtr.Size != 8) return null; // the item layout used below assumes 64-bit pointers

        IntPtr query = IntPtr.Zero;
        try
        {
            if (PdhOpenQueryW(null, IntPtr.Zero, out query) != 0) return null;

            uint stMem = PdhAddEnglishCounterW(query, @"\GPU Process Memory(*)\Dedicated Usage", IntPtr.Zero, out IntPtr memCounter);
            uint stUtil = PdhAddEnglishCounterW(query, @"\GPU Engine(*)\Utilization Percentage", IntPtr.Zero, out IntPtr utilCounter);
            if (stMem != 0 && stUtil != 0) return null; // no GPU counters on this system

            if (PdhCollectQueryData(query) != 0) return null;
            Thread.Sleep(Math.Max(50, sampleDelayMs));
            if (PdhCollectQueryData(query) != 0) return null;

            var result = new Dictionary<int, GpuProcessSample>();
            if (stMem == 0)
            {
                foreach (var (name, value) in ReadArray(memCounter, PDH_FMT_DOUBLE))
                {
                    int pid = ParsePid(name);
                    if (pid <= 0) continue;
                    result.TryGetValue(pid, out var s);
                    result[pid] = new GpuProcessSample(pid, (long)Math.Max(0, value), s.UtilizationPercent);
                }
            }
            if (stUtil == 0)
            {
                foreach (var (name, value) in ReadArray(utilCounter, PDH_FMT_DOUBLE | PDH_FMT_NOCAP100))
                {
                    int pid = ParsePid(name);
                    if (pid <= 0) continue;
                    result.TryGetValue(pid, out var s);
                    result[pid] = new GpuProcessSample(pid, s.DedicatedBytes, s.UtilizationPercent + Math.Max(0, value));
                }
            }
            return result;
        }
        catch
        {
            return null;
        }
        finally
        {
            if (query != IntPtr.Zero) PdhCloseQuery(query);
        }
    }

    private static int ParsePid(string instanceName)
    {
        // Instance names look like "pid_1234_luid_0x00000000_0x0000C5A9_phys_0_eng_0_engtype_3D".
        const string prefix = "pid_";
        if (!instanceName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return -1;
        int end = instanceName.IndexOf('_', prefix.Length);
        if (end < 0) return -1;
        return int.TryParse(instanceName.AsSpan(prefix.Length, end - prefix.Length), out int pid) ? pid : -1;
    }

    private static List<(string Name, double Value)> ReadArray(IntPtr counter, uint format)
    {
        var list = new List<(string, double)>();
        uint size = 0, count = 0;
        uint status = PdhGetFormattedCounterArrayW(counter, format, ref size, ref count, IntPtr.Zero);
        if (status != PDH_MORE_DATA || size == 0 || count == 0) return list;

        // A little extra padding so reading the union as an aligned 8-byte double is always in bounds.
        IntPtr buffer = Marshal.AllocHGlobal((int)size + 16);
        try
        {
            status = PdhGetFormattedCounterArrayW(counter, format, ref size, ref count, buffer);
            if (status != 0) return list;

            const int itemSize = 24;   // x64: LPWSTR(8) + CStatus(4) + padding(4) + double(8)
            const int valueOffset = 16;
            for (int i = 0; i < count; i++)
            {
                IntPtr item = buffer + i * itemSize;
                IntPtr namePtr = Marshal.ReadIntPtr(item);
                if (namePtr == IntPtr.Zero) continue;
                string? name = Marshal.PtrToStringUni(namePtr);
                if (name == null) continue;

                uint cstatus = (uint)Marshal.ReadInt32(item + 8);
                if (cstatus > 1) continue; // 0 = valid data, 1 = new data

                double value = BitConverter.Int64BitsToDouble(Marshal.ReadInt64(item + valueOffset));
                if (double.IsNaN(value) || double.IsInfinity(value)) continue;
                list.Add((name, value));
            }
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
        return list;
    }
}

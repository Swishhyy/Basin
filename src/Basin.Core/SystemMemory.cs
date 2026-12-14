using System.Runtime.InteropServices;

namespace Basin;

public static class SystemMemory
{
    [StructLayout(LayoutKind.Sequential)]
    struct MemoryInfo
    {
        public uint length, load;
        public ulong TotalPhysicalMemory, AvailablePhysicalMemory, pageTotal, pageFree, virtualTotal, virtualFree, extended;
    }
    [DllImport("kernel32.dll")]
    static extern bool GlobalMemoryStatusEx(ref MemoryInfo info);

    /// <summary>Physical RAM in bytes, or null when this OS has no supported probe.</summary>
    public static (ulong Total, ulong Available)? Read()
    {
        if (OperatingSystem.IsWindows())
        {
            var info = new MemoryInfo { length = (uint)Marshal.SizeOf<MemoryInfo>() };
            return GlobalMemoryStatusEx(ref info) ? (info.TotalPhysicalMemory, info.AvailablePhysicalMemory) : null;
        }
        if (OperatingSystem.IsLinux())
        {
            try { return ParseMeminfo(File.ReadAllText("/proc/meminfo")); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
        }
        return null;
    }

    public static (ulong Total, ulong Available)? ParseMeminfo(string text)
    {
        ulong? total = null, available = null;
        foreach (var line in text.Split('\n'))
        {
            var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2 || !ulong.TryParse(parts[1], out ulong kib)) continue;
            if (parts[0] == "MemTotal:") total = kib * 1024;
            else if (parts[0] == "MemAvailable:") available = kib * 1024;
        }
        return total is ulong t && available is ulong a ? (t, a) : null;
    }
}

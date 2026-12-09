using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Bonomi.BIM.Agent.Metrics;

/// <summary>Amostra de GetSystemTimes (o tempo de kernel inclui o tempo ocioso).</summary>
public readonly record struct WindowsCpuSample(ulong Idle, ulong Kernel, ulong User)
{
    public static double CpuPercent(WindowsCpuSample previous, WindowsCpuSample current)
    {
        var total = (current.Kernel - previous.Kernel) + (current.User - previous.User);
        if (total == 0) return 0;
        var idle = current.Idle - previous.Idle;
        return Math.Round(100.0 * (total - idle) / total, 2);
    }

    public static double MemoryPercent(ulong totalBytes, ulong availableBytes)
        => totalBytes == 0 ? 0 : Math.Round(100.0 * (totalBytes - availableBytes) / totalBytes, 2);
}

[SupportedOSPlatform("windows")]
internal static partial class WindowsNative
{
    [StructLayout(LayoutKind.Sequential)]
    private struct FileTime { public uint Low; public uint High; public readonly ulong Value => ((ulong)High << 32) | Low; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatusEx
    {
        public uint Length, MemoryLoad;
        public ulong TotalPhys, AvailPhys, TotalPageFile, AvailPageFile, TotalVirtual, AvailVirtual, AvailExtendedVirtual;
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetSystemTimes(out FileTime idle, out FileTime kernel, out FileTime user);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GlobalMemoryStatusEx(ref MemoryStatusEx status);

    public static WindowsCpuSample ReadCpu()
        => GetSystemTimes(out var i, out var k, out var u) ? new WindowsCpuSample(i.Value, k.Value, u.Value) : default;

    public static (ulong Total, ulong Available) ReadMemory()
    {
        var s = new MemoryStatusEx { Length = (uint)Marshal.SizeOf<MemoryStatusEx>() };
        return GlobalMemoryStatusEx(ref s) ? (s.TotalPhys, s.AvailPhys) : (0, 0);
    }
}

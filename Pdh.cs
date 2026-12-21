using System.Runtime.InteropServices;

namespace CpuRamMonitor;

/// <summary>
/// Счётчики производительности Windows (PDH). Используются только системные
/// pdh.dll, поэтому внешние пакеты не нужны.
/// </summary>
internal static class Pdh
{
    public const uint FMT_DOUBLE = 0x00000200;
    public const uint MORE_DATA = 0x800007D2;

    [StructLayout(LayoutKind.Sequential)]
    public struct PDH_FMT_COUNTERVALUE
    {
        public uint CStatus;
        public double DoubleValue;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct PDH_FMT_COUNTERVALUE_ITEM_W
    {
        public IntPtr szName;
        public PDH_FMT_COUNTERVALUE FmtValue;
    }

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    public static extern uint PdhOpenQuery(string? dataSource, IntPtr userData, out IntPtr query);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    public static extern uint PdhAddEnglishCounter(IntPtr query, string fullPath, IntPtr userData, out IntPtr counter);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    public static extern uint PdhExpandWildCardPath(
        string? dataSource,
        string wildCardPath,
        IntPtr buffer,
        ref uint bufferLength,
        uint flags);

    [DllImport("pdh.dll")]
    public static extern uint PdhRemoveCounter(IntPtr counter);

    [DllImport("pdh.dll")]
    public static extern uint PdhCollectQueryData(IntPtr query);

    [DllImport("pdh.dll")]
    public static extern uint PdhGetFormattedCounterValue(IntPtr counter, uint format, out uint type, out PDH_FMT_COUNTERVALUE value);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    public static extern uint PdhGetFormattedCounterArray(IntPtr counter, uint format, ref uint bufferSize, out uint itemCount, IntPtr buffer);

    [DllImport("pdh.dll")]
    public static extern uint PdhCloseQuery(IntPtr query);

    /// <summary>PDH_CSTATUS_VALID_DATA (0) и PDH_CSTATUS_NEW_DATA (1) — оба валидны.</summary>
    public static bool IsValidStatus(uint status) => status is 0 or 1;
}

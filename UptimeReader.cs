using System.Runtime.InteropServices;

namespace CpuRamMonitor;

/// <summary>Время работы системы и момент её запуска.</summary>
public readonly record struct UptimeInfo(TimeSpan Uptime, DateTime BootTime);

/// <summary>
/// Аптайм через GetTickCount64: в отличие от Environment.TickCount он
/// не переполняется через 24,9 дня и поддерживается начиная с Windows Vista.
/// </summary>
public static class UptimeReader
{
    [DllImport("kernel32.dll")]
    private static extern ulong GetTickCount64();

    public static UptimeInfo Read()
    {
        ulong milliseconds;
        try
        {
            milliseconds = GetTickCount64();
        }
        catch
        {
            milliseconds = 0;
        }

        TimeSpan uptime = TimeSpan.FromMilliseconds(milliseconds);
        return new UptimeInfo(uptime, DateTime.Now - uptime);
    }
}

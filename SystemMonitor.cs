using System.Runtime.InteropServices;

namespace CpuRamMonitor;

public readonly record struct MemoryInfo(double Percent, ulong UsedBytes, ulong TotalBytes);

public readonly record struct NetworkInfo(bool Available, double DownBytesPerSecond, double UpBytesPerSecond);

public readonly record struct Sample(
    double? CpuPercent,
    double? CpuPerformance,
    MemoryInfo Memory,
    double? DiskPercent,
    IReadOnlyDictionary<int, double>? DiskBusy,
    NetworkInfo Network,
    IReadOnlyList<TemperatureZone> Temperatures);

/// <summary>
/// Считывает загрузку процессора, оперативной памяти, диска и скорость сети
/// напрямую через Win32 API, без внешних зависимостей.
/// </summary>
public sealed class SystemMonitor : IDisposable
{
    private readonly PerformanceCounters _perf = new();
    private readonly TemperatureMonitor _temperatures = new();
    private ulong _prevIdle;
    private ulong _prevKernel;
    private ulong _prevUser;
    private bool _hasBaseline;

    /// <summary>Значения за один тик. Первый вызов не содержит загрузки CPU.</summary>
    public Sample Sample()
    {
        double? cpu = GetCpuUsagePercent();
        MemoryInfo memory = GetMemory();

        bool refreshed = _perf.Refresh();
        double? disk = refreshed ? _perf.GetDiskBusyPercent() : null;
        IReadOnlyDictionary<int, double>? diskBusy = refreshed ? _perf.GetDiskBusyByIndex() : null;

        NetworkInfo network = refreshed && _perf.NetworkAvailable
            ? CreateNetworkInfo()
            : new NetworkInfo(false, 0, 0);

        double? cpuPerformance = refreshed ? _perf.GetProcessorPerformancePercent() : null;

        IReadOnlyList<TemperatureZone> temperatures = _temperatures.Read();

        return new Sample(cpu, cpuPerformance, memory, disk, diskBusy, network, temperatures);
    }

    private NetworkInfo CreateNetworkInfo()
    {
        (double down, double up) = _perf.GetNetworkRates();
        return new NetworkInfo(true, down, up);
    }

    /// <summary>
    /// Загрузка CPU в процентах. Первый вызов только запоминает базовые значения
    /// и возвращает null.
    /// </summary>
    private double? GetCpuUsagePercent()
    {
        if (!NativeMethods.GetSystemTimes(out NativeMethods.FILETIME idle,
                                          out NativeMethods.FILETIME kernel,
                                          out NativeMethods.FILETIME user))
        {
            return null;
        }

        ulong i = idle.ToUInt64();
        ulong k = kernel.ToUInt64();
        ulong u = user.ToUInt64();

        if (!_hasBaseline)
        {
            _prevIdle = i;
            _prevKernel = k;
            _prevUser = u;
            _hasBaseline = true;
            return null;
        }

        ulong idleDelta = i - _prevIdle;
        ulong kernelDelta = k - _prevKernel;   // включает время простоя
        ulong userDelta = u - _prevUser;

        _prevIdle = i;
        _prevKernel = k;
        _prevUser = u;

        ulong total = kernelDelta + userDelta;
        if (total == 0)
        {
            return 0;
        }

        ulong busy = total > idleDelta ? total - idleDelta : 0;
        return Math.Min(busy * 100.0 / total, 100);
    }

    private static MemoryInfo GetMemory()
    {
        var status = new NativeMethods.MEMORYSTATUSEX
        {
            dwLength = (uint)Marshal.SizeOf<NativeMethods.MEMORYSTATUSEX>(),
        };

        if (!NativeMethods.GlobalMemoryStatusEx(ref status) || status.ullTotalPhys == 0)
        {
            return new MemoryInfo(0, 0, 0);
        }

        ulong total = status.ullTotalPhys;
        ulong used = total - status.ullAvailPhys;
        return new MemoryInfo(used * 100.0 / total, used, total);
    }

    public void Dispose()
    {
        _perf.Dispose();
        _temperatures.Dispose();
    }

    private static class NativeMethods
    {
        [StructLayout(LayoutKind.Sequential)]
        public struct FILETIME
        {
            public uint Low;
            public uint High;

            public readonly ulong ToUInt64() => ((ulong)High << 32) | Low;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct MEMORYSTATUSEX
        {
            public uint dwLength;
            public uint dwMemoryLoad;
            public ulong ullTotalPhys;
            public ulong ullAvailPhys;
            public ulong ullTotalPageFile;
            public ulong ullAvailPageFile;
            public ulong ullTotalVirtual;
            public ulong ullAvailVirtual;
            public ulong ullAvailExtendedVirtual;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GetSystemTimes(out FILETIME idleTime,
                                                 out FILETIME kernelTime,
                                                 out FILETIME userTime);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX buffer);
    }
}

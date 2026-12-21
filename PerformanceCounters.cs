using System.Runtime.InteropServices;

namespace CpuRamMonitor;

/// <summary>
/// Счётчики производительности Windows (PDH): загрузка диска и скорость сети.
/// Используются только системные pdh.dll, поэтому внешние пакеты не нужны.
/// </summary>
internal sealed class PerformanceCounters : IDisposable
{
    private IntPtr _query;
    private IntPtr _disk;
    private IntPtr _diskArray;
    private IntPtr _cpuPerf;
    private IntPtr _netIn;
    private IntPtr _netOut;
    private bool _disposed;

    public bool DiskAvailable => _disk != IntPtr.Zero;

    public bool NetworkAvailable => _netIn != IntPtr.Zero || _netOut != IntPtr.Zero;

    public PerformanceCounters()
    {
        if (Pdh.PdhOpenQuery(null, IntPtr.Zero, out _query) != 0)
        {
            _query = IntPtr.Zero;
            return;
        }

        string[] diskPaths =
        {
            @"\PhysicalDisk(_Total)\% Disk Time",
            @"\LogicalDisk(_Total)\% Disk Time",
        };

        foreach (string path in diskPaths)
        {
            if (Pdh.PdhAddEnglishCounter(_query, path, IntPtr.Zero, out _disk) == 0)
            {
                break;
            }
        }

        // Отдельные счётчики для каждого физического диска: нужны, когда
        // накопителей несколько и загрузку показываем построчно.
        if (Pdh.PdhAddEnglishCounter(
                _query,
                @"\PhysicalDisk(*)\% Disk Time",
                IntPtr.Zero,
                out _diskArray) != 0)
        {
            _diskArray = IntPtr.Zero;
        }

        // Текущая частота: 100% — номинальная частота, меньше — энергосбережение,
        // больше — турбо-режим. Есть во всех поддерживаемых Windows (Vista+).
        if (Pdh.PdhAddEnglishCounter(
                _query,
                @"\Processor Information(_Total)\% Processor Performance",
                IntPtr.Zero,
                out _cpuPerf) != 0)
        {
            _cpuPerf = IntPtr.Zero;
        }

        if (Pdh.PdhAddEnglishCounter(_query, @"\Network Interface(*)\Bytes Received/sec", IntPtr.Zero, out _netIn) != 0)
        {
            _netIn = IntPtr.Zero;
        }

        if (Pdh.PdhAddEnglishCounter(_query, @"\Network Interface(*)\Bytes Sent/sec", IntPtr.Zero, out _netOut) != 0)
        {
            _netOut = IntPtr.Zero;
        }

        // Первый сбор данных нужен, чтобы PDH мог посчитать скорость.
        Pdh.PdhCollectQueryData(_query);
    }

    /// <summary>Обновляет все счётчики. Вызывать один раз за тик.</summary>
    public bool Refresh() => _query != IntPtr.Zero && Pdh.PdhCollectQueryData(_query) == 0;

    public double? GetDiskBusyPercent()
    {
        if (_disk == IntPtr.Zero)
        {
            return null;
        }

        if (Pdh.PdhGetFormattedCounterValue(_disk, Pdh.FMT_DOUBLE, out _, out Pdh.PDH_FMT_COUNTERVALUE value) != 0)
        {
            return null;
        }

        if (!Pdh.IsValidStatus(value.CStatus))
        {
            return null;
        }

        double percent = value.DoubleValue;
        bool finite = !double.IsNaN(percent) && !double.IsInfinity(percent);
        return finite ? Math.Min(Math.Max(percent, 0), 100) : null;
    }

    /// <summary>
    /// Производительность процессора в процентах от номинальной частоты:
    /// 50 — вдвое ниже номинала, 120 — турбо-режим.
    /// </summary>
    public double? GetProcessorPerformancePercent()
    {
        if (_cpuPerf == IntPtr.Zero)
        {
            return null;
        }

        if (Pdh.PdhGetFormattedCounterValue(_cpuPerf, Pdh.FMT_DOUBLE, out _, out Pdh.PDH_FMT_COUNTERVALUE value) != 0)
        {
            return null;
        }

        if (!Pdh.IsValidStatus(value.CStatus))
        {
            return null;
        }

        double percent = value.DoubleValue;
        bool finite = !double.IsNaN(percent) && !double.IsInfinity(percent);

        // Ниже 5% и выше 400% — заведомо мусорные значения счётчика.
        return finite && percent > 5 && percent < 400 ? percent : null;
    }

    /// <summary>
    /// Загрузка каждого физического диска: номер диска → процент времени активности.
    /// Экземпляры счётчика называются «0 C:», «1 D:»; «_Total» пропускается.
    /// </summary>
    public IReadOnlyDictionary<int, double>? GetDiskBusyByIndex()
    {
        if (_diskArray == IntPtr.Zero)
        {
            return null;
        }

        uint size = 0;
        uint status = Pdh.PdhGetFormattedCounterArray(
            _diskArray,
            Pdh.FMT_DOUBLE,
            ref size,
            out uint count,
            IntPtr.Zero);

        if (status != Pdh.MORE_DATA || size == 0)
        {
            return null;
        }

        IntPtr buffer = Marshal.AllocHGlobal((int)size);
        try
        {
            status = Pdh.PdhGetFormattedCounterArray(
                _diskArray,
                Pdh.FMT_DOUBLE,
                ref size,
                out count,
                buffer);

            if (status != 0)
            {
                return null;
            }

            int itemSize = Marshal.SizeOf<Pdh.PDH_FMT_COUNTERVALUE_ITEM_W>();
            var result = new Dictionary<int, double>();

            for (uint i = 0; i < count; i++)
            {
                IntPtr item = IntPtr.Add(buffer, (int)(i * itemSize));
                var entry = Marshal.PtrToStructure<Pdh.PDH_FMT_COUNTERVALUE_ITEM_W>(item);
                string name = Marshal.PtrToStringUni(entry.szName) ?? string.Empty;

                if (!TryGetDiskIndex(name, out int index) ||
                    !Pdh.IsValidStatus(entry.FmtValue.CStatus))
                {
                    continue;
                }

                double percent = entry.FmtValue.DoubleValue;
                if (!double.IsNaN(percent) && !double.IsInfinity(percent))
                {
                    result[index] = Math.Min(Math.Max(percent, 0), 100);
                }
            }

            return result.Count > 0 ? result : null;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    /// <summary>«0 C:» → 0. «_Total» и прочие имена без номера отбрасываются.</summary>
    private static bool TryGetDiskIndex(string instance, out int index)
    {
        index = -1;

        int space = instance.IndexOf(' ');
        string head = space > 0 ? instance.Substring(0, space) : instance;

        return int.TryParse(head, out index) && index >= 0;
    }

    public (double Down, double Up) GetNetworkRates() => (SumInterfaces(_netIn), SumInterfaces(_netOut));

    private static double SumInterfaces(IntPtr counter)
    {
        if (counter == IntPtr.Zero)
        {
            return 0;
        }

        uint size = 0;
        uint status = Pdh.PdhGetFormattedCounterArray(counter, Pdh.FMT_DOUBLE, ref size, out uint count, IntPtr.Zero);
        if (status != Pdh.MORE_DATA || size == 0)
        {
            return 0;
        }

        IntPtr buffer = Marshal.AllocHGlobal((int)size);
        try
        {
            status = Pdh.PdhGetFormattedCounterArray(counter, Pdh.FMT_DOUBLE, ref size, out count, buffer);
            if (status != 0)
            {
                return 0;
            }

            int itemSize = Marshal.SizeOf<Pdh.PDH_FMT_COUNTERVALUE_ITEM_W>();
            double total = 0;

            for (uint i = 0; i < count; i++)
            {
                IntPtr item = IntPtr.Add(buffer, (int)(i * itemSize));
                var entry = Marshal.PtrToStructure<Pdh.PDH_FMT_COUNTERVALUE_ITEM_W>(item);
                string name = Marshal.PtrToStringUni(entry.szName) ?? string.Empty;

                if (IsIgnoredInterface(name))
                {
                    continue;
                }

                double value = entry.FmtValue.DoubleValue;
                if (!double.IsNaN(value) && !double.IsInfinity(value) && value > 0)
                {
                    total += value;
                }
            }

            return total;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    /// <summary>Псевдоинтерфейсы, которые дублируют или завышают трафик.</summary>
    private static bool IsIgnoredInterface(string name)
    {
        return name.Contains("loopback", StringComparison.OrdinalIgnoreCase)
            || name.Contains("isatap", StringComparison.OrdinalIgnoreCase)
            || name.Contains("teredo", StringComparison.OrdinalIgnoreCase)
            || name.Contains("pseudo", StringComparison.OrdinalIgnoreCase)
            || name.Contains("wi-fi direct", StringComparison.OrdinalIgnoreCase);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        if (_query != IntPtr.Zero)
        {
            Pdh.PdhCloseQuery(_query);
            _query = IntPtr.Zero;
        }
    }

}

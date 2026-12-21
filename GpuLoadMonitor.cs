using System.Management;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace CpuRamMonitor;

/// <summary>Загрузка GPU: общий процент и разбивка по типам движков.</summary>
public readonly record struct GpuLoadSample(
    double Percent,
    IReadOnlyList<KeyValuePair<string, double>> Engines);

/// <summary>
/// Нагрузка на видеокарту по счётчикам Windows «GPU Engine».
/// Такой счётчик есть только на Windows 10/11 с драйвером WDDM 2.0 и новее;
/// на Windows 7 и старых драйверах он отсутствует — тогда строка скрывается.
/// </summary>
internal sealed class GpuLoadMonitor : IDisposable
{
    private const string CounterPath = @"\GPU Engine(*)\Utilization Percentage";
    private static readonly TimeSpan InstanceRefresh = TimeSpan.FromSeconds(10);

    private readonly List<Counter> _counters = new();
    private readonly object _sync = new();
    private IntPtr _query;
    private DateTime _nextRefresh = DateTime.MinValue;
    private volatile bool _probed;
    private volatile bool _available;
    private bool _disposed;

    /// <summary>Windows не предоставляет счётчики нагрузки на GPU.</summary>
    public bool IsUnavailable => _probed && !_available;

    /// <summary>
    /// Проверяет, обновляет ли система счётчики. Вызывать в фоне: внутри WMI-запрос.
    /// Нулевой RunningTime означает, что драйвер счётчики не публикует
    /// (так ведут себя, например, старые Intel HD Graphics).
    /// </summary>
    public void Prime()
    {
        bool available = DetectProvider();
        _available = available;
        _probed = true;
    }

    public GpuLoadSample? Sample()
    {
        if (_disposed || !_probed || !_available)
        {
            return null;
        }

        lock (_sync)
        {
            if (_query == IntPtr.Zero)
            {
                if (!OpenQuery())
                {
                    _available = false;
                    return null;
                }
            }
            else if (DateTime.UtcNow >= _nextRefresh)
            {
                _nextRefresh = DateTime.UtcNow + InstanceRefresh;
                RefreshCounters();
            }

            if (_query == IntPtr.Zero || _counters.Count == 0)
            {
                return null;
            }

            if (Pdh.PdhCollectQueryData(_query) != 0)
            {
                return null;
            }

            var engines = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            bool anyValid = false;

            foreach (Counter counter in _counters)
            {
                uint status = Pdh.PdhGetFormattedCounterValue(
                    counter.Handle,
                    Pdh.FMT_DOUBLE,
                    out _,
                    out Pdh.PDH_FMT_COUNTERVALUE value);

                if (status != 0 || !Pdh.IsValidStatus(value.CStatus))
                {
                    continue;
                }

                double load = value.DoubleValue;
                if (double.IsNaN(load) || double.IsInfinity(load) || load < 0)
                {
                    continue;
                }

                anyValid = true;
                engines.TryGetValue(counter.Engine, out double sum);
                engines[counter.Engine] = sum + load;
            }

            if (!anyValid || engines.Count == 0)
            {
                return null;
            }

            // Как в диспетчере задач: общая загрузка — самый нагруженный тип движка.
            double overall = 0;
            foreach (double load in engines.Values)
            {
                overall = Math.Max(overall, load);
            }

            var breakdown = engines
                .OrderByDescending(pair => pair.Value)
                .Select(pair => new KeyValuePair<string, double>(
                    pair.Key,
                    Math.Min(100, Math.Max(0, pair.Value))))
                .ToList();

            return new GpuLoadSample(Math.Min(100, Math.Max(0, overall)), breakdown);
        }
    }

    private bool OpenQuery()
    {
        if (Pdh.PdhOpenQuery(null, IntPtr.Zero, out _query) != 0)
        {
            _query = IntPtr.Zero;
            return false;
        }

        _nextRefresh = DateTime.UtcNow + InstanceRefresh;
        RefreshCounters();

        // Первый сбор запускает расчёт скорость-счётчиков; значения появятся
        // на следующем тике.
        Pdh.PdhCollectQueryData(_query);
        return _counters.Count > 0;
    }

    private void RefreshCounters()
    {
        List<string>? paths = ExpandPaths();
        if (paths is null || paths.Count == 0)
        {
            return;
        }

        var current = new HashSet<string>(paths, StringComparer.OrdinalIgnoreCase);

        // Пропавшие процессы: убираем их счётчики.
        for (int i = _counters.Count - 1; i >= 0; i--)
        {
            if (!current.Contains(_counters[i].Path))
            {
                Pdh.PdhRemoveCounter(_counters[i].Handle);
                _counters.RemoveAt(i);
            }
        }

        // Новые процессы: добавляем, не трогая уже работающие счётчики.
        var present = new HashSet<string>(
            _counters.Select(counter => counter.Path),
            StringComparer.OrdinalIgnoreCase);

        foreach (string path in paths)
        {
            if (present.Contains(path))
            {
                continue;
            }

            if (Pdh.PdhAddEnglishCounter(_query, path, IntPtr.Zero, out IntPtr handle) != 0)
            {
                continue;
            }

            _counters.Add(new Counter(path, handle, EngineName(path)));
        }
    }

    /// <summary>Разворачивает шаблон в пути конкретных экземпляров счётчика.</summary>
    private static List<string>? ExpandPaths()
    {
        uint length = 0;
        Pdh.PdhExpandWildCardPath(null, CounterPath, IntPtr.Zero, ref length, 0);
        if (length == 0)
        {
            return null;
        }

        IntPtr buffer = Marshal.AllocHGlobal((int)length * 2);
        try
        {
            if (Pdh.PdhExpandWildCardPath(null, CounterPath, buffer, ref length, 0) != 0)
            {
                return null;
            }

            string text = Marshal.PtrToStringUni(buffer, (int)length) ?? string.Empty;
            var result = new List<string>();

            foreach (string raw in text.Split('\0'))
            {
                string path = raw.Trim();
                if (path.Length == 0)
                {
                    continue;
                }

                // «\\ПК\GPU Engine(...)\...» → локальный путь без имени машины.
                if (path.StartsWith(@"\\", StringComparison.Ordinal))
                {
                    int machineEnd = path.IndexOf('\\', 2);
                    if (machineEnd > 2)
                    {
                        path = path.Substring(machineEnd);
                    }
                }

                if (path.StartsWith(@"\GPU Engine(", StringComparison.OrdinalIgnoreCase))
                {
                    result.Add(path);
                }
            }

            return result;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static string EngineName(string path)
    {
        Match match = Regex.Match(path, @"engtype_([A-Za-z0-9]+)", RegexOptions.IgnoreCase);
        if (!match.Success)
        {
            return "GPU";
        }

        string raw = match.Groups[1].Value;
        return raw.ToUpperInvariant() switch
        {
            "3D" => "3D",
            "COPY" => "Copy",
            "COMPUTE" => "Compute",
            "VIDEODECODE" => "Video Decode",
            "VIDEOENCODE" => "Video Encode",
            "VIDEOPROCESSING" => "Video Processing",
            _ => raw,
        };
    }

    /// <summary>Есть ли у системы живые счётчики GPU Engine (WDDM 2.0+).</summary>
    private static bool DetectProvider()
    {
        Dictionary<string, ulong>? first = ReadRunningTimes();
        if (first is null || first.Count == 0)
        {
            return false;
        }

        // На драйверах WDDM 1.x класс существует, но значения замирают:
        // RunningTime не растёт, а загрузка всегда 0. Проверяем, что счётчик жив.
        Thread.Sleep(900);

        Dictionary<string, ulong>? second = ReadRunningTimes();
        if (second is null)
        {
            return false;
        }

        foreach (KeyValuePair<string, ulong> pair in second)
        {
            if (first.TryGetValue(pair.Key, out ulong before) && pair.Value > before)
            {
                return true;
            }
        }

        return false;
    }

    private static Dictionary<string, ulong>? ReadRunningTimes()
    {
        try
        {
            var result = new Dictionary<string, ulong>(StringComparer.OrdinalIgnoreCase);
            var scope = new ManagementScope(@"\\.\root\cimv2");
            using var searcher = new ManagementObjectSearcher(
                scope,
                new ObjectQuery(
                    "SELECT Name, RunningTime FROM Win32_PerfRawData_GPUPerformanceCounters_GPUEngine"));

            foreach (ManagementObject engine in searcher.Get())
            {
                using (engine)
                {
                    object? name = engine["Name"];
                    object? running = engine["RunningTime"];
                    if (name is null || running is null)
                    {
                        continue;
                    }

                    if (ulong.TryParse(running.ToString(), out ulong value))
                    {
                        result[name.ToString() ?? string.Empty] = value;
                    }
                }
            }

            return result;
        }
        catch
        {
            // Класса нет (Windows 7) или WMI недоступен.
            return null;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        lock (_sync)
        {
            if (_query != IntPtr.Zero)
            {
                Pdh.PdhCloseQuery(_query);
                _query = IntPtr.Zero;
            }

            _counters.Clear();
        }
    }

    private readonly record struct Counter(string Path, IntPtr Handle, string Engine);
}

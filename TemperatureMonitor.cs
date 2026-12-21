using System.Runtime.InteropServices;

namespace CpuRamMonitor;

/// <summary>Температура одной зоны ACPI, в градусах Цельсия.</summary>
public readonly record struct TemperatureZone(string Name, double Celsius);

/// <summary>
/// Температуры процессора и чипсета. Без прав администратора Windows не даёт
/// доступ к MSR/драйверам датчиков, поэтому используются ACPI-зоны, которые
/// публикует BIOS через счётчики производительности PDH.
/// </summary>
internal sealed class TemperatureMonitor : IDisposable
{
    private IntPtr _query;
    private IntPtr _highPrecision;
    private IntPtr _plain;
    private bool _disposed;

    public bool Available => _highPrecision != IntPtr.Zero || _plain != IntPtr.Zero;

    public TemperatureMonitor()
    {
        if (Pdh.PdhOpenQuery(null, IntPtr.Zero, out _query) != 0)
        {
            _query = IntPtr.Zero;
            return;
        }

        if (Pdh.PdhAddEnglishCounter(
                _query,
                @"\Thermal Zone Information(*)\High Precision Temperature",
                IntPtr.Zero,
                out _highPrecision) != 0)
        {
            _highPrecision = IntPtr.Zero;
        }

        if (Pdh.PdhAddEnglishCounter(
                _query,
                @"\Thermal Zone Information(*)\Temperature",
                IntPtr.Zero,
                out _plain) != 0)
        {
            _plain = IntPtr.Zero;
        }

        // Первый сбор нужен, чтобы PDH подготовил значения.
        Pdh.PdhCollectQueryData(_query);
    }

    /// <summary>Текущие показания всех ACPI-зон, отсортированные по имени.</summary>
    public IReadOnlyList<TemperatureZone> Read()
    {
        if (_query == IntPtr.Zero || Pdh.PdhCollectQueryData(_query) != 0)
        {
            return Array.Empty<TemperatureZone>();
        }

        List<TemperatureZone> zones = ReadArray(_highPrecision);
        if (zones.Count == 0)
        {
            // На части систем точный счётчик пуст — берём обычный.
            zones = ReadArray(_plain);
        }

        zones.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));
        return zones;
    }

    private static List<TemperatureZone> ReadArray(IntPtr counter)
    {
        var result = new List<TemperatureZone>();

        if (counter == IntPtr.Zero)
        {
            return result;
        }

        uint size = 0;
        uint status = Pdh.PdhGetFormattedCounterArray(counter, Pdh.FMT_DOUBLE, ref size, out uint count, IntPtr.Zero);
        if (status != Pdh.MORE_DATA || size == 0 || count == 0)
        {
            return result;
        }

        IntPtr buffer = Marshal.AllocHGlobal((int)size);
        try
        {
            status = Pdh.PdhGetFormattedCounterArray(counter, Pdh.FMT_DOUBLE, ref size, out count, buffer);
            if (status != 0)
            {
                return result;
            }

            int itemSize = Marshal.SizeOf<Pdh.PDH_FMT_COUNTERVALUE_ITEM_W>();

            for (uint i = 0; i < count; i++)
            {
                IntPtr item = IntPtr.Add(buffer, (int)(i * itemSize));
                var entry = Marshal.PtrToStructure<Pdh.PDH_FMT_COUNTERVALUE_ITEM_W>(item);

                if (!Pdh.IsValidStatus(entry.FmtValue.CStatus))
                {
                    continue;
                }

                double raw = entry.FmtValue.DoubleValue;
                if (double.IsNaN(raw) || double.IsInfinity(raw) || raw <= 0)
                {
                    continue;
                }

                // «High Precision Temperature» приходит в десятых долях кельвина
                // (3010 = 301,0 K), обычный «Temperature» — в кельвинах.
                // На случай драйверов, отдающих сразу градусы Цельсия, оставляем
                // третий вариант.
                double celsius = raw > 2000 ? raw / 10.0 - 273.15
                    : raw > 150 ? raw - 273.15
                    : raw;

                // Отсекаем мусорные значения (например, пустые зоны).
                if (celsius < -40 || celsius > 150)
                {
                    continue;
                }

                string name = Marshal.PtrToStringUni(entry.szName) ?? string.Empty;
                result.Add(new TemperatureZone(CleanName(name), celsius));
            }
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }

        return result;
    }

    /// <summary>«\_tz.tz00» превращаем в «TZ00».</summary>
    private static string CleanName(string name)
    {
        string trimmed = name.Trim().TrimStart('\\');
        int dot = trimmed.LastIndexOf('.');
        if (dot >= 0 && dot < trimmed.Length - 1)
        {
            trimmed = trimmed.Substring(dot + 1);
        }

        return trimmed.Length == 0 ? "ACPI" : trimmed.ToUpperInvariant();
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

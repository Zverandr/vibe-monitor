using System.IO;
using System.Management;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace CpuRamMonitor;

/// <summary>Тип накопителя: твёрдотельный, механический или не удалось определить.</summary>
public enum DiskKind
{
    Unknown,
    SolidState,
    Mechanical,
}

/// <summary>Процессор: имя, физические ядра и логические потоки.</summary>
public readonly record struct CpuHardware(string Name, int Cores, int Threads, int BaseMhz);

/// <summary>Один установленный модуль памяти из SMBIOS.</summary>
public readonly record struct RamModule(
    string Manufacturer,
    string PartNumber,
    string MemoryType,
    int SpeedMhz,
    ulong SizeBytes);

/// <summary>Оперативная память: установленные модули и общий объём.</summary>
public readonly record struct RamHardware(IReadOnlyList<RamModule> Modules, ulong TotalBytes);

/// <summary>Видеоадаптер: точное название, версия драйвера и PnP-идентификатор.</summary>
public sealed record GpuInfo(string Name, string DriverVersion, string PnpDeviceId);

/// <summary>Видеоадаптеры, которые Windows считает активными.</summary>
public sealed record GpuHardware(IReadOnlyList<GpuInfo> Gpus);

/// <summary>Материнская плата: производитель, модель и чипсет (пустая строка — не определён).</summary>
public readonly record struct BoardHardware(string Manufacturer, string Product, string Chipset);

/// <summary>Свободное и занятое место на томах физического диска.</summary>
public readonly record struct DiskSpace(ulong TotalBytes, ulong FreeBytes)
{
    public ulong UsedBytes => TotalBytes >= FreeBytes ? TotalBytes - FreeBytes : 0;
}

/// <summary>Внутренний накопитель, его тип, температура и занятое место (если известно).</summary>
public readonly record struct DiskHardware(
    int Index,
    string Model,
    string Serial,
    ulong SizeBytes,
    DiskKind Kind,
    double? Celsius,
    DiskSpace? Space);

/// <summary>
/// Сведения о «железе», которых нет в обычных счётчиках: процессор, видеокарта,
/// материнская плата и чипсет, модули памяти из SMBIOS, накопители и их температуры.
/// Всё читается через Win32 API, WMI и SMBIOS.
/// </summary>
public sealed class HardwareInfo
{
    private static readonly Lazy<CpuHardware> CpuLazy = new(ReadCpu);
    private static readonly Lazy<RamHardware> RamLazy = new(ReadRam);
    private static readonly Lazy<GpuHardware> GpuLazy = new(ReadGpu);
    private static readonly Lazy<BoardHardware> BoardLazy = new(ReadBoard);
    private static readonly TimeSpan DiskCacheLifetime = TimeSpan.FromSeconds(5);

    private readonly object _sync = new();
    private IReadOnlyList<DiskHardware> _disks = Array.Empty<DiskHardware>();
    private DateTime _disksExpire = DateTime.MinValue;

    public static CpuHardware Cpu => CpuLazy.Value;

    public static RamHardware Ram => RamLazy.Value;

    public static GpuHardware Gpu => GpuLazy.Value;

    /// <summary>Материнская плата и чипсет.</summary>
    public static BoardHardware Board => BoardLazy.Value;

    /// <summary>
    /// Список внутренних накопителей. SMART-запросы медленные, поэтому результат
    /// кэшируется на несколько секунд; вызывать лучше из фонового потока.
    /// </summary>
    public IReadOnlyList<DiskHardware> Disks()
    {
        lock (_sync)
        {
            if (DateTime.UtcNow < _disksExpire)
            {
                return _disks;
            }

            _disksExpire = DateTime.UtcNow + DiskCacheLifetime;
            _disks = ReadDisks();
            return _disks;
        }
    }

    // ---------- процессор ----------

    private static CpuHardware ReadCpu()
    {
        string name = ReadProcessorName();
        int threads = Environment.ProcessorCount;
        int cores = CountCores(threads);
        return new CpuHardware(name, cores, threads, ReadProcessorMhz());
    }

    /// <summary>Номинальная частота процессора в МГц (ключ ~MHz в реестре).</summary>
    private static int ReadProcessorMhz()
    {
        try
        {
            object? value = Registry.GetValue(
                @"HKEY_LOCAL_MACHINE\HARDWARE\DESCRIPTION\System\CentralProcessor\0",
                "~MHz",
                null);

            return value is int mhz && mhz > 0 ? mhz : 0;
        }
        catch
        {
            return 0;
        }
    }

    private static string ReadProcessorName()
    {
        try
        {
            object? value = Registry.GetValue(
                @"HKEY_LOCAL_MACHINE\HARDWARE\DESCRIPTION\System\CentralProcessor\0",
                "ProcessorNameString",
                null);

            return (value as string)?.Trim() ?? string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    private static int CountCores(int fallback)
    {
        const int relationProcessorCore = 0;
        const int errorInsufficientBuffer = 122;

        uint length = 0;
        if (Native.GetLogicalProcessorInformationEx(relationProcessorCore, IntPtr.Zero, ref length))
        {
            return fallback;
        }

        if (length == 0 || Marshal.GetLastWin32Error() != errorInsufficientBuffer)
        {
            return fallback;
        }

        IntPtr buffer = Marshal.AllocHGlobal((int)length);
        try
        {
            if (!Native.GetLogicalProcessorInformationEx(relationProcessorCore, buffer, ref length))
            {
                return fallback;
            }

            int cores = 0;
            int offset = 0;

            // Каждая запись начинается с полей Relationship (4 байта) и Size (4 байта).
            while (offset + 8 <= length)
            {
                int relationship = Marshal.ReadInt32(buffer, offset);
                int size = Marshal.ReadInt32(buffer, offset + 4);
                if (size <= 0)
                {
                    break;
                }

                if (relationship == relationProcessorCore)
                {
                    cores++;
                }

                offset += size;
            }

            return cores > 0 ? cores : fallback;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    // ---------- видеокарта ----------

    private static GpuHardware ReadGpu()
    {
        var gpus = new List<GpuInfo>();
        Dictionary<string, string> preciseNames = ReadGpuRegistryNames();

        try
        {
            var scope = new ManagementScope(@"\\.\root\cimv2");
            scope.Connect();

            using var searcher = new ManagementObjectSearcher(
                scope,
                new ObjectQuery("SELECT Name, DriverVersion, PNPDeviceID FROM Win32_VideoController"));

            foreach (ManagementObject gpu in searcher.Get())
            {
                using (gpu)
                {
                    string reported = gpu["Name"]?.ToString()?.Trim() ?? string.Empty;

                    if (reported.Length == 0 ||
                        reported.Contains("Basic Display", StringComparison.OrdinalIgnoreCase) ||
                        reported.Contains("Remote Display", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    string pnp = gpu["PNPDeviceID"]?.ToString()?.Trim() ?? string.Empty;
                    string driver = gpu["DriverVersion"]?.ToString()?.Trim() ?? string.Empty;
                    string name = reported;

                    // Драйвер хранит точное маркетинговое название («Intel(R) HD Graphics 2500»),
                    // тогда как WMI часто отдаёт общее «Intel(R) HD Graphics».
                    if (pnp.Length > 0 && preciseNames.TryGetValue(GpuDeviceKey(pnp), out string? precise))
                    {
                        name = precise;
                    }

                    if (!gpus.Any(g => string.Equals(g.PnpDeviceId, pnp, StringComparison.OrdinalIgnoreCase)))
                    {
                        gpus.Add(new GpuInfo(name, driver, pnp));
                    }
                }
            }
        }
        catch
        {
            // Без WMI останется «—».
        }

        return new GpuHardware(gpus);
    }

    /// <summary>
    /// Точные названия видеоадаптеров из ветки драйвера отображения:
    /// значение HardwareInformation.AdapterString. Ключ — «VEN_8086&amp;DEV_0152».
    /// </summary>
    private static Dictionary<string, string> ReadGpuRegistryNames()
    {
        const string classKey =
            @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}";

        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        try
        {
            using RegistryKey? root = Registry.LocalMachine.OpenSubKey(classKey);
            if (root is null)
            {
                return result;
            }

            foreach (string subKeyName in root.GetSubKeyNames())
            {
                using RegistryKey? key = root.OpenSubKey(subKeyName);
                if (key is null)
                {
                    continue;
                }

                string matching = key.GetValue("MatchingDeviceId") as string ?? string.Empty;
                string adapter = ReadAdapterString(key.GetValue("HardwareInformation.AdapterString"));

                if (matching.Length == 0 || adapter.Length == 0)
                {
                    continue;
                }

                result[GpuDeviceKey(matching)] = adapter;
            }
        }
        catch
        {
            // Нет доступа к ветке драйвера — используем название из WMI.
        }

        return result;
    }

    /// <summary>REG_BINARY с UTF-16 строкой (AdapterString) → обычная строка.</summary>
    private static string ReadAdapterString(object? value)
    {
        if (value is string text)
        {
            return text.Trim();
        }

        if (value is not byte[] bytes || bytes.Length == 0)
        {
            return string.Empty;
        }

        string decoded = Encoding.Unicode.GetString(bytes);
        int terminator = decoded.IndexOf('\0');
        if (terminator >= 0)
        {
            decoded = decoded.Substring(0, terminator);
        }

        return decoded.Trim();
    }

    /// <summary>
    /// Из «PCI\VEN_8086&amp;DEV_0152&amp;SUBSYS_…» оставляет «VEN_8086&amp;DEV_0152»,
    /// чтобы сопоставить WMI-устройство с записью драйвера.
    /// </summary>
    private static string GpuDeviceKey(string deviceId)
    {
        string upper = deviceId.ToUpperInvariant();

        int ven = upper.IndexOf("VEN_", StringComparison.Ordinal);
        int dev = upper.IndexOf("DEV_", StringComparison.Ordinal);
        if (ven < 0 || dev < 0 || dev <= ven)
        {
            return upper;
        }

        int venEnd = upper.IndexOf('&', ven);
        string venPart = venEnd > ven ? upper.Substring(ven, venEnd - ven) : upper.Substring(ven);

        int devEnd = upper.IndexOf('&', dev);
        string devPart = devEnd > dev ? upper.Substring(dev, devEnd - dev) : upper.Substring(dev);

        return venPart + "&" + devPart;
    }

    // ---------- материнская плата ----------

    private static BoardHardware ReadBoard()
    {
        string manufacturer = string.Empty;
        string product = string.Empty;

        try
        {
            var scope = new ManagementScope(@"\\.\root\cimv2");
            scope.Connect();

            using var searcher = new ManagementObjectSearcher(
                scope,
                new ObjectQuery("SELECT Manufacturer, Product FROM Win32_BaseBoard"));

            foreach (ManagementObject board in searcher.Get())
            {
                using (board)
                {
                    manufacturer = board["Manufacturer"]?.ToString()?.Trim() ?? string.Empty;
                    product = board["Product"]?.ToString()?.Trim() ?? string.Empty;
                    break;
                }
            }
        }
        catch
        {
            // Без WMI останется «—».
        }

        string chipset = DetectChipset(product);
        if (chipset.Length > 0)
        {
            string cpu = ReadProcessorName();
            string vendor =
                cpu.Contains("AMD", StringComparison.OrdinalIgnoreCase) ? "AMD" :
                cpu.Contains("Intel", StringComparison.OrdinalIgnoreCase) ? "Intel" :
                string.Empty;

            if (vendor.Length > 0)
            {
                chipset = $"{vendor} {chipset}";
            }
        }

        return new BoardHardware(manufacturer, product, chipset);
    }

    // Названия чипсетов, которые производители плат указывают в модели:
    // «H61M-K» → H61, «B560M» → B560, «X670E» → X670E.
    private static readonly string[] KnownChipsets =
    {
        // Intel
        "X38", "X48", "X58", "X79", "X99", "X299", "W680", "W790",
        "H55", "H57", "H61", "H67", "B65", "P67", "Q65", "Q67", "Z68",
        "B75", "H77", "Z75", "Z77",
        "H81", "B85", "H87", "Z87", "H97", "Z97",
        "H110", "B150", "H170", "Z170", "C232", "C236",
        "B250", "H270", "Z270",
        "H310", "B360", "H370", "Z370", "B365", "Z390",
        "H410", "B460", "H470", "Z490", "W480",
        "H510", "B560", "H570", "Z590", "W580",
        "H610", "B660", "H670", "Z690",
        "B760", "H770", "Z790",
        // AMD
        "A320", "B350", "X370", "B450", "X470", "A520", "B550", "X570",
        "A620", "B650", "B650E", "X670", "X670E", "B840", "B850", "X870", "X870E",
        "X399", "TRX40", "WRX80", "TRX50", "WRX90",
    };

    /// <summary>
    /// Достаёт код чипсета из названия платы. Для розничных плат ASUS, Gigabyte,
    /// MSI и ASRock он входит в модель, поэтому отдельный драйвер не нужен.
    /// </summary>
    private static string DetectChipset(string boardProduct)
    {
        if (string.IsNullOrWhiteSpace(boardProduct))
        {
            return string.Empty;
        }

        // Кандидат — буква семейства, 2–3 цифры и необязательный суффикс (E).
        foreach (System.Text.RegularExpressions.Match match in
                 System.Text.RegularExpressions.Regex.Matches(
                     boardProduct.ToUpperInvariant(),
                     @"(?<![A-Z0-9])([ABHXZQW]\d{2,3}[A-Z]?)(?![0-9])"))
        {
            string candidate = match.Groups[1].Value;

            if (Array.IndexOf(KnownChipsets, candidate) >= 0)
            {
                return candidate;
            }

            // «H61M», «B560M»: последняя буква — форм-фактор, а не часть чипсета.
            string trimmed = candidate.Substring(0, candidate.Length - 1);
            if (candidate.Length > 3 && Array.IndexOf(KnownChipsets, trimmed) >= 0)
            {
                return trimmed;
            }
        }

        return string.Empty;
    }

    // ---------- оперативная память ----------

    private static RamHardware ReadRam()
    {
        ulong total = ReadTotalPhysicalMemory();
        return new RamHardware(ReadMemoryModules(), total);
    }

    private static ulong ReadTotalPhysicalMemory()
    {
        var status = new Native.MemoryStatusEx
        {
            Length = (uint)Marshal.SizeOf<Native.MemoryStatusEx>(),
        };

        return Native.GlobalMemoryStatusEx(ref status) ? status.TotalPhys : 0;
    }

    /// <summary>
    /// Читает установленные модули памяти из таблицы SMBIOS (структуры типа 17),
    /// которую прошивка отдаёт через GetSystemFirmwareTable: объём, производитель,
    /// номер модели (Part Number) и частоту.
    /// </summary>
    private static IReadOnlyList<RamModule> ReadMemoryModules()
    {
        const uint rsmbProvider = 0x52534D42; // 'RSMB'
        var result = new List<RamModule>();

        uint size = Native.GetSystemFirmwareTable(rsmbProvider, 0, IntPtr.Zero, 0);
        if (size == 0)
        {
            return result;
        }

        IntPtr buffer = Marshal.AllocHGlobal((int)size);
        try
        {
            if (Native.GetSystemFirmwareTable(rsmbProvider, 0, buffer, size) != size)
            {
                return result;
            }

            int length = (int)size;

            // Заголовок RawSMBIOSData: 4 однобайтовых поля и DWORD с длиной таблицы.
            int offset = 8;

            while (offset + 4 <= length)
            {
                byte type = Marshal.ReadByte(buffer, offset);
                byte structLength = Marshal.ReadByte(buffer, offset + 1);

                if (type == 127 || structLength < 4)
                {
                    break;
                }

                if (type == 17 && IsMemoryDevicePopulated(buffer, offset))
                {
                    result.Add(ReadMemoryDevice(buffer, offset, structLength, length));
                }

                offset = NextSmbiosStructure(buffer, offset, structLength, length);
                if (offset < 0)
                {
                    break;
                }
            }
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }

        return result;
    }

    private static RamModule ReadMemoryDevice(IntPtr buffer, int offset, int structLength, int total)
    {
        // Скорость из SMBIOS указана в «маркетинговых» МГц: DDR3-1600 → 1600.
        int ratedSpeed = structLength > 0x16 ? (ushort)Marshal.ReadInt16(buffer, offset + 0x15) : 0;

        // SMBIOS 2.7+: фактическая частота, на которой модуль работает сейчас.
        // Она может быть ниже номинальной, если BIOS снизил частоту.
        int configuredSpeed = structLength > 0x21 ? (ushort)Marshal.ReadInt16(buffer, offset + 0x20) : 0;

        int speed = configuredSpeed is > 0 and not 0xFFFF
            ? configuredSpeed
            : ratedSpeed;

        if (speed is 0 or 0xFFFF)
        {
            speed = 0;
        }

        byte typeCode = structLength > 0x12 ? Marshal.ReadByte(buffer, offset + 0x12) : (byte)0;

        string manufacturer = structLength > 0x17
            ? SmbiosString(buffer, offset, structLength, total, Marshal.ReadByte(buffer, offset + 0x17))
            : string.Empty;

        string partNumber = structLength > 0x1A
            ? SmbiosString(buffer, offset, structLength, total, Marshal.ReadByte(buffer, offset + 0x1A))
            : string.Empty;

        return new RamModule(
            manufacturer,
            partNumber,
            MemoryTypeName(typeCode),
            speed,
            ReadMemoryDeviceSize(buffer, offset, structLength));
    }

    /// <summary>Код типа памяти SMBIOS (поле Memory Type) → DDR2/DDR3/DDR4/DDR5.</summary>
    private static string MemoryTypeName(byte code) => code switch
    {
        0x12 => "DDR",
        0x13 => "DDR2",
        0x14 => "DDR2 FB-DIMM",
        0x18 => "DDR3",
        0x19 => "FBD2",
        0x1A => "DDR4",
        0x1B => "LPDDR",
        0x1C => "LPDDR2",
        0x1D => "LPDDR3",
        0x1E => "LPDDR4",
        0x1F => "NVDIMM",
        0x20 => "HBM",
        0x21 => "HBM2",
        0x22 => "DDR5",
        0x23 => "LPDDR5",
        0x24 => "HBM3",
        _ => string.Empty,
    };

    private static ulong ReadMemoryDeviceSize(IntPtr buffer, int offset, int structLength)
    {
        ushort size = (ushort)Marshal.ReadInt16(buffer, offset + 0x0C);

        // 0x7FFF — объём не влез в слово, читаем расширенное поле в мегабайтах.
        if (size == 0x7FFF && structLength >= 0x20)
        {
            uint extended = (uint)Marshal.ReadInt32(buffer, offset + 0x1C);
            return extended > 0 ? extended * 1024UL * 1024UL : 0;
        }

        if (size == 0xFFFF)
        {
            return 0;
        }

        // Старший бит означает, что значение задано в килобайтах.
        return (size & 0x8000) != 0
            ? (ulong)(size & 0x7FFF) * 1024UL
            : (ulong)size * 1024UL * 1024UL;
    }

    /// <summary>Строка SMBIOS по индексу (1 — первая строка после структуры).</summary>
    private static string SmbiosString(IntPtr buffer, int structStart, int structLength, int total, byte index)
    {
        if (index == 0)
        {
            return string.Empty;
        }

        int end = NextSmbiosStructure(buffer, structStart, structLength, total);
        if (end < 0)
        {
            end = total;
        }

        int position = structStart + structLength;
        int current = 0;

        while (position < end)
        {
            int start = position;
            while (position < end && Marshal.ReadByte(buffer, position) != 0)
            {
                position++;
            }

            int stringLength = position - start;
            if (stringLength == 0)
            {
                // Двойной ноль — строк больше нет.
                break;
            }

            current++;
            if (current == index)
            {
                byte[] bytes = new byte[stringLength];
                Marshal.Copy(IntPtr.Add(buffer, start), bytes, 0, stringLength);
                return Encoding.ASCII.GetString(bytes).Trim();
            }

            position++;
        }

        return string.Empty;
    }

    private static bool IsMemoryDevicePopulated(IntPtr buffer, int offset)
    {
        // Size (WORD) в структуре «Memory Device»: 0 — пустой слот.
        ushort size = (ushort)Marshal.ReadInt16(buffer, offset + 0x0C);
        return size != 0;
    }

    private static int NextSmbiosStructure(IntPtr buffer, int offset, int structLength, int total)
    {
        int position = offset + structLength;

        // После форматированной части идут строки, завершённые двойным нулём.
        while (position + 1 < total)
        {
            if (Marshal.ReadByte(buffer, position) == 0 &&
                Marshal.ReadByte(buffer, position + 1) == 0)
            {
                return position + 2;
            }

            position++;
        }

        return -1;
    }

    // ---------- накопители ----------

    private static IReadOnlyList<DiskHardware> ReadDisks()
    {
        var result = new List<DiskHardware>();
        Dictionary<int, double> smartTemperatures = ReadSmartTemperatures();
        Dictionary<int, DiskSpace> spaces = ReadVolumeSpaces();

        // Физические диски нумеруются подряд; пропуски просто игнорируются.
        for (int index = 0; index < 32; index++)
        {
            DiskHardware? disk = ReadDisk(index, smartTemperatures, spaces);
            if (disk is DiskHardware value)
            {
                result.Add(value);
            }
        }

        return result;
    }

    private static DiskHardware? ReadDisk(
        int index,
        IReadOnlyDictionary<int, double> smartTemperatures,
        IReadOnlyDictionary<int, DiskSpace> spaces)
    {
        // Объём и температуру драйвер отдаёт только при доступе на чтение.
        using SafeFileHandle handle = Native.CreateFile(
            $@"\\.\PhysicalDrive{index}",
            Native.GenericRead,
            Native.FileShareRead | Native.FileShareWrite,
            IntPtr.Zero,
            Native.OpenExisting,
            0,
            IntPtr.Zero);

        if (handle.IsInvalid)
        {
            return null;
        }

        byte[] descriptor = QueryStorageProperty(handle, Native.StorageDeviceProperty, 1024);
        if (descriptor.Length < 36)
        {
            return null;
        }

        // Смещение 8 — DeviceType. Ноль означает обычный жёсткий диск/SSD,
        // остальные значения (CD-ROM, лента и т.п.) нам не нужны.
        if (descriptor[8] != 0)
        {
            return null;
        }

        int busType = BitConverter.ToInt32(descriptor, 28);
        if (!IsInternalBus(busType) || descriptor[10] != 0)
        {
            return null;
        }

        string vendor = ReadDescriptorString(descriptor, BitConverter.ToInt32(descriptor, 12));
        string model = ReadDescriptorString(descriptor, BitConverter.ToInt32(descriptor, 16));
        string serial = ReadDescriptorString(descriptor, BitConverter.ToInt32(descriptor, 24));

        if (model.Length == 0)
        {
            model = vendor.Length > 0 ? vendor : $"Диск {index}";
        }
        else if (vendor.Length > 0 && !model.StartsWith(vendor, StringComparison.OrdinalIgnoreCase))
        {
            model = $"{vendor} {model}";
        }

        DiskKind kind = busType == Native.BusTypeNvme
            ? DiskKind.SolidState
            : ReadSeekPenalty(handle);

        double? celsius = ReadStorageTemperature(handle);

        if (celsius is null && smartTemperatures.TryGetValue(index, out double smart))
        {
            celsius = smart;
        }

        if (celsius is null)
        {
            celsius = ReadAtaSmartTemperature(index);
        }

        DiskSpace? space = spaces.TryGetValue(index, out DiskSpace value) ? value : null;

        return new DiskHardware(
            index,
            model,
            serial,
            ReadDiskLength(handle),
            kind,
            celsius,
            space);
    }

    /// <summary>
    /// Занятое и свободное место на томах каждого физического диска.
    /// Номер физического диска для буквы тома отдаёт IOCTL_STORAGE_GET_DEVICE_NUMBER,
    /// поэтому WMI и сопоставление разделов не нужны.
    /// </summary>
    private static Dictionary<int, DiskSpace> ReadVolumeSpaces()
    {
        var result = new Dictionary<int, DiskSpace>();

        DriveInfo[] drives;
        try
        {
            drives = DriveInfo.GetDrives();
        }
        catch
        {
            return result;
        }

        foreach (DriveInfo drive in drives)
        {
            try
            {
                if (!drive.IsReady || drive.DriveType != DriveType.Fixed)
                {
                    continue;
                }

                string letter = drive.Name.TrimEnd('\\');
                if (letter.Length == 0)
                {
                    continue;
                }

                // Достаточно открыть том без прав на чтение данных.
                using SafeFileHandle handle = Native.CreateFile(
                    $@"\\.\{letter}",
                    0,
                    Native.FileShareRead | Native.FileShareWrite,
                    IntPtr.Zero,
                    Native.OpenExisting,
                    0,
                    IntPtr.Zero);

                if (handle.IsInvalid)
                {
                    continue;
                }

                int structSize = Marshal.SizeOf<Native.StorageDeviceNumber>();
                if (!Native.DeviceIoControl(
                        handle,
                        Native.IoctlStorageGetDeviceNumber,
                        IntPtr.Zero,
                        0,
                        out Native.StorageDeviceNumber number,
                        structSize,
                        out _,
                        IntPtr.Zero))
                {
                    continue;
                }

                ulong total = (ulong)drive.TotalSize;
                if (total == 0)
                {
                    continue;
                }

                ulong free = (ulong)drive.AvailableFreeSpace;
                if (free > total)
                {
                    free = total;
                }

                int index = number.DeviceNumber;
                if (result.TryGetValue(index, out DiskSpace existing))
                {
                    result[index] = new DiskSpace(
                        existing.TotalBytes + total,
                        existing.FreeBytes + free);
                }
                else
                {
                    result[index] = new DiskSpace(total, free);
                }
            }
            catch
            {
                // Том занят, зашифрован или недоступен — пропускаем его.
            }
        }

        return result;
    }

    /// <summary>Внутренние интерфейсы; USB, FireWire, iSCSI и виртуальные диски пропускаем.</summary>
    private static bool IsInternalBus(int busType) => busType is not (4 or 5 or 6 or 7 or 9 or 14 or 15 or 16);

    /// <summary>
    /// Температуры всех дисков из SMART-данных, которые Windows отдаёт через
    /// WMI-класс MSStorageDriver_ATAPISmartData. Для SATA-дисков это самый
    /// надёжный путь: свойство STORAGE_DEVICE_TEMPERATURE драйвер не поддерживает,
    /// а ATA pass-through для системного диска часто запрещён.
    /// </summary>
    private static Dictionary<int, double> ReadSmartTemperatures()
    {
        var result = new Dictionary<int, double>();
        var pnpToIndex = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        // Win32_DiskDrive даёт соответствие «номер физического диска ↔ PnP-идентификатор».
        try
        {
            var scope = new ManagementScope(@"\\.\root\cimv2");
            scope.Connect();

            using var searcher = new ManagementObjectSearcher(
                scope,
                new ObjectQuery("SELECT Index, PNPDeviceID FROM Win32_DiskDrive"));

            foreach (ManagementObject drive in searcher.Get())
            {
                using (drive)
                {
                    string pnp = drive["PNPDeviceID"]?.ToString() ?? string.Empty;
                    if (pnp.Length == 0 || drive["Index"] is null)
                    {
                        continue;
                    }

                    if (int.TryParse(drive["Index"].ToString(), out int index))
                    {
                        pnpToIndex[pnp] = index;
                    }
                }
            }
        }
        catch
        {
            // Без Win32_DiskDrive останутся прямые способы чтения температуры.
        }

        if (pnpToIndex.Count == 0)
        {
            return result;
        }

        // InstanceName SMART-класса — это PNPDeviceID с суффиксом «_0».
        try
        {
            var scope = new ManagementScope(@"\\.\root\wmi");
            scope.Connect();

            using var searcher = new ManagementObjectSearcher(
                scope,
                new ObjectQuery("SELECT InstanceName, VendorSpecific FROM MSStorageDriver_ATAPISmartData"));

            foreach (ManagementObject entry in searcher.Get())
            {
                using (entry)
                {
                    if (entry["VendorSpecific"] is not byte[] data ||
                        ParseSmartTemperature(data) is not double celsius)
                    {
                        continue;
                    }

                    string instance = entry["InstanceName"]?.ToString() ?? string.Empty;

                    foreach (KeyValuePair<string, int> pair in pnpToIndex)
                    {
                        if (instance.StartsWith(pair.Key, StringComparison.OrdinalIgnoreCase))
                        {
                            result[pair.Value] = celsius;
                            break;
                        }
                    }
                }
            }
        }
        catch
        {
            // SMART через WMI может быть отключён политикой — не критично.
        }

        return result;
    }

    private static byte[] QueryStorageProperty(SafeFileHandle handle, uint property, int bufferSize)
    {
        var query = new Native.StoragePropertyQuery
        {
            PropertyId = property,
            QueryType = 0,
        };

        byte[] output = new byte[bufferSize];
        bool ok = Native.DeviceIoControl(
            handle,
            Native.IoctlStorageQueryProperty,
            ref query,
            Marshal.SizeOf<Native.StoragePropertyQuery>(),
            output,
            output.Length,
            out int returned,
            IntPtr.Zero);

        if (!ok || returned <= 0)
        {
            return Array.Empty<byte>();
        }

        if (returned < output.Length)
        {
            Array.Resize(ref output, returned);
        }

        return output;
    }

    private static DiskKind ReadSeekPenalty(SafeFileHandle handle)
    {
        byte[] data = QueryStorageProperty(handle, Native.StorageDeviceSeekPenaltyProperty, 64);
        if (data.Length < 9)
        {
            return DiskKind.Unknown;
        }

        // DEVICE_SEEK_PENALTY_DESCRIPTOR: Version (4), Size (4), IncursSeekPenalty (1).
        return data[8] != 0 ? DiskKind.Mechanical : DiskKind.SolidState;
    }

    private static double? ReadStorageTemperature(SafeFileHandle handle)
    {
        byte[] data = QueryStorageProperty(handle, Native.StorageDeviceTemperatureProperty, 512);
        if (data.Length < 24)
        {
            return null;
        }

        // STORAGE_TEMPERATURE_DATA_DESCRIPTOR: заголовок 24 байта,
        // далее массив STORAGE_TEMPERATURE_INFO по 16 байт.
        ushort count = BitConverter.ToUInt16(data, 12);

        for (int i = 0; i < count; i++)
        {
            int offset = 24 + i * 16;
            if (offset + 16 > data.Length)
            {
                break;
            }

            short celsius = BitConverter.ToInt16(data, offset + 2);
            if (celsius > 0 && celsius < 120)
            {
                return celsius;
            }
        }

        return null;
    }

    private static ulong ReadDiskLength(SafeFileHandle handle)
    {
        IntPtr buffer = Marshal.AllocHGlobal(8);
        try
        {
            if (!Native.DeviceIoControl(
                    handle,
                    Native.IoctlDiskGetLengthInfo,
                    IntPtr.Zero,
                    0,
                    buffer,
                    8,
                    out int returned,
                    IntPtr.Zero) || returned < 8)
            {
                return 0;
            }

            return (ulong)Marshal.ReadInt64(buffer);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static string ReadDescriptorString(byte[] descriptor, int offset)
    {
        if (offset <= 0 || offset >= descriptor.Length)
        {
            return string.Empty;
        }

        int end = offset;
        while (end < descriptor.Length && descriptor[end] != 0)
        {
            end++;
        }

        return Encoding.ASCII.GetString(descriptor, offset, end - offset).Trim();
    }

    /// <summary>
    /// SMART через ATA pass-through: так температуру отдают почти все SATA-диски.
    /// Требуются права администратора, иначе диск не открыть на запись.
    /// </summary>
    private static double? ReadAtaSmartTemperature(int index)
    {
        // 0xA0 — master, 0xB0 — slave (актуально только для старых IDE).
        foreach (byte driveHead in new byte[] { 0xA0, 0xB0 })
        {
            double? celsius = ReadAtaSmartTemperature(index, driveHead);
            if (celsius is not null)
            {
                return celsius;
            }
        }

        return null;
    }

    private static double? ReadAtaSmartTemperature(int index, byte driveHead)
    {
        using SafeFileHandle handle = Native.CreateFile(
            $@"\\.\PhysicalDrive{index}",
            Native.GenericRead | Native.GenericWrite,
            Native.FileShareRead | Native.FileShareWrite,
            IntPtr.Zero,
            Native.OpenExisting,
            0,
            IntPtr.Zero);

        if (handle.IsInvalid)
        {
            return null;
        }

        const int headerSize = 64;
        const int dataSize = 512;

        IntPtr buffer = Marshal.AllocHGlobal(headerSize + dataSize);
        try
        {
            for (int i = 0; i < headerSize + dataSize; i++)
            {
                Marshal.WriteByte(buffer, i, 0);
            }

            IntPtr dataPointer = IntPtr.Add(buffer, headerSize);

            var packet = new Native.AtaPassThroughEx
            {
                Length = (ushort)Marshal.SizeOf<Native.AtaPassThroughEx>(),
                AtaFlags = Native.AtaFlagsDataIn | Native.AtaFlagsReady,
                DataTransferLength = dataSize,
                TimeOutValue = 5,
                DataBufferOffset = dataPointer,
                PreviousTaskFile = new byte[8],
                CurrentTaskFile = new byte[8],
            };

            packet.CurrentTaskFile[0] = 0xD0; // функция SMART READ DATA
            packet.CurrentTaskFile[1] = 0x01; // один сектор
            packet.CurrentTaskFile[2] = 0x00;
            packet.CurrentTaskFile[3] = 0x4F;
            packet.CurrentTaskFile[4] = 0xC2;
            packet.CurrentTaskFile[5] = driveHead;
            packet.CurrentTaskFile[6] = 0xB0; // команда SMART

            Marshal.StructureToPtr(packet, buffer, false);

            bool ok = Native.DeviceIoControl(
                handle,
                Native.IoctlAtaPassThrough,
                buffer,
                headerSize,
                buffer,
                headerSize + dataSize,
                out _,
                IntPtr.Zero);

            if (!ok)
            {
                return null;
            }

            var result = Marshal.PtrToStructure<Native.AtaPassThroughEx>(buffer);
            if (result.CurrentTaskFile is null || (result.CurrentTaskFile[6] & 0x01) != 0)
            {
                return null;
            }

            byte[] smart = new byte[dataSize];
            Marshal.Copy(dataPointer, smart, 0, dataSize);
            return ParseSmartTemperature(smart);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    /// <summary>Ищет температуру в таблице SMART-атрибутов (194, 190, 195).</summary>
    private static double? ParseSmartTemperature(byte[] smart)
    {
        // 30 атрибутов по 12 байт; таблица начинается с байта 2.
        for (int i = 0; i < 30; i++)
        {
            int offset = 2 + i * 12;
            if (offset + 12 > smart.Length)
            {
                break;
            }

            byte id = smart[offset];
            if (id == 0)
            {
                break;
            }

            if (id is 194 or 190 or 195)
            {
                // Raw[0] — текущая температура в градусах Цельсия.
                byte raw = smart[offset + 5];
                if (raw > 0 && raw < 120)
                {
                    return raw;
                }
            }
        }

        return null;
    }

    private static class Native
    {
        public const uint FileShareRead = 0x00000001;
        public const uint FileShareWrite = 0x00000002;
        public const uint OpenExisting = 3;
        public const uint GenericRead = 0x80000000;
        public const uint GenericWrite = 0x40000000;

        public const uint IoctlStorageQueryProperty = 0x002D1400;
        public const uint IoctlStorageGetDeviceNumber = 0x002D1080;
        public const uint IoctlDiskGetLengthInfo = 0x0007405C;
        public const uint IoctlAtaPassThrough = 0x0004D02C;

        public const uint StorageDeviceProperty = 0;
        public const uint StorageDeviceSeekPenaltyProperty = 7;
        public const uint StorageDeviceTemperatureProperty = 52;

        public const int BusTypeNvme = 17;

        public const ushort AtaFlagsReady = 0x01;
        public const ushort AtaFlagsDataIn = 0x02;

        [StructLayout(LayoutKind.Sequential)]
        public struct StoragePropertyQuery
        {
            public uint PropertyId;
            public uint QueryType;
            public byte AdditionalParameters;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct StorageDeviceNumber
        {
            public int DeviceType;
            public int DeviceNumber;
            public int PartitionNumber;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct AtaPassThroughEx
        {
            public ushort Length;
            public ushort AtaFlags;
            public byte PathId;
            public byte TargetId;
            public byte Lun;
            public byte ReservedAsUchar;
            public uint DataTransferLength;
            public uint TimeOutValue;
            public uint ReservedAsUlong;
            public IntPtr DataBufferOffset;

            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 8)]
            public byte[] PreviousTaskFile;

            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 8)]
            public byte[] CurrentTaskFile;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct MemoryStatusEx
        {
            public uint Length;
            public uint MemoryLoad;
            public ulong TotalPhys;
            public ulong AvailPhys;
            public ulong TotalPageFile;
            public ulong AvailPageFile;
            public ulong TotalVirtual;
            public ulong AvailVirtual;
            public ulong AvailExtendedVirtual;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern SafeFileHandle CreateFile(
            string fileName,
            uint desiredAccess,
            uint shareMode,
            IntPtr securityAttributes,
            uint creationDisposition,
            uint flagsAndAttributes,
            IntPtr templateFile);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool DeviceIoControl(
            SafeFileHandle device,
            uint controlCode,
            ref StoragePropertyQuery input,
            int inputSize,
            byte[] output,
            int outputSize,
            out int bytesReturned,
            IntPtr overlapped);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool DeviceIoControl(
            SafeFileHandle device,
            uint controlCode,
            IntPtr input,
            int inputSize,
            IntPtr output,
            int outputSize,
            out int bytesReturned,
            IntPtr overlapped);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool DeviceIoControl(
            SafeFileHandle device,
            uint controlCode,
            IntPtr input,
            int inputSize,
            out StorageDeviceNumber output,
            int outputSize,
            out int bytesReturned,
            IntPtr overlapped);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern uint GetSystemFirmwareTable(uint provider, uint tableId, IntPtr buffer, uint size);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GetLogicalProcessorInformationEx(int relationshipType, IntPtr buffer, ref uint returnedLength);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx buffer);
    }
}

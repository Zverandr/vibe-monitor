using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace CpuRamMonitor;

public partial class MainWindow : Window
{
    // 120 точек при обновлении дважды в секунду — это 60 секунд истории.
    private const int MaxPoints = 120;
    private const double DefaultMargin = 24;
    private const double EdgeMargin = 8;
    private static readonly TimeSpan RefreshInterval = TimeSpan.FromMilliseconds(500);
    private const double MinNetChartMax = 128 * 1024; // 128 КБ/с

    // Локальный адрес меняется редко; внешний IP опрашиваем ещё реже,
    // а при отсутствии сети — повторяем через минуту.
    private static readonly TimeSpan LocalIpInterval = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ExternalIpInterval = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan ExternalIpRetryInterval = TimeSpan.FromSeconds(60);

    private readonly SystemMonitor _monitor = new();
    private readonly HardwareInfo _hardware = new();
    private readonly GpuLoadMonitor _gpu = new();
    private readonly CpuCoreMonitor _cores = new();
    private readonly List<double> _ramHistory = new(MaxPoints);
    private readonly List<double> _diskHistory = new(MaxPoints);
    private readonly List<double> _gpuHistory = new(MaxPoints);
    private readonly List<double> _netHistory = new(MaxPoints);
    private List<double>[] _coreHistories = Array.Empty<List<double>>();
    private readonly List<CoreVisual> _coreVisuals = new();
    private readonly DispatcherTimer _timer;
    private readonly DispatcherTimer _viewportTimer;
    private readonly DispatcherTimer _reportTimer;
    private readonly AppState _state;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Brush _tempNormal;
    private readonly Brush _tempWarm;
    private readonly Brush _tempHot;
    private readonly Brush _cpuAccent;
    private readonly Brush _coreNormalFill;
    private readonly Brush _coreWarmFill;
    private readonly Brush _coreHotFill;
    private double _netChartMax = MinNetChartMax;
    private string? _externalIp;
    private bool _externalIpBusy;
    private IReadOnlyList<TemperatureZone> _lastTemperatures = Array.Empty<TemperatureZone>();
    private readonly List<TextBlock> _diskTemperatures = new();
    private readonly List<DiskSpaceRow> _diskSpaces = new();
    private readonly Dictionary<int, TextBlock> _diskLoads = new();
    private IReadOnlyDictionary<int, double>? _diskBusy;
    private string? _diskSignature;
    private long _uptimeMinutes = -1;
    private bool _disksBusy;
    private DateTime _nextDiskCheck = DateTime.MinValue;
    private DateTime _nextLocalIpCheck = DateTime.MinValue;
    private DateTime _nextExternalIpCheck = DateTime.MinValue;
    private bool _defaultPlacement;
    private bool _reportNeedsExternalIp;

    public MainWindow()
    {
        InitializeComponent();

        _tempNormal = (Brush)FindResource("TempNormal");
        _tempWarm = (Brush)FindResource("TempWarm");
        _tempHot = (Brush)FindResource("TempHot");
        _cpuAccent = (Brush)FindResource("CpuAccent");
        _coreNormalFill = new SolidColorBrush(Color.FromArgb(0x38, 0x55, 0xB9, 0xFF));
        _coreWarmFill = new SolidColorBrush(Color.FromArgb(0x38, 0xFF, 0xC4, 0x6B));
        _coreHotFill = new SolidColorBrush(Color.FromArgb(0x38, 0xFF, 0x8A, 0x8A));

        _state = AppState.Load();
        Topmost = _state.Topmost;

        if (_state.X is double x && _state.Y is double y && IsOnScreen(x, y))
        {
            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = x;
            Top = y;
        }
        else
        {
            PlaceDefault();
            _defaultPlacement = true;
        }

        _timer = new DispatcherTimer { Interval = RefreshInterval };
        _timer.Tick += (_, _) => UpdateStats();

        // Размер окна меняется по мере появления данных; проверяем границы
        // экрана один раз, когда раскладка успокоилась, а не на каждый шаг.
        _viewportTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(600) };
        _viewportTimer.Tick += (_, _) =>
        {
            _viewportTimer.Stop();
            EnsureVisible();

            if (_defaultPlacement)
            {
                PlaceDefault();
                _defaultPlacement = false;
            }

            RememberPosition();
        };

        // Отчёт пишем, когда уже подтянулись накопители и внешний IP:
        // первый опрос SMART и сети занимает несколько секунд.
        _reportTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(6) };
        _reportTimer.Tick += (_, _) =>
        {
            _reportTimer.Stop();
            WriteReport();
        };
    }

    private void Window_Loaded(object sender, RoutedEventArgs e)
    {
        TopmostItem.IsChecked = Topmost;

        // Версия без прав администратора писала автозапуск в HKCU\Run.
        // Переносим его в задачу планировщика, чтобы не было запроса UAC при входе.
        Autostart.MigrateFromRunKey();
        AutostartItem.IsChecked = Autostart.IsEnabled();

        SwapTempItem.IsChecked = _state.SwapTemperatureZones;

        // Запоминаем базовые значения, чтобы первый тик таймера уже показал загрузку.
        Sample prime = _monitor.Sample();
        _cores.Sample(); // первый замер только запоминает счётчики
        UpdateMemoryText(prime.Memory);
        UpdateHardware();
        UpdateWindowsInfo();
        UpdateUserName();
        UpdateTemperatures(prime.Temperatures);
        RefreshDisksAsync();

        _ = ProbeGpuAsync();

        RefreshLocalNetwork();
        _ = RefreshExternalIpAsync();

        _timer.Start();
        _reportTimer.Start();
    }

    private void Window_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        _timer.Stop();
        _viewportTimer.Stop();
        _reportTimer.Stop();
        _lifetime.Cancel();
        RememberPosition();
        _gpu.Dispose();
        _monitor.Dispose();
    }

    /// <summary>
    /// Сохраняет рядом с программой текстовый отчёт со всеми показанными
    /// параметрами. Имя файла — дата, сетевое имя компьютера и пользователь.
    /// </summary>
    private void WriteReport()
    {
        if (Root.Child is not DependencyObject content)
        {
            return;
        }

        if (ReportWriter.Write(content) is not null)
        {
            // Если внешний IP ещё не пришёл, обновим отчёт, когда он появится.
            _reportNeedsExternalIp = _externalIp is null;
        }
    }

    private void UpdateStats()
    {
        Sample sample = _monitor.Sample();

        if (sample.CpuPercent is double cpu)
        {
            CpuValue.Text = ToPercent(cpu);
        }

        UpdateCpuFrequency(sample.CpuPerformance);
        UpdateCpuCores();

        MemoryInfo memory = sample.Memory;
        Push(_ramHistory, memory.Percent);
        UpdateMemoryText(memory);
        DrawChart(RamCanvas, RamFill, RamLine, _ramHistory, 100);

        if (sample.DiskPercent is double disk)
        {
            Push(_diskHistory, disk);
            DiskValue.Text = ToPercent(disk);
            DrawChart(DiskCanvas, DiskFill, DiskLine, _diskHistory, 100);
        }

        _diskBusy = sample.DiskBusy;
        ApplyDiskLoads();

        NetworkInfo network = sample.Network;
        if (network.Available)
        {
            double total = network.DownBytesPerSecond + network.UpBytesPerSecond;
            Push(_netHistory, total);

            NetSpeeds.Text = $"↓ {FormatSpeed(network.DownBytesPerSecond)}   ↑ {FormatSpeed(network.UpBytesPerSecond)}";

            double peak = _netHistory.Count > 0 ? _netHistory.Max() : 0;
            _netChartMax = Math.Max(MinNetChartMax, peak * 1.15);
            DrawChart(NetCanvas, NetFill, NetLine, _netHistory, _netChartMax);
        }

        UpdateGpu();

        DateTime now = DateTime.UtcNow;
        if (now >= _nextLocalIpCheck)
        {
            RefreshLocalNetwork();
        }

        if (now >= _nextExternalIpCheck && !_externalIpBusy)
        {
            _ = RefreshExternalIpAsync();
        }

        _lastTemperatures = sample.Temperatures;
        UpdateTemperatures(_lastTemperatures);

        // SMART-запросы медленные — читаем их в фоне и не чаще раза в 5 секунд.
        if (DateTime.UtcNow >= _nextDiskCheck)
        {
            RefreshDisksAsync();
        }

        UpdateUptime();
    }

    /// <summary>
    /// Счётчики «GPU Engine» публикует только Windows 10/11 с драйвером WDDM 2.0.
    /// Проверяем их в фоне, чтобы WMI-запрос не задерживал первый кадр, и
    /// прячем строку целиком на Windows 7 и старых видеодрайверах.
    /// </summary>
    private async Task ProbeGpuAsync()
    {
        bool available;
        try
        {
            available = await Task.Run(() =>
            {
                _gpu.Prime();
                return !_gpu.IsUnavailable;
            });
        }
        catch
        {
            return;
        }

        if (_lifetime.IsCancellationRequested)
        {
            return;
        }

        if (!available)
        {
            GpuStatsPanel.Visibility = Visibility.Collapsed;
            return;
        }

        GpuStatsPanel.Visibility = Visibility.Visible;
        UpdateGpu();
    }

    private void UpdateGpu()
    {
        if (GpuStatsPanel.Visibility != Visibility.Visible)
        {
            return;
        }

        GpuLoadSample? sample = _gpu.Sample();
        if (sample is not GpuLoadSample gpu)
        {
            return;
        }

        Push(_gpuHistory, gpu.Percent);
        GpuValue.Text = ToPercent(gpu.Percent);
        GpuDetail.Text = FormatGpuEngines(gpu.Engines);
        DrawChart(GpuCanvas, GpuFill, GpuLine, _gpuHistory, 100);
    }

    /// <summary>Два самых загруженных движка: «3D», «Copy», «Video Decode» и т. п.</summary>
    private static string FormatGpuEngines(IReadOnlyList<KeyValuePair<string, double>> engines)
    {
        if (engines.Count == 0)
        {
            return string.Empty;
        }

        var names = new List<string>(2);
        foreach (KeyValuePair<string, double> engine in engines)
        {
            if (engine.Value < 0.5)
            {
                continue;
            }

            names.Add(engine.Key);
            if (names.Count == 2)
            {
                break;
            }
        }

        // Видеокарта простаивает — показываем основной движок, обычно 3D.
        if (names.Count == 0)
        {
            names.Add(engines[0].Key);
        }

        return string.Join(" · ", names);
    }

    /// <summary>
    /// Текущая частота процессора в МГц: номинальная частота × процент
    /// производительности (ниже 100% — энергосбережение, выше — турбо).
    /// </summary>
    private void UpdateCpuFrequency(double? performance)
    {
        int baseMhz = HardwareInfo.Cpu.BaseMhz;

        if (performance is not double percent || baseMhz <= 0 || percent <= 0)
        {
            CpuMhzText.Text = string.Empty;
            CpuMhzText.Visibility = Visibility.Collapsed;
            return;
        }

        double mhz = baseMhz * percent / 100.0;
        double rounded = Math.Round(mhz / 10.0) * 10;

        CpuMhzText.Text = $"{rounded:0} МГц";
        CpuMhzText.ToolTip = $"Текущая частота процессора\nНоминал: {baseMhz} МГц";
        CpuMhzText.Visibility = Visibility.Visible;
    }

    /// <summary>
    /// Квадратик на каждый логический процессор с собственной историей загрузки.
    /// Ширина окна делится поровну между потоками, проценты не подписываются.
    /// </summary>
    private void UpdateCpuCores()
    {
        double[]? loads = _cores.Sample();
        if (loads is null || loads.Length == 0)
        {
            return;
        }

        if (_coreVisuals.Count != loads.Length)
        {
            BuildCpuCoreSquares(loads.Length);
        }

        for (int i = 0; i < loads.Length && i < _coreVisuals.Count; i++)
        {
            double load = loads[i];
            Push(_coreHistories[i], load);

            CoreVisual visual = _coreVisuals[i];
            visual.Line.Stroke = load >= 85 ? _tempHot : load >= 60 ? _tempWarm : _cpuAccent;
            visual.Fill.Fill = load >= 85 ? _coreHotFill : load >= 60 ? _coreWarmFill : _coreNormalFill;

            DrawCoreChart(i);
        }
    }

    private void BuildCpuCoreSquares(int count)
    {
        CpuCorePanel.Children.Clear();
        _coreVisuals.Clear();
        _coreHistories = new List<double>[count];

        // Высота зависит от числа потоков; ширину UniformGrid делит поровну.
        double height = count <= 4 ? 34 : count <= 6 ? 28 : 24;

        for (int i = 0; i < count; i++)
        {
            _coreHistories[i] = new List<double>(MaxPoints);

            var border = new Border
            {
                Height = height,
                Margin = new Thickness(1.5, 0, 1.5, 0),
                CornerRadius = new CornerRadius(4),
                Background = new SolidColorBrush(Color.FromArgb(0x1A, 0xFF, 0xFF, 0xFF)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(0x24, 0xFF, 0xFF, 0xFF)),
                BorderThickness = new Thickness(1),
                ToolTip = $"Логический процессор {i + 1}: загрузка и история за 60 секунд",
            };

            var canvas = new Canvas
            {
                ClipToBounds = true,
                Background = Brushes.Transparent,
                Margin = new Thickness(2, 2, 2, 2),
            };

            var fill = new Polygon { Fill = _coreNormalFill };
            var line = new Polyline
            {
                Stroke = _cpuAccent,
                StrokeThickness = 1.2,
                StrokeLineJoin = PenLineJoin.Round,
            };

            canvas.Children.Add(fill);
            canvas.Children.Add(line);

            int index = i;
            canvas.SizeChanged += (_, _) => DrawCoreChart(index);

            border.Child = canvas;
            CpuCorePanel.Children.Add(border);

            _coreVisuals.Add(new CoreVisual(canvas, fill, line));
        }
    }

    private void DrawCoreChart(int index)
    {
        if (index < 0 || index >= _coreVisuals.Count || index >= _coreHistories.Length)
        {
            return;
        }

        CoreVisual visual = _coreVisuals[index];
        DrawChart(visual.Canvas, visual.Fill, visual.Line, _coreHistories[index], 100);
    }

    private sealed class CoreVisual
    {
        public CoreVisual(Canvas canvas, Polygon fill, Polyline line)
        {
            Canvas = canvas;
            Fill = fill;
            Line = line;
        }

        public Canvas Canvas { get; }

        public Polygon Fill { get; }

        public Polyline Line { get; }
    }

    /// <summary>
    /// Windows без драйвера датчиков отдаёт температуры только через ACPI-зоны.
    /// Первую зону считаем процессором, вторую — чипсетом; порядок можно
    /// поменять в меню, если на конкретной плате он другой.
    /// </summary>
    private void UpdateTemperatures(IReadOnlyList<TemperatureZone> zones)
    {
        TemperatureZone? cpu = null;
        TemperatureZone? chipset = null;

        if (zones.Count > 0)
        {
            cpu = zones[0];
        }

        if (zones.Count > 1)
        {
            chipset = zones[1];
        }

        if (_state.SwapTemperatureZones && zones.Count > 1)
        {
            (cpu, chipset) = (chipset, cpu);
        }

        // Нет данных — температуру не показываем совсем, чтобы не держать прочерк.
        CpuTempText.Visibility = cpu is null ? Visibility.Collapsed : Visibility.Visible;
        ChipsetTempText.Visibility = chipset is null ? Visibility.Collapsed : Visibility.Visible;

        ApplyTemperature(CpuTempText, cpu);
        ApplyTemperature(ChipsetTempText, chipset);
    }

    private void ApplyTemperature(TextBlock block, TemperatureZone? zone)
    {
        if (zone is not TemperatureZone value)
        {
            block.Text = "—";
            block.Foreground = _tempNormal;
            block.ToolTip = "Датчик недоступен: BIOS не публикует эту ACPI-зону";
            return;
        }

        block.Text = $"{value.Celsius:0.0} °C";
        block.Foreground = value.Celsius >= 75 ? _tempHot
            : value.Celsius >= 60 ? _tempWarm
            : _tempNormal;
        block.ToolTip = $"ACPI-зона {value.Name}. Windows получает её от BIOS; " +
                        "без отдельного драйвера датчиков значение может быть приблизительным.";
    }

    /// <summary>Ядра/потоки и модели: процессор, видеокарта, чипсет, материнская плата, модули памяти.</summary>
    private void UpdateHardware()
    {
        CpuHardware cpu = HardwareInfo.Cpu;

        if (cpu.Cores > 0)
        {
            CpuDetail.Text = $"{cpu.Cores} {Plural(cpu.Cores, "ядро", "ядра", "ядер")} / " +
                             $"{cpu.Threads} {Plural(cpu.Threads, "поток", "потока", "потоков")}";
            CpuDetail.Visibility = Visibility.Visible;
        }
        else
        {
            CpuDetail.Visibility = Visibility.Collapsed;
        }

        if (string.IsNullOrWhiteSpace(cpu.Name))
        {
            ProcessorText.Text = string.Empty;
            ProcessorText.Visibility = Visibility.Collapsed;
        }
        else
        {
            ProcessorText.Text = ShortenHardwareName(cpu.Name);
            ProcessorText.ToolTip = cpu.Name;
            ProcessorText.Visibility = Visibility.Visible;
        }

        UpdateGpuHardware();

        BoardHardware board = HardwareInfo.Board;

        // В блоке CPU оставляем только чипсет: модель платы убрана, чтобы не
        // удлинять строку.
        if (board.Chipset.Length > 0)
        {
            PlatformText.Text = board.Chipset;
            PlatformText.ToolTip = $"{board.Chipset} — чипсет материнской платы";
            PlatformText.Visibility = Visibility.Visible;
        }
        else
        {
            PlatformText.Text = string.Empty;
            PlatformText.Visibility = Visibility.Collapsed;
        }

        RamHardware ram = HardwareInfo.Ram;
        int moduleCount = ram.Modules.Count;

        if (moduleCount > 0)
        {
            RamModules.Text = $"{moduleCount} {Plural(moduleCount, "модуль", "модуля", "модулей")}";
            RamModules.ToolTip = $"Установлено модулей памяти: {moduleCount}";
            RamModules.Visibility = Visibility.Visible;
        }
        else
        {
            RamModules.Visibility = Visibility.Collapsed;
        }

        UpdateRamModel(ram);
    }

    /// <summary>Модель видеокарты и версия драйвера — в строке под графиком GPU.</summary>
    private void UpdateGpuHardware()
    {
        GpuHardware gpu = HardwareInfo.Gpu;

        if (gpu.Gpus.Count == 0)
        {
            GpuText.Text = string.Empty;
            GpuText.Visibility = Visibility.Collapsed;
            return;
        }

        string models = string.Join(
            " · ",
            gpu.Gpus.Select(g => ShortenHardwareName(g.Name)));

        List<string> drivers = gpu.Gpus
            .Select(g => g.DriverVersion)
            .Where(v => v.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (drivers.Count > 0)
        {
            models += (drivers.Count == 1 ? " · драйвер " : " · драйверы ") +
                      string.Join(" · ", drivers);
        }

        GpuText.Text = models;
        GpuText.ToolTip = string.Join(
            "\n",
            gpu.Gpus.Select(g =>
            {
                string driver = g.DriverVersion.Length > 0 ? $"\nДрайвер: {g.DriverVersion}" : string.Empty;
                string pnp = g.PnpDeviceId.Length > 0 ? $"\n{g.PnpDeviceId}" : string.Empty;
                return g.Name + driver + pnp;
            }));
        GpuText.Visibility = Visibility.Visible;
    }

    /// <summary>Модель, тип (DDR3/DDR4/…) и рабочая частота модулей памяти из SMBIOS.</summary>
    private void UpdateRamModel(RamHardware ram)
    {
        if (ram.Modules.Count == 0)
        {
            RamModelText.Text = string.Empty;
            RamModelText.Visibility = Visibility.Collapsed;
            return;
        }

        // Одинаковые модули сворачиваем в «2 × модель».
        List<string> groups = ram.Modules
            .GroupBy(BuildModuleName)
            .Select(g => g.Count() > 1 ? $"{g.Count()} × {g.Key}" : g.Key)
            .ToList();

        string details = string.Join(
            "\n",
            ram.Modules.Select(m =>
            {
                string spec = FormatMemorySpec(m);
                string size = m.SizeBytes > 0 ? $" · {ToGb(m.SizeBytes):0.#} ГБ" : string.Empty;
                return BuildModuleName(m) + (spec.Length > 0 ? $" · {spec}" : string.Empty) + size;
            }));

        // Тип и частота: «DDR3 · 1600 МГц». Если модули разные — перечисляем оба варианта.
        List<string> specs = ram.Modules
            .Select(FormatMemorySpec)
            .Where(s => s.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        string text = string.Join(" · ", groups);
        if (specs.Count > 0)
        {
            text += " · " + string.Join(" · ", specs);
        }

        RamModelText.Text = text;
        RamModelText.ToolTip = details;
        RamModelText.Visibility = Visibility.Visible;
    }

    /// <summary>«DDR3 · 1600 МГц» — тип и фактическая частота модуля.</summary>
    private static string FormatMemorySpec(RamModule module)
    {
        string speed = module.SpeedMhz > 0 ? $"{module.SpeedMhz} МГц" : string.Empty;

        if (module.MemoryType.Length > 0 && speed.Length > 0)
        {
            return $"{module.MemoryType} · {speed}";
        }

        return module.MemoryType.Length > 0 ? module.MemoryType : speed;
    }

    private static string BuildModuleName(RamModule module)
    {
        string name = $"{module.Manufacturer} {module.PartNumber}".Trim();
        return name.Length > 0 ? name : "без модели";
    }

    /// <summary>«Intel(R) Core(TM) i5-3470 CPU @ 3.20GHz» → «Intel Core i5-3470».</summary>
    private static string ShortenHardwareName(string name)
    {
        string result = name.Replace("(R)", string.Empty).Replace("(TM)", string.Empty);

        int cpuAt = result.IndexOf(" CPU @", StringComparison.OrdinalIgnoreCase);
        if (cpuAt > 0)
        {
            result = result.Substring(0, cpuAt);
        }

        while (result.Contains("  ", StringComparison.Ordinal))
        {
            result = result.Replace("  ", " ");
        }

        return result.Trim();
    }

    /// <summary>«ASUSTeK COMPUTER INC.» → «ASUS», «Micro-Star International» → «MSI».</summary>
    private static string ShortenBoardVendor(string manufacturer)
    {
        string name = manufacturer.Trim();

        if (name.Length == 0)
        {
            return string.Empty;
        }

        if (name.Contains("ASUSTeK", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("ASUS", StringComparison.OrdinalIgnoreCase))
        {
            return "ASUS";
        }

        if (name.Contains("Gigabyte", StringComparison.OrdinalIgnoreCase))
        {
            return "Gigabyte";
        }

        if (name.Contains("Micro-Star", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("MSI", StringComparison.OrdinalIgnoreCase))
        {
            return "MSI";
        }

        if (name.Contains("ASRock", StringComparison.OrdinalIgnoreCase))
        {
            return "ASRock";
        }

        if (name.Contains("Biostar", StringComparison.OrdinalIgnoreCase))
        {
            return "Biostar";
        }

        return name;
    }

    /// <summary>Имя учётной записи, под которой запущен виджет.</summary>
    private void UpdateUserName()
    {
        string userName = Environment.UserName;

        if (string.IsNullOrWhiteSpace(userName))
        {
            UserNameText.Visibility = Visibility.Collapsed;
            return;
        }

        string domain = Environment.UserDomainName;

        UserNameText.Text = userName;
        UserNameText.ToolTip = string.IsNullOrWhiteSpace(domain)
            ? "Нажмите, чтобы скопировать"
            : $"{domain}\\{userName} — нажмите, чтобы скопировать";
        UserNameText.Visibility = Visibility.Visible;
    }

    /// <summary>Редакция и сборка Windows (10/11/7 и т.д.).</summary>
    private void UpdateWindowsInfo()
    {
        WindowsInfo info = WindowsInfoReader.Read();

        WindowsText.Text = info.Release.Length > 0
            ? $"{info.Name} {info.Release}"
            : info.Name;

        if (info.Build.Length > 0)
        {
            WindowsBuildText.Text = $"сборка {info.Build} · " +
                                    (info.Is64Bit ? "x64" : "x86");
            WindowsBuildText.Visibility = Visibility.Visible;
        }
        else
        {
            WindowsBuildText.Text = string.Empty;
            WindowsBuildText.Visibility = Visibility.Collapsed;
        }
    }

    /// <summary>Время работы Windows и дата/время её запуска.</summary>
    private void UpdateUptime()
    {
        UptimeInfo info = UptimeReader.Read();

        // Достаточно обновлять раз в минуту, чтобы текст не дёргался.
        long minutes = (long)info.Uptime.TotalMinutes;
        if (minutes == _uptimeMinutes)
        {
            return;
        }

        _uptimeMinutes = minutes;

        BootTimeText.Text = info.BootTime.ToString("dd.MM.yyyy HH:mm");
        BootTimeText.ToolTip = "Дата и время запуска Windows";

        UptimeText.Text = FormatUptime(info.Uptime);
        UptimeText.ToolTip = "Время непрерывной работы системы";
    }

    private static string FormatUptime(TimeSpan value)
    {
        if (value.TotalDays >= 1)
        {
            return $"{(int)value.TotalDays} д {value.Hours} ч";
        }

        if (value.TotalHours >= 1)
        {
            return $"{(int)value.TotalHours} ч {value.Minutes} мин";
        }

        return $"{Math.Max(0, value.Minutes)} мин";
    }

    private async void RefreshDisksAsync()
    {
        if (_disksBusy)
        {
            return;
        }

        _disksBusy = true;
        _nextDiskCheck = DateTime.UtcNow + TimeSpan.FromSeconds(5);

        try
        {
            IReadOnlyList<DiskHardware> disks = await Task.Run(() => _hardware.Disks());

            if (_lifetime.IsCancellationRequested)
            {
                return;
            }

            UpdateDisks(disks);
        }
        catch
        {
            // Накопители — дополнительная информация; сбой чтения не должен ронять виджет.
        }
        finally
        {
            _disksBusy = false;
        }
    }

    private void UpdateDisks(IReadOnlyList<DiskHardware> disks)
    {
        string signature = string.Join(
            "|",
            disks.Select(d => $"{d.Index}:{d.Model}:{d.SizeBytes}:{d.Space?.TotalBytes ?? 0}"));

        if (!string.Equals(signature, _diskSignature, StringComparison.Ordinal))
        {
            _diskSignature = signature;
            BuildDiskRows(disks);
        }

        for (int i = 0; i < disks.Count && i < _diskTemperatures.Count; i++)
        {
            ApplyDiskTemperature(_diskTemperatures[i], disks[i]);

            if (i < _diskSpaces.Count)
            {
                ApplyDiskSpace(_diskSpaces[i], disks[i]);
            }
        }

        if (disks.Count == 0)
        {
            DiskSummaryText.Text = string.Empty;
            DiskSummaryText.Visibility = Visibility.Collapsed;
            DiskSummaryText.ToolTip = "Внутренние накопители не найдены";
            return;
        }

        int solid = disks.Count(d => d.Kind == DiskKind.SolidState);
        int mechanical = disks.Count(d => d.Kind == DiskKind.Mechanical);
        int other = disks.Count - solid - mechanical;

        List<string> parts = new() { $"SSD {solid}", $"HDD {mechanical}" };
        if (other > 0)
        {
            parts.Add($"другие {other}");
        }

        DiskSummaryText.Text = string.Join(" · ", parts);
        DiskSummaryText.Visibility = Visibility.Visible;
        DiskSummaryText.ToolTip = $"Внутренних накопителей: SSD {solid}, HDD {mechanical}" +
                                  (other > 0 ? $", прочих {other}" : string.Empty);
    }

    private void BuildDiskRows(IReadOnlyList<DiskHardware> disks)
    {
        DiskList.Children.Clear();
        _diskTemperatures.Clear();
        _diskSpaces.Clear();
        _diskLoads.Clear();

        foreach (DiskHardware disk in disks)
        {
            var row = new Grid { Margin = new Thickness(0, 4, 0, 0) };
            row.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            row.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            row.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            row.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            string tooltip = disk.Model;
            if (!string.IsNullOrWhiteSpace(disk.Serial))
            {
                tooltip += $"\nS/N {disk.Serial}";
            }

            tooltip += $"\nФизический диск {disk.Index}";

            // Первая строка: название модели во всю ширину, с переносом.
            var model = new TextBlock
            {
                Text = string.IsNullOrWhiteSpace(disk.Model) ? KindName(disk.Kind) : disk.Model,
                FontSize = 9.5,
                Foreground = (Brush)FindResource("TextPrimary"),
                TextWrapping = TextWrapping.Wrap,
                VerticalAlignment = VerticalAlignment.Center,
                ToolTip = tooltip,
            };
            Grid.SetColumnSpan(model, 2);

            var temperature = new TextBlock
            {
                Text = "—",
                Style = (Style)FindResource("TempValue"),
                ToolTip = tooltip + "\nДатчик температуры диска",
                Margin = new Thickness(disks.Count > 1 ? 6 : 0, 0, 0, 0),
            };

            // Вторая строка: тип и объём слева; загрузка и температура справа.
            var right = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center,
            };
            Grid.SetRow(right, 1);
            Grid.SetColumn(right, 1);

            if (disks.Count > 1)
            {
                var load = new TextBlock
                {
                    Text = "—",
                    FontSize = 9,
                    Foreground = _tempNormal,
                    VerticalAlignment = VerticalAlignment.Center,
                    ToolTip = "Загрузка диска: время активности",
                };

                right.Children.Add(load);
                _diskLoads[disk.Index] = load;
            }

            right.Children.Add(temperature);

            // Вторая строка: тип и объём слева, загрузка и температура справа.
            var type = new TextBlock
            {
                Text = $"{KindName(disk.Kind)} · {FormatCapacity(disk.SizeBytes)}",
                Style = (Style)FindResource("IpLabel"),
                ToolTip = tooltip,
            };
            Grid.SetRow(type, 1);

            row.Children.Add(model);
            row.Children.Add(type);
            row.Children.Add(right);
            _diskTemperatures.Add(temperature);

            // Инфографика места: занятая часть полосы и подпись под ней.
            DiskSpaceRow? spaceRow = null;
            if (disk.Space is DiskSpace space && space.TotalBytes > 0)
            {
                var bar = new Grid
                {
                    Height = 5,
                    Margin = new Thickness(0, 3, 0, 0),
                    ToolTip = "Заполнение тома: занято и свободно",
                };

                var usedColumn = new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) };
                var freeColumn = new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) };
                bar.ColumnDefinitions.Add(usedColumn);
                bar.ColumnDefinitions.Add(freeColumn);

                var usedPart = new Border
                {
                    Background = (Brush)FindResource("DiskAccent"),
                    CornerRadius = new CornerRadius(2),
                };

                var freePart = new Border
                {
                    Background = new SolidColorBrush(Color.FromArgb(0x2E, 0xFF, 0xFF, 0xFF)),
                    CornerRadius = new CornerRadius(2),
                    Margin = new Thickness(1, 0, 0, 0),
                };
                Grid.SetColumn(freePart, 1);

                bar.Children.Add(usedPart);
                bar.Children.Add(freePart);
                Grid.SetRow(bar, 2);
                Grid.SetColumnSpan(bar, 2);

                var spaceLabel = new TextBlock
                {
                    FontSize = 9,
                    Foreground = (Brush)FindResource("TextMuted"),
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 2, 0, 0),
                };
                Grid.SetRow(spaceLabel, 3);
                Grid.SetColumnSpan(spaceLabel, 2);

                row.Children.Add(bar);
                row.Children.Add(spaceLabel);
                spaceRow = new DiskSpaceRow(usedColumn, freeColumn, spaceLabel);
                ApplyDiskSpace(spaceRow, disk);
            }

            _diskSpaces.Add(spaceRow ?? DiskSpaceRow.Empty);
            DiskList.Children.Add(row);
        }
    }

    private void ApplyDiskSpace(DiskSpaceRow row, DiskHardware disk)
    {
        if (disk.Space is not DiskSpace space || space.TotalBytes == 0 ||
            row.UsedColumn is null || row.FreeColumn is null || row.Label is null)
        {
            return;
        }

        double total = space.TotalBytes;
        double used = Math.Min(space.UsedBytes, space.TotalBytes);
        double usedPart = used / total;
        int percent = (int)Math.Round(usedPart * 100);

        row.UsedColumn.Width = new GridLength(usedPart, GridUnitType.Star);
        row.FreeColumn.Width = new GridLength(1 - usedPart, GridUnitType.Star);

        row.Label.Text = $"{FormatCapacity(space.UsedBytes)} занято · " +
                         $"{FormatCapacity(space.FreeBytes)} свободно";
        row.Label.ToolTip = $"Всего {FormatCapacity(space.TotalBytes)} · " +
                            $"занято {percent}% · свободно {100 - percent}%";
    }

    /// <summary>Строки инфографики места; null-поля — диск без смонтированных томов.</summary>
    private sealed class DiskSpaceRow
    {
        public static readonly DiskSpaceRow Empty = new(null, null, null);

        public DiskSpaceRow(ColumnDefinition? usedColumn, ColumnDefinition? freeColumn, TextBlock? label)
        {
            UsedColumn = usedColumn;
            FreeColumn = freeColumn;
            Label = label;
        }

        public ColumnDefinition? UsedColumn { get; }

        public ColumnDefinition? FreeColumn { get; }

        public TextBlock? Label { get; }
    }

    /// <summary>Обновляет загрузку каждого диска в его строке (когда накопителей несколько).</summary>
    private void ApplyDiskLoads()
    {
        if (_diskLoads.Count == 0)
        {
            return;
        }

        foreach (KeyValuePair<int, TextBlock> pair in _diskLoads)
        {
            if (_diskBusy is not null && _diskBusy.TryGetValue(pair.Key, out double percent))
            {
                pair.Value.Text = ToPercent(percent);
                pair.Value.Foreground = percent >= 85 ? _tempHot
                    : percent >= 60 ? _tempWarm
                    : _tempNormal;
                pair.Value.Visibility = Visibility.Visible;
            }
            else
            {
                pair.Value.Visibility = Visibility.Collapsed;
            }
        }
    }

    private void ApplyDiskTemperature(TextBlock block, DiskHardware disk)
    {
        if (disk.Celsius is not double celsius || celsius <= 0 || celsius >= 120)
        {
            // Диск не сообщает температуру — значение датчика не показываем.
            block.Visibility = Visibility.Collapsed;
            return;
        }

        block.Visibility = Visibility.Visible;
        block.Text = $"{celsius:0.0} °C";
        block.Foreground = celsius >= 75 ? _tempHot
            : celsius >= 60 ? _tempWarm
            : _tempNormal;
    }

    private static string KindName(DiskKind kind) => kind switch
    {
        DiskKind.SolidState => "SSD",
        DiskKind.Mechanical => "HDD",
        _ => "ДИСК",
    };

    private static string FormatCapacity(ulong bytes)
    {
        if (bytes == 0)
        {
            return "?";
        }

        double gigabytes = bytes / 1_000_000_000.0;

        if (gigabytes >= 1000)
        {
            return $"{gigabytes / 1000:0.#} ТБ";
        }

        return gigabytes >= 1
            ? $"{gigabytes:0} ГБ"
            : $"{bytes / 1_000_000.0:0} МБ";
    }

    /// <summary>Русские формы множественного числа: 1 ядро, 2 ядра, 5 ядер.</summary>
    private static string Plural(int count, string one, string few, string many)
    {
        int mod100 = count % 100;
        if (mod100 is >= 11 and <= 14)
        {
            return many;
        }

        return (count % 10) switch
        {
            1 => one,
            >= 2 and <= 4 => few,
            _ => many,
        };
    }

    private void SwapTemperatures_Click(object sender, RoutedEventArgs e)
    {
        _state.SwapTemperatureZones = SwapTempItem.IsChecked;
        _state.Save();
        UpdateTemperatures(_lastTemperatures);
    }

    /// <summary>Локальные адреса читаются быстро, без сети.</summary>
    private void RefreshLocalNetwork()
    {
        _nextLocalIpCheck = DateTime.UtcNow + LocalIpInterval;

        LocalNetworkInfo info = NetworkAddresses.GetLocalNetwork();

        LocalIpText.Text = info.Address ?? "—";
        GatewayText.Text = info.Gateway ?? "—";
        DnsText.Text = info.DnsServers.Count > 0 ? string.Join(", ", info.DnsServers) : "—";
        ComputerNameText.Text = string.IsNullOrWhiteSpace(info.ComputerName) ? "—" : info.ComputerName;

        // Скорость линка активного адаптера: 1 Гбит/с, 100 Мбит/с и т.п.
        if (info.LinkSpeedBitsPerSecond > 0)
        {
            LinkSpeedText.Text = FormatLinkSpeed(info.LinkSpeedBitsPerSecond);
            LinkSpeedText.ToolTip = string.IsNullOrWhiteSpace(info.AdapterName)
                ? "Скорость соединения активного адаптера"
                : $"{info.AdapterName} — скорость соединения";
            LinkSpeedText.Visibility = Visibility.Visible;
        }
        else
        {
            // Адаптер не сообщает скорость — строку не показываем.
            LinkSpeedText.Visibility = Visibility.Collapsed;
        }

        LocalIpText.ToolTip = info.Address is null ? "Локальный адрес не найден" : "Нажмите, чтобы скопировать";
        GatewayText.ToolTip = info.Gateway is null ? "Шлюз не найден" : "Нажмите, чтобы скопировать";
        DnsText.ToolTip = info.DnsServers.Count > 0 ? "Нажмите, чтобы скопировать" : "DNS-серверы не найдены";
        ComputerNameText.ToolTip = "Нажмите, чтобы скопировать";

        UpdateRdpStatus(NetworkAddresses.GetRdpStatus());
    }

    /// <summary>Разрешён ли удалённый рабочий стол и слушается ли порт 3389.</summary>
    private void UpdateRdpStatus(RdpStatus status)
    {
        if (status.Enabled is not bool enabled)
        {
            RdpText.Text = "—";
            RdpText.ToolTip = "Не удалось прочитать настройку удалённого рабочего стола";
            return;
        }

        if (!enabled)
        {
            RdpText.Text = "выключен";
            RdpText.ToolTip = "Удалённый рабочий стол запрещён (fDenyTSConnections = 1)";
            return;
        }

        if (status.Listening)
        {
            RdpText.Text = "включён";
            RdpText.ToolTip = "Удалённый рабочий стол разрешён, порт 3389 слушается";
        }
        else
        {
            RdpText.Text = "включён, порт закрыт";
            RdpText.ToolTip = "Удалённый рабочий стол разрешён, но система не слушает порт 3389. " +
                              "Проверьте службу «Удалённые рабочие столы» (TermService) и брандмауэр.";
        }
    }

    /// <summary>Внешний IP запрашивается в фоне, чтобы не подвешивать интерфейс.</summary>
    private async Task RefreshExternalIpAsync()
    {
        if (_externalIpBusy)
        {
            return;
        }

        _externalIpBusy = true;

        // Пока идёт запрос, следующий запускаем не раньше чем через минуту.
        _nextExternalIpCheck = DateTime.UtcNow + ExternalIpRetryInterval;

        try
        {
            if (_externalIp is null)
            {
                ExternalIpText.Text = "…";
            }

            string? ip = await NetworkAddresses.GetExternalIpAsync(_lifetime.Token);
            if (_lifetime.IsCancellationRequested)
            {
                return;
            }

            _externalIp = ip;
            ExternalIpText.Text = ip ?? "—";
            ExternalIpText.ToolTip = ip is null
                ? "Внешний IP недоступен (нет сети?)"
                : "Нажмите, чтобы скопировать";

            _nextExternalIpCheck = DateTime.UtcNow + (ip is null ? ExternalIpRetryInterval : ExternalIpInterval);

            if (ip is not null && _reportNeedsExternalIp)
            {
                // Отчёт уже был записан без адреса — обновляем его.
                WriteReport();
            }
        }
        finally
        {
            _externalIpBusy = false;
        }
    }

    private void RefreshIp_Click(object sender, RoutedEventArgs e)
    {
        _nextLocalIpCheck = DateTime.MinValue;
        _nextExternalIpCheck = DateTime.MinValue;
        RefreshLocalNetwork();
        _ = RefreshExternalIpAsync();
    }

    private async void IpText_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        // Не даём событию дойти до Border — иначе начнётся перетаскивание окна.
        e.Handled = true;

        if (sender is not TextBlock block)
        {
            return;
        }

        string text = block.Text;
        if (string.IsNullOrWhiteSpace(text) || text is "…" or "—")
        {
            return;
        }

        try
        {
            Clipboard.SetText(text);
        }
        catch
        {
            // Буфер обмена может быть занят другим приложением — не падаем.
            return;
        }

        Brush original = block.Foreground;
        block.Foreground = (Brush)FindResource("CpuAccent");
        block.ToolTip = "Скопировано";
        await Task.Delay(700);
        block.Foreground = original;
        block.ToolTip = "Нажмите, чтобы скопировать";
    }

    private void UpdateMemoryText(MemoryInfo memory)
    {
        RamValue.Text = ToPercent(memory.Percent);
        RamDetail.Text = memory.TotalBytes > 0
            ? $"{ToGb(memory.UsedBytes):0.0} / {ToGb(memory.TotalBytes):0.0} ГБ"
            : string.Empty;
    }

    private static string ToPercent(double value) => $"{value:0}%";

    private static double ToGb(ulong bytes) => bytes / 1024.0 / 1024.0 / 1024.0;

    /// <summary>Скорость линка: 100 Мбит/с, 1 Гбит/с, 2.5 Гбит/с и т.д.</summary>
    private static string FormatLinkSpeed(long bitsPerSecond)
    {
        double megabits = bitsPerSecond / 1_000_000.0;

        return megabits >= 1000
            ? $"{megabits / 1000:0.##} Гбит/с"
            : $"{megabits:0.#} Мбит/с";
    }

    private static string FormatSpeed(double bytesPerSecond)
    {
        if (bytesPerSecond < 1024)
        {
            return $"{bytesPerSecond:0} Б/с";
        }

        double kb = bytesPerSecond / 1024;
        if (kb < 999.5)
        {
            return $"{kb:0} КБ/с";
        }

        double mb = kb / 1024;
        if (mb < 999.5)
        {
            return $"{mb:0.0} МБ/с";
        }

        return $"{mb / 1024:0.0} ГБ/с";
    }

    private static void Push(List<double> history, double value)
    {
        history.Add(value);
        if (history.Count > MaxPoints)
        {
            history.RemoveAt(0);
        }
    }

    private void DrawChart(Canvas canvas, Polygon fill, Polyline line, List<double> data, double maxValue)
    {
        double width = canvas.ActualWidth;
        double height = canvas.ActualHeight;

        if (width <= 1 || height <= 1)
        {
            return;
        }

        if (data.Count < 2)
        {
            line.Points = new PointCollection();
            fill.Points = new PointCollection();
            return;
        }

        if (maxValue <= 0)
        {
            maxValue = 1;
        }

        double step = width / (data.Count - 1);

        var linePoints = new PointCollection(data.Count);
        var fillPoints = new PointCollection(data.Count + 2);

        for (int i = 0; i < data.Count; i++)
        {
            double x = width - (data.Count - 1 - i) * step;
            double y = height - 1 - Math.Min(Math.Max(data[i], 0), maxValue) / maxValue * (height - 2);
            linePoints.Add(new Point(x, y));
            fillPoints.Add(new Point(x, y));
        }

        fillPoints.Add(new Point(width, height));
        fillPoints.Add(new Point(width - (data.Count - 1) * step, height));

        line.Points = linePoints;
        fill.Points = fillPoints;
    }

    private void Chart_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        DrawChart(RamCanvas, RamFill, RamLine, _ramHistory, 100);
        DrawChart(DiskCanvas, DiskFill, DiskLine, _diskHistory, 100);
        DrawChart(GpuCanvas, GpuFill, GpuLine, _gpuHistory, 100);
        DrawChart(NetCanvas, NetFill, NetLine, _netHistory, _netChartMax);
    }

    private void Root_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState != MouseButtonState.Pressed)
        {
            return;
        }

        try
        {
            DragMove();
        }
        catch (InvalidOperationException)
        {
            // Кнопка уже отпущена — ничего не делаем.
        }

        RememberPosition();
    }

    private void Close_Click(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        Close();
    }

    private void Topmost_Click(object sender, RoutedEventArgs e)
    {
        Topmost = TopmostItem.IsChecked;
        _state.Topmost = Topmost;
        _state.Save();
    }

    private void Autostart_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Autostart.Set(AutostartItem.IsChecked);
        }
        catch
        {
            // Политика безопасности может запрещать изменение автозапуска — не падаем.
        }

        // Показываем реальное состояние: если включить не удалось, галочка снимется.
        AutostartItem.IsChecked = Autostart.IsEnabled();
    }

    private void ResetPosition_Click(object sender, RoutedEventArgs e)
    {
        PlaceDefault();
        RememberPosition();
    }

    private void Exit_Click(object sender, RoutedEventArgs e) => Close();

    private void PlaceDefault()
    {
        Rect area = SystemParameters.WorkArea;

        // Ширина окна зависит от содержимого; до первой раскладки её ещё нет.
        double width = ActualWidth > 0
            ? ActualWidth
            : (double.IsNaN(Width) || Width <= 0 ? 216 : Width);

        Left = area.Right - width - DefaultMargin;
        Top = area.Top + DefaultMargin;
    }

    /// <summary>
    /// Ширина и высота подстраиваются под содержимое, поэтому окно может вырасти.
    /// Проверяем границы рабочего стола, когда размер перестал меняться.
    /// </summary>
    private void Window_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!IsLoaded)
        {
            return;
        }

        _viewportTimer.Stop();
        _viewportTimer.Start();
    }

    /// <summary>Не даём виджету уехать за край экрана (например, после смены разрешения).</summary>
    private void EnsureVisible()
    {
        if (ActualWidth <= 0 || ActualHeight <= 0)
        {
            return;
        }

        Rect bounds = new(
            SystemParameters.VirtualScreenLeft,
            SystemParameters.VirtualScreenTop,
            SystemParameters.VirtualScreenWidth,
            SystemParameters.VirtualScreenHeight);

        Rect work = SystemParameters.WorkArea;
        if (Left + ActualWidth > work.Left && Left < work.Right)
        {
            bounds = work;
        }

        double maxLeft = Math.Max(bounds.Left, bounds.Right - ActualWidth - EdgeMargin);
        double maxTop = Math.Max(bounds.Top, bounds.Bottom - ActualHeight - EdgeMargin);
        Left = Math.Min(Math.Max(Left, bounds.Left + EdgeMargin), maxLeft);
        Top = Math.Min(Math.Max(Top, bounds.Top + EdgeMargin), maxTop);
    }

    private void RememberPosition()
    {
        _state.X = Left;
        _state.Y = Top;
        _state.Save();
    }

    private static bool IsOnScreen(double left, double top)
    {
        Rect screen = new(
            SystemParameters.VirtualScreenLeft,
            SystemParameters.VirtualScreenTop,
            SystemParameters.VirtualScreenWidth,
            SystemParameters.VirtualScreenHeight);

        // Хотя бы часть окна должна быть видна на каком-либо мониторе.
        const double visiblePart = 40;
        return left + visiblePart > screen.Left
            && left + visiblePart < screen.Right
            && top + visiblePart > screen.Top
            && top + visiblePart < screen.Bottom;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);

        // Убираем виджет из Alt+Tab, оставляя его на рабочем столе.
        IntPtr handle = new WindowInteropHelper(this).Handle;
        int exStyle = NativeMethods.GetWindowLong(handle, NativeMethods.GWL_EXSTYLE);
        NativeMethods.SetWindowLong(handle, NativeMethods.GWL_EXSTYLE, exStyle | NativeMethods.WS_EX_TOOLWINDOW);
    }

    private static class NativeMethods
    {
        public const int GWL_EXSTYLE = -20;
        public const int WS_EX_TOOLWINDOW = 0x00000080;

        [DllImport("user32.dll")]
        public static extern int GetWindowLong(IntPtr hWnd, int nIndex);

        [DllImport("user32.dll")]
        public static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);
    }
}

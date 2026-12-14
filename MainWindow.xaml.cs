using LibreHardwareMonitor.Hardware;
using HidSharp;
using Microsoft.Win32;
using System.Text;
using System.Text.Json;
using System.Security.Principal;
using System.Diagnostics;
using System.Threading.Tasks;
using System.IO;
using System.Media;
using System.Runtime.InteropServices;
using System.IO.MemoryMappedFiles;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using System.Windows.Media;

namespace PcHardwareMonitor;

public partial class MainWindow : Window
{
    private sealed record HwInfoReading(string Group, string Label, string Type, double Value, string Unit);
    private sealed record HistorySample(DateTime Time, double? CpuTemp, double? GpuTemp, double? CpuLoad, double? GpuLoad,
        double? GpuHotspot, double? RamLoad, double? GpuFan, double? CpuFan,
        double? PumpFan, double? SystemTemp, double? MosTemp, double? ChipsetTemp, double? VrTemp,
        double? CpuClock, double? CpuPower, double? GpuClock, double? GpuPower);
    private sealed record DriveDisplay(string Name, string Details, string Capacity,
        double UsedPercent, string Status);
    private sealed record SmartDisplay(string Name, string Health, string Details);
    private sealed class GeneralSettings
    {
        public int SamplingIntervalMs { get; set; } = 500;
    }

    private sealed class AlarmSettings
    {
        public double Cpu { get; set; } = 90;
        public double Gpu { get; set; } = 85;
        public double Hotspot { get; set; } = 100;
        public double Ssd { get; set; } = 70;
        public bool Sound { get; set; } = true;
    }


    private sealed class WindowPlacement
    {
        public double Left { get; set; }
        public double Top { get; set; }
        public double Width { get; set; }
        public double Height { get; set; }
        public WindowState State { get; set; }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private class MEMORYSTATUSEX
    {
        public uint dwLength = (uint)Marshal.SizeOf(typeof(MEMORYSTATUSEX));
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    private static extern bool GlobalMemoryStatusEx([In, Out] MEMORYSTATUSEX lpBuffer);

    private static string PlacementFile =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "PC-Hardware-Monitor", "window-placement.json");

    private readonly Computer _computer = new()
    {
        IsCpuEnabled = true,
        IsGpuEnabled = true,
        IsMemoryEnabled = true
    };
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private readonly DispatcherTimer _smartTimer = new() { Interval = TimeSpan.FromSeconds(30) };
    private bool _smartRefreshRunning;
    private CancellationTokenSource? _klimCancellation;
    private Task? _klimReaderTask;
    private CancellationTokenSource? _seendaCancellation;
    private Task? _seendaReaderTask;
    private readonly Queue<double> _gameFrameTimes = new();
    private readonly object _gameFrameLock = new();
    private AlarmSettings _alarmSettings = new();
    private readonly HashSet<string> _activeTemperatureAlarmKeys = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _activeSsdAlarmKeys = new(StringComparer.OrdinalIgnoreCase);
    private static string AlarmSettingsFile =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "PC-Hardware-Monitor", "alarm-settings.json");
    private static string GeneralSettingsFile =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "PC-Hardware-Monitor", "settings.json");
    private GeneralSettings _generalSettings = new();
    private bool _computerOpened;
    private bool _hwinfoConnected;
    private DateTime _lastSensorReadStarted;
    private readonly Queue<double> _recentSensorIntervalsMs = new();
    private double? _lastSensorReadDurationMs;
    private readonly Queue<HistorySample> _history = new();
    private List<HwInfoReading> _lastHwInfoReadings = new();
    private const int HistoryCapacity = 15000;

    public MainWindow()
    {
        InitializeComponent();
        LoadAlarmSettings();
        LoadGeneralSettings();
        RestoreWindowPlacement();
        Loaded += MainWindow_Loaded;
        Loaded += (_, _) => StartKlimReader();
        Loaded += (_, _) => StartSeendaReader();
        Loaded += async (_, _) => await StartKlimSoftwareMinimizedAsync();
        _smartTimer.Tick += async (_, _) =>
        {
            if (DrivePage.Visibility == Visibility.Visible)
                await RefreshSmartInformationAsync();
        };
        Closing += (_, _) => SaveWindowPlacement();
        Closed += (_, _) =>
        {
            _timer.Stop();
            _smartTimer.Stop();
            _klimCancellation?.Cancel();
            _seendaCancellation?.Cancel();
            if (_computerOpened)
            {
                try { _computer.Close(); } catch { }
            }
        };
    }

    private void RestoreWindowPlacement()
    {
        WindowStartupLocation = WindowStartupLocation.Manual;
        try
        {
            if (!File.Exists(PlacementFile))
            {
                WindowStartupLocation = WindowStartupLocation.CenterScreen;
                return;
            }

            var json = File.ReadAllText(PlacementFile);
            var saved = JsonSerializer.Deserialize<WindowPlacement>(json);
            if (saved is null || saved.Width < MinWidth || saved.Height < MinHeight)
            {
                WindowStartupLocation = WindowStartupLocation.CenterScreen;
                return;
            }

            // Wenn ein zuvor verwendeter Monitor nicht mehr angeschlossen ist,
            // das Fenster innerhalb des aktuell verfügbaren virtuellen Desktops halten.
            double virtualLeft = SystemParameters.VirtualScreenLeft;
            double virtualTop = SystemParameters.VirtualScreenTop;
            double virtualRight = virtualLeft + SystemParameters.VirtualScreenWidth;
            double virtualBottom = virtualTop + SystemParameters.VirtualScreenHeight;

            double left = saved.Left;
            double top = saved.Top;
            bool intersects = left < virtualRight && left + saved.Width > virtualLeft &&
                              top < virtualBottom && top + saved.Height > virtualTop;

            if (!intersects)
            {
                left = Math.Max(virtualLeft, Math.Min(left, virtualRight - Math.Min(saved.Width, SystemParameters.VirtualScreenWidth)));
                top = Math.Max(virtualTop, Math.Min(top, virtualBottom - Math.Min(saved.Height, SystemParameters.VirtualScreenHeight)));
            }

            double targetWidth = Math.Min(1380, SystemParameters.VirtualScreenWidth);
            double targetHeight = Math.Min(Math.Max(saved.Height, 900), SystemParameters.VirtualScreenHeight);
            left = Math.Max(virtualLeft, Math.Min(left, virtualRight - targetWidth));
            top = Math.Max(virtualTop, Math.Min(top, virtualBottom - targetHeight));

            Left = left;
            Top = top;
            Width = targetWidth;
            Height = targetHeight;
            WindowState = saved.State == WindowState.Maximized ? WindowState.Maximized : WindowState.Normal;
        }
        catch
        {
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
        }
    }

    private void SaveWindowPlacement()
    {
        try
        {
            var bounds = WindowState == WindowState.Normal ? RestoreBounds : RestoreBounds;
            if (bounds.Width < MinWidth || bounds.Height < MinHeight)
                bounds = new Rect(Left, Top, Width, Height);

            var saved = new WindowPlacement
            {
                Left = bounds.Left,
                Top = bounds.Top,
                Width = bounds.Width,
                Height = bounds.Height,
                State = WindowState
            };

            var directory = Path.GetDirectoryName(PlacementFile)!;
            Directory.CreateDirectory(directory);
            File.WriteAllText(PlacementFile, JsonSerializer.Serialize(saved, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch
        {
            // Die App soll auch dann normal schließen, wenn die Positionsdatei nicht geschrieben werden kann.
        }
    }

    private static List<HwInfoReading> ReadHwInfoSharedMemory()
    {
        string[] mapNames =
        {
            @"Global\HWiNFO_SENS_SM2",
            @"Local\HWiNFO_SENS_SM2",
            "HWiNFO_SENS_SM2"
        };

        MemoryMappedFile? map = null;
        Exception? lastError = null;

        foreach (var mapName in mapNames)
        {
            try
            {
                map = MemoryMappedFile.OpenExisting(mapName, MemoryMappedFileRights.Read);
                break;
            }
            catch (Exception ex) when (ex is FileNotFoundException ||
                                       ex is UnauthorizedAccessException ||
                                       ex is IOException ||
                                       ex is ArgumentException)
            {
                lastError = ex;
            }
        }

        if (map is null)
            throw new InvalidOperationException(
                "HWiNFO Shared Memory nicht erreichbar. Prüfe, ob HWiNFO läuft und Shared Memory Support aktiviert ist.",
                lastError);

        using (map)
        using (var view = map.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read))
        {
            // HWiNFO speichert den FOURCC-Wert little-endian als die Bytes "HWiS".
            // Die Schreibweise "SiWH" ist die DWORD-Konstante, nicht die Bytefolge.
            byte[] header = new byte[44];
            view.ReadArray(0, header, 0, header.Length);

            string signature = Encoding.ASCII.GetString(header, 0, 4);
            if (signature != "HWiS")
                throw new InvalidDataException(
                    $"Unbekannte HWiNFO Shared-Memory-Signatur: '{signature}' (erwartet: 'HWiS').");

            uint version = BitConverter.ToUInt32(header, 4);
            uint revision = BitConverter.ToUInt32(header, 8);

            // HWiNFO Shared Memory v2 Header: byte-packed, poll_time at 0x0C,
            // followed by the six section descriptors starting at 0x14.
            uint offsetSensors = BitConverter.ToUInt32(header, 20);
            uint sizeSensor = BitConverter.ToUInt32(header, 24);
            uint countSensors = BitConverter.ToUInt32(header, 28);
            uint offsetReadings = BitConverter.ToUInt32(header, 32);
            uint sizeReading = BitConverter.ToUInt32(header, 36);
            uint countReadings = BitConverter.ToUInt32(header, 40);

            if (sizeSensor < 264 || sizeSensor > 4096 ||
                sizeReading < 316 || sizeReading > 8192 ||
                countSensors > 50000 || countReadings > 500000 ||
                offsetSensors < 44 || offsetReadings < 44)
            {
                throw new InvalidDataException(
                    $"Ungültiger HWiNFO-Header (Version {version}, Revision {revision}; " +
                    $"Sensor-Element {sizeSensor} B, {countSensors} Sensoren; " +
                    $"Reading-Element {sizeReading} B, {countReadings} Werte).");
            }

            long sensorEnd = checked((long)offsetSensors + (long)countSensors * sizeSensor);
            long readingEnd = checked((long)offsetReadings + (long)countReadings * sizeReading);
            long requiredBytes = Math.Max(sensorEnd, readingEnd);

            if (requiredBytes <= 44 || requiredBytes > view.Capacity)
                throw new InvalidDataException(
                    $"HWiNFO-Sensorbereiche liegen außerhalb des Shared-Memory-Bereichs ({requiredBytes} / {view.Capacity} Bytes).");

            byte[] sensorBytes = new byte[checked((int)((long)countSensors * sizeSensor))];
            view.ReadArray(offsetSensors, sensorBytes, 0, sensorBytes.Length);

            string ReadCString(byte[] data, int offset, int length, Encoding encoding)
            {
                if (offset < 0 || length < 0 || offset + length > data.Length) return "";
                int end = offset;
                while (end < offset + length && data[end] != 0) end++;
                return encoding.GetString(data, offset, end - offset).Trim();
            }

            var groups = new string[checked((int)countSensors)];
            int sensorStride = checked((int)sizeSensor);
            for (int i = 0; i < groups.Length; i++)
            {
                int baseOffset = checked(i * sensorStride);

                // HWiNFO v2 appends a UTF-8 sensor name at 0x108.
                string utf8Name = version >= 2 && sensorStride >= 392
                    ? ReadCString(sensorBytes, baseOffset + 264, 128, Encoding.UTF8)
                    : "";

                string original = ReadCString(sensorBytes, baseOffset + 8, 128, Encoding.Default);
                string user = ReadCString(sensorBytes, baseOffset + 136, 128, Encoding.Default);
                groups[i] = !string.IsNullOrWhiteSpace(utf8Name)
                    ? utf8Name
                    : (!string.IsNullOrWhiteSpace(user) ? user : original);
            }

            var result = new List<HwInfoReading>(checked((int)countReadings));
            int readingStride = checked((int)sizeReading);
            byte[] readingBytes = new byte[readingStride];

            for (int i = 0; i < countReadings; i++)
            {
                long absoluteOffset = checked((long)offsetReadings + (long)i * sizeReading);
                view.ReadArray(absoluteOffset, readingBytes, 0, readingStride);

                uint readingType = BitConverter.ToUInt32(readingBytes, 0);
                uint sensorIndex = BitConverter.ToUInt32(readingBytes, 4);
                if (sensorIndex >= groups.Length) continue;

                // Base offsets are unchanged in v2; UTF-8 copies are appended.
                string utf8Label = version >= 2 && readingStride >= 460
                    ? ReadCString(readingBytes, 316, 128, Encoding.UTF8)
                    : "";
                string originalLabel = ReadCString(readingBytes, 12, 128, Encoding.Default);
                string userLabel = ReadCString(readingBytes, 140, 128, Encoding.Default);
                string label = !string.IsNullOrWhiteSpace(utf8Label)
                    ? utf8Label
                    : (!string.IsNullOrWhiteSpace(userLabel) ? userLabel : originalLabel);

                string utf8Unit = version >= 2 && readingStride >= 460
                    ? ReadCString(readingBytes, 444, 16, Encoding.UTF8)
                    : "";
                string unit = !string.IsNullOrWhiteSpace(utf8Unit)
                    ? utf8Unit
                    : ReadCString(readingBytes, 268, 16, Encoding.Default);

                // Value remains at 0x11C (284) in both v1 and v2.
                const int valueOffset = 284;
                if (valueOffset + sizeof(double) > readingBytes.Length) continue;

                double value = BitConverter.ToDouble(readingBytes, valueOffset);
                if (!double.IsFinite(value)) continue;

                string type = readingType switch
                {
                    1 => "Temperature",
                    2 => "Voltage",
                    3 => "Fan",
                    4 => "Current",
                    5 => "Power",
                    6 => "Clock",
                    7 => "Usage",
                    8 => "Other",
                    _ => "Other"
                };

                result.Add(new HwInfoReading(groups[sensorIndex], label, type, value, unit));
            }

            return result;
        }
    }

    private static string ReadBiosRegistry(params string[] valueNames)
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\BIOS");
            if (key is null) return "N/A";
            foreach (var name in valueNames)
            {
                var value = key.GetValue(name)?.ToString();
                if (!string.IsNullOrWhiteSpace(value)) return value.Trim();
            }
        }
        catch { }
        return "N/A";
    }

    private static string FormatUptime(TimeSpan uptime)
    {
        int days = (int)Math.Floor(uptime.TotalDays);
        return days > 0
            ? $"{days} Tage  {uptime.Hours:00}:{uptime.Minutes:00}:{uptime.Seconds:00}"
            : $"{uptime.Hours:00}:{uptime.Minutes:00}:{uptime.Seconds:00}";
    }

    private void UpdateSystemOverview(List<IHardware> hardwareList)
    {
        var now = DateTime.Now;
        ClockText.Text = now.ToString("HH:mm:ss");
        DateText.Text = now.ToString("dd.MM.yyyy");
        UptimeText.Text = "Up Time  " + FormatUptime(TimeSpan.FromMilliseconds(Environment.TickCount64));

        try
        {
            var memory = new MEMORYSTATUSEX();
            if (GlobalMemoryStatusEx(memory))
            {
                double totalGb = memory.ullTotalPhys / 1024d / 1024d / 1024d;
                double freeGb = memory.ullAvailPhys / 1024d / 1024d / 1024d;
                double usedGb = totalGb - freeGb;
                MemoryLoad.Text = $"{memory.dwMemoryLoad}%";
                MemoryBar.Value = memory.dwMemoryLoad;
                MemoryUsed.Text = $"Belegt: {usedGb:0.0} GB";
                MemoryFree.Text = $"Frei: {freeGb:0.0} GB";
            }
        }
        catch { }

        ProcessCount.Text = $"Prozesse: {Process.GetProcesses().Length}";

        var boardName = ReadBiosRegistry("BaseBoardProduct");
        var boardVendor = ReadBiosRegistry("BaseBoardManufacturer");
        var biosVersion = ReadBiosRegistry("BIOSVersion", "SystemBiosVersion");
        var biosDate = ReadBiosRegistry("BIOSReleaseDate");
        var model = string.Join(" ", new[] { boardVendor, boardName }.Where(s => s != "N/A")).Trim();
        if (string.IsNullOrWhiteSpace(model)) model = hardwareList.FirstOrDefault(h => h.HardwareType == HardwareType.Motherboard)?.Name ?? "Mainboard nicht erkannt";
        BoardTitle.Text = model;
        ChipsetText.Text = model.Contains("B650", StringComparison.OrdinalIgnoreCase)
            ? "Chipsatz: AMD B650 (aus Modellbezeichnung)"
            : "Chipsatz: nicht sicher ermittelt";
        BiosText.Text = $"BIOS: {biosVersion}" + (biosDate != "N/A" ? $" · {biosDate}" : "");

        var hwinfoReadings = new List<HwInfoReading>();
        string hwinfoStatus;
        try
        {
            hwinfoReadings = ReadHwInfoSharedMemory();
            hwinfoStatus = $"HWiNFO Shared Memory aktiv · {hwinfoReadings.Count} Sensorwerte";
        }
        catch (Exception ex)
        {
            hwinfoStatus = "HWiNFO nicht verbunden: " + ex.Message;
        }
        _hwinfoConnected = hwinfoReadings.Count > 0;
        _lastHwInfoReadings = hwinfoReadings;

        var boardReadings = hwinfoReadings
            .Where(r => r.Group.Contains("Nuvoton NCT6687", StringComparison.OrdinalIgnoreCase) ||
                        r.Group.Contains("MSI B650", StringComparison.OrdinalIgnoreCase))
            .ToList();

        var boardTemps = boardReadings
            .Where(r => r.Type == "Temperature")
            .Where(r => new[] { "CPU", "System", "MOS", "Chipsatz", "VR" }
                .Any(n => r.Label.Equals(n, StringComparison.OrdinalIgnoreCase)))
            .ToList();

        var systemTemp = boardTemps.FirstOrDefault(r => r.Label.Equals("System", StringComparison.OrdinalIgnoreCase));
        var mosTemp = boardTemps.FirstOrDefault(r => r.Label.Equals("MOS", StringComparison.OrdinalIgnoreCase));
        var chipsetTemp = boardTemps.FirstOrDefault(r => r.Label.Equals("Chipsatz", StringComparison.OrdinalIgnoreCase));
        var vrTemp = boardTemps.FirstOrDefault(r => r.Label.Equals("VR", StringComparison.OrdinalIgnoreCase));
        BoardTemp.Text = boardTemps.Count > 0
            ? string.Join("  ·  ", new[]
            {
                systemTemp is null ? null : $"System {systemTemp.Value:0.0} °C",
                mosTemp is null ? null : $"MOS {mosTemp.Value:0.0} °C",
                chipsetTemp is null ? null : $"Chipsatz {chipsetTemp.Value:0.0} °C",
                vrTemp is null ? null : $"VR {vrTemp.Value:0.0} °C"
            }.Where(s => s is not null))
            : "Mainboard-Temperatur: N/A";

        var fanReadings = boardReadings
            .Where(r => r.Type == "Fan" && r.Value >= 0)
            .ToList();

        FanPanel.Children.Clear();
        FanStatus.Text = hwinfoStatus;
        if (fanReadings.Count == 0)
        {
            FanPanel.Children.Add(new TextBlock
            {
                Text = "Keine Mainboard-Lüfterwerte gefunden. HWiNFO muss geöffnet sein und Shared Memory Support muss aktiv sein.",
                Foreground = System.Windows.Media.Brushes.LightGray,
                TextWrapping = System.Windows.TextWrapping.Wrap
            });
        }
        else
        {
            foreach (var item in fanReadings)
            {
                string displayName = item.Label switch
                {
                    "CPU" => "3 Lüfter Oben",
                    "PUMPFAN" => "Wasserpumpe",
                    "System 2" => "Front Lüfter",
                    "System 4" => "Lüfter hinten",
                    _ => item.Label
                };

                var fanContent = new StackPanel();
                var fanRow = new Border
                {
                    Background = new SolidColorBrush(Color.FromRgb(25, 38, 54)),
                    CornerRadius = new CornerRadius(7),
                    Padding = new Thickness(10, 7, 10, 7),
                    Margin = new Thickness(6, 3, 6, 5),
                    Child = fanContent
                };
                var header = new Grid { Margin = new Thickness(0, 0, 0, 5) };
                header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(110) });

                var name = new TextBlock
                {
                    Text = displayName,
                    Foreground = System.Windows.Media.Brushes.LightGray,
                    VerticalAlignment = VerticalAlignment.Center,
                    FontSize = 13
                };
                var value = new TextBlock
                {
                    Text = $"{item.Value:0} RPM",
                    Foreground = new SolidColorBrush(Color.FromRgb(22, 163, 122)),
                    FontWeight = FontWeights.Bold,
                    FontSize = 16,
                    HorizontalAlignment = HorizontalAlignment.Right
                };
                Grid.SetColumn(value, 1);
                header.Children.Add(name);
                header.Children.Add(value);

                // 3.000 RPM is the visual reference range; values above it
                // remain visible as RPM text while the bar stays capped.
                var rpmBar = new ProgressBar
                {
                    Minimum = 0,
                    Maximum = 3000,
                    Value = Math.Clamp(item.Value, 0, 3000),
                    Height = 9,
                    BorderThickness = new Thickness(0),
                    Background = new SolidColorBrush(Color.FromRgb(238, 238, 238)),
                    Foreground = new SolidColorBrush(Color.FromRgb(22, 163, 122)),
                    IsIndeterminate = false
                };

                fanContent.Children.Add(header);
                fanContent.Children.Add(rpmBar);
                FanPanel.Children.Add(fanRow);
            }
        }

        // HWiNFO names this sensor "Speichertakt" in the German UI.
        // DDR transfers data twice per physical clock cycle, so 3000 MHz = 6000 MT/s.
        var memorySpeedReading = hwinfoReadings.FirstOrDefault(r =>
            r.Type == "Clock" &&
            (r.Label.Contains("Speichertakt", StringComparison.OrdinalIgnoreCase) ||
             r.Label.Contains("Memory Clock", StringComparison.OrdinalIgnoreCase) ||
             r.Label.Contains("DRAM Clock", StringComparison.OrdinalIgnoreCase) ||
             r.Label.Contains("Mem Clock", StringComparison.OrdinalIgnoreCase)));

        if (memorySpeedReading is not null)
        {
            var unit = memorySpeedReading.Unit.Trim();
            var realClockMhz = memorySpeedReading.Value;
            var effectiveRate = unit.Equals("MHz", StringComparison.OrdinalIgnoreCase)
                ? realClockMhz * 2.0
                : realClockMhz * 2.0;
            MemorySpeed.Text = $"Geschwindigkeit: {effectiveRate:0} MT/s ({realClockMhz:0} {unit})";
        }
        else
        {
            MemorySpeed.Text = "Geschwindigkeit: N/A (HWiNFO-Sensor nicht verfügbar)";
        }
    }

    private double? FindHwInfoFan(params string[] labels)
    {
        var match = _lastHwInfoReadings.FirstOrDefault(r =>
            r.Type == "Fan" && labels.Any(label =>
                r.Label.Contains(label, StringComparison.OrdinalIgnoreCase)) &&
            double.IsFinite(r.Value) && r.Value >= 0);
        return match?.Value;
    }

    private double? FindHwInfoReading(string type, params string[] labels)
    {
        var match = _lastHwInfoReadings.FirstOrDefault(r =>
            r.Type.Equals(type, StringComparison.OrdinalIgnoreCase) &&
            labels.Any(label => r.Label.Equals(label, StringComparison.OrdinalIgnoreCase)) &&
            double.IsFinite(r.Value));
        return match?.Value;
    }

    private void AddHistorySample(double? cpuTemp, double? gpuTemp, double? cpuLoad, double? gpuLoad,
        double? gpuHotspot, double? ramLoad, double? gpuFan, double? cpuFan, double? pumpFan,
        double? systemTemp, double? mosTemp, double? chipsetTemp, double? vrTemp,
        double? cpuClock, double? cpuPower, double? gpuClock, double? gpuPower)
    {
        _history.Enqueue(new HistorySample(DateTime.Now, cpuTemp, gpuTemp, cpuLoad, gpuLoad,
            gpuHotspot, ramLoad, gpuFan, cpuFan, pumpFan, systemTemp, mosTemp, chipsetTemp, vrTemp,
            cpuClock, cpuPower, gpuClock, gpuPower));
        while (_history.Count > HistoryCapacity)
            _history.Dequeue();

        if (StatisticsPage.Visibility == Visibility.Visible)
            DrawStatisticsCharts();
    }

    private int GetSelectedStatisticsMinutes()
    {
        if (StatisticsPeriodCombo?.SelectedItem is ComboBoxItem item &&
            int.TryParse(item.Tag?.ToString(), out int minutes) &&
            minutes is 1 or 5 or 15 or 30 or 60)
            return minutes;
        return 1;
    }

    private List<HistorySample> GetStatisticsSamples()
    {
        var cutoff = DateTime.Now.AddMinutes(-GetSelectedStatisticsMinutes());
        return _history.Where(sample => sample.Time >= cutoff).ToList();
    }

    private static string FormatStats(IEnumerable<double?> source, string unit)
    {
        var values = source.Where(v => v.HasValue && double.IsFinite(v.Value))
                           .Select(v => v!.Value).ToArray();
        if (values.Length == 0) return $"N/A {unit} (keine Daten)";
        return $"Min {values.Min():0.0} · Max {values.Max():0.0} · Ø {values.Average():0.0} {unit}";
    }

    private void UpdateStatisticsSummary(List<HistorySample> samples)
    {
        StatisticsSummary.Text =
            "PROZESSOR\n" +
            $"CPU-Temperatur: {FormatStats(samples.Select(s => s.CpuTemp), "°C")}\n" +
            $"CPU-Auslastung: {FormatStats(samples.Select(s => s.CpuLoad), "%")}\n" +
            $"CPU-Takt: {FormatStats(samples.Select(s => s.CpuClock), "MHz")}\n" +
            $"CPU-Leistung: {FormatStats(samples.Select(s => s.CpuPower), "W")}\n" +
            $"CPU-Lüfter: {FormatStats(samples.Select(s => s.CpuFan), "RPM")}\n\n" +
            "GRAFIKKARTE\n" +
            $"GPU-Temperatur: {FormatStats(samples.Select(s => s.GpuTemp), "°C")}\n" +
            $"GPU-Hotspot: {FormatStats(samples.Select(s => s.GpuHotspot), "°C")}\n" +
            $"GPU-Auslastung: {FormatStats(samples.Select(s => s.GpuLoad), "%")}\n" +
            $"GPU-Takt: {FormatStats(samples.Select(s => s.GpuClock), "MHz")}\n" +
            $"GPU-Leistung: {FormatStats(samples.Select(s => s.GpuPower), "W")}\n" +
            $"GPU-Lüfter: {FormatStats(samples.Select(s => s.GpuFan), "RPM")}\n\n" +
            "ARBEITSSPEICHER\n" +
            $"RAM-Auslastung: {FormatStats(samples.Select(s => s.RamLoad), "%")}\n\n" +
            "LÜFTER UND PUMPE\n" +
            $"Wasserpumpe: {FormatStats(samples.Select(s => s.PumpFan), "RPM")}\n\n" +
            "MAINBOARD\n" +
            $"System: {FormatStats(samples.Select(s => s.SystemTemp), "°C")}\n" +
            $"MOS: {FormatStats(samples.Select(s => s.MosTemp), "°C")}\n" +
            $"Chipsatz: {FormatStats(samples.Select(s => s.ChipsetTemp), "°C")}\n" +
            $"VR: {FormatStats(samples.Select(s => s.VrTemp), "°C")}";
    }

    private void StatisticsPeriod_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded || StatisticsPage is null) return;
        DrawStatisticsCharts();
    }

    private void DrawStatisticsCharts()
    {
        var samples = GetStatisticsSamples();
        int minutes = GetSelectedStatisticsMinutes();
        StatisticsSubtitle.Text = $"Live-Verläufe · Zeitraum: letzte {minutes} Minute{(minutes == 1 ? "" : "n")}";
        DrawChart(CpuTempChart, samples.Select(s => s.CpuTemp).ToList(), 0, 110, "#F5B45C", "°C");
        DrawChart(GpuTempChart, samples.Select(s => s.GpuTemp).ToList(), 0, 110, "#FF765E", "°C");
        DrawChart(CpuLoadChart, samples.Select(s => s.CpuLoad).ToList(), 0, 100, "#55C6A9", "%");
        DrawChart(GpuLoadChart, samples.Select(s => s.GpuLoad).ToList(), 0, 100, "#78A9FF", "%");
        DrawChart(CpuClockChart, samples.Select(s => s.CpuClock).ToList(), 0, 6000, "#E2B86B", "MHz");
        DrawChart(CpuPowerChart, samples.Select(s => s.CpuPower).ToList(), 0, 200, "#F08B65", "W");
        DrawChart(GpuClockChart, samples.Select(s => s.GpuClock).ToList(), 0, 3000, "#78A9FF", "MHz");
        DrawChart(GpuPowerChart, samples.Select(s => s.GpuPower).ToList(), 0, 400, "#FF765E", "W");
        DrawChart(GpuHotspotChart, samples.Select(s => s.GpuHotspot).ToList(), 0, 120, "#FF5D73", "°C");
        DrawChart(RamLoadChart, samples.Select(s => s.RamLoad).ToList(), 0, 100, "#B68CFF", "%");
        DrawChart(GpuFanChart, samples.Select(s => s.GpuFan).ToList(), 0, 3000, "#45C6D9", "RPM");
        DrawChart(CpuFanChart, samples.Select(s => s.CpuFan).ToList(), 0, 3000, "#56C99B", "RPM");
        DrawChart(PumpFanChart, samples.Select(s => s.PumpFan).ToList(), 0, 5000, "#E2B86B", "RPM");
        DrawChart(SystemTempChart, samples.Select(s => s.SystemTemp).ToList(), 0, 100, "#78A9FF", "°C");
        DrawChart(MosTempChart, samples.Select(s => s.MosTemp).ToList(), 0, 110, "#F08B65", "°C");
        DrawChart(ChipsetTempChart, samples.Select(s => s.ChipsetTemp).ToList(), 0, 100, "#B68CFF", "°C");
        DrawChart(VrTempChart, samples.Select(s => s.VrTemp).ToList(), 0, 110, "#55C6A9", "°C");
        UpdateStatisticsSummary(samples);

        StatisticsStatus.Text = samples.Count == 0
            ? $"Für die letzten {minutes} Minute{(minutes == 1 ? "" : "n")} liegen noch keine Messwerte vor. Die Aufzeichnung beginnt beim Programmstart."
            : $"Messpunkte im ausgewählten Zeitraum: {samples.Count:N0} · Ältester Messpunkt: {samples[0].Time:HH:mm:ss} · Aktuellster Messpunkt: {samples[^1].Time:HH:mm:ss}. Maximal werden bis zu 60 Minuten im Arbeitsspeicher gehalten.";
    }

    private static void DrawChart(Canvas canvas, List<double?> values, double min, double max, string color, string unit)
    {
        canvas.Children.Clear();
        double width = Math.Max(100, canvas.ActualWidth);
        double height = Math.Max(100, canvas.ActualHeight);
        const double left = 42, right = 12, top = 10, bottom = 22;
        double plotWidth = Math.Max(10, width - left - right);
        double plotHeight = Math.Max(10, height - top - bottom);

        var brush = (SolidColorBrush)new BrushConverter().ConvertFromString(color)!;
        for (int i = 0; i <= 4; i++)
        {
            double y = top + plotHeight * i / 4;
            canvas.Children.Add(new System.Windows.Shapes.Line
            {
                X1 = left, X2 = left + plotWidth, Y1 = y, Y2 = y,
                Stroke = new SolidColorBrush(Color.FromArgb(55, 170, 190, 215)),
                StrokeThickness = 1
            });
            double labelValue = max - (max - min) * i / 4;
            var label = new TextBlock
            {
                Text = $"{labelValue:0}",
                Foreground = new SolidColorBrush(Color.FromRgb(145, 160, 183)),
                FontSize = 9
            };
            Canvas.SetLeft(label, 2);
            Canvas.SetTop(label, y - 7);
            canvas.Children.Add(label);
        }

        var points = new PointCollection();
        int validCount = 0;
        for (int i = 0; i < values.Count; i++)
        {
            if (values[i] is not double value || !double.IsFinite(value)) continue;
            double x = left + (values.Count <= 1 ? 0 : plotWidth * i / (values.Count - 1));
            double clamped = Math.Clamp(value, min, max);
            double y = top + plotHeight - (clamped - min) / (max - min) * plotHeight;
            points.Add(new Point(x, y));
            validCount++;
        }

        if (validCount >= 2)
        {
            canvas.Children.Add(new System.Windows.Shapes.Polyline
            {
                Points = points,
                Stroke = brush,
                StrokeThickness = 2.2,
                StrokeLineJoin = PenLineJoin.Round
            });
        }
        else if (validCount == 1)
        {
            var point = points[0];
            var dot = new System.Windows.Shapes.Ellipse
            {
                Width = 6, Height = 6, Fill = brush
            };
            Canvas.SetLeft(dot, point.X - 3);
            Canvas.SetTop(dot, point.Y - 3);
            canvas.Children.Add(dot);
        }
        else
        {
            var noData = new TextBlock
            {
                Text = "Warte auf Sensorwerte …",
                Foreground = new SolidColorBrush(Color.FromRgb(145, 160, 183)),
                FontSize = 12
            };
            Canvas.SetLeft(noData, left + 10);
            Canvas.SetTop(noData, top + plotHeight / 2 - 8);
            canvas.Children.Add(noData);
        }

        var latest = values.LastOrDefault(v => v.HasValue && double.IsFinite(v.Value));
        if (latest.HasValue)
        {
            var current = new TextBlock
            {
                Text = $"{latest.Value:0.0} {unit}",
                Foreground = brush,
                FontSize = 11,
                FontWeight = FontWeights.Bold
            };
            Canvas.SetLeft(current, Math.Max(left + 8, width - 95));
            Canvas.SetTop(current, 2);
            canvas.Children.Add(current);
        }
    }

    private void UnavailableFeature_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button button && button.Tag is string feature)
        {
            MessageBox.Show(
                $"Der Bereich „{feature}“ ist für die Modern Edition vorgesehen, aber noch nicht implementiert. Die vorhandenen Sensorfunktionen bleiben verfügbar.",
                "PC Hardware Monitor 3.0",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
        }
    }

    private void Performance_Click(object sender, RoutedEventArgs e)
    {
        Topmost = false;
        WindowStyle = WindowStyle.SingleBorderWindow;
        SettingsPage.Visibility = Visibility.Collapsed;
        PeripheralBatteryPage.Visibility = Visibility.Collapsed;
        DashboardPage.Visibility = Visibility.Collapsed;
        PeripheralBatteryPage.Visibility = Visibility.Collapsed;
        StatisticsPage.Visibility = Visibility.Collapsed;
        PeripheralBatteryPage.Visibility = Visibility.Collapsed;
        DrivePage.Visibility = Visibility.Collapsed;
        PeripheralBatteryPage.Visibility = Visibility.Collapsed;
        WarningsPage.Visibility = Visibility.Collapsed;
        PeripheralBatteryPage.Visibility = Visibility.Collapsed;
        PerformancePage.Visibility = Visibility.Visible;
        _smartTimer.Stop();
    }

    private void Warnings_Click(object sender, RoutedEventArgs e)
    {
        Topmost = false;
        WindowStyle = WindowStyle.SingleBorderWindow;
        SettingsPage.Visibility = Visibility.Collapsed;
        PeripheralBatteryPage.Visibility = Visibility.Collapsed;
        DashboardPage.Visibility = Visibility.Collapsed;
        PeripheralBatteryPage.Visibility = Visibility.Collapsed;
        StatisticsPage.Visibility = Visibility.Collapsed;
        PeripheralBatteryPage.Visibility = Visibility.Collapsed;
        DrivePage.Visibility = Visibility.Collapsed;
        PeripheralBatteryPage.Visibility = Visibility.Collapsed;
        PerformancePage.Visibility = Visibility.Collapsed;
        PeripheralBatteryPage.Visibility = Visibility.Collapsed;
        WarningsPage.Visibility = Visibility.Visible;
        _smartTimer.Stop();
        UpdateAlarmSettingsUi();
    }

    private void LoadGeneralSettings()
    {
        try
        {
            if (File.Exists(GeneralSettingsFile))
                _generalSettings = JsonSerializer.Deserialize<GeneralSettings>(File.ReadAllText(GeneralSettingsFile)) ?? new GeneralSettings();
        }
        catch { _generalSettings = new GeneralSettings(); }

        _generalSettings.SamplingIntervalMs = _generalSettings.SamplingIntervalMs is 250 or 500 or 1000
            ? _generalSettings.SamplingIntervalMs : 500;
        _timer.Interval = TimeSpan.FromMilliseconds(_generalSettings.SamplingIntervalMs);
        if (SamplingIntervalCombo is not null)
        {
            SamplingIntervalCombo.SelectedIndex = _generalSettings.SamplingIntervalMs switch
            {
                250 => 0,
                1000 => 2,
                _ => 1
            };
            GeneralSettingsStatus.Text = $"Aktuelles Intervall: {_generalSettings.SamplingIntervalMs} ms";
            SamplingStatusText.Text = $"Abfrageintervall: {_generalSettings.SamplingIntervalMs / 1000.0:0.###} s";
            LiveIntervalText.Text = $"LIVE · {_generalSettings.SamplingIntervalMs} ms";
            ActualSamplingStatusText.Text = "Tatsächlich: Messung läuft …";
        }
    }

    private void SaveGeneralSettings_Click(object sender, RoutedEventArgs e)
    {
        if (SamplingIntervalCombo.SelectedItem is not ComboBoxItem item ||
            !int.TryParse(item.Tag?.ToString(), out int interval) ||
            interval is not (250 or 500 or 1000))
        {
            GeneralSettingsStatus.Text = "Bitte ein gültiges Abfrageintervall auswählen.";
            return;
        }

        _generalSettings.SamplingIntervalMs = interval;
        _timer.Interval = TimeSpan.FromMilliseconds(interval);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(GeneralSettingsFile)!);
            File.WriteAllText(GeneralSettingsFile, JsonSerializer.Serialize(_generalSettings, new JsonSerializerOptions { WriteIndented = true }));
            GeneralSettingsStatus.Text = $"Gespeichert. Sensorabfrage läuft jetzt alle {interval} ms.";
            StatusText.Text = $"Sensorintervall geändert: {interval} ms.";
            SamplingStatusText.Text = $"Abfrageintervall: {interval / 1000.0:0.###} s";
            LiveIntervalText.Text = $"LIVE · {interval} ms";
            ActualSamplingStatusText.Text = "Tatsächlich: Messung wird neu ermittelt …";
        }
        catch (Exception ex)
        {
            GeneralSettingsStatus.Text = "Speichern fehlgeschlagen: " + ex.Message;
        }
    }

    private void Settings_Click(object sender, RoutedEventArgs e)
    {
        Topmost = false;
        WindowStyle = WindowStyle.SingleBorderWindow;
        DashboardPage.Visibility = Visibility.Collapsed;
        PeripheralBatteryPage.Visibility = Visibility.Collapsed;
        StatisticsPage.Visibility = Visibility.Collapsed;
        PeripheralBatteryPage.Visibility = Visibility.Collapsed;
        DrivePage.Visibility = Visibility.Collapsed;
        PeripheralBatteryPage.Visibility = Visibility.Collapsed;
        WarningsPage.Visibility = Visibility.Collapsed;
        PeripheralBatteryPage.Visibility = Visibility.Collapsed;
        PerformancePage.Visibility = Visibility.Collapsed;
        PeripheralBatteryPage.Visibility = Visibility.Collapsed;
        SettingsPage.Visibility = Visibility.Visible;
        _smartTimer.Stop();
    }

    private void ExportHistoryCsv_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var samples = GetStatisticsSamples();
            if (samples.Count == 0)
            {
                MessageBox.Show("Es sind noch keine Messwerte vorhanden.", "CSV-Export",
                    MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            var csv = new StringBuilder();
            csv.AppendLine("Zeitstempel;CPU_Temperatur_C;GPU_Temperatur_C;CPU_Auslastung_Prozent;GPU_Auslastung_Prozent;GPU_Hotspot_C;RAM_Auslastung_Prozent;GPU_Luefter_RPM;CPU_Luefter_RPM;Wasserpumpe_RPM;Mainboard_System_C;Mainboard_MOS_C;Mainboard_Chipsatz_C;Mainboard_VR_C;CPU_Takt_MHz;CPU_Leistung_W;GPU_Takt_MHz;GPU_Leistung_W");
            foreach (var sample in samples)
            {
                string Value(double? value) => value.HasValue
                    ? value.Value.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)
                    : "";
                csv.Append(sample.Time.ToString("yyyy-MM-dd HH:mm:ss.fff", System.Globalization.CultureInfo.InvariantCulture)).Append(';')
                   .Append(Value(sample.CpuTemp)).Append(';')
                   .Append(Value(sample.GpuTemp)).Append(';')
                   .Append(Value(sample.CpuLoad)).Append(';')
                   .Append(Value(sample.GpuLoad)).Append(';')
                   .Append(Value(sample.GpuHotspot)).Append(';')
                   .Append(Value(sample.RamLoad)).Append(';')
                   .Append(Value(sample.GpuFan)).Append(';')
                   .Append(Value(sample.CpuFan)).Append(';')
                   .Append(Value(sample.PumpFan)).Append(';')
                   .Append(Value(sample.SystemTemp)).Append(';')
                   .Append(Value(sample.MosTemp)).Append(';')
                   .Append(Value(sample.ChipsetTemp)).Append(';')
                   .Append(Value(sample.VrTemp)).Append(';')
                   .Append(Value(sample.CpuClock)).Append(';')
                   .Append(Value(sample.CpuPower)).Append(';')
                   .Append(Value(sample.GpuClock)).Append(';')
                   .AppendLine(Value(sample.GpuPower));
            }

            var dialog = new SaveFileDialog
            {
                Title = "Messwerte als CSV exportieren",
                FileName = $"PC-Hardware-Messwerte-{DateTime.Now:yyyyMMdd-HHmmss}.csv",
                Filter = "CSV-Datei (*.csv)|*.csv",
                DefaultExt = ".csv",
                AddExtension = true
            };
            if (dialog.ShowDialog(this) == true)
            {
                File.WriteAllText(dialog.FileName, "\uFEFF" + csv.ToString(), Encoding.UTF8);
                StatisticsStatus.Text = $"CSV exportiert: {samples.Count} Messpunkte aus den letzten {GetSelectedStatisticsMinutes()} Minuten · {dialog.FileName}";
            }
        }
        catch (Exception ex)
        {
            StatisticsStatus.Text = "CSV-Export fehlgeschlagen: " + ex.Message;
        }
    }

    private void LoadAlarmSettings()
    {
        try
        {
            if (File.Exists(AlarmSettingsFile))
                _alarmSettings = JsonSerializer.Deserialize<AlarmSettings>(File.ReadAllText(AlarmSettingsFile)) ?? new AlarmSettings();
        }
        catch { _alarmSettings = new AlarmSettings(); }
    }

    private void UpdateAlarmSettingsUi()
    {
        CpuAlarmInput.Text = _alarmSettings.Cpu.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture);
        GpuAlarmInput.Text = _alarmSettings.Gpu.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture);
        HotspotAlarmInput.Text = _alarmSettings.Hotspot.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture);
        SsdAlarmInput.Text = _alarmSettings.Ssd.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture);
        SoundAlarmCheck.IsChecked = _alarmSettings.Sound;
    }

    private void SaveAlarmSettings_Click(object sender, RoutedEventArgs e)
    {
        bool ReadLimit(System.Windows.Controls.TextBox box, double min, double max, out double value)
        {
            return double.TryParse(box.Text, System.Globalization.NumberStyles.Float,
                       System.Globalization.CultureInfo.CurrentCulture, out value) ||
                   double.TryParse(box.Text, System.Globalization.NumberStyles.Float,
                       System.Globalization.CultureInfo.InvariantCulture, out value)
                   ? value >= min && value <= max
                   : false;
        }

        if (!ReadLimit(CpuAlarmInput, 40, 110, out double cpu) ||
            !ReadLimit(GpuAlarmInput, 40, 110, out double gpu) ||
            !ReadLimit(HotspotAlarmInput, 50, 130, out double hotspot) ||
            !ReadLimit(SsdAlarmInput, 30, 100, out double ssd))
        {
            AlarmSettingsStatus.Text = "Ungültige Eingabe. CPU/GPU: 40–110 °C, Hotspot: 50–130 °C, SSD: 30–100 °C.";
            return;
        }

        _alarmSettings = new AlarmSettings
        {
            Cpu = cpu, Gpu = gpu, Hotspot = hotspot, Ssd = ssd,
            Sound = SoundAlarmCheck.IsChecked == true
        };
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(AlarmSettingsFile)!);
            File.WriteAllText(AlarmSettingsFile,
                JsonSerializer.Serialize(_alarmSettings, new JsonSerializerOptions { WriteIndented = true }));
            AlarmSettingsStatus.Text = $"Gespeichert: CPU {cpu:0.#} °C · GPU {gpu:0.#} °C · Hotspot {hotspot:0.#} °C · SSD {ssd:0.#} °C.";
        }
        catch (Exception ex)
        {
            AlarmSettingsStatus.Text = "Speichern fehlgeschlagen: " + ex.Message;
        }
    }

    private void TestAlarm_Click(object sender, RoutedEventArgs e)
    {
        AlarmCurrentStatus.Text = "TEST: Akustische Warnung und Anzeige funktionieren.";
        if (_alarmSettings.Sound)
            SystemSounds.Exclamation.Play();
        AlarmSettingsStatus.Text = _alarmSettings.Sound
            ? "Testalarm ausgelöst. Die akustische Warnung ist eingeschaltet."
            : "Testanzeige ausgelöst. Akustische Warnung ist ausgeschaltet.";
    }

    private void CheckTemperatureAlarms(double? cpu, double? gpu, double? hotspot)
    {
        var warnings = new List<string>();
        var newlyTriggered = false;

        Check("CPU", cpu, _alarmSettings.Cpu, warnings);
        Check("GPU", gpu, _alarmSettings.Gpu, warnings);
        Check("GPU-Hotspot", hotspot, _alarmSettings.Hotspot, warnings);

        if (WarningsPage.Visibility == Visibility.Visible)
        {
            var allWarnings = warnings.Concat(_activeSsdAlarmKeys.Select(name => $"{name}: SSD-Temperatur weiterhin über Grenzwert.")).ToList();
            AlarmCurrentStatus.Text = allWarnings.Count == 0
                ? "Keine Grenzwertüberschreitung erkannt."
                : string.Join(Environment.NewLine, allWarnings);
        }

        if (newlyTriggered && _alarmSettings.Sound)
            SystemSounds.Exclamation.Play();

        void Check(string name, double? value, double limit, List<string> list)
        {
            bool isValid = value.HasValue && double.IsFinite(value.Value) && value.Value > 0;
            bool wasActive = _activeTemperatureAlarmKeys.Contains(name);

            // Zwei Grad Rücksetzabstand verhindern wiederholtes Auslösen bei schwankenden Sensorwerten.
            if (!isValid || (wasActive && value!.Value < limit - 2))
            {
                _activeTemperatureAlarmKeys.Remove(name);
                return;
            }

            if (value!.Value >= limit)
            {
                if (!wasActive)
                {
                    _activeTemperatureAlarmKeys.Add(name);
                    newlyTriggered = true;
                }
                list.Add($"{name}: {value.Value:0.0} °C (Grenzwert {limit:0.#} °C)");
            }
            else if (wasActive)
            {
                list.Add($"{name}: {value.Value:0.0} °C (Abkühlung; Alarm wird bei {limit - 2:0.#} °C zurückgesetzt)");
            }
        }
    }

    private async void RefreshSmart_Click(object sender, RoutedEventArgs e)
    {
        await RefreshSmartInformationAsync();
    }

    private async Task RefreshSmartInformationAsync()
    {
        if (_smartRefreshRunning) return;
        _smartRefreshRunning = true;
        SmartStatus.Text = "SMART-Daten werden über die Windows-Speicherverwaltung abgefragt …";
        SmartItems.ItemsSource = null;

        const string script = @"
$ErrorActionPreference = 'SilentlyContinue'
$items = @(
  Get-PhysicalDisk | ForEach-Object {
    $disk = $_
    $rel = $null
    try { $rel = Get-StorageReliabilityCounter -PhysicalDisk $disk -ErrorAction Stop } catch {}
    [pscustomobject]@{
      Name = [string]$disk.FriendlyName
      MediaType = [string]$disk.MediaType
      HealthStatus = [string]$disk.HealthStatus
      OperationalStatus = (@($disk.OperationalStatus) -join ', ')
      Size = [string]$disk.Size
      Temperature = if ($null -ne $rel) { $rel.Temperature } else { $null }
      Wear = if ($null -ne $rel) { $rel.Wear } else { $null }
      PowerOnHours = if ($null -ne $rel) { $rel.PowerOnHours } else { $null }
      ReadErrors = if ($null -ne $rel) { $rel.ReadErrorsTotal } else { $null }
      WriteErrors = if ($null -ne $rel) { $rel.WriteErrorsTotal } else { $null }
    }
  }
)
ConvertTo-Json -InputObject $items -Compress -Depth 4
";
        try
        {
            var start = new ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = "-NoLogo -NoProfile -NonInteractive -ExecutionPolicy Bypass -Command " +
                            "\"" + script.Replace("\"", "`\"") + "\"",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };

            using var process = new Process { StartInfo = start };
            process.Start();
            Task<string> outputTask = process.StandardOutput.ReadToEndAsync();
            Task<string> errorTask = process.StandardError.ReadToEndAsync();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            try
            {
                await process.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(true); } catch { }
                SmartStatus.Text = "SMART-Abfrage dauerte zu lange und wurde abgebrochen.";
                return;
            }

            string output = (await outputTask).Trim();
            string error = (await errorTask).Trim();
            if (string.IsNullOrWhiteSpace(output))
            {
                SmartStatus.Text = "Windows hat keine SMART-Daten geliefert. " +
                    (string.IsNullOrWhiteSpace(error) ? "Möglicherweise unterstützt der Treiber diese Abfrage nicht." : error);
                return;
            }

            using var document = JsonDocument.Parse(output);
            var rootElement = document.RootElement;
            var elements = rootElement.ValueKind == JsonValueKind.Array
                ? rootElement.EnumerateArray().ToList()
                : new List<JsonElement> { rootElement };

            var rows = new List<SmartDisplay>();
            foreach (var item in elements)
            {
                string GetString(string name)
                {
                    if (!item.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null)
                        return "N/A";
                    return value.ValueKind == JsonValueKind.String ? value.GetString() ?? "N/A" : value.ToString();
                }

                string name = GetString("Name");
                string media = GetString("MediaType");
                string healthRaw = GetString("HealthStatus");
                string health = healthRaw.Equals("Healthy", StringComparison.OrdinalIgnoreCase) ? "Healthy"
                    : healthRaw.Equals("Warning", StringComparison.OrdinalIgnoreCase) ? "Warning"
                    : healthRaw.Equals("Unhealthy", StringComparison.OrdinalIgnoreCase) ? "Unhealthy" : "N/A";
                string temp = GetString("Temperature");
                if (double.TryParse(temp, System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out double tempValue) && tempValue <= 0)
                    temp = "N/A";
                string wear = GetString("Wear");
                string hours = GetString("PowerOnHours");
                string operational = GetString("OperationalStatus");
                string size = GetString("Size");

                var details = new List<string>
                {
                    $"Typ: {media}",
                    $"Temperatur: {(temp == "N/A" ? "N/A" : temp + " °C")}",
                    $"Verschleiß: {(wear == "N/A" ? "N/A" : wear + " %")}",
                    $"Betriebsstunden: {hours}",
                    $"Kapazität: {FormatBytes(long.TryParse(size, out long bytes) ? bytes : 0)}",
                    $"Status: {operational}"
                };
                rows.Add(new SmartDisplay(name, health, string.Join("  ·  ", details)));
            }

            SmartItems.ItemsSource = rows;
            var hotSsds = elements.Select(item =>
            {
                if (!item.TryGetProperty("Temperature", out var value) || value.ValueKind == JsonValueKind.Null) return (string?)null;
                if (double.TryParse(value.ToString(), System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out double t) && t > 0 && t >= _alarmSettings.Ssd)
                    return $"{(item.TryGetProperty("Name", out var n) ? n.ToString() : "SSD")}: {t:0} °C";
                return null;
            }).Where(v => v is not null).ToList();
            var currentHotSsdNames = new HashSet<string>(
                hotSsds.Select(value => value!.Split(':')[0]),
                StringComparer.OrdinalIgnoreCase);
            bool newSsdAlarm = currentHotSsdNames.Any(name => !_activeSsdAlarmKeys.Contains(name));

            // SMART-Abfrage kommt nur alle 30 Sekunden; bei N/A wird ein vorhandener Alarmzustand nicht zurückgesetzt.
            foreach (var name in currentHotSsdNames)
                _activeSsdAlarmKeys.Add(name);
            foreach (var oldName in _activeSsdAlarmKeys.ToList())
            {
                if (!currentHotSsdNames.Contains(oldName) &&
                    !elements.Any(item =>
                        item.TryGetProperty("Name", out var n) &&
                        n.ToString().Equals(oldName, StringComparison.OrdinalIgnoreCase) &&
                        item.TryGetProperty("Temperature", out var t) &&
                        double.TryParse(t.ToString(), System.Globalization.NumberStyles.Float,
                            System.Globalization.CultureInfo.InvariantCulture, out double v) &&
                        v > 0 && v >= _alarmSettings.Ssd - 2))
                    _activeSsdAlarmKeys.Remove(oldName);
            }

            if (hotSsds.Count > 0)
                SmartStatus.Text = "SSD-TEMPERATURWARNUNG: " + string.Join(" · ", hotSsds);
            else
                SmartStatus.Text = rows.Count > 0
                    ? $"Abfrage abgeschlossen: {rows.Count} physische Laufwerke · {DateTime.Now:HH:mm:ss}. N/A bedeutet: Windows/Treiber liefert diesen Wert nicht."
                    : "Windows hat keine physischen Laufwerke gemeldet.";

            if (newSsdAlarm && _alarmSettings.Sound)
                SystemSounds.Exclamation.Play();
            if (WarningsPage.Visibility == Visibility.Visible && _activeSsdAlarmKeys.Count > 0)
                AlarmCurrentStatus.Text = string.Join(Environment.NewLine,
                    _activeSsdAlarmKeys.Select(name => $"{name}: SSD-Temperatur über Grenzwert {_alarmSettings.Ssd:0.#} °C."));
        }
        catch (Exception ex)
        {
            SmartStatus.Text = "SMART-Abfrage nicht verfügbar: " + ex.Message;
        }
        finally
        {
            _smartRefreshRunning = false;
        }
    }

    private void Drive_Click(object sender, RoutedEventArgs e)
    {
        Topmost = false;
        WindowStyle = WindowStyle.SingleBorderWindow;
        SettingsPage.Visibility = Visibility.Collapsed;
        PeripheralBatteryPage.Visibility = Visibility.Collapsed;
        DashboardPage.Visibility = Visibility.Collapsed;
        PeripheralBatteryPage.Visibility = Visibility.Collapsed;
        StatisticsPage.Visibility = Visibility.Collapsed;
        PeripheralBatteryPage.Visibility = Visibility.Collapsed;
        WarningsPage.Visibility = Visibility.Collapsed;
        PeripheralBatteryPage.Visibility = Visibility.Collapsed;
        PerformancePage.Visibility = Visibility.Collapsed;
        PeripheralBatteryPage.Visibility = Visibility.Collapsed;
        DrivePage.Visibility = Visibility.Visible;
        RefreshDriveInformation();
        _smartTimer.Start();
        _ = RefreshSmartInformationAsync();
    }

    private void RefreshDriveInformation()
    {
        try
        {
            var drives = new List<DriveDisplay>();
            foreach (var drive in DriveInfo.GetDrives().Where(d => d.DriveType == DriveType.Fixed))
            {
                try
                {
                    if (!drive.IsReady) continue;
                    long total = drive.TotalSize;
                    long free = drive.AvailableFreeSpace;
                    if (total <= 0) continue;
                    long used = Math.Max(0, total - free);
                    double percent = Math.Clamp(used * 100.0 / total, 0, 100);
                    string label = string.IsNullOrWhiteSpace(drive.VolumeLabel) ? "Lokales Laufwerk" : drive.VolumeLabel;
                    string fileSystem = string.IsNullOrWhiteSpace(drive.DriveFormat) ? "Dateisystem unbekannt" : drive.DriveFormat;
                    drives.Add(new DriveDisplay(
                        $"{drive.Name}  ·  {label}",
                        $"Dateisystem: {fileSystem}",
                        $"Belegt: {FormatBytes(used)}  ·  Frei: {FormatBytes(free)}  ·  Gesamt: {FormatBytes(total)}",
                        percent,
                        $"{percent:0}% belegt"));
                }
                catch { }
            }

            DriveItems.ItemsSource = drives;
            DriveStatus.Text = drives.Count > 0
                ? $"Letzte Aktualisierung: {DateTime.Now:HH:mm:ss} · {drives.Count} lokale Laufwerke erkannt."
                : "Keine lesbaren lokalen Laufwerke gefunden.";
        }
        catch (Exception ex)
        {
            DriveStatus.Text = "Laufwerksinformationen konnten nicht gelesen werden: " + ex.Message;
        }
    }

    private static string FormatBytes(long bytes)
    {
        string[] units = { "B", "KB", "MB", "GB", "TB" };
        double value = bytes;
        int unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }
        return $"{value:0.0} {units[unit]}";
    }

    private void Statistics_Click(object sender, RoutedEventArgs e)
    {
        Topmost = false;
        WindowStyle = WindowStyle.SingleBorderWindow;
        SettingsPage.Visibility = Visibility.Collapsed;
        PeripheralBatteryPage.Visibility = Visibility.Collapsed;
        DashboardPage.Visibility = Visibility.Collapsed;
        PeripheralBatteryPage.Visibility = Visibility.Collapsed;
        DrivePage.Visibility = Visibility.Collapsed;
        PeripheralBatteryPage.Visibility = Visibility.Collapsed;
        _smartTimer.Stop();
        PerformancePage.Visibility = Visibility.Collapsed;
        PeripheralBatteryPage.Visibility = Visibility.Collapsed;
        StatisticsPage.Visibility = Visibility.Visible;
        DrawStatisticsCharts();
    }

    private void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        try
        {
            _computer.Open();
            _computerOpened = true;
            StatusText.Text = "Sensorzugriff aktiv. Aktualisierung jede Sekunde.";
            _timer.Tick += (_, _) => ReadSensors();
            _timer.Start();
            ReadSensors();
            RefreshDriveInformation();
        }
        catch (Exception ex)
        {
            StatusText.Text = "Sensorinitialisierung fehlgeschlagen: " + ex.Message;
        }
    }

    private static IEnumerable<IHardware> AllHardware(IEnumerable<IHardware> items)
    {
        foreach (var item in items)
        {
            yield return item;
            foreach (var child in AllHardware(item.SubHardware))
                yield return child;
        }
    }

    private void ReadSensors()
    {
        var readStarted = DateTime.UtcNow;
        if (_lastSensorReadStarted != default)
        {
            var elapsedMs = (readStarted - _lastSensorReadStarted).TotalMilliseconds;
            if (elapsedMs > 0 && elapsedMs < 10000)
            {
                _recentSensorIntervalsMs.Enqueue(elapsedMs);
                while (_recentSensorIntervalsMs.Count > 12)
                    _recentSensorIntervalsMs.Dequeue();
                var ordered = _recentSensorIntervalsMs.OrderBy(v => v).ToArray();
                var medianMs = ordered.Length % 2 == 1
                    ? ordered[ordered.Length / 2]
                    : (ordered[ordered.Length / 2 - 1] + ordered[ordered.Length / 2]) / 2.0;
                ActualSamplingStatusText.Text = $"Tatsächlich: Ø-Median {medianMs:0} ms";
            }
        }
        _lastSensorReadStarted = readStarted;
        try
        {
            var hardwareList = AllHardware(_computer.Hardware).ToList();
            foreach (var hardware in hardwareList)
                hardware.Update();

            UpdateSystemOverview(hardwareList);

            var cpu = hardwareList.FirstOrDefault(h => h.HardwareType == HardwareType.Cpu &&
                                                       h.Name.Contains("Ryzen 7 7700X", StringComparison.OrdinalIgnoreCase))
                      ?? hardwareList.FirstOrDefault(h => h.HardwareType == HardwareType.Cpu);

            // Wichtig: AMD-Systeme können sowohl eine integrierte Radeon-GPU als auch
            // die RX 6800 XT melden. Für die GPU-Anzeige gezielt die RX 6800 XT wählen.
            var gpu = hardwareList.FirstOrDefault(h => h.HardwareType == HardwareType.GpuAmd &&
                                                       h.Name.Contains("RX 6800 XT", StringComparison.OrdinalIgnoreCase));

            double? Find(IHardware? hardware, SensorType sensorType, params string[] names)
            {
                if (hardware is null) return null;
                foreach (var name in names)
                {
                    var found = hardware.Sensors.FirstOrDefault(s =>
                        s.SensorType == sensorType &&
                        s.Name.Contains(name, StringComparison.OrdinalIgnoreCase));
                    if (found?.Value is float value && float.IsFinite(value))
                        return value;
                }
                return null;
            }

            // 0 °C ist bei diesem Sensorbericht kein plausibler Live-Messwert.
            var cpuTemp = Find(cpu, SensorType.Temperature, "Tctl/Tdie", "CPU Package", "CPU Die");
            if (cpuTemp is <= 0) cpuTemp = null;

            var cpuPower = Find(cpu, SensorType.Power, "Package");
            if (cpuPower is <= 0) cpuPower = null; // Sensorbericht meldete bisher 0 W, daher nicht als Messwert ausgeben.

            var gpuTempValue = Find(gpu, SensorType.Temperature, "GPU Core");
            var gpuHotspotValue = Find(gpu, SensorType.Temperature, "GPU Hot Spot", "Hotspot");
            Set(CpuTemp, cpuTemp, "°C");
            Set(CpuLoad, Find(cpu, SensorType.Load, "CPU Total"), "%");
            Set(CpuClock, Find(cpu, SensorType.Clock, "Core Average", "Core #1"), "MHz");
            Set(CpuPower, cpuPower, "W");
            Set(PerfCpuLoad, Find(cpu, SensorType.Load, "CPU Total"), "%");
            Set(PerfCpuClock, Find(cpu, SensorType.Clock, "Core Average", "Core #1"), "MHz");
            Set(PerfCpuPower, cpuPower, "W");

            Set(GpuTemp, gpuTempValue, "°C");
            Set(GpuHotspot, gpuHotspotValue, "°C");
            CheckTemperatureAlarms(cpuTemp, gpuTempValue, gpuHotspotValue);
            Set(GpuLoad, Find(gpu, SensorType.Load, "GPU Core"), "%");
            var gpuCoreClock = Find(gpu, SensorType.Clock, "GPU Core", "Core Clock", "GPU Clock", "Graphics Clock");
            if (gpuCoreClock is < 50) gpuCoreClock = null;
            if (gpuCoreClock is null && gpu is not null)
            {
                var fallbackClock = gpu.Sensors.FirstOrDefault(s =>
                    s.SensorType == SensorType.Clock &&
                    (s.Name.Contains("Core", StringComparison.OrdinalIgnoreCase) ||
                     s.Name.Contains("Graphics", StringComparison.OrdinalIgnoreCase) ||
                     s.Name.Contains("GPU", StringComparison.OrdinalIgnoreCase)) &&
                    s.Value.HasValue && float.IsFinite(s.Value.Value) && s.Value.Value >= 50);
                if (fallbackClock?.Value is float clockValue)
                    gpuCoreClock = clockValue;
            }
            Set(GpuClock, gpuCoreClock, "MHz");
            Set(VramClock, Find(gpu, SensorType.Clock, "GPU Memory"), "MHz");
            Set(VramUsed, Find(gpu, SensorType.SmallData, "GPU Memory Used"), "MB");
            var gpuPowerValue = Find(gpu, SensorType.Power, "GPU Package", "GPU Core");
            Set(GpuPower, gpuPowerValue, "W");
            Set(PerfGpuLoad, Find(gpu, SensorType.Load, "GPU Core"), "%");
            Set(PerfGpuClock, gpuCoreClock, "MHz");
            Set(PerfGpuPower, gpuPowerValue, "W");
            Set(GpuFan, Find(gpu, SensorType.Fan, "GPU Fan"), "RPM");

            double? ramLoad = null;
            try
            {
                var memoryStatus = new MEMORYSTATUSEX();
                if (GlobalMemoryStatusEx(memoryStatus))
                    ramLoad = memoryStatus.dwMemoryLoad;
            }
            catch { }

            AddHistorySample(
                cpuTemp,
                gpuTempValue,
                Find(cpu, SensorType.Load, "CPU Total"),
                Find(gpu, SensorType.Load, "GPU Core"),
                gpuHotspotValue,
                ramLoad,
                Find(gpu, SensorType.Fan, "GPU Fan"),
                FindHwInfoFan("CPU"),
                FindHwInfoFan("PUMPFAN"),
                FindHwInfoReading("Temperature", "System"),
                FindHwInfoReading("Temperature", "MOS"),
                FindHwInfoReading("Temperature", "Chipsatz"),
                FindHwInfoReading("Temperature", "VR"),
                Find(cpu, SensorType.Clock, "Core Average", "Core #1"),
                cpuPower,
                gpuCoreClock,
                gpuPowerValue);

            var gpuName = gpu?.Name ?? "RX 6800 XT nicht gefunden";
            _lastSensorReadDurationMs = (DateTime.UtcNow - readStarted).TotalMilliseconds;
            StatusText.Text = $"Letzte Aktualisierung: {DateTime.Now:HH:mm:ss} · Dauer: {_lastSensorReadDurationMs:0} ms · GPU: {gpuName} · HWiNFO: {(_hwinfoConnected ? "verbunden" : "nicht verbunden")} · Mainboard-Lüfter werden aus HWiNFO übernommen.";
        }
        catch (Exception ex)
        {
            StatusText.Text = "Fehler beim Auslesen der Sensoren: " + ex.Message;
        }
    }

    private static void Set(System.Windows.Controls.TextBlock target, double? value, string unit)
    {
        target.Text = value.HasValue && double.IsFinite(value.Value)
            ? $"{value.Value:0.0} {unit}"
            : "N/A";
    }

    private void SensorReport_Click(object sender, RoutedEventArgs e)
    {
        SettingsPage.Visibility = Visibility.Collapsed;
        PeripheralBatteryPage.Visibility = Visibility.Collapsed;
        try
        {
            var report = new StringBuilder();
            report.AppendLine("PC Hardware Monitor – Sensorbericht");
            report.AppendLine($"Zeitpunkt: {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
            report.AppendLine($"Hardware erkannt: {_computer.Hardware.Count()}");
            report.AppendLine();

            foreach (var hardware in AllHardware(_computer.Hardware))
            {
                report.AppendLine($"HARDWARE: {hardware.Name}");
                report.AppendLine($"Typ: {hardware.HardwareType}");
                foreach (var sensor in hardware.Sensors)
                {
                    var value = sensor.Value.HasValue && float.IsFinite(sensor.Value.Value)
                        ? sensor.Value.Value.ToString("0.###")
                        : "kein Wert";
                    report.AppendLine($"  [{sensor.SensorType}] {sensor.Name} = {value} {sensor.Identifier}");
                }
                report.AppendLine();
            }

            var dialog = new SaveFileDialog
            {
                Title = "Sensorbericht speichern",
                FileName = "PC-Hardware-Sensorbericht.txt",
                Filter = "Textdatei (*.txt)|*.txt",
                DefaultExt = ".txt"
            };
            if (dialog.ShowDialog(this) == true)
            {
                File.WriteAllText(dialog.FileName, report.ToString(), Encoding.UTF8);
                StatusText.Text = "Sensorbericht gespeichert: " + dialog.FileName;
            }
        }
        catch (Exception ex)
        {
            StatusText.Text = "Sensorbericht konnte nicht erstellt werden: " + ex.Message;
        }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    private async Task StartKlimSoftwareMinimizedAsync()
    {
        try
        {
            const string klimExe = @"C:\Program Files (x86)\KLIM Blaze\OemDrv.exe";
            Process? klimProcess = Process.GetProcessesByName("OemDrv").FirstOrDefault();

            if (klimProcess is null)
            {
                if (!File.Exists(klimExe))
                {
                    return;
                }

                var startInfo = new ProcessStartInfo
                {
                    FileName = klimExe,
                    WorkingDirectory = Path.GetDirectoryName(klimExe)!,
                    UseShellExecute = true
                };

                klimProcess = Process.Start(startInfo);
            }

            // KLIM ignoriert offenbar WindowStyle=Minimized. Deshalb nach dem Laden
            // das tatsächliche Hauptfenster über Windows minimieren.
            for (int attempt = 0; attempt < 20; attempt++)
            {
                await Task.Delay(500);
                klimProcess?.Refresh();
                IntPtr handle = klimProcess?.MainWindowHandle ?? IntPtr.Zero;
                if (handle != IntPtr.Zero)
                {
                    ShowWindow(handle, 6); // SW_MINIMIZE
                    return;
                }
            }

        }
        catch (Exception ex)
        {
        }
    }

    private void StartKlimReader()
    {
        if (_klimReaderTask is not null) return;
        _klimCancellation = new CancellationTokenSource();
        _klimReaderTask = Task.Run(() => ReadKlimBatteryLoopAsync(_klimCancellation.Token));
    }

    private async Task ReadKlimBatteryLoopAsync(CancellationToken token)
    {
        int? lastBattery = null;
        DateTime? lastReportAt = null;

        while (!token.IsCancellationRequested)
        {
            try
            {
                // COL05 ist laut Diagnose die Schnittstelle mit 17-Byte-Input-Reports.
                var device = DeviceList.Local.GetHidDevices(0x260D, 0x1026)
                    .FirstOrDefault(d => (d.DevicePath ?? "").Contains("&col05#", StringComparison.OrdinalIgnoreCase));

                if (device is null)
                {
                    await SetKlimStatusAsync("KLIM-Schnittstelle COL05 nicht gefunden.",
                        "USB-HID VID 260D / PID 1026 wird gesucht.", lastBattery, lastReportAt);
                    await Task.Delay(2000, token);
                    continue;
                }

                if (!device.TryOpen(out HidStream stream))
                {
                    await SetKlimStatusAsync("KLIM-Schnittstelle COL05 gefunden, aber nicht geöffnet.",
                        "Bitte KLIM-Software geöffnet lassen und erneut versuchen.", lastBattery, lastReportAt);
                    await Task.Delay(2000, token);
                    continue;
                }

                using (stream)
                {
                    stream.ReadTimeout = 1000;
                    var buffer = new byte[Math.Max(64, device.GetMaxInputReportLength() + 8)];
                    while (!token.IsCancellationRequested)
                    {
                        try
                        {
                            int count = stream.Read(buffer, 0, buffer.Length);
                            if (count <= 0) continue;

                            // Abgleich mit der KLIM-Software: 50 % -> 05, 60 % -> 06,
                            // 70 % -> 07 und 80 % -> 08.
                            if (count >= 7 && buffer[0] == 0x09 && buffer[1] == 0x04)
                            {
                                int rawLevel = buffer[6];
                                if (rawLevel >= 1 && rawLevel <= 10)
                                {
                                    lastBattery = rawLevel * 10;
                                    lastReportAt = DateTime.Now;
                                }
                            }

                            await SetKlimStatusAsync("", "", lastBattery, lastReportAt);
                        }
                        catch (TimeoutException)
                        {
                            await SetKlimStatusAsync("", "", lastBattery, lastReportAt);
                        }
                        catch (IOException ex)
                        {
                            await SetKlimStatusAsync("Verbindung zu COL05 unterbrochen.",
                                "Die Schnittstelle wird erneut geöffnet.", lastBattery, lastReportAt);
                            break;
                        }
                    }
                }
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                await SetKlimStatusAsync("KLIM-Auslesefehler: " + ex.Message,
                    "Die KLIM-Schnittstelle wird erneut geprüft.", lastBattery, lastReportAt);
            }

            try { await Task.Delay(1000, token); }
            catch (OperationCanceledException) { break; }
        }
    }

    private Task SetKlimStatusAsync(string status, string raw, int? candidate, DateTime? reportAt)
    {
        return Dispatcher.InvokeAsync(() =>
        {
            KlimBatteryValue.Text = candidate.HasValue
                ? $"Akkustand: {candidate.Value}%"
                : "Akkustand: warte auf Report";
        }).Task;
    }


    // SEENDA KMG500: Die Hersteller-Weboberfläche verarbeitet den HID-Befehl
    // BatteryLevel (Event-ID 4); der Prozentwert steht im sechsten Byte (Mt[5]).
    // Wir protokollieren zunächst alle empfangenen Reports und werten nur dieses
    // eindeutig zugeordnete Ereignis als Akkustand aus.
    // Die Akku-Auslesung läuft ohne separate SEENDA-Diagnosedatei.
    private static void LogSeendaReport(string line) { }

    private void StartSeendaReader()
    {
        if (_seendaReaderTask is not null) return;
        _seendaCancellation = new CancellationTokenSource();
        _seendaReaderTask = Task.Run(() => ReadSeendaBatteryLoopAsync(_seendaCancellation.Token));
    }

    // Entspricht der Spannungstabelle der SEENDA-Weboberfläche.
    // Jeder Tabellenpunkt entspricht einem 5-%-Schritt. Der Hersteller zeigt
    // bei 3740 mV 33 % an; deshalb wird der interpolierte Wert kaufmännisch gerundet.
    private static int? SeendaVoltageToPercent(int voltageMv, bool isCharging)
    {
        int[] voltageSteps =
        {
            3050, 3420, 3480, 3540, 3600, 3660, 3720, 3760, 3800, 3840,
            3880, 3920, 3940, 3960, 3980, 4000, 4020, 4040, 4060, 4080, 4110
        };

        if (voltageMv <= 0 || voltageMv < voltageSteps[0] - 100 || voltageMv > 4300)
            return null;

        if (voltageMv > voltageSteps[^1])
            return isCharging ? 99 : 100;

        if (voltageMv <= voltageSteps[0])
            return 0;

        for (int i = 1; i < voltageSteps.Length; i++)
        {
            if (voltageMv <= voltageSteps[i])
            {
                double stepWidth = (voltageSteps[i] - voltageSteps[i - 1]) / 5.0;
                double percent = ((voltageMv - voltageSteps[i - 1]) / stepWidth) + ((i - 1) * 5);
                return Math.Clamp((int)Math.Round(percent, MidpointRounding.AwayFromZero), 0, 100);
            }
        }

        return null;
    }

    // Die USB-Aufzeichnung der SEENDA-Weboberfläche zeigt zwei HID-Output-Reports
    // (Report-ID 0x08): 08 03 initialisiert die Abfrage, 08 04 fordert BatteryLevel an.
    // Die letzten Bytes (CA/C9) sind Bestandteil der vom Hersteller gesendeten Reports.
    private static void SendSeendaBatteryQuery(HidStream stream)
    {
        byte[] initReport = { 0x08, 0x03, 0x00, 0x00, 0x00, 0x80, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0xCA };
        byte[] batteryReport = { 0x08, 0x04, 0x00, 0x00, 0x00, 0x80, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0xC9 };
        stream.Write(initReport, 0, initReport.Length);
        stream.Write(batteryReport, 0, batteryReport.Length);
    }

    private async Task ReadSeendaBatteryLoopAsync(CancellationToken token)
    {
        int? lastBattery = null;
        DateTime? lastReportAt = null;
        LogSeendaReport("=== SEENDA KMG500 HID-Auslesung gestartet ===");

        while (!token.IsCancellationRequested)
        {
            try
            {
                HidDevice? device = null;
                // Die Diagnose hat zwei SEENDA-Schnittstellen gezeigt:
                // MI_00/COL06 liefert Input=0 und kann nicht gelesen werden.
                // MI_01/COL05 liefert die tatsächlichen 17-Byte-Akku-Reports.
                // Deshalb ausschließlich die bestätigte MI_01/COL05-Schnittstelle wählen.
                foreach (var candidate in DeviceList.Local.GetHidDevices())
                {
                    string product = "";
                    string path = candidate.DevicePath ?? "";
                    int inputLength = 0;
                    int outputLength = 0;
                    try { product = candidate.GetProductName() ?? ""; } catch { }
                    try { inputLength = candidate.GetMaxInputReportLength(); } catch { }
                    try { outputLength = candidate.GetMaxOutputReportLength(); } catch { }

                    bool isSeenda = product.Contains("SEENDA", StringComparison.OrdinalIgnoreCase) ||
                                    product.Contains("KMG500", StringComparison.OrdinalIgnoreCase);
                    bool isBatteryCollection = path.Contains("&mi_01&col05#", StringComparison.OrdinalIgnoreCase);

                    if (isSeenda)
                        LogSeendaReport($"HID-Kandidat: Produkt='{product}', Pfad='{path}', Input={inputLength}, Output={outputLength}");

                    if (isSeenda && isBatteryCollection && inputLength >= 7 && outputLength >= 17)
                    {
                        device = candidate;
                        LogSeendaReport($"Bestätigte Akku-Schnittstelle gewählt: Pfad='{path}', Input={inputLength}");
                        break;
                    }
                }

                if (device is null)
                {
                    await SetSeendaStatusAsync("SEENDA KMG500 Akku-Schnittstelle wird gesucht.",
                        "Warte auf MI_01/COL05 mit gültigem Input-Report.", lastBattery, lastReportAt);
                    await Task.Delay(2500, token);
                    continue;
                }

                if (!device.TryOpen(out HidStream stream))
                {
                    await SetSeendaStatusAsync("SEENDA gefunden, Schnittstelle belegt oder nicht zu öffnen.",
                        "Bitte SEENDA-Software schließen und erneut versuchen.", lastBattery, lastReportAt);
                    LogSeendaReport("TryOpen fehlgeschlagen.");
                    await Task.Delay(2500, token);
                    continue;
                }

                using (stream)
                {
                    stream.ReadTimeout = 1500;
                    var buffer = new byte[Math.Max(64, device.GetMaxInputReportLength() + 8)];
                    try
                    {
                        SendSeendaBatteryQuery(stream);
                        LogSeendaReport("SEENDA-Abfrage gesendet: HID-Reports 08 03 und 08 04.");
                    }
                    catch (IOException ex)
                    {
                        LogSeendaReport("SEENDA-Abfrage konnte nicht gesendet werden: " + ex.Message);
                    }

                    while (!token.IsCancellationRequested)
                    {
                        try
                        {
                            int count = stream.Read(buffer, 0, buffer.Length);
                            if (count <= 0) continue;

                            string hex = BitConverter.ToString(buffer, 0, count).Replace('-', ' ');
                            LogSeendaReport($"Input-Report Länge={count}: {hex}");

                            // HID-Input-Report enthält vorne die Report-ID 0x08.
                            // Der WebHID-Datenpuffer der Herstellerseite beginnt erst
                            // NACH dieser Report-ID. Beim BatteryLevel-Event (04) gilt:
                            // buffer[6] ist ein Roh-/Statuswert (z.B. 0x64), NICHT der
                            // angezeigte Prozentwert. Die Herstellerseite berechnet den
                            // Akkustand aus der Spannung in buffer[8..9] (Big Endian).
                            if (count >= 10 &&
                                buffer[0] == 0x08 &&
                                buffer[1] == 0x04 &&
                                buffer[2] == 0x00)
                            {
                                int voltageMv = (buffer[8] << 8) | buffer[9];
                                bool isCharging = buffer[7] == 1;
                                int? calculatedLevel = SeendaVoltageToPercent(voltageMv, isCharging);
                                if (calculatedLevel.HasValue)
                                {
                                    lastBattery = calculatedLevel.Value;
                                    lastReportAt = DateTime.Now;
                                    LogSeendaReport($"BatteryLevel: Rohwert={buffer[6]}, Spannung={voltageMv} mV, Laden={isCharging}, Anzeige={lastBattery}%");
                                }
                                else
                                {
                                    LogSeendaReport($"BatteryLevel-Report nicht plausibel: Rohwert={buffer[6]}, Spannung={voltageMv} mV");
                                }
                            }

                            await SetSeendaStatusAsync(
                                lastBattery.HasValue ? "SEENDA-HID-Reports werden empfangen." : "SEENDA verbunden · warte auf BatteryLevel-Ereignis.",
                                $"Letzter Report: {hex}", lastBattery, lastReportAt);
                        }
                        catch (TimeoutException)
                        {
                            // Die Herstellerseite fordert den BatteryLevel-Report aktiv an.
                            // Bei ausbleibender Antwort wird die bestätigte Abfrage wiederholt.
                            try
                            {
                                SendSeendaBatteryQuery(stream);
                                LogSeendaReport("SEENDA-BatteryLevel-Abfrage wiederholt.");
                            }
                            catch (IOException ex)
                            {
                                LogSeendaReport("SEENDA-Abfrage fehlgeschlagen: " + ex.Message);
                            }
                            await SetSeendaStatusAsync(
                                lastBattery.HasValue ? "SEENDA verbunden · letzter Wert bleibt erhalten." : "SEENDA verbunden · frage Akku ab.",
                                lastReportAt.HasValue ? $"Letzter Akku-Report: {lastReportAt.Value:HH:mm:ss}" : "Warte auf BatteryLevel-Antwort.",
                                lastBattery, lastReportAt);
                        }
                        catch (IOException ex)
                        {
                            LogSeendaReport("Lesefehler: " + ex.Message);
                            await SetSeendaStatusAsync("SEENDA-HID-Verbindung unterbrochen.",
                                "Die Schnittstelle wird erneut gesucht.", lastBattery, lastReportAt);
                            break;
                        }
                    }
                }
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                LogSeendaReport("Ausnahme: " + ex);
                await SetSeendaStatusAsync("SEENDA-Auslesefehler.",
                    ex.Message, lastBattery, lastReportAt);
            }

            try { await Task.Delay(1000, token); }
            catch (OperationCanceledException) { break; }
        }

        LogSeendaReport("=== SEENDA HID-Auslesung beendet ===");
    }

    private Task SetSeendaStatusAsync(string status, string raw, int? battery, DateTime? reportAt)
    {
        return Dispatcher.InvokeAsync(() =>
        {
            SeendaBatteryValue.Text = battery.HasValue
                ? $"Akkustand: {battery.Value}%"
                : "Akkustand: warte auf Report";
        }).Task;
    }

    private void PeripheralBattery_Click(object sender, RoutedEventArgs e)
    {
        Topmost = false;
        WindowStyle = WindowStyle.SingleBorderWindow;
        DashboardPage.Visibility = Visibility.Collapsed;
        StatisticsPage.Visibility = Visibility.Collapsed;
        DrivePage.Visibility = Visibility.Collapsed;
        WarningsPage.Visibility = Visibility.Collapsed;
        PerformancePage.Visibility = Visibility.Collapsed;
        SettingsPage.Visibility = Visibility.Collapsed;
        PeripheralBatteryPage.Visibility = Visibility.Visible;
        _smartTimer.Stop();
    }

    private void Dashboard_Click(object sender, RoutedEventArgs e)
    {
        Topmost = false;
        WindowStyle = WindowStyle.SingleBorderWindow;
        SettingsPage.Visibility = Visibility.Collapsed;
        PeripheralBatteryPage.Visibility = Visibility.Collapsed;
        StatisticsPage.Visibility = Visibility.Collapsed;
        PeripheralBatteryPage.Visibility = Visibility.Collapsed;
        DrivePage.Visibility = Visibility.Collapsed;
        PeripheralBatteryPage.Visibility = Visibility.Collapsed;
        WarningsPage.Visibility = Visibility.Collapsed;
        PeripheralBatteryPage.Visibility = Visibility.Collapsed;
        _smartTimer.Stop();
        PerformancePage.Visibility = Visibility.Collapsed;
        PeripheralBatteryPage.Visibility = Visibility.Collapsed;
        DashboardPage.Visibility = Visibility.Visible;
        Width = 1380; Height = 940;
        WindowState = WindowState.Normal;
    }

    private void Compact_Click(object sender, RoutedEventArgs e)
    {
        Topmost = false;
        WindowStyle = WindowStyle.SingleBorderWindow;
        SettingsPage.Visibility = Visibility.Collapsed;
        PeripheralBatteryPage.Visibility = Visibility.Collapsed;
        Width = 680; Height = 590;
        WindowState = WindowState.Normal;
    }

    private void Overlay_Click(object sender, RoutedEventArgs e)
    {
        SettingsPage.Visibility = Visibility.Collapsed;
        PeripheralBatteryPage.Visibility = Visibility.Collapsed;
        Topmost = true;
        WindowStyle = WindowStyle.ToolWindow;
        Width = 700; Height = 560;
        WindowState = WindowState.Normal;
    }

    private void Autostart_Click(object sender, RoutedEventArgs e)
    {
        SettingsPage.Visibility = Visibility.Collapsed;
        PeripheralBatteryPage.Visibility = Visibility.Collapsed;
        const string taskName = "PC Hardware Monitor";
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            var principal = new WindowsPrincipal(identity);
            if (!principal.IsInRole(WindowsBuiltInRole.Administrator))
            {
                MessageBox.Show(
                    "Bitte starte PC Hardware Monitor einmal mit Rechtsklick → Als Administrator ausführen. Danach kannst du hier den Autostart mit höchsten Rechten einrichten.",
                    "Administratorrechte erforderlich",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
                return;
            }

            var query = RunSchtasks("/Query", "/TN", taskName);
            if (query.ExitCode == 0)
            {
                var confirm = MessageBox.Show(
                    "Der automatische Start mit Administratorrechten ist bereits eingerichtet. Soll er entfernt werden?",
                    "Autostart verwalten",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Question);
                if (confirm != MessageBoxResult.Yes) return;

                var delete = RunSchtasks("/Delete", "/TN", taskName, "/F");
                StatusText.Text = delete.ExitCode == 0
                    ? "Autostart mit Administratorrechten wurde entfernt."
                    : "Autostart konnte nicht entfernt werden: " + delete.Output;
                return;
            }

            var exePath = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
            {
                StatusText.Text = "EXE-Pfad konnte nicht ermittelt werden.";
                return;
            }

            var create = RunSchtasks(
                "/Create",
                "/SC", "ONLOGON",
                "/TN", taskName,
                "/TR", "\"" + exePath + "\"",
                "/RL", "HIGHEST",
                "/F");

            StatusText.Text = create.ExitCode == 0
                ? "Autostart eingerichtet: Start bei Windows-Anmeldung mit höchsten verfügbaren Rechten."
                : "Autostart konnte nicht eingerichtet werden: " + create.Output;
        }
        catch (Exception ex)
        {
            StatusText.Text = "Fehler beim Einrichten des Autostarts: " + ex.Message;
        }
    }

    private static (int ExitCode, string Output) RunSchtasks(params string[] arguments)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = "schtasks.exe",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        foreach (var argument in arguments)
            startInfo.ArgumentList.Add(argument);

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Windows-Aufgabenplanung konnte nicht gestartet werden.");

        string stdout = process.StandardOutput.ReadToEnd();
        string stderr = process.StandardError.ReadToEnd();
        process.WaitForExit();

        return (process.ExitCode, (stdout + Environment.NewLine + stderr).Trim());
    }
}

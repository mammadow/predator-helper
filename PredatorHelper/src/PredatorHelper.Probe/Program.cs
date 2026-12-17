using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Security.Principal;
using System.Text.Json;
using System.Text.Json.Serialization;
using PredatorHelper.Core.Hardware;
using PredatorHelper.Core.Hardware.Ec;
using PredatorHelper.Core.Hardware.Gpu;
using PredatorHelper.Core.Hardware.System;
using PredatorHelper.Core.Hardware.Wmi;

namespace PredatorHelper.Probe;

internal static class Program
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    private static int Main(string[] args)
    {
        if (ProbeArgs.IsHelpRequested(args))
        {
            PrintUsage();
            return 0;
        }

        HardwareResult<ProbeOptions> parsed = ProbeArgs.Parse(args);
        if (!parsed.IsOk)
        {
            Console.Error.WriteLine($"Error: {parsed.Message}");
            Console.Error.WriteLine();
            PrintUsage();
            return 1;
        }

        ProbeOptions options = parsed.Value!;
        return options.Command switch
        {
            ProbeCommand.ReadOnly => RunReadOnly(options),
            ProbeCommand.Hotkeys => RunHotkeys(options.DurationSeconds),
            ProbeCommand.DiffMisc => RunDiffMisc(options.DurationSeconds),
            ProbeCommand.TestFan => RunTestFan(),
            ProbeCommand.TestBattery => RunTestBattery(),
            ProbeCommand.TestNvapiOc => RunTestNvapiOc(),
            ProbeCommand.TestEcRgb => RunTestEcRgb(),
            ProbeCommand.TestMisc => RunTestMisc(options.MiscId!.Value, options.MiscValue!.Value),
            ProbeCommand.Fps => RunFps(options.DurationSeconds),
            _ => 1,
        };
    }

    private static void PrintUsage()
    {
        Console.WriteLine("PredatorHelper.Probe - PHN16-71 hardware verification CLI");
        Console.WriteLine();
        Console.WriteLine("Usage:");
        Console.WriteLine("  PredatorHelper.Probe [readonly] [--json <path>]");
        Console.WriteLine("  PredatorHelper.Probe hotkeys [seconds=15]");
        Console.WriteLine("  PredatorHelper.Probe diff-misc [seconds=15]");
        Console.WriteLine("  PredatorHelper.Probe fps [seconds=15]   (needs admin; read-only)");
        Console.WriteLine("  PredatorHelper.Probe test-fan --yes");
        Console.WriteLine("  PredatorHelper.Probe test-battery --yes");
        Console.WriteLine("  PredatorHelper.Probe test-nvapi-oc --yes");
        Console.WriteLine("  PredatorHelper.Probe test-ec-rgb --yes");
        Console.WriteLine("  PredatorHelper.Probe test-misc <hexId> <hexVal> --yes");
    }

    /// <summary>Counts Present calls per process with the overlay's ETW session and prints the busiest ones.</summary>
    private static string LowText(EtwFrameRateMonitor monitor, int processId) =>
        monitor.GetFrameStats(processId)?.OnePercentLowFps is double low
            ? string.Create(CultureInfo.InvariantCulture, $" (1% low {low:0})")
            : string.Empty;

    private static int RunFps(int seconds)
    {
        Console.WriteLine($"=== Frame rate (ETW session \"{EtwFrameRateMonitor.SessionName}\") for {seconds} s ===");
        using var monitor = new EtwFrameRateMonitor();
        var timer = Stopwatch.StartNew();
        HardwareResult started = monitor.Start();
        if (!started.IsOk)
        {
            Console.WriteLine($"Couldn't start: {started.Message}");
            return 1;
        }

        Console.WriteLine($"Started in {timer.ElapsedMilliseconds} ms.");
        Console.WriteLine(WaitForFrames(monitor, timer) is long first
            ? $"First frames counted after {first} ms."
            : "No frames counted within 5 s (is anything animating?).");

        for (int i = 0; i < seconds; i++)
        {
            Thread.Sleep(1000);
            IReadOnlyDictionary<int, double> rates = monitor.GetAllFramesPerSecond();
            string top = string.Join("  ", rates
                .OrderByDescending(r => r.Value)
                .Take(5)
                .Select(r => string.Create(CultureInfo.InvariantCulture, $"{ProcessName(r.Key)}({r.Key})={r.Value:0.0}{LowText(monitor, r.Key)}")));
            Console.WriteLine($"{i + 1,3}s  {(top.Length == 0 ? "(no presents)" : top)}");
        }

        timer.Restart();
        monitor.Stop();
        Console.WriteLine($"Stopped in {timer.ElapsedMilliseconds} ms.");

        // Starting again must work after a stop, the way the overlay does when it's shown a second time.
        timer.Restart();
        HardwareResult again = monitor.Start();
        if (!again.IsOk)
        {
            Console.WriteLine($"Couldn't restart: {again.Message}");
            return 1;
        }

        Console.WriteLine($"Restarted in {timer.ElapsedMilliseconds} ms.");
        long? firstAgain = WaitForFrames(monitor, timer);
        Console.WriteLine(firstAgain is long ms
            ? $"After restart: first frames counted after {ms} ms, {monitor.GetAllFramesPerSecond().Count} process(es) presenting."
            : "After restart: no frames counted within 5 s.");
        timer.Restart();
        monitor.Stop();
        Console.WriteLine($"Stopped again in {timer.ElapsedMilliseconds} ms.");
        return firstAgain is null ? 1 : 0;

        // Frames reach the counter in batches (see EtwFrameRateMonitor.FlushIntervalMs), so the first ones take a moment.
        static long? WaitForFrames(EtwFrameRateMonitor monitor, Stopwatch sinceStart)
        {
            while (sinceStart.ElapsedMilliseconds < 5000)
            {
                if (monitor.GetAllFramesPerSecond().Count > 0)
                {
                    return sinceStart.ElapsedMilliseconds;
                }

                Thread.Sleep(50);
            }

            return null;
        }

        static string ProcessName(int pid)
        {
            try
            {
                using Process p = Process.GetProcessById(pid);
                return p.ProcessName;
            }
            catch (ArgumentException)
            {
                return "?";
            }
            catch (InvalidOperationException)
            {
                return "?";
            }
        }
    }

    private static int RunReadOnly(ProbeOptions options)
    {
        bool isElevated = IsProcessElevated();
        Console.WriteLine("=== PredatorHelper.Probe (readonly) ===");
        Console.WriteLine($"Timestamp (UTC): {DateTimeOffset.UtcNow:O}");
        Console.WriteLine($"Elevated (Administrator): {isElevated}");
        Console.WriteLine();

        var wmiTransport = new SystemManagementWmiTransport();
        var gamingWmi = new AcerGamingWmi(wmiTransport);
        var batteryWmi = new AcerBatteryWmi(wmiTransport);

        // 1. AcerGamingFunction WMI
        Console.WriteLine("--- WMI: AcerGamingFunction ---");
        HardwareResult<ulong> supportedProfiles = gamingWmi.GetSupportedProfilesRaw();
        Console.WriteLine($"Supported profiles (0x0A): {(supportedProfiles.IsOk ? $"0x{supportedProfiles.Value:X}" : FormatFailure(supportedProfiles))}");

        HardwareResult<byte> activeProfileRaw = gamingWmi.GetMiscSettingRaw(0x0B);
        if (activeProfileRaw.IsOk)
        {
            ThermalMode? mapped = ThermalModeMap.FromWmiValue(activeProfileRaw.Value);
            Console.WriteLine($"Active profile (0x0B):     0x{activeProfileRaw.Value:X2} ({mapped?.ToString() ?? "Unknown"})");
        }
        else
        {
            Console.WriteLine($"Active profile (0x0B):     {FormatFailure(activeProfileRaw)}");
        }

        HardwareResult<ulong> sensorsMask = gamingWmi.GetSupportedSensorsMask();
        Console.WriteLine($"Supported sensors (0x00):  {(sensorsMask.IsOk ? $"0x{sensorsMask.Value:X}" : FormatFailure(sensorsMask))}");

        var sensorEntries = new Dictionary<string, string>();
        bool sensorSweepAborted = false;
        Console.WriteLine("Raw sensors (0x01..0x10):");
        for (byte id = 0x01; id <= 0x10; id++)
        {
            HardwareResult<ushort> reading = gamingWmi.ReadSensorRaw(id);
            string key = $"0x{id:X2}";
            if (reading.IsOk)
            {
                string val = $"{reading.Value} (0x{reading.Value:X4})";
                sensorEntries[key] = val;
                Console.WriteLine($"  [{key}] {val}");
            }
            else
            {
                string err = FormatFailure(reading);
                sensorEntries[key] = err;
                Console.WriteLine($"  [{key}] {err}");
                if (reading.Status is HardwareStatus.AccessDenied or HardwareStatus.Unavailable)
                {
                    sensorSweepAborted = true;
                    Console.WriteLine($"  (stopping sensor sweep: {reading.Status})");
                    break;
                }
            }
        }

        HardwareResult<FanBehaviorState> fanBehavior = gamingWmi.GetFanBehavior(FanChannel.Both);
        Console.WriteLine($"Fan behavior (0x09):       {(fanBehavior.IsOk ? $"CPU={fanBehavior.Value.CpuMode}, GPU={fanBehavior.Value.GpuMode}" : FormatFailure(fanBehavior))}");

        var miscEntries = new Dictionary<string, string>();
        bool miscSweepAborted = false;
        Console.WriteLine("GetGamingMiscSetting sweep (0x00..0x20):");
        for (byte id = 0x00; id <= 0x20; id++)
        {
            HardwareResult<byte> misc = gamingWmi.GetMiscSettingRaw(id);
            string key = $"0x{id:X2}";
            if (misc.IsOk)
            {
                string val = $"0x{misc.Value:X2} ({misc.Value})";
                miscEntries[key] = val;
                Console.WriteLine($"  [{key}] {val}");
            }
            else
            {
                string err = FormatFailure(misc);
                miscEntries[key] = err;
                Console.WriteLine($"  [{key}] {err}");
                if (misc.Status is HardwareStatus.AccessDenied or HardwareStatus.Unavailable)
                {
                    miscSweepAborted = true;
                    Console.WriteLine($"  (stopping misc sweep: {misc.Status})");
                    break;
                }
            }
        }
        Console.WriteLine();

        // 2. BatteryControl WMI
        Console.WriteLine("--- WMI: BatteryControl ---");
        HardwareResult<BatteryHealthState> batteryHealth = batteryWmi.GetBatteryHealthStatus();
        if (batteryHealth.IsOk)
        {
            BatteryHealthState b = batteryHealth.Value;
            Console.WriteLine($"Charge limit:  supported={b.ChargeLimitSupported}, enabled={b.ChargeLimitEnabled}");
            Console.WriteLine($"Calibration:   supported={b.CalibrationSupported}, active={b.CalibrationActive}");
            Console.WriteLine($"Raw list/stat: list=0x{b.RawFunctionList:X2}, status=[{FormatHexBytes(b.RawFunctionStatus)}]");
        }
        else
        {
            Console.WriteLine($"BatteryControl status: {FormatFailure(batteryHealth)}");
        }

        var batteryFuncData = new Dictionary<string, object?>();
        foreach (byte mask in new byte[] { 0x01, 0x02 })
        {
            HardwareResult<WmiMethodOutput> funcData = batteryWmi.GetBatteryFunctionDataRaw(mask);
            string maskKey = $"0x{mask:X2}";
            if (funcData.IsOk)
            {
                string formatted = FormatWmiProperties(funcData.Value!.Properties);
                batteryFuncData[maskKey] = FormatWmiPropertiesForJson(funcData.Value.Properties);
                Console.WriteLine($"GetBatteryFunctionData({maskKey}): {formatted}");
            }
            else
            {
                string err = FormatFailure(funcData);
                batteryFuncData[maskKey] = err;
                Console.WriteLine($"GetBatteryFunctionData({maskKey}): {err}");
                if (funcData.Status is HardwareStatus.AccessDenied or HardwareStatus.Unavailable)
                {
                    break;
                }
            }
        }
        Console.WriteLine();

        // 3. EC IT5570E
        Console.WriteLine("--- EC: IT5570E (inpoutx64) ---");
        object ecSnapshot;
        using (var ec = new It5570EcClient(new InpoutPortIo()))
        {
            HardwareResult ecInit = ec.Initialize();
            if (!ecInit.IsOk)
            {
                Console.WriteLine($"EC init: {FormatFailure(ecInit)}");
                ecSnapshot = new { Status = ecInit.Status.ToString(), ecInit.Message };
            }
            else
            {
                try
                {
                    byte id1 = ec.ReadXram(It5570EcClient.XramChipId1);
                    byte id2 = ec.ReadXram(It5570EcClient.XramChipId2);
                    byte raw0554 = ec.ReadXram(It5570EcClient.XramModeAcpi);
                    ThermalMode? ecMode = ThermalModeMap.FromEcByte(raw0554);
                    (byte fanA, byte fanB) = ec.ReadFanPwmDuty();

                    Console.WriteLine($"Chip ID:       0x{id1:X2}{id2:X2}");
                    Console.WriteLine($"EC 0x0554:     0x{raw0554:X2} ({ecMode?.ToString() ?? "Unknown"})");
                    Console.WriteLine($"Fan PWM duty:  FanA=0x{fanA:X2} ({fanA}), FanB=0x{fanB:X2} ({fanB})");

                    ecSnapshot = new
                    {
                        Status = "Ok",
                        ChipId = $"0x{id1:X2}{id2:X2}",
                        ModeAcpi0x0554 = $"0x{raw0554:X2}",
                        Mode = ecMode?.ToString(),
                        FanPwmA = fanA,
                        FanPwmB = fanB,
                    };
                }
                catch (Exception ex) when (ex is Win32Exception or IOException or TimeoutException or InvalidOperationException)
                {
                    Console.WriteLine($"EC read error: {ex.Message}");
                    ecSnapshot = new { Status = "Error", ex.Message };
                }
            }
        }
        Console.WriteLine();

        // 4. NVAPI GPU
        Console.WriteLine("--- GPU: NVAPI ---");
        HardwareResult<GpuTelemetry> gpuTelemetry;
        HardwareResult<GpuClockOffset> gpuOffsets;
        bool nvapiAvailable;
        using (var nvapi = new NvApiController())
        {
            nvapiAvailable = nvapi.IsAvailable;
            gpuTelemetry = nvapi.ReadTelemetry();
            gpuOffsets = nvapi.GetClockOffsets();
        }

        Console.WriteLine($"NVAPI available: {nvapiAvailable}");
        if (gpuTelemetry.IsOk)
        {
            GpuTelemetry g = gpuTelemetry.Value;
            Console.WriteLine($"GPU:             {g.Name}");
            Console.WriteLine($"Telemetry:       Temp={FormatOpt(g.TemperatureC, "C")}, Util={FormatOpt(g.UtilizationPercent, "%")}, Core={FormatOpt(g.CoreClockMhz, " MHz")}, Mem={FormatOpt(g.MemoryClockMhz, " MHz")}, Power={FormatOpt(g.PowerWatts, " W")}");
        }
        else
        {
            Console.WriteLine($"GPU telemetry:   {FormatFailure(gpuTelemetry)}");
        }

        if (gpuOffsets.IsOk)
        {
            Console.WriteLine($"Clock offsets:   Core={gpuOffsets.Value.CoreMhz:+#;-#;0} MHz, Memory={gpuOffsets.Value.MemoryMhz:+#;-#;0} MHz");
        }
        else
        {
            Console.WriteLine($"Clock offsets:   {FormatFailure(gpuOffsets)}");
        }
        Console.WriteLine();

        // 5. Display
        Console.WriteLine("--- Display ---");
        IReadOnlyList<int> supportedRates;
        int? currentRate;
        using (var display = new DisplayController())
        {
            supportedRates = display.GetSupportedRefreshRates();
            currentRate = display.GetCurrentRefreshRate();
        }
        Console.WriteLine($"Current refresh rate:    {(currentRate.HasValue ? $"{currentRate.Value} Hz" : "Unavailable")}");
        Console.WriteLine($"Supported refresh rates: {(supportedRates.Count > 0 ? string.Join(", ", supportedRates.Select(r => $"{r} Hz")) : "None detected")}");
        Console.WriteLine();

        // 6. Battery wear & NVMe SMART
        Console.WriteLine("--- System: Battery Wear & NVMe SMART ---");
        var smartMonitor = new BatterySmartMonitor();
        HardwareResult<BatteryTelemetry> batteryTelemetry = smartMonitor.ReadBatteryTelemetry();
        if (batteryTelemetry.IsOk)
        {
            BatteryTelemetry bt = batteryTelemetry.Value;
            string wearStr = bt.WearPercent.HasValue
                ? string.Create(CultureInfo.InvariantCulture, $"{bt.WearPercent.Value:F2}%")
                : "N/A";
            Console.WriteLine($"Battery:         {FormatOpt(bt.Percent, "%")}, AC={FormatOpt(bt.OnAcPower)}, Design={FormatOpt(bt.DesignCapacityMwh, " mWh")}, Full={FormatOpt(bt.FullChargeCapacityMwh, " mWh")}, Wear={wearStr}, Cycles={FormatOpt(bt.CycleCount)}");
            Console.WriteLine($"Battery rates:   Charge={FormatOpt(bt.ChargeRateMw, " mW")}, Discharge={FormatOpt(bt.DischargeRateMw, " mW")}");
        }
        else
        {
            Console.WriteLine($"Battery:         {FormatFailure(batteryTelemetry)}");
        }

        HardwareResult<IReadOnlyList<NvmeSmartSummary>> nvmeHealth = smartMonitor.ReadNvmeHealth();
        if (nvmeHealth.IsOk)
        {
            if (nvmeHealth.Value!.Count == 0)
            {
                Console.WriteLine("NVMe drives:     None detected");
            }
            else
            {
                foreach (NvmeSmartSummary drive in nvmeHealth.Value)
                {
                    Console.WriteLine($"NVMe [{drive.DeviceId}]: {drive.Model}, Healthy={drive.Healthy}, Temp={FormatOpt(drive.TemperatureC, "C")}, Wear={FormatOpt(drive.WearPercent, "%")}");
                }
            }
        }
        else
        {
            Console.WriteLine($"NVMe health:     {FormatFailure(nvmeHealth)}");
        }
        Console.WriteLine();

        // 7. CPU PDH telemetry
        Console.WriteLine("--- System: CPU Telemetry (PDH) ---");
        CpuTelemetry cpuTelemetry;
        using (var cpuReader = new CpuTelemetryReader())
        {
            cpuTelemetry = cpuReader.Read();
        }
        string cpuUsageStr = cpuTelemetry.UsagePercent.HasValue
            ? string.Create(CultureInfo.InvariantCulture, $"{cpuTelemetry.UsagePercent.Value:F1}%")
            : "N/A";
        Console.WriteLine($"CPU usage:           {cpuUsageStr}");
        Console.WriteLine($"CPU effective clock: {FormatOpt(cpuTelemetry.EffectiveClockMhz, " MHz")}");
        Console.WriteLine();

        // 8. DTS:X Ultra sound mode (read only)
        Console.WriteLine("--- Audio: DTS:X Ultra ---");
        var dts = new DtsAudioPresetController();
        HardwareResult<AudioPreset> dtsPreset = dts.GetPreset();
        Console.WriteLine(dtsPreset.IsOk
            ? $"Sound mode:          {dtsPreset.Value.ToDisplayName()} ({(int)dtsPreset.Value})"
            : $"Sound mode:          unavailable ({dtsPreset.Message})");
        HardwareResult<bool> dtsOnOutput = dts.IsOnDefaultOutput();
        Console.WriteLine(dtsOnOutput.IsOk
            ? $"On default output:   {dtsOnOutput.Value}"
            : $"On default output:   unknown ({dtsOnOutput.Message})");
        Console.WriteLine();

        // 9. AcerServiceManager snapshot
        Console.WriteLine("--- Services: AcerServiceManager ---");
        var serviceManager = new AcerServiceManager();
        IReadOnlyList<ServiceEntryStatus> services = serviceManager.GetStatusSnapshot();
        bool conflictingRunning = serviceManager.HasConflictingAcerServicesRunning();
        Console.WriteLine($"Conflicting Acer services running: {conflictingRunning}");
        foreach (ServiceEntryStatus svc in services)
        {
            Console.WriteLine($"  [{svc.Group}] {svc.Name,-28} Exists={svc.Exists,-5} State={svc.State,-12} StartType={svc.StartType}");
        }

        if (!string.IsNullOrWhiteSpace(options.JsonOutPath))
        {
            var report = new
            {
                TimestampUtc = DateTimeOffset.UtcNow,
                Elevated = isElevated,
                AcerGamingWmi = new
                {
                    SupportedProfiles = supportedProfiles.IsOk ? $"0x{supportedProfiles.Value:X}" : FormatFailure(supportedProfiles),
                    ActiveProfile = activeProfileRaw.IsOk
                        ? new { Raw = $"0x{activeProfileRaw.Value:X2}", Mode = ThermalModeMap.FromWmiValue(activeProfileRaw.Value)?.ToString() }
                        : (object)FormatFailure(activeProfileRaw),
                    SupportedSensorsMask = sensorsMask.IsOk ? $"0x{sensorsMask.Value:X}" : FormatFailure(sensorsMask),
                    SensorsSweepAborted = sensorSweepAborted,
                    Sensors = sensorEntries,
                    FanBehavior = fanBehavior.IsOk
                        ? new { CpuMode = fanBehavior.Value.CpuMode.ToString(), GpuMode = fanBehavior.Value.GpuMode.ToString() }
                        : (object)FormatFailure(fanBehavior),
                    MiscSweepAborted = miscSweepAborted,
                    MiscSettings = miscEntries,
                },
                BatteryControlWmi = new
                {
                    Health = batteryHealth.IsOk
                        ? new
                        {
                            batteryHealth.Value.ChargeLimitSupported,
                            batteryHealth.Value.ChargeLimitEnabled,
                            batteryHealth.Value.CalibrationSupported,
                            batteryHealth.Value.CalibrationActive,
                            RawFunctionList = $"0x{batteryHealth.Value.RawFunctionList:X2}",
                            RawFunctionStatus = FormatHexBytes(batteryHealth.Value.RawFunctionStatus),
                        }
                        : (object)FormatFailure(batteryHealth),
                    FunctionData = batteryFuncData,
                },
                Ec = ecSnapshot,
                Gpu = new
                {
                    Available = nvapiAvailable,
                    Telemetry = gpuTelemetry.IsOk ? (object)gpuTelemetry.Value : FormatFailure(gpuTelemetry),
                    ClockOffsets = gpuOffsets.IsOk ? (object)gpuOffsets.Value : FormatFailure(gpuOffsets),
                },
                Display = new
                {
                    CurrentRefreshRateHz = currentRate,
                    SupportedRefreshRatesHz = supportedRates,
                },
                BatteryTelemetry = batteryTelemetry.IsOk ? (object)batteryTelemetry.Value : FormatFailure(batteryTelemetry),
                NvmeHealth = nvmeHealth.IsOk ? (object?)nvmeHealth.Value : FormatFailure(nvmeHealth),
                CpuTelemetry = cpuTelemetry,
                Services = new
                {
                    ConflictingAcerServicesRunning = conflictingRunning,
                    Entries = services,
                },
            };

            try
            {
                string fullPath = Path.GetFullPath(options.JsonOutPath);
                string? directory = Path.GetDirectoryName(fullPath);
                if (!string.IsNullOrWhiteSpace(directory))
                {
                    Directory.CreateDirectory(directory);
                }

                File.WriteAllText(fullPath, JsonSerializer.Serialize(report, JsonOptions));
                Console.WriteLine();
                Console.WriteLine($"JSON report written to: {fullPath}");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                Console.Error.WriteLine($"Failed to write JSON report to '{options.JsonOutPath}': {ex.Message}");
                return 1;
            }
        }

        return 0;
    }

    private static int RunHotkeys(int durationSeconds)
    {
        Console.WriteLine($"=== PredatorHelper.Probe (hotkeys: {durationSeconds} s) ===");
        Console.WriteLine("Press Predator / Mode buttons (WMI + Raw Input + EC 0x0554; Ctrl+C to stop early)...");

        var consoleGate = new object();
        var transport = new SystemManagementWmiTransport();
        using var watcher = new AcerHotkeyWatcher(transport);
        using var rawListener = new RawInputHotkeyListener();
        using var ec = new It5570EcClient(new InpoutPortIo());

        watcher.HotkeyReceived += evt =>
        {
            lock (consoleGate)
            {
                Console.WriteLine($"[{evt.Timestamp:HH:mm:ss.fff}] WMI {evt.SourceClass,-16} bytes=[{FormatHexBytes(evt.EventDetail)}]");
            }
        };

        rawListener.InputReceived += evt =>
        {
            lock (consoleGate)
            {
                if (evt.Kind == RawInputEventKind.Keyboard)
                {
                    Console.WriteLine(
                        $"[{evt.Timestamp:HH:mm:ss.fff}] RAW KB   MakeCode=0x{evt.MakeCode:X4} Flags=0x{evt.Flags:X4} VKey=0x{evt.VKey:X4}");
                }
                else
                {
                    Console.WriteLine(
                        $"[{evt.Timestamp:HH:mm:ss.fff}] RAW HID  bytes=[{FormatHexBytes(evt.RawHidBytes ?? [])}]");
                }
            }
        };

        HardwareResult watchResult = watcher.Start();
        if (!watchResult.IsOk)
        {
            lock (consoleGate)
            {
                Console.WriteLine($"[warn] WMI hotkey watcher unavailable ({FormatFailure(watchResult)})");
            }
        }

        HardwareResult rawResult = rawListener.Start();
        if (!rawResult.IsOk)
        {
            lock (consoleGate)
            {
                Console.WriteLine($"[warn] Raw Input hotkey listener unavailable ({FormatFailure(rawResult)})");
            }
        }

        if (!watchResult.IsOk && !rawResult.IsOk)
        {
            lock (consoleGate)
            {
                Console.Error.WriteLine("Both WMI and Raw Input hotkey listeners failed to start.");
            }
            return 1;
        }

        bool ecReady = false;
        byte? lastEcByte = null;
        HardwareResult ecInit = ec.Initialize();
        if (ecInit.IsOk)
        {
            ecReady = true;
            try
            {
                byte initial = ec.ReadXram(It5570EcClient.XramModeAcpi);
                lastEcByte = initial;
                ThermalMode? mode = ThermalModeMap.FromEcByte(initial);
                lock (consoleGate)
                {
                    Console.WriteLine($"[init] EC 0x0554 = 0x{initial:X2} ({mode?.ToString() ?? "Unknown"})");
                }
            }
            catch (Exception ex) when (ex is Win32Exception or IOException or TimeoutException or InvalidOperationException)
            {
                lock (consoleGate)
                {
                    Console.WriteLine($"[warn] Initial EC 0x0554 read failed: {ex.Message}");
                }
                ecReady = false;
            }
        }
        else
        {
            lock (consoleGate)
            {
                Console.WriteLine($"[warn] EC unavailable ({FormatFailure(ecInit)}); logging WMI events only.");
            }
        }

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(durationSeconds));
        ConsoleCancelEventHandler cancelHandler = (_, e) =>
        {
            e.Cancel = true;
            cts.Cancel();
        };
        Console.CancelKeyPress += cancelHandler;

        try
        {
            while (!cts.IsCancellationRequested)
            {
                if (ecReady)
                {
                    try
                    {
                        byte current = ec.ReadXram(It5570EcClient.XramModeAcpi);
                        if (lastEcByte is null || current != lastEcByte.Value)
                        {
                            ThermalMode? oldMode = lastEcByte.HasValue ? ThermalModeMap.FromEcByte(lastEcByte.Value) : null;
                            ThermalMode? newMode = ThermalModeMap.FromEcByte(current);
                            lock (consoleGate)
                            {
                                Console.WriteLine(
                                    $"[{DateTimeOffset.UtcNow:HH:mm:ss.fff}] EC 0x0554 changed: " +
                                    $"0x{lastEcByte ?? 0:X2} ({oldMode?.ToString() ?? "Unknown"}) -> " +
                                    $"0x{current:X2} ({newMode?.ToString() ?? "Unknown"})");
                            }
                            lastEcByte = current;
                        }
                    }
                    catch (Exception ex) when (ex is Win32Exception or IOException or TimeoutException or InvalidOperationException)
                    {
                        lock (consoleGate)
                        {
                            Console.WriteLine($"[{DateTimeOffset.UtcNow:HH:mm:ss.fff}] EC 0x0554 poll error: {ex.Message}");
                        }
                    }
                }

                try
                {
                    Task.Delay(100, cts.Token).GetAwaiter().GetResult();
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }
        finally
        {
            Console.CancelKeyPress -= cancelHandler;
        }

        Console.WriteLine("Hotkey capture complete.");
        return 0;
    }

    private static int RunDiffMisc(int durationSeconds)
    {
        Console.WriteLine($"=== PredatorHelper.Probe (diff-misc: {durationSeconds} s) ===");
        var gamingWmi = new AcerGamingWmi(new SystemManagementWmiTransport());

        if (!TryCaptureMiscSnapshot(gamingWmi, "Before", out Dictionary<byte, HardwareResult<byte>> before))
        {
            return 1;
        }

        Console.WriteLine($"Captured baseline GetGamingMiscSetting(0x00..0x20). Waiting {durationSeconds} s...");
        Console.WriteLine("Flip one PredatorSense toggle now (or press Ctrl+C to capture post-snapshot early)...");

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(durationSeconds));
        ConsoleCancelEventHandler cancelHandler = (_, e) =>
        {
            e.Cancel = true;
            cts.Cancel();
        };
        Console.CancelKeyPress += cancelHandler;

        try
        {
            for (int remaining = durationSeconds; remaining > 0 && !cts.IsCancellationRequested; remaining--)
            {
                if (remaining == durationSeconds || remaining <= 5 || remaining % 5 == 0)
                {
                    Console.WriteLine($"  {remaining} s remaining...");
                }

                try
                {
                    Task.Delay(1000, cts.Token).GetAwaiter().GetResult();
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }
        finally
        {
            Console.CancelKeyPress -= cancelHandler;
        }

        if (!TryCaptureMiscSnapshot(gamingWmi, "After", out Dictionary<byte, HardwareResult<byte>> after))
        {
            return 1;
        }

        int changeCount = 0;
        Console.WriteLine();
        Console.WriteLine("--- Diff (0x00..0x20) ---");
        for (byte id = 0x00; id <= 0x20; id++)
        {
            HardwareResult<byte> b = before[id];
            HardwareResult<byte> a = after[id];
            string label = GetMiscSettingLabel(id);
            string idDisplay = label.Length > 0 ? $"0x{id:X2} ({label})" : $"0x{id:X2}";

            if (b.IsOk && a.IsOk)
            {
                if (b.Value != a.Value)
                {
                    changeCount++;
                    Console.WriteLine($"  [{idDisplay}] CHANGED: 0x{b.Value:X2} ({b.Value}) -> 0x{a.Value:X2} ({a.Value})");
                }
            }
            else if (b.Status != a.Status || b.FirmwareCode != a.FirmwareCode)
            {
                changeCount++;
                string beforeStr = b.IsOk ? $"0x{b.Value:X2} ({b.Value})" : FormatFailure(b);
                string afterStr = a.IsOk ? $"0x{a.Value:X2} ({a.Value})" : FormatFailure(a);
                Console.WriteLine($"  [{idDisplay}] STATUS CHANGED: {beforeStr} -> {afterStr}");
            }
        }

        if (changeCount == 0)
        {
            Console.WriteLine("  No misc registers changed across 0x00..0x20.");
        }
        else
        {
            Console.WriteLine($"Total changed registers: {changeCount}");
        }

        return 0;
    }

    private static bool TryCaptureMiscSnapshot(
        AcerGamingWmi gamingWmi,
        string label,
        out Dictionary<byte, HardwareResult<byte>> snapshot)
    {
        snapshot = new Dictionary<byte, HardwareResult<byte>>(33);
        Console.WriteLine($"[{label}] Reading GetGamingMiscSetting(0x00..0x20):");

        for (byte id = 0x00; id <= 0x20; id++)
        {
            HardwareResult<byte> reading = gamingWmi.GetMiscSettingRaw(id);
            snapshot[id] = reading;

            if (reading.IsOk)
            {
                string known = GetMiscSettingLabel(id);
                string suffix = known.Length > 0 ? $" ({known})" : string.Empty;
                Console.WriteLine($"  [0x{id:X2}{suffix}] 0x{reading.Value:X2} ({reading.Value})");
            }
            else if (reading.Status is HardwareStatus.AccessDenied or HardwareStatus.Unavailable)
            {
                Console.Error.WriteLine($"  [0x{id:X2}] Aborting {label} sweep: {FormatFailure(reading)}");
                return false;
            }
        }

        return true;
    }

    private static string GetMiscSettingLabel(byte id) => id switch
    {
        AcerGamingMiscIds.GpuMode => nameof(AcerGamingMiscIds.GpuMode),
        AcerGamingMiscIds.BootAnimationSound => nameof(AcerGamingMiscIds.BootAnimationSound),
        AcerGamingMiscIds.GpuModeSupported => nameof(AcerGamingMiscIds.GpuModeSupported),
        AcerGamingMiscIds.SupportedProfiles => nameof(AcerGamingMiscIds.SupportedProfiles),
        AcerGamingMiscIds.PlatformProfile => nameof(AcerGamingMiscIds.PlatformProfile),
        _ => string.Empty,
    };

    private static int RunTestFan()
    {
        Console.WriteLine("=== PredatorHelper.Probe (test-fan) ===");
        var gamingWmi = new AcerGamingWmi(new SystemManagementWmiTransport());

        HardwareResult<FanBehaviorState> originalRes = gamingWmi.GetFanBehavior(FanChannel.Both);
        FanBehaviorState? original = originalRes.IsOk ? originalRes.Value : null;
        Console.WriteLine($"Original fan behavior: {(originalRes.IsOk ? $"CPU={originalRes.Value.CpuMode}, GPU={originalRes.Value.GpuMode}" : FormatFailure(originalRes))}");
        if (!originalRes.IsOk && originalRes.Status is HardwareStatus.AccessDenied or HardwareStatus.Unavailable)
        {
            return 1;
        }

        bool restoredToOriginal = false;
        try
        {
            HardwareResult maxRes = gamingWmi.SetFanBehavior(FanChannel.Both, FanMode.Max, FanMode.Max);
            Console.WriteLine($"Set Max (2 s):        {FormatResult(maxRes)}");
            if (!maxRes.IsOk)
            {
                return 1;
            }

            HardwareResult<FanBehaviorState> maxReadback = gamingWmi.GetFanBehavior(FanChannel.Both);
            Console.WriteLine($"Readback (Max):       {(maxReadback.IsOk ? $"CPU={maxReadback.Value.CpuMode}, GPU={maxReadback.Value.GpuMode}" : FormatFailure(maxReadback))}");
            Thread.Sleep(2000);

            HardwareResult customBehaviorRes = gamingWmi.SetFanBehavior(FanChannel.Both, FanMode.Custom, FanMode.Custom);
            HardwareResult cpuSpeedRes = gamingWmi.SetFanSpeed(FanIndex.Cpu, 50);
            HardwareResult gpuSpeedRes = gamingWmi.SetFanSpeed(FanIndex.Gpu, 50);
            Console.WriteLine($"Set Custom 50% (2 s): behavior={FormatResult(customBehaviorRes)}, cpu50={FormatResult(cpuSpeedRes)}, gpu50={FormatResult(gpuSpeedRes)}");
            if (!customBehaviorRes.IsOk || !cpuSpeedRes.IsOk || !gpuSpeedRes.IsOk)
            {
                return 1;
            }

            HardwareResult<FanBehaviorState> customReadback = gamingWmi.GetFanBehavior(FanChannel.Both);
            Console.WriteLine($"Readback (Custom):    {(customReadback.IsOk ? $"CPU={customReadback.Value.CpuMode}, GPU={customReadback.Value.GpuMode}" : FormatFailure(customReadback))}");
            Thread.Sleep(2000);

            if (original is FanBehaviorState orig && Enum.IsDefined(orig.CpuMode) && Enum.IsDefined(orig.GpuMode))
            {
                HardwareResult restoreRes = gamingWmi.SetFanBehavior(FanChannel.Both, orig.CpuMode, orig.GpuMode);
                Console.WriteLine($"Restore original:     {FormatResult(restoreRes)}");
                restoredToOriginal = restoreRes.IsOk;
                return restoreRes.IsOk ? 0 : 1;
            }

            return 0;
        }
        finally
        {
            if (!restoredToOriginal)
            {
                HardwareResult autoRes = gamingWmi.SetFanBehavior(FanChannel.Both, FanMode.Auto, FanMode.Auto);
                Console.WriteLine($"[finally] Restore Auto: {FormatResult(autoRes)}");
            }
        }
    }

    private static int RunTestBattery()
    {
        Console.WriteLine("=== PredatorHelper.Probe (test-battery) ===");
        var batteryWmi = new AcerBatteryWmi(new SystemManagementWmiTransport());

        HardwareResult<BatteryHealthState> initialRes = batteryWmi.GetBatteryHealthStatus();
        if (!initialRes.IsOk)
        {
            Console.WriteLine($"Initial read failed: {FormatFailure(initialRes)}");
            return 1;
        }

        bool originalEnabled = initialRes.Value.ChargeLimitEnabled;
        bool targetEnabled = !originalEnabled;
        Console.WriteLine($"Initial 80% charge limit: supported={initialRes.Value.ChargeLimitSupported}, enabled={originalEnabled}");

        try
        {
            HardwareResult setRes = batteryWmi.SetChargeLimit(targetEnabled);
            Console.WriteLine($"Toggle -> {targetEnabled}:       {FormatResult(setRes)}");
            if (!setRes.IsOk)
            {
                return 1;
            }

            HardwareResult<BatteryHealthState> readbackRes = batteryWmi.GetBatteryHealthStatus();
            Console.WriteLine($"Readback after toggle:    {(readbackRes.IsOk ? $"enabled={readbackRes.Value.ChargeLimitEnabled}" : FormatFailure(readbackRes))}");
            return readbackRes.IsOk ? 0 : 1;
        }
        finally
        {
            HardwareResult restoreRes = batteryWmi.SetChargeLimit(originalEnabled);
            Console.WriteLine($"[finally] Restore -> {originalEnabled}: {FormatResult(restoreRes)}");
            HardwareResult<BatteryHealthState> finalRes = batteryWmi.GetBatteryHealthStatus();
            Console.WriteLine($"[finally] Final readback: {(finalRes.IsOk ? $"enabled={finalRes.Value.ChargeLimitEnabled}" : FormatFailure(finalRes))}");
        }
    }

    private static int RunTestNvapiOc()
    {
        Console.WriteLine("=== PredatorHelper.Probe (test-nvapi-oc) ===");
        using var nvapi = new NvApiController();
        if (!nvapi.IsAvailable)
        {
            Console.WriteLine("NVAPI unavailable or no NVIDIA GPU detected.");
            return 1;
        }

        HardwareResult<GpuClockOffset> initialRes = nvapi.GetClockOffsets();
        Console.WriteLine($"Initial offsets:  {(initialRes.IsOk ? $"{initialRes.Value.CoreMhz:+#;-#;0} / {initialRes.Value.MemoryMhz:+#;-#;0} MHz" : FormatFailure(initialRes))}");
        if (!initialRes.IsOk)
        {
            return 1;
        }

        try
        {
            HardwareResult applyRes = nvapi.SetClockOffsets(GpuClockOffset.PredatorTurbo);
            Console.WriteLine($"Apply +100/+200:  {FormatResult(applyRes)}");
            if (!applyRes.IsOk)
            {
                return 1;
            }

            HardwareResult<GpuClockOffset> readbackRes = nvapi.GetClockOffsets();
            Console.WriteLine($"Readback offsets: {(readbackRes.IsOk ? $"{readbackRes.Value.CoreMhz:+#;-#;0} / {readbackRes.Value.MemoryMhz:+#;-#;0} MHz" : FormatFailure(readbackRes))}");
            return readbackRes.IsOk ? 0 : 1;
        }
        finally
        {
            HardwareResult resetRes = nvapi.ResetClockOffsets();
            Console.WriteLine($"[finally] Reset 0/0: {FormatResult(resetRes)}");
            HardwareResult<GpuClockOffset> finalRes = nvapi.GetClockOffsets();
            Console.WriteLine($"[finally] Final:     {(finalRes.IsOk ? $"{finalRes.Value.CoreMhz:+#;-#;0} / {finalRes.Value.MemoryMhz:+#;-#;0} MHz" : FormatFailure(finalRes))}");
        }
    }

    private static int RunTestEcRgb()
    {
        Console.WriteLine("=== PredatorHelper.Probe (test-ec-rgb) ===");
        using var ec = new It5570EcClient(new InpoutPortIo());
        HardwareResult ecInit = ec.Initialize();
        if (!ecInit.IsOk)
        {
            Console.WriteLine($"EC init failed: {FormatFailure(ecInit)}");
            return 1;
        }

        var driver = new FastKeyboardRgbDriver(ec);
        var cyan = new RgbColor(0x00, 0xFF, 0xFF);
        var purple = new RgbColor(0x80, 0x00, 0xFF);
        const int frameCount = 30;
        const byte brightness = 100;

        double totalMs = 0.0;
        double maxMs = 0.0;
        int errorCount = 0;

        try
        {
            for (int i = 0; i < frameCount; i++)
            {
                double t = frameCount == 1 ? 1.0 : (double)i / (frameCount - 1);
                byte r = (byte)Math.Round(cyan.R + ((purple.R - cyan.R) * t));
                byte g = (byte)Math.Round(cyan.G + ((purple.G - cyan.G) * t));
                byte b = (byte)Math.Round(cyan.B + ((purple.B - cyan.B) * t));
                var color = new RgbColor(r, g, b);
                var zones = new KeyboardZones(color, color, color, color, brightness);

                long start = Stopwatch.GetTimestamp();
                HardwareResult res = driver.ApplyZones(zones, waitQuietWindow: false);
                double elapsedMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;

                totalMs += elapsedMs;
                if (elapsedMs > maxMs)
                {
                    maxMs = elapsedMs;
                }

                if (!res.IsOk)
                {
                    errorCount++;
                    Console.WriteLine(string.Create(
                        CultureInfo.InvariantCulture,
                        $"Frame {i + 1:D2}/{frameCount}: FAILED ({elapsedMs:F2} ms) - {FormatFailure(res)}"));
                    TimeSpan backoff = driver.RecommendedBackoffDelay;
                    if (backoff > TimeSpan.Zero)
                    {
                        Thread.Sleep(backoff);
                    }
                }
            }

            double avgMs = totalMs / frameCount;
            Console.WriteLine(string.Create(
                CultureInfo.InvariantCulture,
                $"Streamed {frameCount} frames: avg={avgMs:F2} ms, max={maxMs:F2} ms, errors={errorCount}"));
            return errorCount == 0 ? 0 : 1;
        }
        finally
        {
            var stockCyan = new RgbColor(0x00, 0xAE, 0xC7);
            var cyanZones = new KeyboardZones(stockCyan, stockCyan, stockCyan, stockCyan, brightness);
            HardwareResult restoreRes = driver.ApplyZones(cyanZones, waitQuietWindow: true);
            Console.WriteLine($"[finally] Restore cyan: {FormatResult(restoreRes)}");
        }
    }

    private static int RunTestMisc(byte id, byte value)
    {
        Console.WriteLine($"=== PredatorHelper.Probe (test-misc 0x{id:X2} <- 0x{value:X2}) ===");
        var gamingWmi = new AcerGamingWmi(new SystemManagementWmiTransport());

        HardwareResult<byte> before = gamingWmi.GetMiscSettingRaw(id);
        Console.WriteLine($"Before   (0x{id:X2}): {(before.IsOk ? $"0x{before.Value:X2} ({before.Value})" : FormatFailure(before))}");
        if (!before.IsOk && before.Status is HardwareStatus.AccessDenied or HardwareStatus.Unavailable)
        {
            return 1;
        }

        HardwareResult writeRes = gamingWmi.SetMiscSettingRaw(id, value);
        Console.WriteLine($"Write    (0x{id:X2}): {FormatResult(writeRes)}");

        HardwareResult<byte> after = gamingWmi.GetMiscSettingRaw(id);
        Console.WriteLine($"Readback (0x{id:X2}): {(after.IsOk ? $"0x{after.Value:X2} ({after.Value})" : FormatFailure(after))}");

        if (before.IsOk && after.IsOk)
        {
            string changed = before.Value == after.Value ? "unchanged" : $"changed (delta {after.Value - before.Value:+#;-#;0})";
            Console.WriteLine($"Diff:               0x{before.Value:X2} -> 0x{after.Value:X2} [{changed}]");
        }

        return writeRes.IsOk ? 0 : 1;
    }

    private static bool IsProcessElevated()
    {
        try
        {
            using WindowsIdentity identity = WindowsIdentity.GetCurrent();
            var principal = new WindowsPrincipal(identity);
            return principal.IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    private static string FormatResult(HardwareResult result) =>
        result.IsOk ? "Ok" : FormatFailure(result.Status, result.Message, result.FirmwareCode);

    private static string FormatFailure(HardwareResult result) =>
        FormatFailure(result.Status, result.Message, result.FirmwareCode);

    private static string FormatFailure<T>(HardwareResult<T> result) =>
        FormatFailure(result.Status, result.Message, result.FirmwareCode);

    private static string FormatFailure(HardwareStatus status, string? message, uint firmwareCode)
    {
        string fw = firmwareCode != 0 ? $" [fw=0x{firmwareCode:X}]" : string.Empty;
        return string.IsNullOrWhiteSpace(message) ? $"{status}{fw}" : $"{status}{fw}: {message}";
    }

    private static string FormatOpt<T>(T? value, string suffix = "") where T : struct =>
        value.HasValue ? string.Create(CultureInfo.InvariantCulture, $"{value.Value}{suffix}") : "N/A";

    private static string FormatHexBytes(byte[] bytes) =>
        bytes.Length == 0 ? string.Empty : string.Join(" ", bytes.Select(b => $"{b:X2}"));

    private static string FormatWmiProperties(IReadOnlyDictionary<string, object?> props)
    {
        var parts = new List<string>(props.Count);
        foreach (KeyValuePair<string, object?> kvp in props.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
        {
            string valStr = kvp.Value switch
            {
                null => "null",
                byte[] bytes => $"[{FormatHexBytes(bytes)}]",
                Array arr => $"[{string.Join(", ", arr.Cast<object?>().Select(x => Convert.ToString(x, CultureInfo.InvariantCulture)))}]",
                _ => Convert.ToString(kvp.Value, CultureInfo.InvariantCulture) ?? string.Empty,
            };
            parts.Add($"{kvp.Key}={valStr}");
        }

        return string.Join(", ", parts);
    }

    private static Dictionary<string, object?> FormatWmiPropertiesForJson(IReadOnlyDictionary<string, object?> props)
    {
        var result = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        foreach (KeyValuePair<string, object?> kvp in props)
        {
            result[kvp.Key] = kvp.Value is byte[] bytes ? FormatHexBytes(bytes) : kvp.Value;
        }

        return result;
    }
}

using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using LibreHardwareMonitor.Hardware;
using LibreHardwareMonitor.PawnIo;

namespace SysMonitor.Services;

internal enum CpuTemperatureAvailability
{
    Unknown,
    Available,
    PawnIoMissing,
    Unavailable,
}

/// <summary>
/// Keeps a CPU-only LibreHardwareMonitor session open and reads the physical
/// package/die temperature. Missing sensors remain unknown instead of being
/// replaced with an estimated value.
/// </summary>
internal sealed class CpuTemperatureReader : IDisposable
{
    private static readonly TimeSpan RetryInterval = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan HelperValueMaxAge = TimeSpan.FromSeconds(5);
    private const int NoSensorRetryThreshold = 1;
    private const string HelperArgument = "--cpu-temperature-helper";
    private const string HelperPipePrefix = "SysMonitor.CpuTemperature.";
    private readonly object _gate = new();
    private readonly Func<bool, Computer> _computerFactory;
    private readonly Action<Computer> _computerOpen;
    private readonly bool _allowElevatedHelper;
    private readonly Func<bool> _isPawnIoInstalled;
    private Computer? _computer;
    private CancellationTokenSource? _helperCancellation;
    private NamedPipeServerStream? _helperPipe;
    private Process? _helperProcess;
    private Task? _helperTask;
    private long _nextRetryTimestamp;
    private long _helperTemperatureTimestamp;
    private double _helperTemperature;
    private long _helperPowerTimestamp;
    private double _helperPower;
    private string? _loggedSensor;
    private string? _loggedPowerSensor;
    private CpuTemperatureAvailability _availability = CpuTemperatureAvailability.Unknown;
    private int _consecutiveNoSensorReads;
    // The motherboard/Super-I/O tree can retain significantly more native
    // driver state. Open it only after a CPU-only scan has actually failed.
    private bool _motherboardFallbackAttempted;
    private bool _helperLaunchAttempted;
    private bool _helperLaunchInProgress;
    private bool _openInProgress;
    private bool _running;
    private bool _disposed;
    private int _lifecycleGeneration;

    internal CpuTemperatureReader()
        : this(
            includeMotherboard => new Computer
            {
                IsCpuEnabled = true,
                IsMotherboardEnabled = includeMotherboard,
            },
            computer => computer.Open())
    {
    }

    internal CpuTemperatureReader(
        Func<bool, Computer> computerFactory,
        Action<Computer> computerOpen)
        : this(computerFactory, computerOpen, allowElevatedHelper: true, isPawnIoInstalled: null)
    {
    }

    internal CpuTemperatureReader(
        Func<bool, Computer> computerFactory,
        Action<Computer> computerOpen,
        bool allowElevatedHelper)
        : this(computerFactory, computerOpen, allowElevatedHelper, isPawnIoInstalled: null)
    {
    }

    internal CpuTemperatureReader(
        Func<bool, Computer> computerFactory,
        Action<Computer> computerOpen,
        bool allowElevatedHelper,
        Func<bool>? isPawnIoInstalled)
    {
        _computerFactory = computerFactory ?? throw new ArgumentNullException(nameof(computerFactory));
        _computerOpen = computerOpen ?? throw new ArgumentNullException(nameof(computerOpen));
        _allowElevatedHelper = allowElevatedHelper;
        _isPawnIoInstalled = isPawnIoInstalled ?? SafeIsPawnIoInstalled;
    }

    public event EventHandler? ReaderReady;
    public event EventHandler<CpuTemperatureAvailability>? AvailabilityChanged;

    internal CpuTemperatureAvailability Availability
    {
        get
        {
            lock (_gate)
            {
                return _availability;
            }
        }
    }

    internal bool OpenInProgress
    {
        get
        {
            lock (_gate)
            {
                return _openInProgress;
            }
        }
    }

    internal bool HasOpenComputer
    {
        get
        {
            lock (_gate)
            {
                return _computer is not null;
            }
        }
    }

    internal bool HelperLaunchInProgress
    {
        get
        {
            lock (_gate)
            {
                return _helperLaunchInProgress;
            }
        }
    }

    internal long NextRetryTimestampForTests
    {
        get
        {
            lock (_gate)
            {
                return _nextRetryTimestamp;
            }
        }
    }

    internal bool MotherboardFallbackAttempted
    {
        get
        {
            lock (_gate)
            {
                return _motherboardFallbackAttempted;
            }
        }
    }

    internal void Start()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_running)
            {
                return;
            }

            _running = true;
            ResetOpenStateLocked();
            TryScheduleOpenLocked();
        }
    }

    internal void RetryNow()
    {
        lock (_gate)
        {
            if (_disposed || !_running || _helperLaunchInProgress)
            {
                return;
            }

            ResetOpenStateLocked();
            StopHelperLocked();
            CloseLocked();
            TryScheduleOpenLocked();
        }
    }

    private void ResetOpenStateLocked()
    {
        // An in-flight LHM open must close before its replacement starts.
        _lifecycleGeneration++;
        _nextRetryTimestamp = 0;
        _motherboardFallbackAttempted = false;
        _helperLaunchAttempted = false;
        _consecutiveNoSensorReads = 0;
        _availability = CpuTemperatureAvailability.Unknown;
    }

    internal double? Read() => ReadTelemetry().Temperature;

    internal double? ReadPower() => ReadTelemetry().PowerWatts;

    internal (double? Temperature, double? PowerWatts) ReadTelemetry()
    {
        CpuTemperatureAvailability? pendingAvailability = null;
        (double? Temperature, double? PowerWatts) result;

        lock (_gate)
        {
            if (_disposed || !_running)
            {
                return (null, null);
            }

            if (_computer is null &&
                !_openInProgress &&
                !_helperLaunchInProgress &&
                _helperProcess is null &&
                Stopwatch.GetTimestamp() >= _nextRetryTimestamp)
            {
                TryScheduleOpenLocked();
            }

            if (_computer is null)
            {
                double? helperTemp = ReadHelperTemperatureLocked();
                double? helperPower = ReadHelperPowerLocked();
                if (helperTemp is not null)
                {
                    pendingAvailability = SetAvailabilityLocked(CpuTemperatureAvailability.Available);
                }

                result = (helperTemp, helperPower);
            }
            else
            {
                try
                {
                    (TemperatureCandidate? selectedTemp, PowerCandidate? selectedPower) = ReadBestTelemetry(_computer);
                    if (selectedTemp is null)
                    {
                        BandDiagnostics.LogRateLimited(
                            "cpu-temperature-no-sensor",
                            "CPU temperature unavailable in primary reader, checking fallback",
                            TimeSpan.FromMinutes(5));
                        pendingAvailability = RecordUnavailableReadLocked();
                        double? helperTemp = ReadHelperTemperatureLocked();
                        double? helperPower = ReadHelperPowerLocked();
                        if (helperTemp is not null)
                        {
                            pendingAvailability = SetAvailabilityLocked(CpuTemperatureAvailability.Available);
                        }

                        result = (helperTemp, selectedPower?.Value ?? helperPower);
                    }
                    else
                    {
                        _consecutiveNoSensorReads = 0;
                        StopHelperLocked();
                        pendingAvailability = SetAvailabilityLocked(CpuTemperatureAvailability.Available);

                        if (!string.Equals(_loggedSensor, selectedTemp.Name, StringComparison.Ordinal))
                        {
                            _loggedSensor = selectedTemp.Name;
                            BandDiagnostics.Log(
                                $"CPU temperature source=LibreHardwareMonitor sensor=\"{selectedTemp.Name}\" value={selectedTemp.Value:0.0}C");
                        }

                        if (selectedPower is not null && !string.Equals(_loggedPowerSensor, selectedPower.Name, StringComparison.Ordinal))
                        {
                            _loggedPowerSensor = selectedPower.Name;
                            BandDiagnostics.Log(
                                $"CPU power source=LibreHardwareMonitor sensor=\"{selectedPower.Name}\" value={selectedPower.Value:0.0}W");
                        }

                        result = (selectedTemp.Value, selectedPower?.Value ?? ReadHelperPowerLocked());
                    }
                }
                catch (Exception ex)
                {
                    BandDiagnostics.LogRateLimited(
                        "cpu-temperature-read-failed",
                        $"CPU temperature read failed type={ex.GetType().Name}",
                        TimeSpan.FromMinutes(1));
                    CloseLocked();
                    ScheduleRetryLocked();
                    pendingAvailability = RecordUnavailableReadLocked();
                    result = (ReadHelperTemperatureLocked(), ReadHelperPowerLocked());
                }
            }
        }

        NotifyAvailability(pendingAvailability);
        return result;
    }

    internal void Stop()
    {
        Task? helperTask;
        lock (_gate)
        {
            if (_running)
            {
                _running = false;
                _lifecycleGeneration++;
            }

            CloseLocked();
            helperTask = StopHelperLocked();
        }

        WaitBrieflyForHelper(helperTask);
    }

    public void Dispose()
    {
        Task? helperTask;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _running = false;
            _lifecycleGeneration++;
            CloseLocked();
            helperTask = StopHelperLocked();
        }

        WaitBrieflyForHelper(helperTask);
    }

    private void TryScheduleOpenLocked()
    {
        if (_computer is not null || _openInProgress || _disposed || !_running)
        {
            return;
        }

        bool includeMotherboard = _motherboardFallbackAttempted;
        int generation = _lifecycleGeneration;
        _openInProgress = true;
        BandDiagnostics.Log(
            $"CPU temperature reader open scheduled motherboard={includeMotherboard}");
        _ = Task.Run(() => OpenComputer(includeMotherboard, generation));
    }

    private void OpenComputer(bool includeMotherboard, int generation)
    {
        Computer? openingComputer = null;
        Exception? openError = null;
        try
        {
            openingComputer = _computerFactory(includeMotherboard);
            _computerOpen(openingComputer);
        }
        catch (Exception ex)
        {
            openError = ex;
        }

        Computer? computerToClose = null;
        bool raiseReaderReady = false;
        lock (_gate)
        {
            if (openError is null &&
                openingComputer is not null &&
                _running &&
                !_disposed &&
                generation == _lifecycleGeneration)
            {
                _computer = openingComputer;
                openingComputer = null;
                _openInProgress = false;
                _nextRetryTimestamp = 0;
                BandDiagnostics.Log("CPU temperature reader opened source=LibreHardwareMonitor");
                raiseReaderReady = true;
            }
            else
            {
                // Keep the open marked in progress until a rejected Computer has
                // been closed. This serializes LHM sessions across stop/restart.
                computerToClose = openingComputer;
            }
        }

        if (raiseReaderReady)
        {
            ReaderReady?.Invoke(this, EventArgs.Empty);
            return;
        }

        if (computerToClose is not null)
        {
            try
            {
                computerToClose.Close();
            }
            catch
            {
            }
        }

        if (openError is not null)
        {
            BandDiagnostics.LogRateLimited(
                "cpu-temperature-open-failed",
                $"CPU temperature reader open failed type={openError.GetType().Name}",
                TimeSpan.FromMinutes(1));
        }

        CpuTemperatureAvailability? pendingAvailability = null;
        lock (_gate)
        {
            _openInProgress = false;
            if (!_running || _disposed)
            {
                return;
            }

            if (generation != _lifecycleGeneration)
            {
                _nextRetryTimestamp = 0;
                TryScheduleOpenLocked();
            }
            else if (openError is not null)
            {
                pendingAvailability = RecordUnavailableReadLocked();
            }
            else
            {
                ScheduleRetryLocked();
            }
        }

        NotifyAvailability(pendingAvailability);
    }

    internal static double? ReadTemperature(Computer computer) =>
        ReadCpuTelemetry(computer).Temperature;

    internal static (double? Temperature, double? PowerWatts) ReadCpuTelemetry(Computer computer)
    {
        (TemperatureCandidate? temp, PowerCandidate? power) = ReadBestTelemetry(computer);
        return (temp?.Value, power?.Value);
    }

    private static (TemperatureCandidate? Temperature, PowerCandidate? Power) ReadBestTelemetry(Computer computer)
    {
        var tempCandidates = new List<TemperatureCandidate>();
        var powerCandidates = new List<PowerCandidate>();
        foreach (IHardware hardware in computer.Hardware)
        {
            CollectCpuTelemetry(hardware, tempCandidates, powerCandidates);
        }

        TemperatureCandidate? bestTemp = tempCandidates
            .OrderBy(candidate => candidate.Priority)
            .ThenByDescending(candidate => candidate.Value)
            .FirstOrDefault();

        PowerCandidate? bestPower = powerCandidates
            .OrderBy(candidate => candidate.Priority)
            .ThenByDescending(candidate => candidate.Value)
            .FirstOrDefault();

        return (bestTemp, bestPower);
    }

    private static void CollectCpuTelemetry(
        IHardware hardware,
        ICollection<TemperatureCandidate> tempCandidates,
        ICollection<PowerCandidate> powerCandidates)
    {
        hardware.Update();
        bool isCpuHardware = hardware.HardwareType == HardwareType.Cpu;
        if (isCpuHardware ||
            hardware.HardwareType is HardwareType.Motherboard or HardwareType.SuperIO)
        {
            foreach (ISensor sensor in hardware.Sensors)
            {
                if (sensor.Value is not float value)
                {
                    continue;
                }

                string sensorName = sensor.Name ?? string.Empty;
                if (sensor.SensorType == SensorType.Temperature)
                {
                    double temperature = value;
                    if (!double.IsFinite(temperature) || temperature is < 1 or > 125)
                    {
                        continue;
                    }

                    int? priority = GetTemperatureSensorPriority(hardware.HardwareType, sensorName);
                    if (priority is null)
                    {
                        continue;
                    }

                    tempCandidates.Add(new TemperatureCandidate(
                        $"{hardware.Name} / {sensorName}",
                        temperature,
                        priority.Value));
                }
                else if (isCpuHardware && sensor.SensorType == SensorType.Power)
                {
                    double power = value;
                    if (!double.IsFinite(power) || power is <= 0.5 or > 2000)
                    {
                        continue;
                    }

                    if (GetCpuPowerPriority(sensorName) is int priority)
                    {
                        powerCandidates.Add(new PowerCandidate(
                            $"{hardware.Name} / {sensorName}", power, priority));
                    }
                }
            }
        }

        foreach (IHardware subHardware in hardware.SubHardware)
        {
            CollectCpuTelemetry(subHardware, tempCandidates, powerCandidates);
        }
    }

    internal static int? GetTemperatureSensorPriority(HardwareType hardwareType, string sensorName)
    {
        if (IsNonCpuSensor(sensorName) ||
            sensorName.Contains("TjMax", StringComparison.OrdinalIgnoreCase) ||
            sensorName.Contains("Tj Max", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        int priority = GetSensorPriority(sensorName);
        if (hardwareType == HardwareType.Cpu)
        {
            return priority;
        }

        // A broad priority (for example "Max") does not identify a CPU sensor.
        // Motherboard chipset, VRM and ambient readings must remain unknown.
        return hardwareType is HardwareType.Motherboard or HardwareType.SuperIO &&
               IsCpuTemperatureName(sensorName)
            ? priority + 4
            : null;
    }

    private static int GetSensorPriority(string sensorName)
    {
        if (sensorName.Contains("Package", StringComparison.OrdinalIgnoreCase))
        {
            return 0;
        }

        if (sensorName.Contains("Tctl", StringComparison.OrdinalIgnoreCase) ||
            sensorName.Contains("Tdie", StringComparison.OrdinalIgnoreCase) ||
            sensorName.Contains("Die", StringComparison.OrdinalIgnoreCase))
        {
            return 1;
        }

        if (sensorName.Contains("Max", StringComparison.OrdinalIgnoreCase))
        {
            return 2;
        }

        return 3;
    }

    private static bool IsNonCpuSensor(string name) =>
        name.Contains("GPU", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("Graphics", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("DRAM", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("Memory", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("VRM", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("MOSFET", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("PCH", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("Chipset", StringComparison.OrdinalIgnoreCase);

    internal static int? GetCpuPowerPriority(string sensorName)
    {
        if (IsNonCpuSensor(sensorName) ||
            sensorName.Contains("Uncore", StringComparison.OrdinalIgnoreCase) ||
            sensorName.Contains("Limit", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        if (sensorName.Contains("Package", StringComparison.OrdinalIgnoreCase))
        {
            return 0;
        }

        if (sensorName.Contains("Total", StringComparison.OrdinalIgnoreCase) ||
            sensorName.Contains("PPT", StringComparison.OrdinalIgnoreCase))
        {
            return 1;
        }

        if (sensorName.Contains("Core", StringComparison.OrdinalIgnoreCase))
        {
            return 2;
        }

        if (sensorName.Contains("CPU", StringComparison.OrdinalIgnoreCase))
        {
            return 3;
        }

        return null;
    }

    private static bool IsCpuTemperatureName(string name) =>
        name.Contains("CPU", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("Processor", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("Package", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("Tctl", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("Tdie", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("Die", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("Core", StringComparison.OrdinalIgnoreCase);

    private void ScheduleRetryLocked()
    {
        _nextRetryTimestamp = Stopwatch.GetTimestamp() +
            (long)(RetryInterval.TotalSeconds * Stopwatch.Frequency);
    }

    private CpuTemperatureAvailability? RecordUnavailableReadLocked()
    {
        _consecutiveNoSensorReads++;
        if (_consecutiveNoSensorReads < NoSensorRetryThreshold)
        {
            return null;
        }

        // Some firmware exposes the CPU package through a motherboard sensor.
        // Try that heavier tree only after the lean CPU-only reader proves empty.
        CloseLocked();
        if (!_motherboardFallbackAttempted)
        {
            _motherboardFallbackAttempted = true;
            _nextRetryTimestamp = 0;
            _consecutiveNoSensorReads = 0;
            TryScheduleOpenLocked();
            return null;
        }

        // If both regular readers are empty, check whether the PawnIO kernel driver
        // is missing before prompting for elevation (elevation cannot read Ryzen SMU
        // without PawnIO installed).
        ScheduleRetryLocked();
        _consecutiveNoSensorReads = 0;

        if (!_isPawnIoInstalled())
        {
            BandDiagnostics.LogRateLimited(
                "cpu-temperature-pawnio-missing",
                "CPU temperature unavailable: PawnIO driver is not installed",
                TimeSpan.FromMinutes(10));
            return SetAvailabilityLocked(CpuTemperatureAvailability.PawnIoMissing);
        }

        TryStartHelperLocked();
        return _helperProcess is null && !_helperLaunchInProgress
            ? SetAvailabilityLocked(CpuTemperatureAvailability.Unavailable)
            : null;
    }

    private CpuTemperatureAvailability? SetAvailabilityLocked(CpuTemperatureAvailability next)
    {
        if (_availability == next)
        {
            return null;
        }

        _availability = next;
        return next;
    }

    private void NotifyAvailability(CpuTemperatureAvailability? availability)
    {
        if (availability is CpuTemperatureAvailability value)
        {
            AvailabilityChanged?.Invoke(this, value);
        }
    }

    private static bool SafeIsPawnIoInstalled()
    {
        try
        {
            return PawnIo.IsInstalled;
        }
        catch
        {
            return false;
        }
    }

    private double? ReadHelperTemperatureLocked()
    {
        long timestamp = _helperTemperatureTimestamp;
        if (timestamp == 0 ||
            Stopwatch.GetElapsedTime(timestamp, Stopwatch.GetTimestamp()) > HelperValueMaxAge)
        {
            return null;
        }

        return _helperTemperature;
    }

    private double? ReadHelperPowerLocked()
    {
        long timestamp = _helperPowerTimestamp;
        if (timestamp == 0 ||
            Stopwatch.GetElapsedTime(timestamp, Stopwatch.GetTimestamp()) > HelperValueMaxAge)
        {
            return null;
        }

        return _helperPower;
    }

    private void TryStartHelperLocked()
    {
        if (_disposed || !_running || !_allowElevatedHelper || _helperLaunchAttempted)
        {
            return;
        }

        string? executablePath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(executablePath))
        {
            _helperLaunchAttempted = true;
            return;
        }

        _helperLaunchAttempted = true;
        _helperLaunchInProgress = true;
        var cancellation = new CancellationTokenSource();
        _helperCancellation = cancellation;
        string pipeName = HelperPipePrefix + Guid.NewGuid().ToString("N");
        _helperTask = Task.Run(() => RunHelperClientAsync(
            executablePath,
            pipeName,
            cancellation));
    }

    private static NamedPipeServerStream CreateHelperPipeServer(string pipeName)
    {
        var security = new PipeSecurity();
        using WindowsIdentity identity = WindowsIdentity.GetCurrent();
        SecurityIdentifier? currentUser = identity.User;
        if (currentUser is not null)
        {
            security.AddAccessRule(new PipeAccessRule(
                currentUser,
                PipeAccessRights.FullControl,
                AccessControlType.Allow));
        }

        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
            PipeAccessRights.ReadWrite | PipeAccessRights.Synchronize,
            AccessControlType.Allow));

        return NamedPipeServerStreamAcl.Create(
            pipeName,
            PipeDirection.In,
            1,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous,
            0,
            0,
            security);
    }

    private async Task RunHelperClientAsync(
        string executablePath,
        string pipeName,
        CancellationTokenSource ownerCancellation)
    {
        NamedPipeServerStream? pipe = null;
        Process? process = null;
        bool everProducedReading = false;
        try
        {
            pipe = CreateHelperPipeServer(pipeName);

            lock (_gate)
            {
                if (_disposed ||
                    ownerCancellation.IsCancellationRequested ||
                    !ReferenceEquals(_helperCancellation, ownerCancellation))
                {
                    return;
                }

                _helperPipe = pipe;
            }

            var startInfo = new ProcessStartInfo
            {
                FileName = executablePath,
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden,
            };
            startInfo.ArgumentList.Add(HelperArgument);
            startInfo.ArgumentList.Add(pipeName);
            process = Process.Start(startInfo);
            if (process is null)
            {
                return;
            }

            BandDiagnostics.Log($"CPU temperature elevated helper started pid={process.Id}");

            lock (_gate)
            {
                if (_disposed ||
                    ownerCancellation.IsCancellationRequested ||
                    !ReferenceEquals(_helperCancellation, ownerCancellation))
                {
                    return;
                }

                _helperProcess = process;
            }

            using var connectionTimeout = CancellationTokenSource.CreateLinkedTokenSource(
                ownerCancellation.Token);
            connectionTimeout.CancelAfter(TimeSpan.FromSeconds(15));
            await pipe.WaitForConnectionAsync(connectionTimeout.Token).ConfigureAwait(false);
            BandDiagnostics.Log("CPU temperature elevated helper connected");

            using var reader = new StreamReader(
                pipe,
                Encoding.UTF8,
                detectEncodingFromByteOrderMarks: false,
                bufferSize: 128,
                leaveOpen: true);
            bool notifiedReady = false;
            while (!ownerCancellation.IsCancellationRequested)
            {
                string? line = await reader.ReadLineAsync(ownerCancellation.Token).ConfigureAwait(false);
                if (line is null)
                {
                    break;
                }

                ParseHelperTelemetryLine(line, out double? parsedTemp, out double? parsedPower);

                bool raiseReady = false;
                CpuTemperatureAvailability? pendingAvailability = null;
                lock (_gate)
                {
                    if (_disposed ||
                        ownerCancellation.IsCancellationRequested ||
                        !ReferenceEquals(_helperCancellation, ownerCancellation))
                    {
                        break;
                    }

                    _helperLaunchInProgress = false;
                    long now = Stopwatch.GetTimestamp();
                    if (parsedTemp is double validTemp)
                    {
                        _helperTemperature = validTemp;
                        _helperTemperatureTimestamp = now;
                        everProducedReading = true;
                        pendingAvailability = SetAvailabilityLocked(CpuTemperatureAvailability.Available);
                    }

                    if (parsedPower is double validPower)
                    {
                        _helperPower = validPower;
                        _helperPowerTimestamp = now;
                    }

                    if ((parsedTemp is not null || parsedPower is not null) && !notifiedReady)
                    {
                        notifiedReady = true;
                        raiseReady = true;
                    }
                }

                NotifyAvailability(pendingAvailability);
                if (raiseReady)
                {
                    ReaderReady?.Invoke(this, EventArgs.Empty);
                }

                if (parsedTemp is not null || parsedPower is not null)
                {
                    string tempText = parsedTemp is double t ? $"{t:0.0}C" : "unknown";
                    string powerText = parsedPower is double p ? $"{p:0.0}W" : "unknown";
                    BandDiagnostics.LogRateLimited(
                        "cpu-temperature-helper-value",
                        $"CPU telemetry source=ElevatedHelper temp={tempText} power={powerText}",
                        TimeSpan.FromMinutes(5));
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            // UAC cancellation (Win32 error 1223), policy denial, driver errors,
            // and pipe failures are deliberately non-fatal to the normal monitor.
            BandDiagnostics.LogRateLimited(
                "cpu-temperature-helper-failed",
                $"Elevated CPU temperature helper unavailable type={ex.GetType().Name}",
                TimeSpan.FromMinutes(5));
        }
        finally
        {
            CpuTemperatureAvailability? exitAvailability = null;
            lock (_gate)
            {
                if (ReferenceEquals(_helperCancellation, ownerCancellation))
                {
                    _helperCancellation = null;
                    _helperPipe = null;
                    _helperProcess = null;
                    _helperTask = null;
                    _helperLaunchInProgress = false;
                    if (!everProducedReading && _running && !_disposed && _computer is null)
                    {
                        exitAvailability = SetAvailabilityLocked(
                            _isPawnIoInstalled()
                                ? CpuTemperatureAvailability.Unavailable
                                : CpuTemperatureAvailability.PawnIoMissing);
                    }
                }
            }

            NotifyAvailability(exitAvailability);
            TryTerminate(process);
            process?.Dispose();
            pipe?.Dispose();
            ownerCancellation.Dispose();
        }
    }

    private Task? StopHelperLocked()
    {
        Task? task = _helperTask;
        _helperTask = null;
        _helperLaunchInProgress = false;
        _helperTemperatureTimestamp = 0;
        _helperTemperature = 0;
        _helperPowerTimestamp = 0;
        _helperPower = 0;

        CancellationTokenSource? cancellation = _helperCancellation;
        _helperCancellation = null;
        try
        {
            cancellation?.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        _helperPipe?.Dispose();
        _helperPipe = null;
        TryTerminate(_helperProcess);
        _helperProcess = null;
        return task;
    }

    private static void TryTerminate(Process? process)
    {
        if (process is null)
        {
            return;
        }

        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch
        {
            // Closing the pipe is the reliable cross-integrity shutdown signal.
            // The elevated helper exits as soon as that pipe is broken.
        }
    }

    private static void WaitBrieflyForHelper(Task? helperTask)
    {
        if (helperTask is null)
        {
            return;
        }

        try
        {
            _ = helperTask.Wait(TimeSpan.FromSeconds(2));
        }
        catch (AggregateException)
        {
        }
    }

    private void CloseLocked()
    {
        Computer? computer = _computer;
        _computer = null;
        if (computer is null)
        {
            return;
        }

        try
        {
            computer.Close();
        }
        catch
        {
        }
    }

    internal static void ParseHelperTelemetryLine(
        string line,
        out double? temperature,
        out double? powerWatts)
    {
        temperature = null;
        powerWatts = null;
        if (string.IsNullOrWhiteSpace(line))
        {
            return;
        }

        if (line.Contains(','))
        {
            string[] parts = line.Split(',');
            if (double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double tempVal) &&
                double.IsFinite(tempVal) && tempVal is >= 1 and <= 125)
            {
                temperature = tempVal;
            }

            if (parts.Length > 1 && double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double powerVal) &&
                double.IsFinite(powerVal) && powerVal is > 0.5 and <= 2000)
            {
                powerWatts = powerVal;
            }

            return;
        }

        if (double.TryParse(
                line,
                NumberStyles.Float,
                CultureInfo.InvariantCulture,
                out double value) &&
            double.IsFinite(value) &&
            value is >= 1 and <= 125)
        {
            temperature = value;
        }
    }

    private sealed record TemperatureCandidate(string Name, double Value, int Priority);
    private sealed record PowerCandidate(string Name, double Value, int Priority);
}

using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace RustToolkit;

internal static class LocalState
{
    internal static string DirectoryPath { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RustToolkit");
    internal static string FilePath(string name) => Path.Combine(DirectoryPath, name);

    internal static void Write<T>(string path, T data)
    {
        Directory.CreateDirectory(DirectoryPath);
        string temporary = path + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(data));
        File.Move(temporary, path, overwrite: true);
    }

    internal static T? Read<T>(string path) where T : class =>
        File.Exists(path) ? JsonSerializer.Deserialize<T>(File.ReadAllText(path)) : null;
}

internal static class ExternalCommand
{
    internal static async Task<string> RunAsync(string program, IEnumerable<string> arguments, int timeoutSeconds = 5)
    {
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = program, UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true
            }
        };
        foreach (string argument in arguments) process.StartInfo.ArgumentList.Add(argument);
        if (!process.Start()) throw new InvalidOperationException("No se pudo iniciar el servicio.");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds));
        var output = process.StandardOutput.ReadToEndAsync();
        var errors = process.StandardError.ReadToEndAsync();
        try { await process.WaitForExitAsync(deadline.Token); }
        catch (OperationCanceledException)
        {
            if (!process.HasExited) process.Kill();
            await process.WaitForExitAsync();
            throw new TimeoutException("El servicio de Windows tardó demasiado.");
        }
        string result = await output;
        await errors;
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"El servicio devolvió el código {process.ExitCode}.");
        return result;
    }
}

internal sealed record PowerPlan(Guid Id, string Name);
internal sealed record PowerRecovery(Guid Original, Guid Applied);

internal sealed partial class PowerService
{
    private const uint Continuous = 0x80000000;
    private const uint SystemRequired = 0x00000001;
    private const uint DisplayRequired = 0x00000002;

    [DllImport("kernel32.dll")]
    private static extern uint SetThreadExecutionState(uint executionState);

    // This request belongs to the calling thread and must be released on it.
    internal static void SetSystemAwake(bool awake)
    {
        uint flags = awake ? Continuous | SystemRequired : Continuous;
        if (SetThreadExecutionState(flags) == 0)
            throw new InvalidOperationException("Windows rechazó la solicitud de suspensión.");
    }

    internal static void RequestDisplayAwake()
    {
        if (SetThreadExecutionState(DisplayRequired) == 0)
            throw new InvalidOperationException("Windows rechazó la solicitud de reactivación de pantalla.");
    }

    private readonly string recoveryPath = LocalState.FilePath("power-session.json");
    private readonly string executable = Path.Combine(Environment.SystemDirectory, "powercfg.exe");
    [GeneratedRegex(@"[0-9a-fA-F]{8}-(?:[0-9a-fA-F]{4}-){3}[0-9a-fA-F]{12}")]
    private static partial Regex GuidPattern();

    internal async Task<Guid> ActiveAsync()
    {
        string response = await ExternalCommand.RunAsync(executable, ["/getactivescheme"]);
        Match match = GuidPattern().Match(response);
        return Guid.TryParse(match.Value, out Guid guid) ? guid : throw new InvalidOperationException("Plan activo no identificado.");
    }

    internal async Task<IReadOnlyList<PowerPlan>> PlansAsync()
    {
        string response = await ExternalCommand.RunAsync(executable, ["/list"]);
        var plans = new List<PowerPlan>();
        foreach (string line in response.Split('\n'))
        {
            Match match = GuidPattern().Match(line);
            if (!Guid.TryParse(match.Value, out Guid id)) continue;
            string name = line[(match.Index + match.Length)..].Trim().TrimEnd('*').Trim();
            plans.Add(new PowerPlan(id, name.Trim('(', ')')));
        }
        return plans;
    }

    internal async Task ActivateAsync(Guid selected)
    {
        if (File.Exists(recoveryPath))
            throw new InvalidOperationException("Primero restaura la sesión de energía anterior.");
        Guid original = await ActiveAsync();
        if (original == selected) return;
        var recovery = new PowerRecovery(original, selected);
        LocalState.Write(recoveryPath, recovery);
        try
        {
            await ExternalCommand.RunAsync(executable, ["/setactive", selected.ToString()]);
            if (await ActiveAsync() != selected)
                throw new InvalidOperationException("Windows no confirmó el cambio de plan.");
        }
        catch
        {
            await RestoreAsync();
            throw;
        }
    }

    internal async Task<bool> RestoreAsync()
    {
        PowerRecovery? recovery = LocalState.Read<PowerRecovery>(recoveryPath);
        if (recovery is null) return false;
        Guid current = await ActiveAsync();
        if (current == recovery.Applied)
        {
            await ExternalCommand.RunAsync(executable, ["/setactive", recovery.Original.ToString()]);
            if (await ActiveAsync() != recovery.Original)
                throw new InvalidOperationException("No se pudo confirmar la restauración del plan.");
        }
        File.Delete(recoveryPath);
        return true;
    }
}

internal sealed record DisplayMode(int Width, int Height, int Hz, int Bits)
{
    public string Label => $"{Width} × {Height}  ·  {Hz} Hz";
}
internal sealed record DisplayRecovery(DisplayMode Original, DisplayMode Applied, DisplayMode? Before = null);

internal sealed class DisplayService
{
    private readonly string recoveryPath = LocalState.FilePath("display-session.json");
    private const int CurrentSettings = -1;
    private const uint TestMode = 2;
    private const uint ModeFields = 0x00040000 | 0x00080000 | 0x00100000 | 0x00400000;
    private DisplayRecovery? recovery;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DevMode
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DeviceName;
        public ushort SpecVersion, DriverVersion, Size, DriverExtra;
        public uint Fields;
        public int PositionX, PositionY;
        public uint Orientation, FixedOutput;
        public short Color, Duplex, YResolution, TTOption, Collate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string FormName;
        public ushort LogPixels;
        public uint BitsPerPel, PelsWidth, PelsHeight, DisplayFlags, DisplayFrequency;
        public uint ICMMethod, ICMIntent, MediaType, DitherType, Reserved1, Reserved2, PanningWidth, PanningHeight;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumDisplaySettings(string? deviceName, int modeNum, ref DevMode devMode);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int ChangeDisplaySettings(ref DevMode devMode, uint flags);
    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessage(IntPtr window, uint message, UIntPtr wParam, IntPtr lParam);

    private static DevMode CreateMode() => new()
    {
        Size = (ushort)Marshal.SizeOf<DevMode>(), DeviceName = "", FormName = ""
    };
    private static DisplayMode ToMode(DevMode mode) =>
        new((int)mode.PelsWidth, (int)mode.PelsHeight, (int)mode.DisplayFrequency, (int)mode.BitsPerPel);

    internal DisplayMode Current()
    {
        var mode = CreateMode();
        if (!EnumDisplaySettings(null, CurrentSettings, ref mode))
            throw new InvalidOperationException("Windows no pudo consultar la pantalla principal.");
        return ToMode(mode);
    }

    internal IReadOnlyList<DisplayMode> Modes()
    {
        var current = Current();
        var result = new HashSet<DisplayMode>();
        for (int index = 0; ; index++)
        {
            var mode = CreateMode();
            if (!EnumDisplaySettings(null, index, ref mode)) break;
            DisplayMode value = ToMode(mode);
            if (value.Bits == current.Bits && value.Width >= 800 && value.Height >= 600 && value.Hz > 1)
                result.Add(value);
        }
        result.Add(current);
        return result.OrderByDescending(value => (long)value.Width * value.Height)
            .ThenByDescending(value => value.Hz).ToArray();
    }

    private static void Change(DisplayMode value)
    {
        var mode = CreateMode();
        mode.Fields = ModeFields;
        mode.PelsWidth = (uint)value.Width;
        mode.PelsHeight = (uint)value.Height;
        mode.DisplayFrequency = (uint)value.Hz;
        mode.BitsPerPel = (uint)value.Bits;
        int test = ChangeDisplaySettings(ref mode, TestMode);
        if (test != 0) throw new InvalidOperationException($"Modo de pantalla rechazado por Windows ({test}).");
        int result = ChangeDisplaySettings(ref mode, 0);
        if (result != 0) throw new InvalidOperationException($"No se pudo cambiar el modo de pantalla ({result}).");
    }

    internal void Apply(DisplayMode selected)
    {
        if (!Modes().Contains(selected)) throw new InvalidOperationException("Modo de pantalla no admitido.");
        DisplayMode current = Current();
        recovery ??= LocalState.Read<DisplayRecovery>(recoveryPath);
        if (recovery is not null && current != recovery.Applied)
            throw new InvalidOperationException("La pantalla cambió fuera del Toolkit. Restaura primero la sesión.");
        if (current == selected) return;
        var original = recovery?.Original ?? current;
        var previous = recovery;
        recovery = new DisplayRecovery(original, selected, current);
        LocalState.Write(recoveryPath, recovery);
        try
        {
            Change(selected);
            if (Current() != selected) throw new InvalidOperationException("Windows no confirmó el modo solicitado.");
        }
        catch
        {
            // Preserve the journal until the original mode is restored.
            try
            {
                if (Current() != current) Change(current);
                recovery = previous;
                if (previous is null) File.Delete(recoveryPath);
                else LocalState.Write(recoveryPath, previous);
            }
            catch { /* Recovery is attempted at the next launch. */ }
            throw;
        }
    }

    internal bool Restore()
    {
        recovery ??= LocalState.Read<DisplayRecovery>(recoveryPath);
        if (recovery is null) return false;
        DisplayMode current = Current();
        if (current != recovery.Original && (current == recovery.Applied || current == recovery.Before))
        {
            Change(recovery.Original);
            if (Current() != recovery.Original)
                throw new InvalidOperationException("Windows no confirmó el modo original.");
        }
        File.Delete(recoveryPath);
        recovery = null;
        return true;
    }

    internal static void MonitorPower(bool on)
    {
        if (!PostMessage(new IntPtr(0xffff), 0x0112, new UIntPtr(0xF170), new IntPtr(on ? -1 : 2)))
            throw new InvalidOperationException("Windows rechazó la solicitud de energía del monitor.");
    }
}

internal sealed record SystemSample(double? Cpu, double? MemoryPercent, double? MemoryUsedGiB,
    double? MemoryTotalGiB, IReadOnlyList<GpuSample> Gpus, bool RustRunning,
    double? ToolkitWorkingSetMiB, double? ToolkitPrivateMiB)
{
    internal GpuSample? Gpu => Gpus.FirstOrDefault();
}

internal sealed record GpuSample(string Key, string Name, uint VendorId, double? Utilization, double? MemoryUsedMiB,
    double? MemoryTotalMiB, double? SharedUsedMiB, double? SharedTotalMiB, double? Temperature, double? PowerWatts);

internal sealed class TelemetryService : IDisposable
{
    private ulong previousIdle, previousTotal;
    private double? lastCpu;
    private IReadOnlyList<GpuSample> lastGpus = [];
    private IReadOnlyList<GpuSample> nvidiaSensors = [];
    private GraphicsTelemetry? graphics;
    private DateTimeOffset lastGpuRefresh = DateTimeOffset.MinValue;
    private DateTimeOffset lastNvidiaRefresh = DateTimeOffset.MinValue;
    private DateTimeOffset lastGameCheck = DateTimeOffset.MinValue;
    private bool rustRunning;
    private readonly string? nvidiaPath = FindNvidia();

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatus
    {
        public uint Length, MemoryLoad;
        public ulong TotalPhys, AvailPhys, TotalPageFile, AvailPageFile, TotalVirtual, AvailVirtual, AvailExtendedVirtual;
    }
    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);
    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemTimes(out long idle, out long kernel, out long user);

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessMemory
    {
        public uint Size, PageFaultCount;
        public UIntPtr PeakWorkingSet, WorkingSet, QuotaPeakPagedPool, QuotaPagedPool,
            QuotaPeakNonPagedPool, QuotaNonPagedPool, PageFile, PeakPageFile, PrivateUsage;
    }

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();
    [DllImport("kernel32.dll", EntryPoint = "K32GetProcessMemoryInfo")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessMemoryInfo(IntPtr process, ref ProcessMemory memory, uint size);

    private double? Cpu()
    {
        if (!GetSystemTimes(out long idle, out long kernel, out long user)) return null;
        ulong currentIdle = (ulong)idle;
        ulong currentTotal = (ulong)kernel + (ulong)user;
        if (previousTotal > 0 && currentTotal > previousTotal && currentIdle >= previousIdle)
            lastCpu = Math.Clamp(100d * (1d - (currentIdle - previousIdle) / (double)(currentTotal - previousTotal)), 0, 100);
        previousIdle = currentIdle; previousTotal = currentTotal;
        return lastCpu;
    }

    private static string? FindNvidia()
    {
        string[] candidates = [
            Path.Combine(Environment.SystemDirectory, "nvidia-smi.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "NVIDIA Corporation", "NVSMI", "nvidia-smi.exe")
        ];
        return candidates.FirstOrDefault(File.Exists);
    }

    private static double? Number(string value) => double.TryParse(value.Trim(), NumberStyles.Float,
        CultureInfo.InvariantCulture, out double number) && double.IsFinite(number) ? number : null;

    private async Task<IReadOnlyList<GpuSample>> GpuAsync(bool activeMeasurements)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        if (now - lastGpuRefresh < TimeSpan.FromSeconds(5)) return lastGpus;
        lastGpuRefresh = now;
        try
        {
            IReadOnlyList<GpuSample> samples = await Task.Run(() =>
            {
                graphics ??= new GraphicsTelemetry();
                return graphics.Sample();
            });
            if (nvidiaPath is not null && (samples.Count == 0 || samples.Any(gpu => gpu.VendorId == 0x10de)) &&
                now - lastNvidiaRefresh >= TimeSpan.FromSeconds(activeMeasurements ? 5 : 20))
            {
                lastNvidiaRefresh = now;
                nvidiaSensors = await ReadNvidiaAsync();
            }
            lastGpus = CombineNvidia(samples);
        }
        catch (Exception) { lastGpus = []; }
        return lastGpus;
    }

    private async Task<IReadOnlyList<GpuSample>> ReadNvidiaAsync()
    {
        try
        {
            string result = await ExternalCommand.RunAsync(nvidiaPath!, [
                "--query-gpu=name,utilization.gpu,memory.used,memory.total,temperature.gpu,power.draw",
                "--format=csv,noheader,nounits"], 4);
            var sensors = new List<GpuSample>();
            foreach (string line in result.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                string[] fields = line.Split(',');
                if (fields.Length < 6) continue;
                sensors.Add(new GpuSample($"nvidia-{sensors.Count}", fields[0].Trim(), 0x10de,
                    Number(fields[1]), Number(fields[2]), Number(fields[3]), null, null, Number(fields[4]), Number(fields[5])));
            }
            return sensors;
        }
        catch (Exception) { return []; }
    }

    private IReadOnlyList<GpuSample> CombineNvidia(IReadOnlyList<GpuSample> samples)
    {
        if (samples.Count == 0) return nvidiaSensors;
        if (nvidiaSensors.Count == 0) return samples;
        int nvidiaCount = samples.Count(gpu => gpu.VendorId == 0x10de);
        var result = new List<GpuSample>(samples.Count);
        foreach (var gpu in samples)
        {
            if (gpu.VendorId != 0x10de) { result.Add(gpu); continue; }
            GpuSample? sensor = null;
            if (nvidiaCount == 1 && nvidiaSensors.Count == 1) sensor = nvidiaSensors[0];
            else if (samples.Count(candidate => candidate.Name == gpu.Name) == 1)
            {
                var matches = nvidiaSensors.Where(candidate => candidate.Name == gpu.Name).ToArray();
                if (matches.Length == 1) sensor = matches[0];
            }
            result.Add(sensor is null ? gpu : gpu with
            {
                Utilization = gpu.Utilization ?? sensor.Utilization,
                MemoryUsedMiB = gpu.MemoryUsedMiB ?? sensor.MemoryUsedMiB,
                MemoryTotalMiB = gpu.MemoryTotalMiB ?? sensor.MemoryTotalMiB,
                Temperature = sensor.Temperature,
                PowerWatts = sensor.PowerWatts
            });
        }
        return result;
    }

    internal async Task<SystemSample> SampleAsync(bool activeMeasurements = false)
    {
        double? cpu = Cpu();
        var memory = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
        bool memoryAvailable = GlobalMemoryStatusEx(ref memory);
        if (DateTimeOffset.UtcNow - lastGameCheck >= TimeSpan.FromSeconds(10))
        {
            Process[] rust = Process.GetProcessesByName("RustClient");
            rustRunning = rust.Length > 0;
            foreach (Process process in rust) process.Dispose();
            lastGameCheck = DateTimeOffset.UtcNow;
        }
        IReadOnlyList<GpuSample> gpus = await GpuAsync(activeMeasurements);
        var processMemory = new ProcessMemory { Size = (uint)Marshal.SizeOf<ProcessMemory>() };
        bool ownMemoryAvailable = GetProcessMemoryInfo(GetCurrentProcess(), ref processMemory, processMemory.Size);
        const double gib = 1073741824;
        const double mib = 1048576;
        return new SystemSample(cpu, memoryAvailable ? memory.MemoryLoad : null,
            memoryAvailable ? (memory.TotalPhys - memory.AvailPhys) / gib : null,
            memoryAvailable ? memory.TotalPhys / gib : null, gpus, rustRunning,
            ownMemoryAvailable ? processMemory.WorkingSet.ToUInt64() / mib : null,
            ownMemoryAvailable ? processMemory.PrivateUsage.ToUInt64() / mib : null);
    }

    internal void PauseGraphics()
    {
        graphics?.Dispose();
        graphics = null;
        lastGpus = [];
        nvidiaSensors = [];
        lastGpuRefresh = DateTimeOffset.MinValue;
        lastNvidiaRefresh = DateTimeOffset.MinValue;
    }

    public void Dispose() => PauseGraphics();
}

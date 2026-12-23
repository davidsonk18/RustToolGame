using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Media;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;

namespace RustToolkit;

public partial class MainWindow : Window
{
    private readonly DisplayService display = new();
    private readonly PowerService power = new();
    private readonly TelemetryService telemetry = new();
    private readonly DispatcherTimer tick = new() { Interval = TimeSpan.FromSeconds(3) };
    private readonly DispatcherTimer displayTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly Stopwatch afkClock = new();
    private readonly Stopwatch samplingClock = Stopwatch.StartNew();
    private readonly List<Button> nav = [];
    private readonly List<string> events = [];
    private readonly List<string> csv = [];
    private bool ready, sampling, recording, afk, busyEnergy, closing, closeApproved;
    private bool screenOffRequested;
    private bool awakeRequested;
    private DateTimeOffset? alertAt;
    private int displaySeconds;
    private double gpuWh, lastPowerTime;
    private double? lastPower;
    private double recordingStart;
    private IReadOnlyList<GpuSample> latestGpus = [];
    private bool updatingGpuSelection;
    private bool pauseGraphics;
    private ProfilesView? profilesView;
    private DisplayView? displayView;
    private EnergyView? energyView;
    private DiagnosticsView? diagnosticsView;
    private IReadOnlyList<PowerPlan> availablePlans = [];
    private string? afkGpuKey;
    private const string CsvHeader = "elapsed_seconds,cpu_percent,ram_percent,ram_used_gib,ram_total_gib,gpu_percent,vram_used_mib,vram_total_mib,gpu_temperature_c,gpu_power_w,rust_running,gpu_name,gpu_shared_used_mib,gpu_shared_total_mib,toolkit_working_set_mib,toolkit_private_mib";

    public MainWindow()
    {
        InitializeComponent();
        nav.AddRange([NavHome, NavProfiles, NavDisplay, NavEnergy, NavDiagnostics]);
        ShowPage("HomePage");
        Loaded += OnLoaded;
        StateChanged += async (_, _) =>
        {
            UpdateSampling();
            if (ready && WindowState != WindowState.Minimized) await SampleAsync();
        };
        tick.Tick += async (_, _) => await SampleAsync();
        displayTimer.Tick += (_, _) => CountdownDisplay();
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (Environment.GetCommandLineArgs().Contains("--smoke-test"))
        {
            await RunSmokeTest();
            return;
        }
        try
        {
            if (display.Restore()) Report("Recuperación de pantalla de la sesión anterior revisada.");
        }
        catch (Exception ex) { Report("Pantalla: " + ex.Message); }
        try
        {
            if (await power.RestoreAsync()) Report("Recuperación de energía de la sesión anterior revisada.");
            availablePlans = await power.PlansAsync();
            PopulatePowerPlans();
        }
        catch (Exception ex) { Report("Energía: " + ex.Message); }
        ready = true;
        Report("Servicios inicializados. Lecturas locales activas.");
        UpdateSampling();
        await SampleAsync();
        if (Environment.GetCommandLineArgs().Contains("--smoke-close"))
            Close();
    }

    private async Task RunSmokeTest()
    {
        int result = 0;
        try
        {
            EnsurePage("DisplayPage");
            EnsurePage("EnergyPage");
            EnsurePage("DiagnosticsPage");
            LoadDisplays();
            var plans = await power.PlansAsync();
            availablePlans = plans;
            PopulatePowerPlans();
            if (displayView!.DisplayModeChoice.Items.Count == 0 || plans.Count == 0 || await power.ActiveAsync() == Guid.Empty)
                throw new InvalidOperationException("No se pudieron consultar los modos o los planes.");
            await SampleAsync();
            await Task.Delay(500);
            await SampleAsync();
            if (CpuValue.Text == "—" || MemoryValue.Text == "—")
                throw new InvalidOperationException("Telemetría del sistema no disponible.");
            string? csvPath = Environment.GetEnvironmentVariable("RUST_TOOLKIT_SMOKE_CSV");
            if (!string.IsNullOrWhiteSpace(csvPath))
            {
                StartRecording(this, new RoutedEventArgs());
                await SampleAsync();
                recording = false;
                if (csv.Count != 1) throw new InvalidOperationException("No se generó la muestra de diagnóstico.");
                WriteRecording(csvPath);
                string[] exported = File.ReadAllLines(csvPath);
                if (exported.Length != 2 || exported[0] != CsvHeader || exported[1].Split(',').Length < 16)
                    throw new InvalidOperationException("La exportación de diagnóstico no es válida.");
            }
            foreach (Button button in nav)
                ShowPage((string)button.Tag);
            ShowPage("HomePage");
            StatusText.Text = "Servicios locales verificados.";
            UpdateLayout();
            string? imagePath = Environment.GetEnvironmentVariable("RUST_TOOLKIT_SMOKE_IMAGE");
            if (!string.IsNullOrWhiteSpace(imagePath))
            {
                var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap((int)ActualWidth, (int)ActualHeight, 96, 96, PixelFormats.Pbgra32);
                bitmap.Render(this);
                var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
                encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));
                using var stream = File.Create(imagePath);
                encoder.Save(stream);
            }
        }
        catch (Exception ex)
        {
            result = 1;
            string? errorPath = Environment.GetEnvironmentVariable("RUST_TOOLKIT_SMOKE_ERROR");
            if (!string.IsNullOrWhiteSpace(errorPath)) File.WriteAllText(errorPath, ex.Message);
        }
        closeApproved = true;
        telemetry.Dispose();
        Application.Current.Shutdown(result);
    }

    private void Navigate(object sender, RoutedEventArgs e)
    {
        if (sender is Button button && button.Tag is string page) ShowPage(page);
    }

    private void ShowPage(string selected)
    {
        EnsurePage(selected);
        foreach (FrameworkElement page in new FrameworkElement[] { HomePage, ProfilesPage, DisplayPage, EnergyPage, DiagnosticsPage })
            page.Visibility = page.Name == selected ? Visibility.Visible : Visibility.Collapsed;
        foreach (Button button in nav)
        {
            bool active = Equals(button.Tag, selected);
            button.Background = active ? new SolidColorBrush(Color.FromRgb(42, 37, 36)) : Brushes.Transparent;
            button.Foreground = active ? new SolidColorBrush(Color.FromRgb(255, 112, 44)) : (Brush)FindResource("Muted");
        }
        if (selected == "DiagnosticsPage") RefreshEventLog();
    }

    private void EnsurePage(string selected)
    {
        // Secondary views are materialized on first access, reducing startup allocations.
        switch (selected)
        {
            case "ProfilesPage" when profilesView is null:
                profilesView = new ProfilesView();
                ProfilesPage.Content = profilesView;
                profilesView.ProfileChoice.SelectionChanged += ProfileChanged;
                profilesView.CopyFpsButton.Click += CopyFps;
                profilesView.CopyPerfButton.Click += CopyPerf;
                profilesView.CopyBenchmarkButton.Click += CopyBenchmark;
                profilesView.NavigateButton.Click += Navigate;
                UpdateProfile();
                break;
            case "DisplayPage" when displayView is null:
                displayView = new DisplayView();
                DisplayPage.Content = displayView;
                displayView.ApplyDisplayButton.Click += ApplyDisplay;
                displayView.KeepDisplayButton.Click += KeepDisplay;
                displayView.RestoreDisplayButton.Click += RestoreDisplay;
                displayView.RefreshDisplayButton.Click += RefreshDisplay;
                try { LoadDisplays(); }
                catch (Exception ex) { Report("Pantalla: " + ex.Message); }
                break;
            case "EnergyPage" when energyView is null:
                energyView = new EnergyView();
                EnergyPage.Content = energyView;
                energyView.StartAfkButton.Click += StartAfk;
                energyView.StopAfkButton.Click += StopAfk;
                energyView.TestAlertButton.Click += TestAlert;
                energyView.OpenRustPlusButton.Click += OpenRustPlus;
                PopulatePowerPlans();
                RenderGpu(SelectedGpu());
                break;
            case "DiagnosticsPage" when diagnosticsView is null:
                diagnosticsView = new DiagnosticsView();
                DiagnosticsPage.Content = diagnosticsView;
                diagnosticsView.RecordButton.Click += StartRecording;
                diagnosticsView.StopRecordButton.Click += StopRecording;
                RefreshEventLog();
                break;
        }
    }

    private void PopulatePowerPlans()
    {
        if (energyView is null) return;
        energyView.PowerChoice.ItemsSource = availablePlans;
        energyView.PowerChoice.SelectedItem = availablePlans.FirstOrDefault(item => item.Id == Guid.Parse("a1841308-3541-4fab-bc81-f71556f20b4a"))
            ?? availablePlans.FirstOrDefault(item => item.Id == Guid.Parse("381b4222-f694-41f0-9685-ff5bb260df2e"))
            ?? availablePlans.FirstOrDefault();
        energyView.StartAfkButton.IsEnabled = energyView.PowerChoice.SelectedItem is not null;
    }

    private void Report(string message)
    {
        StatusText.Text = message;
        events.Add($"{DateTime.Now:HH:mm:ss}  {message}");
        if (events.Count > 120) events.RemoveAt(0);
        if (DiagnosticsPage.Visibility == Visibility.Visible) RefreshEventLog();
    }

    private void RefreshEventLog()
    {
        if (diagnosticsView is null) return;
        diagnosticsView.EventLog.Text = string.Join(Environment.NewLine, events);
        diagnosticsView.EventLog.ScrollToEnd();
    }

    private void UpdateSampling()
    {
        if (!ready || closing) return;
        if (WindowState == WindowState.Minimized && !afk && !recording)
        {
            tick.Stop();
            pauseGraphics = true;
            if (!sampling) telemetry.PauseGraphics();
            return;
        }
        pauseGraphics = false;
        tick.Interval = TimeSpan.FromSeconds(recording ? 2 : afk ? 5 : 3);
        tick.Start();
    }

    private static string Percent(double? value) => value is double number ? $"{number:F0}%" : "—";
    private static string Value(double? value, string units, string format = "F1") =>
        value is double number ? number.ToString(format, CultureInfo.CurrentCulture) + units : "—";
    private static string Format(double? value) => value?.ToString("F3", CultureInfo.InvariantCulture) ?? "";

    private async Task SampleAsync()
    {
        if (sampling || closing) return;
        sampling = true;
        try
        {
            var sample = await telemetry.SampleAsync(afk || recording);
            if (closing) return;
            CpuValue.Text = Percent(sample.Cpu); CpuBar.Value = sample.Cpu ?? 0;
            MemoryValue.Text = Percent(sample.MemoryPercent); MemoryBar.Value = sample.MemoryPercent ?? 0;
            MemoryDetails.Text = $"{Value(sample.MemoryUsedGiB, " GB")} / {Value(sample.MemoryTotalGiB, " GB")}";
            UpdateGpuSelector(sample.Gpus);
            GpuSample? gpu = SelectedGpu();
            if (afk && afkGpuKey is null) afkGpuKey = gpu?.Key;
            RenderGpu(gpu);
            ToolkitMemoryText.Text = $"Toolkit · {Value(sample.ToolkitWorkingSetMiB, " MiB RAM", "F0")}  /  {Value(sample.ToolkitPrivateMiB, " MiB priv.", "F0")}";
            RustStatus.Text = sample.RustRunning ? "Rust en ejecución" : "Rust cerrado";
            RustIndicator.Fill = sample.RustRunning ? Brushes.MediumSeaGreen : Brushes.Gray;
            double now = samplingClock.Elapsed.TotalSeconds;
            if (afk) TrackEnergy(latestGpus.FirstOrDefault(candidate => candidate.Key == afkGpuKey), now);
            if (recording) RecordSample(sample, gpu, now);
        }
        catch (Exception ex) { Report("No se pudo leer una muestra: " + ex.Message); }
        finally
        {
            sampling = false;
            if (pauseGraphics && !closing) telemetry.PauseGraphics();
        }
    }

    private GpuSample? SelectedGpu()
    {
        if (GpuSelector.SelectedItem is GpuSample selected)
            return latestGpus.FirstOrDefault(gpu => gpu.Key == selected.Key);
        return latestGpus.FirstOrDefault();
    }

    private void UpdateGpuSelector(IReadOnlyList<GpuSample> samples)
    {
        if (ReferenceEquals(samples, latestGpus)) return;
        string? currentKey = (GpuSelector.SelectedItem as GpuSample)?.Key;
        bool sameAdapters = samples.Select(gpu => gpu.Key).SequenceEqual(latestGpus.Select(gpu => gpu.Key));
        latestGpus = samples;
        if (!sameAdapters)
        {
            updatingGpuSelection = true;
            GpuSelector.ItemsSource = samples;
            GpuSelector.SelectedItem = samples.FirstOrDefault(gpu => gpu.Key == currentKey) ?? samples.FirstOrDefault();
            updatingGpuSelection = false;
        }
        GpuSelector.IsEnabled = !afk && samples.Count > 0;
    }

    private void GpuSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!updatingGpuSelection && GpuValue is not null) RenderGpu(SelectedGpu());
    }

    private void RenderGpu(GpuSample? gpu)
    {
        GpuValue.Text = Percent(gpu?.Utilization);
        GpuBar.Value = gpu?.Utilization ?? 0;
        GpuDetails.Text = gpu is null ? "Adaptador no disponible"
            : $"Temperatura: {Value(gpu.Temperature, " °C", "F0")} · Potencia: {Value(gpu.PowerWatts, " W", "F0")}";
        GpuMemoryDetails.Text = gpu is null ? "" :
            $"VRAM: {Value(gpu.MemoryUsedMiB, " MiB", "F0")} / {Value(gpu.MemoryTotalMiB, " MiB", "F0")}\nCompartida: {Value(gpu.SharedUsedMiB, " MiB", "F0")} / {Value(gpu.SharedTotalMiB, " MiB", "F0")}";
        if (energyView is not null)
        {
            GpuSample? energyGpu = afk ? latestGpus.FirstOrDefault(candidate => candidate.Key == afkGpuKey) : gpu;
            energyView.EnergyGpuName.Text = energyGpu?.Name ?? "Adaptador no disponible";
            energyView.PowerValue.Text = Value(energyGpu?.PowerWatts, " W", "F1");
        }
    }

    private void TrackEnergy(GpuSample? gpu, double now)
    {
        double elapsed = now - lastPowerTime;
        if (gpu?.PowerWatts is double watts && lastPower is double previous && elapsed is > 0 and < 15)
            gpuWh += (watts + previous) / 2 * elapsed / 3600;
        lastPower = gpu?.PowerWatts;
        lastPowerTime = now;
        energyView!.AfkElapsed.Text = afkClock.Elapsed.ToString(@"hh\:mm\:ss");
        HomeEnergyText.Text = "Ahorro activo · " + energyView!.AfkElapsed.Text;
        energyView!.EnergyMeasured.Text = lastPower is not null ? $"Energía GPU registrada: {gpuWh:F2} Wh (estimación por muestreo)"
            : $"Energía GPU registrada: {gpuWh:F2} Wh · sin lectura actual";
        if (alertAt is DateTimeOffset deadline && DateTimeOffset.Now >= deadline)
        {
            alertAt = null;
            Alert("Terminó el intervalo configurado.");
        }
    }

    private void RecordSample(SystemSample sample, GpuSample? gpu, double now)
    {
        csv.Add(string.Join(",", Format(now - recordingStart), Format(sample.Cpu), Format(sample.MemoryPercent),
            Format(sample.MemoryUsedGiB), Format(sample.MemoryTotalGiB), Format(gpu?.Utilization),
            Format(gpu?.MemoryUsedMiB), Format(gpu?.MemoryTotalMiB), Format(gpu?.Temperature),
            Format(gpu?.PowerWatts), sample.RustRunning ? "1" : "0",
            CsvText(gpu?.Name), Format(gpu?.SharedUsedMiB), Format(gpu?.SharedTotalMiB),
            Format(sample.ToolkitWorkingSetMiB), Format(sample.ToolkitPrivateMiB)));
        diagnosticsView!.RecordingStatus.Text = $"Grabando · {csv.Count:N0} muestras";
        if (csv.Count >= 18000)
        {
            recording = false;
            diagnosticsView!.RecordingStatus.Text = "Límite de muestras alcanzado. Exporta la sesión.";
            UpdateSampling();
        }
    }

    private static string CsvText(string? value) =>
        value is null ? "" : "\"" + value.Replace("\"", "\"\"") + "\"";

    private void ProfileChanged(object sender, SelectionChangedEventArgs e)
    {
        UpdateProfile();
        if (profilesView!.FpsChoice is not null)
            profilesView!.FpsChoice.SelectedIndex = profilesView!.ProfileChoice.SelectedIndex switch { 0 => 5, 1 => 4, _ => 1 };
    }

    private void UpdateProfile()
    {
        if (profilesView is null) return;
        profilesView!.ProfileDescription.Text = profilesView!.ProfileChoice.SelectedIndex switch
        {
            0 => "Prueba sombras bajas, escalado de resolución y DLSS si tu tarjeta lo admite. Compara tiempos de fotograma en la misma escena.",
            1 => "Ajusta las texturas según la VRAM disponible y limita FPS a un valor que tu equipo mantenga.",
            _ => "Reduce manualmente el límite FPS en Rust y configura el plan energético aparte."
        };
    }

    private void CopyFps(object sender, RoutedEventArgs e)
    {
        if (profilesView!.FpsChoice.SelectedItem is ComboBoxItem item && int.TryParse(item.Content.ToString(), out int limit))
            Copy($"fps.limit {limit}");
    }
    private void CopyPerf(object sender, RoutedEventArgs e) => Copy("perf 4");
    private void CopyBenchmark(object sender, RoutedEventArgs e) => Copy("benchmark");

    private void Copy(string command)
    {
        try { Clipboard.SetText(command); Report("Comando copiado para pegar manualmente: " + command); }
        catch (Exception ex) { Report("No se pudo copiar: " + ex.Message); }
    }

    private void LoadDisplays()
    {
        var current = display.Current();
        displayView!.CurrentDisplay.Text = current.Label;
        displayView!.DisplayModeChoice.ItemsSource = display.Modes();
        displayView!.DisplayModeChoice.SelectedItem = current;
    }

    private void RefreshDisplay(object sender, RoutedEventArgs e)
    {
        try { LoadDisplays(); Report("Modos compatibles actualizados."); }
        catch (Exception ex) { Report(ex.Message); }
    }

    private void ApplyDisplay(object sender, RoutedEventArgs e)
    {
        if (!ready || displayView!.DisplayModeChoice.SelectedItem is not DisplayMode mode) return;
        try
        {
            if (mode == display.Current()) { Report("Este modo ya está activo."); return; }
            display.Apply(mode);
            displaySeconds = 15;
            displayView!.KeepDisplayButton.IsEnabled = true;
            displayView!.ApplyDisplayButton.IsEnabled = false;
            displayView!.DisplayFeedback.Text = "Confirma la prueba en 15 segundos.";
            displayTimer.Start();
            displayView!.CurrentDisplay.Text = display.Current().Label;
            Report("Modo temporal aplicado. Esperando confirmación.");
        }
        catch (Exception ex) { Report("Pantalla: " + ex.Message); }
    }

    private void CountdownDisplay()
    {
        displaySeconds--;
        displayView!.DisplayFeedback.Text = $"Confirma la prueba en {Math.Max(0, displaySeconds)} segundos.";
        if (displaySeconds <= 0) RestoreDisplayMode();
    }

    private void KeepDisplay(object sender, RoutedEventArgs e)
    {
        displayTimer.Stop();
        displayView!.KeepDisplayButton.IsEnabled = false;
        displayView!.ApplyDisplayButton.IsEnabled = true;
        displayView!.DisplayFeedback.Text = "Modo conservado durante esta sesión. Se restaurará al cerrar.";
        Report("Resolución temporal confirmada.");
    }

    private void RestoreDisplay(object sender, RoutedEventArgs e) => RestoreDisplayMode();

    private void RestoreDisplayMode()
    {
        displayTimer.Stop();
        displayView!.KeepDisplayButton.IsEnabled = false;
        displayView!.ApplyDisplayButton.IsEnabled = true;
        try
        {
            bool changed = display.Restore();
            LoadDisplays();
            displayView!.DisplayFeedback.Text = changed ? "Sesión de pantalla restaurada." : "No hay una modificación pendiente.";
            Report(displayView!.DisplayFeedback.Text);
        }
        catch (Exception ex) { displayView!.DisplayFeedback.Text = ex.Message; Report(ex.Message); }
    }

    private async void StartAfk(object sender, RoutedEventArgs e)
    {
        if (!ready || busyEnergy || afk || energyView!.PowerChoice.SelectedItem is not PowerPlan plan) return;
        int minutes = 0;
        if (energyView!.TimedAlert.IsChecked == true && (!int.TryParse(energyView!.AlertMinutes.Text, out minutes) || minutes is < 1 or > 1440))
        {
            Report("Introduce un intervalo entre 1 y 1440 minutos.");
            return;
        }
        busyEnergy = true;
        energyView!.StartAfkButton.IsEnabled = false;
        try
        {
            await power.ActivateAsync(plan.Id);
            try
            {
                if (energyView!.KeepAwake.IsChecked == true)
                {
                    PowerService.SetSystemAwake(true);
                    awakeRequested = true;
                }
            }
            catch
            {
                await power.RestoreAsync();
                throw;
            }
            afk = true;
            afkGpuKey = SelectedGpu()?.Key;
            GpuSelector.IsEnabled = false;
            UpdateSampling();
            afkClock.Restart();
            lastPowerTime = samplingClock.Elapsed.TotalSeconds;
            lastPower = null;
            gpuWh = 0;
            alertAt = minutes > 0 ? DateTimeOffset.Now.AddMinutes(minutes) : null;
            energyView!.AfkStatus.Text = "Ahorro activo";
            HomeEnergyText.Text = "Ahorro activo";
            energyView!.StopAfkButton.IsEnabled = true;
            energyView!.PowerChoice.IsEnabled = false;
            energyView!.TimedAlert.IsEnabled = false;
            energyView!.AlertMinutes.IsEnabled = false;
            energyView!.MonitorOff.IsEnabled = false;
            energyView!.KeepAwake.IsEnabled = false;
            energyView!.EnergyFeedback.Text = $"Plan seleccionado: {plan.Name}.";
            Report("Modo ahorro activado.");
            if (energyView!.MonitorOff.IsChecked == true)
            {
                await Task.Delay(700);
                if (afk && !closing)
                {
                    DisplayService.MonitorPower(false);
                    screenOffRequested = true;
                }
            }
        }
        catch (Exception ex)
        {
            Report("Energía: " + ex.Message);
            if (!afk) energyView!.StartAfkButton.IsEnabled = true;
        }
        finally { busyEnergy = false; }
    }

    private async void StopAfk(object sender, RoutedEventArgs e)
    {
        if (busyEnergy) return;
        busyEnergy = true;
        energyView!.StopAfkButton.IsEnabled = false;
        try { await RestoreEnergy(); }
        catch (Exception ex) { Report("Restauración de energía: " + ex.Message); }
        finally { energyView!.StopAfkButton.IsEnabled = afk; busyEnergy = false; }
    }

    private async Task RestoreEnergy()
    {
        if (awakeRequested)
        {
            PowerService.SetSystemAwake(false);
            awakeRequested = false;
        }
        if (screenOffRequested)
        {
            try
            {
                PowerService.RequestDisplayAwake();
                DisplayService.MonitorPower(true);
            }
            catch (Exception ex) { Report("Monitor: " + ex.Message); }
        }
        screenOffRequested = false;
        await power.RestoreAsync();
        afk = false;
        afkGpuKey = null;
        GpuSelector.IsEnabled = latestGpus.Count > 0;
        UpdateSampling();
        alertAt = null;
        afkClock.Stop();
        HomeEnergyText.Text = "Modo ahorro inactivo";
        if (energyView is null) return;
        energyView.AfkStatus.Text = "Inactivo";
        energyView!.AfkElapsed.Text = "00:00:00";
        energyView!.EnergyFeedback.Text = $"Sesión terminada · energía GPU registrada {gpuWh:F2} Wh.";
        energyView!.StartAfkButton.IsEnabled = energyView!.PowerChoice.SelectedItem is not null;
        energyView!.StopAfkButton.IsEnabled = false;
        energyView!.PowerChoice.IsEnabled = true;
        energyView!.TimedAlert.IsEnabled = true;
        energyView!.AlertMinutes.IsEnabled = true;
        energyView!.MonitorOff.IsEnabled = true;
        energyView!.KeepAwake.IsEnabled = true;
        Report("Modo ahorro finalizado.");
    }

    private void TestAlert(object sender, RoutedEventArgs e) => Alert("Prueba de aviso local.");

    private void Alert(string reason)
    {
        try
        {
            PowerService.RequestDisplayAwake();
            DisplayService.MonitorPower(true);
        }
        catch (Exception ex) { Report("Monitor: " + ex.Message); }
        SystemSounds.Exclamation.Play();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
        energyView!.EnergyFeedback.Text = reason;
        Report(reason);
    }

    private void OpenRustPlus(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo("https://rust.facepunch.com/news/companion-app-update") { UseShellExecute = true });
        }
        catch (Exception ex) { Report(ex.Message); }
    }

    private void StartRecording(object sender, RoutedEventArgs e)
    {
        csv.Clear();
        recordingStart = samplingClock.Elapsed.TotalSeconds;
        recording = true;
        UpdateSampling();
        diagnosticsView!.RecordButton.IsEnabled = false;
        diagnosticsView!.StopRecordButton.IsEnabled = true;
        diagnosticsView!.RecordingStatus.Text = "Grabando · esperando primera muestra";
        Report("Grabación de métricas iniciada.");
    }

    private void StopRecording(object sender, RoutedEventArgs e)
    {
        recording = false;
        UpdateSampling();
        diagnosticsView!.RecordingStatus.Text = $"Sesión detenida · {csv.Count:N0} muestras";
        var dialog = new SaveFileDialog
        {
            FileName = "rust-metrics-" + DateTime.Now.ToString("yyyyMMdd-HHmmss"),
            DefaultExt = ".csv",
            Filter = "CSV (*.csv)|*.csv"
        };
        if (dialog.ShowDialog(this) == true)
        {
            try
            {
                WriteRecording(dialog.FileName);
                diagnosticsView!.RecordButton.IsEnabled = true;
                diagnosticsView!.StopRecordButton.IsEnabled = false;
                Report("Métricas exportadas.");
            }
            catch (Exception ex) { Report("Exportación: " + ex.Message); }
        }
    }

    private void WriteRecording(string destination)
    {
        File.WriteAllLines(destination, new[] { CsvHeader }.Concat(csv));
    }

    private async void WindowClosing(object? sender, CancelEventArgs e)
    {
        if (closeApproved) return;
        e.Cancel = true;
        if (closing) return;
        if (busyEnergy)
        {
            Report("Espera a que termine el cambio de energía antes de salir.");
            return;
        }
        if (csv.Count > 0 && (recording || diagnosticsView!.StopRecordButton.IsEnabled) &&
            MessageBox.Show(this, "La grabación tiene muestras pendientes. ¿Salir sin exportarlas?", "Rust Toolkit",
                MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        closing = true;
        tick.Stop();
        displayTimer.Stop();
        try
        {
            display.Restore();
            await RestoreEnergy();
            while (sampling) await Task.Delay(50);
            telemetry.Dispose();
            closeApproved = true;
            _ = Dispatcher.BeginInvoke(Close);
        }
        catch (Exception ex)
        {
            closing = false;
            UpdateSampling();
            Report("No se pudo restaurar la sesión. " + ex.Message);
            MessageBox.Show(this, "Hay una restauración pendiente. Intenta cerrar nuevamente. " + ex.Message, "Rust Toolkit");
        }
    }
}

using System.Collections.ObjectModel;
using System.Windows.Media;
using SoundShare.App.Infrastructure;
using SoundShare.Engine.Audio;
using SoundShare.Engine.Models;

namespace SoundShare.App.ViewModels;

public sealed class CalibrationTarget : ObservableObject
{
    private static readonly Brush IdleBrush = Frozen(0x64, 0x74, 0x8B);
    private static readonly Brush BusyBrush = Frozen(0xFB, 0xBF, 0x24);
    private static readonly Brush OkBrush = Frozen(0x5E, 0xEA, 0xD4);
    private static readonly Brush ErrorBrush = Frozen(0xFB, 0x71, 0x85);

    private readonly Func<CalibrationTarget, Task> _measure;
    private readonly Func<bool> _canMeasure;

    private string _statusText = "Waiting";
    private Brush _statusBrush = IdleBrush;
    private string _detailText = string.Empty;
    private int _delayMs;
    private AudioInputInfo? _selectedMic;
    private bool _isManual;
    private bool _isBusy;

    public CalibrationTarget(
        string deviceId,
        string name,
        ObservableCollection<AudioInputInfo> micOptions,
        Func<CalibrationTarget, Task> measure,
        Func<bool> canMeasure)
    {
        DeviceId = deviceId;
        Name = name;
        MicOptions = micOptions;
        _measure = measure;
        _canMeasure = canMeasure;
        MeasureCommand = new RelayCommand(() => _ = _measure(this), () => !_isBusy && _canMeasure() && _selectedMic is not null);
    }

    public string DeviceId { get; }

    public string Name { get; }

    public ObservableCollection<AudioInputInfo> MicOptions { get; }

    public RelayCommand MeasureCommand { get; }

    public bool Success { get; private set; }

    public bool Stable { get; private set; }

    public double LatencyMs { get; private set; }

    public AudioInputInfo? SelectedMic
    {
        get => _selectedMic;
        set
        {
            if (Set(ref _selectedMic, value))
            {
                MeasureCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public bool IsManual
    {
        get => _isManual;
        set => Set(ref _isManual, value);
    }

    public bool IsBusy
    {
        get => _isBusy;
        private set => Set(ref _isBusy, value);
    }

    public string StatusText
    {
        get => _statusText;
        private set => Set(ref _statusText, value);
    }

    public Brush StatusBrush
    {
        get => _statusBrush;
        private set => Set(ref _statusBrush, value);
    }

    public string DetailText
    {
        get => _detailText;
        private set => Set(ref _detailText, value);
    }

    public int DelayMs
    {
        get => _delayMs;
        private set
        {
            if (Set(ref _delayMs, value))
            {
                Raise(nameof(DelayText));
            }
        }
    }

    public string DelayText => _delayMs > 0 ? $"delay {_delayMs} ms" : "no delay";

    public void Reset()
    {
        Success = false;
        Stable = false;
        LatencyMs = 0;
        StatusText = "Waiting";
        StatusBrush = IdleBrush;
        DetailText = string.Empty;
    }

    public void SetBusy(bool busy)
    {
        IsBusy = busy;
        MeasureCommand.RaiseCanExecuteChanged();
    }

    public void SetMeasuring()
    {
        StatusText = "Measuring…";
        StatusBrush = BusyBrush;
        DetailText = "playing test tone";
    }

    public void Apply(LatencyMeasurement measurement)
    {
        Success = measurement.Success;
        Stable = measurement.Stable;
        LatencyMs = measurement.LatencyMs;

        if (measurement.Success && !measurement.Stable)
        {
            StatusText = "Unstable";
            StatusBrush = BusyBrush;
            DetailText = $"\u00b1{measurement.SpreadMs:0} ms over {measurement.Samples} tests - retry";
        }
        else if (measurement.Success)
        {
            StatusText = $"{measurement.LatencyMs:0} ms";
            StatusBrush = OkBrush;
            DetailText = measurement.Samples > 1
                ? $"\u00b1{measurement.SpreadMs:0} ms over {measurement.Samples} tests"
                : $"confidence {measurement.Confidence:0.00}";
        }
        else
        {
            StatusText = "Failed";
            StatusBrush = ErrorBrush;
            DetailText = measurement.Error ?? "unknown error";
        }
    }

    public void SetDelay(int delayMs) => DelayMs = delayMs;

    private static Brush Frozen(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }
}

public sealed class CalibrationViewModel : ObservableObject, IDisposable
{
    private readonly FanOutEngine _engine;
    private readonly LatencyMeasurer _measurer = new();
    private CancellationTokenSource? _cts;
    private bool _isRunning;
    private bool _canApply;
    private bool _manual;
    private int _disposed;
    private string _progressText = "Ready when you are.";
    private AudioInputInfo? _selectedInput;

    public CalibrationViewModel(IEnumerable<(string Id, string Name)> targets, FanOutEngine engine)
    {
        _engine = engine;

        var inputs = AudioDeviceCatalog.EnumerateCaptureDevices(out var defaultInput);
        foreach (var input in inputs)
        {
            Inputs.Add(input);
        }

        _selectedInput = Inputs.FirstOrDefault(i => i.Id == defaultInput) ?? Inputs.FirstOrDefault();

        foreach (var (id, name) in targets)
        {
            var target = new CalibrationTarget(id, name, Inputs, MeasureTargetAsync, () => !IsRunning);
            target.SelectedMic = AudioDeviceCatalog.FindCompanionMicrophone(Inputs.ToList(), name) ?? _selectedInput;
            Targets.Add(target);
        }

        StartCommand = new RelayCommand(() => _ = RunAsync(), () => !IsRunning && _selectedInput is not null);
        ApplyCommand = new RelayCommand(Apply, () => CanApply && !IsRunning);
        CancelCommand = new RelayCommand(Cancel, () => IsRunning);
    }

    public ObservableCollection<AudioInputInfo> Inputs { get; } = new();

    public ObservableCollection<CalibrationTarget> Targets { get; } = new();

    public RelayCommand StartCommand { get; }

    public RelayCommand ApplyCommand { get; }

    public RelayCommand CancelCommand { get; }

    public event Action? CloseRequested;

    public AudioInputInfo? SelectedInput
    {
        get => _selectedInput;
        set
        {
            if (Set(ref _selectedInput, value))
            {
                StartCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public bool IsManual
    {
        get => _manual;
        set
        {
            if (!Set(ref _manual, value))
            {
                return;
            }

            Raise(nameof(IsAuto));
            foreach (var target in Targets)
            {
                target.IsManual = value;
            }

            ProgressText = value
                ? "Pick a microphone for each output, then press Measure on each one."
                : "Pick one microphone, then measure all outputs in sequence.";
        }
    }

    public bool IsAuto => !_manual;

    public bool IsRunning
    {
        get => _isRunning;
        private set
        {
            if (!Set(ref _isRunning, value))
            {
                return;
            }

            StartCommand.RaiseCanExecuteChanged();
            ApplyCommand.RaiseCanExecuteChanged();
            CancelCommand.RaiseCanExecuteChanged();
            foreach (var target in Targets)
            {
                target.MeasureCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public bool CanApply
    {
        get => _canApply;
        private set
        {
            if (Set(ref _canApply, value))
            {
                ApplyCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public string ProgressText
    {
        get => _progressText;
        private set => Set(ref _progressText, value);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _cts?.Cancel();
        _cts?.Dispose();
        _cts = null;
    }

    private async Task MeasureTargetAsync(CalibrationTarget target)
    {
        if (Volatile.Read(ref _disposed) != 0 || target.SelectedMic is null || IsRunning)
        {
            return;
        }

        var cts = new CancellationTokenSource();
        _cts = cts;
        IsRunning = true;
        target.SetBusy(true);
        target.Reset();
        target.SetMeasuring();
        ProgressText = $"Measuring {target.Name} with {target.SelectedMic.Name}";

        try
        {
            var measurement = await _measurer.MeasureAsync(target.DeviceId, target.SelectedMic.Id, cts.Token, 3, 8);
            if (Volatile.Read(ref _disposed) == 0 && !cts.IsCancellationRequested)
            {
                target.Apply(measurement);
                RecomputeDelays();
            }
        }
        catch (OperationCanceledException)
        {
            if (Volatile.Read(ref _disposed) == 0)
            {
                target.Reset();
                ProgressText = "Cancelled.";
            }
        }
        catch (Exception ex)
        {
            if (Volatile.Read(ref _disposed) == 0)
            {
                ProgressText = "Measurement failed: " + ex.Message;
            }
        }
        finally
        {
            if (Volatile.Read(ref _disposed) == 0)
            {
                target.SetBusy(false);
                IsRunning = false;
            }
            if (ReferenceEquals(_cts, cts))
            {
                _cts = null;
            }
            cts.Dispose();
        }
    }

    private async Task RunAsync()
    {
        if (Volatile.Read(ref _disposed) != 0 || _selectedInput is null || IsRunning)
        {
            return;
        }

        var cts = new CancellationTokenSource();
        _cts = cts;
        IsRunning = true;
        CanApply = false;

        foreach (var target in Targets)
        {
            target.Reset();
        }

        try
        {
            var index = 0;
            foreach (var target in Targets)
            {
                if (Volatile.Read(ref _disposed) != 0 || cts.IsCancellationRequested)
                {
                    break;
                }

                index++;
                ProgressText = $"Measuring {index} of {Targets.Count}: {target.Name}";
                target.SetMeasuring();

                var measurement = await _measurer.MeasureAsync(target.DeviceId, _selectedInput.Id, cts.Token, 3, 8);
                if (Volatile.Read(ref _disposed) != 0 || cts.IsCancellationRequested)
                {
                    break;
                }

                target.Apply(measurement);
            }

            if (Volatile.Read(ref _disposed) == 0)
            {
                RecomputeDelays();
            }
        }
        catch (OperationCanceledException)
        {
            if (Volatile.Read(ref _disposed) == 0)
            {
                ProgressText = "Cancelled.";
            }
        }
        catch (Exception ex)
        {
            if (Volatile.Read(ref _disposed) == 0)
            {
                ProgressText = "Tuning failed: " + ex.Message;
            }
        }
        finally
        {
            if (Volatile.Read(ref _disposed) == 0)
            {
                IsRunning = false;
            }
            if (ReferenceEquals(_cts, cts))
            {
                _cts = null;
            }
            cts.Dispose();
        }
    }

    private void RecomputeDelays()
    {
        var measured = Targets.Where(t => t.Success && t.Stable).ToList();
        var unstable = Targets.Count(t => t.Success && !t.Stable);

        if (measured.Count >= 2)
        {
            var slowest = measured.Max(t => t.LatencyMs);
            foreach (var target in measured)
            {
                var delay = (int)Math.Round(Math.Clamp(slowest - target.LatencyMs, 0, 500));
                target.SetDelay(delay);
            }

            CanApply = true;
            ProgressText = $"Aligned {measured.Count} outputs. Apply to keep these delays.";
            return;
        }

        CanApply = false;

        if (unstable > 0)
        {
            ProgressText = "Some measurements were unstable (see the ± values). Bring the outputs closer to the microphone and retry.";
        }
        else if (measured.Count == 1)
        {
            ProgressText = "One output measured. Measure at least one more to compute delays.";
        }
        else
        {
            ProgressText = "Nothing measured yet.";
        }
    }

    private void Apply()
    {
        foreach (var target in Targets.Where(t => t.Success && t.Stable))
        {
            _engine.SetSinkDelay(target.DeviceId, target.DelayMs);
        }

        CloseRequested?.Invoke();
    }

    private void Cancel()
    {
        _cts?.Cancel();
        ProgressText = "Cancelled.";
    }
}

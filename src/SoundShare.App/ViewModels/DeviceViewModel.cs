using System.Windows.Media;
using SoundShare.App.Infrastructure;
using SoundShare.Engine.Audio;
using SoundShare.Engine.Models;
using SoundShare.Engine.Spatial;

namespace SoundShare.App.ViewModels;

public sealed record RoleOption(OutputRole Role, string Label)
{
    public override string ToString() => Label;
}

public sealed class DeviceViewModel : ObservableObject
{
    private static readonly Brush AccentBrush = Frozen(0x5E, 0xEA, 0xD4);
    private static readonly Brush WiredBrush = Frozen(0xC7, 0xD2, 0xE1);
    private static readonly Brush IdleBrush = Frozen(0x64, 0x74, 0x8B);
    private static readonly Brush StreamingBrush = Frozen(0x5E, 0xEA, 0xD4);
    private static readonly Brush MutedBrush = Frozen(0xFB, 0xBF, 0x24);
    private static readonly Brush ArmedBrush = Frozen(0x7D, 0xD3, 0xC8);
    private static readonly Brush ErrorBrush = Frozen(0xFB, 0x71, 0x85);

    private readonly FanOutEngine _engine;

    private bool _enabled;
    private double _volume;
    private double _delayMs;
    private bool _muted;
    private OutputRole _role;
    private RoleOption _selectedRoleOption;
    private double _level;
    private string _statusText = "Idle";
    private Brush _statusBrush = IdleBrush;
    private string _bufferText = string.Empty;

    public static IReadOnlyList<RoleOption> RoleOptions { get; } =
        OutputRoleInfo.All.Select(r => new RoleOption(r, OutputRoleInfo.DisplayName(r))).ToList();

    public DeviceViewModel(FanOutEngine engine, AudioEndpointInfo info)
    {
        _engine = engine;
        Info = info;
        _enabled = engine.SinkEnabled(info.Id);
        _volume = engine.SinkVolume(info.Id);
        _delayMs = engine.SinkDelayMs(info.Id);
        _muted = engine.SinkMuted(info.Id);
        _role = engine.SinkRole(info.Id);
        _selectedRoleOption = RoleOptions.FirstOrDefault(o => o.Role == _role) ?? RoleOptions[0];
    }

    public AudioEndpointInfo Info { get; }

    public string Id => Info.Id;

    public string Name => Info.Name;

    public AudioEndpointKind Kind => Info.Kind;

    public string Subtitle => $"{Info.KindLabel} · {Info.SpecLabel}";

    public bool IsBluetooth => Info.IsBluetooth;

    public Brush IconBrush => IsBluetooth ? AccentBrush : WiredBrush;

    public event Action? Edited;

    public event Action<string>? LimitBlocked;

    public bool Enabled
    {
        get => _enabled;
        set
        {
            if (_enabled == value)
            {
                return;
            }

            if (!_engine.TrySetSinkEnabled(Id, value, out var error))
            {
                Raise(nameof(Enabled));
                if (!string.IsNullOrWhiteSpace(error))
                {
                    LimitBlocked?.Invoke(error);
                }
                return;
            }

            _enabled = value;
            Raise(nameof(Enabled));
            Raise(nameof(CanMute));
            if (!value)
            {
                Level = 0;
                SetStatus("Idle", IdleBrush);
                BufferText = string.Empty;
            }
            Edited?.Invoke();
        }
    }

    public double Volume
    {
        get => _volume;
        set
        {
            var clamped = Math.Clamp(value, 0.0, 1.5);
            if (!Set(ref _volume, clamped))
            {
                return;
            }

            _engine.SetSinkVolume(Id, (float)clamped);
            Raise(nameof(VolumeText));
            Edited?.Invoke();
        }
    }

    public double DelayMs
    {
        get => _delayMs;
        set
        {
            var snapped = Math.Clamp(Math.Round(value), 0.0, 500.0);
            if (!Set(ref _delayMs, snapped))
            {
                return;
            }

            _engine.SetSinkDelay(Id, (int)snapped);
            Raise(nameof(DelayText));
            Edited?.Invoke();
        }
    }

    internal void RefreshDelayFromEngine()
    {
        if (Set(ref _delayMs, _engine.SinkDelayMs(Id)))
        {
            Raise(nameof(DelayText));
        }
    }

    public bool Muted
    {
        get => _muted;
        set
        {
            if (!Set(ref _muted, value))
            {
                return;
            }

            _engine.SetSinkMuted(Id, value);
            Raise(nameof(MuteLabel));
            Edited?.Invoke();
        }
    }

    public OutputRole Role
    {
        get => _role;
        set
        {
            var safe = Enum.IsDefined(value) ? value : OutputRole.Mirror;
            if (!Set(ref _role, safe))
            {
                return;
            }

            _engine.SetSinkRole(Id, safe);
            var match = RoleOptions.FirstOrDefault(o => o.Role == safe) ?? RoleOptions[0];
            if (!ReferenceEquals(_selectedRoleOption, match))
            {
                _selectedRoleOption = match;
                Raise(nameof(SelectedRoleOption));
            }
            Raise(nameof(RoleLabel));
            Edited?.Invoke();
        }
    }

    public RoleOption SelectedRoleOption
    {
        get => _selectedRoleOption;
        set
        {
            if (value is null || !Set(ref _selectedRoleOption, value))
            {
                return;
            }

            Role = value.Role;
        }
    }

    public string RoleLabel => OutputRoleInfo.DisplayName(_role);

    public bool CanMute => _enabled;

    public string MuteLabel => _muted ? "Muted" : "Mute";

    public string VolumeText => $"{_volume * 100:0}%";

    public string DelayText => $"{_delayMs:0} ms";

    public double Level
    {
        get => _level;
        private set => Set(ref _level, value);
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

    public string BufferText
    {
        get => _bufferText;
        private set => Set(ref _bufferText, value);
    }

    public void ApplyStats(SinkStats stats, bool engineRunning)
    {
        var shaped = Math.Sqrt(Math.Clamp(stats.Peak, 0.0, 1.0));
        var next = Math.Max(shaped, Level * 0.86);
        Level = next < 0.003 ? 0 : next;

        if (!_enabled)
        {
            SetStatus("Idle", IdleBrush);
            BufferText = string.Empty;
            return;
        }

        if (!engineRunning)
        {
            SetStatus("Armed", ArmedBrush);
            BufferText = string.Empty;
            return;
        }

        switch (stats.State)
        {
            case SinkState.Error:
                SetStatus("Unavailable", ErrorBrush);
                BufferText = string.IsNullOrWhiteSpace(stats.Error) ? string.Empty : Shorten(stats.Error);
                break;
            case SinkState.Streaming:
                if (_muted)
                {
                    SetStatus("Muted", MutedBrush);
                }
                else
                {
                    SetStatus("Streaming", StreamingBrush);
                }
                BufferText = $"{stats.BufferMs:0} ms held";
                break;
            default:
                SetStatus("Starting…", IdleBrush);
                BufferText = string.Empty;
                break;
        }
    }

    private void SetStatus(string text, Brush brush)
    {
        if (_statusText != text)
        {
            StatusText = text;
        }

        if (!ReferenceEquals(_statusBrush, brush))
        {
            StatusBrush = brush;
        }
    }

    private static string Shorten(string text) => text.Length <= 46 ? text : text[..44] + "…";

    private static Brush Frozen(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }
}

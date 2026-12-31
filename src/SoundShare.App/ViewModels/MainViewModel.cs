using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using SoundShare.App.Infrastructure;
using SoundShare.App.Services;
using SoundShare.Engine.Audio;
using SoundShare.Engine.Dsp;
using SoundShare.Engine.Models;
using SoundShare.Engine.Network;
using SoundShare.Engine.Spatial;

namespace SoundShare.App.ViewModels;

public enum AppPage
{
    Outputs,
    Sound,
    Network,
    Telemetry
}

public sealed class MainViewModel : ObservableObject, IDisposable
{
    private readonly FanOutEngine _engine = new();
    private readonly RelayClient _relayClient = new();
    private readonly AppSettings _settings;
    private readonly HashSet<string> _appliedIds = new(StringComparer.OrdinalIgnoreCase);
    private readonly DispatcherTimer _timer;
    private readonly RelayCommand _startStopCommand;
    private readonly RelayCommand _refreshCommand;

    private AudioEndpointInfo? _selectedSource;
    private bool _isRunning;
    private int _refreshPending;
    private bool _settingsDirty;
    private DateTime _lastSave = DateTime.MinValue;
    private double _captureLevel;
    private string? _errorText;
    private string _activeOutputsText = "0";
    private string _bufferText = "—";
    private string _driftText = "—";
    private string _underrunsText = "0";
    private string _deviceCountText = "0";
    private int _disposed;
    private bool _followDefault;
    private bool _refreshingSources;
    private bool _clickSync;
    private bool _muteSource;
    private AudioEndpointInfo? _primaryVirtual;
    private bool _hasDriver;
    private readonly RelayCommand _virtualActionCommand;
    private readonly RelayCommand _autoTuneCommand;
    private readonly RelayCommand _openSpatialStudioCommand;
    private readonly RelayCommand _openRoomMapCommand;
    private readonly RelayCommand _selectFlatCommand;
    private readonly RelayCommand _selectMusicCommand;
    private readonly RelayCommand _selectMovieCommand;
    private readonly RelayCommand _selectGameCommand;
    private readonly RelayCommand _selectVoiceNightCommand;
    private readonly RelayCommand _selectStereoRoomCommand;
    private readonly RelayCommand _selectVirtual51Command;
    private readonly RelayCommand _selectVirtual71Command;
    private readonly RelayCommand _selectVirtual714Command;
    private readonly RelayCommand _toggleNetworkStreamCommand;
    private readonly RelayCommand _toggleRelayServerCommand;
    private readonly RelayCommand _copyRelayUrlCommand;
    private readonly RelayCommand _generateRelayPasswordCommand;
    private readonly RelayCommand _setRelayHostModeCommand;
    private readonly RelayCommand _setRelayClientModeCommand;
    private readonly RelayCommand _toggleRelayClientCommand;
    private readonly RelayCommand _showOutputsPageCommand;
    private readonly RelayCommand _showSoundPageCommand;
    private readonly RelayCommand _showNetworkPageCommand;
    private readonly RelayCommand _showTelemetryPageCommand;

    private AppPage _selectedPage = AppPage.Outputs;
    private long _totalUnderruns;
    private bool _dspEnabled = true;
    private AudioProfile _selectedProfile = AudioProfile.Flat;
    private double _bassDb;
    private double _dialogueDb;
    private double _trebleDb;
    private double _stereoWidth = 1.0;
    private bool _nightMode;
    private bool _applyingProfile;
    private bool _spatialEnabled;
    private SpatialMode _selectedSpatialMode = SpatialMode.Virtual714;
    private double _roomSize = 0.35;
    private string _networkHost = "127.0.0.1";
    private string _networkPort = "48100";
    private bool _networkStreaming;
    private string _networkStatusText = "Idle";
    private string _relayPort = "48200";
    private string _relayPin = string.Empty;
    private bool _relayRunning;
    private string _relayUrl = string.Empty;
    private string _relayStatusText = "Off — start to connect phones or client PCs";
    private string _relayClientsText = "0 clients";
    private bool _isRelayClientMode;
    private string _clientHost = string.Empty;
    private string _clientPort = "48200";
    private string _clientPassword = string.Empty;
    private bool _clientFanOutBluetooth;
    private bool _clientRunning;
    private string _clientStatusText = "Enter host IP/URL and server password";

    public MainViewModel()
    {
        _settings = AppSettings.Load();
        _engine.DevicesChanged += OnEngineDevicesChanged;
        _engine.Stopped += OnEngineStopped;

        _startStopCommand = new RelayCommand(ToggleStart);
        _refreshCommand = new RelayCommand(ReloadDevices);
        _virtualActionCommand = new RelayCommand(HandleVirtualAction);
        _autoTuneCommand = new RelayCommand(OpenAutoTune);
        _openSpatialStudioCommand = new RelayCommand(OpenSpatialStudio);
        _openRoomMapCommand = new RelayCommand(OpenRoomMap);
        _selectFlatCommand = new RelayCommand(() => ApplyProfile(AudioProfile.Flat));
        _selectMusicCommand = new RelayCommand(() => ApplyProfile(AudioProfile.Music));
        _selectMovieCommand = new RelayCommand(() => ApplyProfile(AudioProfile.Movie));
        _selectGameCommand = new RelayCommand(() => ApplyProfile(AudioProfile.Game));
        _selectVoiceNightCommand = new RelayCommand(() => ApplyProfile(AudioProfile.VoiceNight));
        _selectStereoRoomCommand = new RelayCommand(() => ApplySpatialMode(SpatialMode.StereoRoom));
        _selectVirtual51Command = new RelayCommand(() => ApplySpatialMode(SpatialMode.Virtual51));
        _selectVirtual71Command = new RelayCommand(() => ApplySpatialMode(SpatialMode.Virtual71));
        _selectVirtual714Command = new RelayCommand(() => ApplySpatialMode(SpatialMode.Virtual714));
        _toggleNetworkStreamCommand = new RelayCommand(ToggleNetworkStream);
        _toggleRelayServerCommand = new RelayCommand(ToggleRelayServer);
        _copyRelayUrlCommand = new RelayCommand(CopyRelayUrl, () => _relayRunning && !string.IsNullOrEmpty(_relayUrl));
        _generateRelayPasswordCommand = new RelayCommand(GenerateRelayPassword, () => !_relayRunning);
        _setRelayHostModeCommand = new RelayCommand(() => IsRelayClientMode = false);
        _setRelayClientModeCommand = new RelayCommand(() => IsRelayClientMode = true);
        _toggleRelayClientCommand = new RelayCommand(ToggleRelayClient);
        _showOutputsPageCommand = new RelayCommand(() => NavigateTo(AppPage.Outputs));
        _showSoundPageCommand = new RelayCommand(() => NavigateTo(AppPage.Sound));
        _showNetworkPageCommand = new RelayCommand(() => NavigateTo(AppPage.Network));
        _showTelemetryPageCommand = new RelayCommand(() => NavigateTo(AppPage.Telemetry));
        _followDefault = _settings.FollowDefault;
        _muteSource = _settings.MuteSource;
        _engine.MuteSource = _muteSource;

        var net = _settings.Network ?? new NetworkStreamSettings();
        _networkHost = string.IsNullOrWhiteSpace(net.Host) ? "127.0.0.1" : net.Host;
        _networkPort = (net.Port is >= 1 and <= 65535 ? net.Port : 48100).ToString();

        var relay = _settings.Relay ?? new RelayServerSettings();
        _relayPort = (relay.Port is >= 1 and <= 65535 ? relay.Port : 48200).ToString();
        var savedPassword = !string.IsNullOrWhiteSpace(relay.Password) ? relay.Password : relay.Pin;
        _relayPin = !string.IsNullOrWhiteSpace(savedPassword) && savedPassword.Trim().Length >= RelayServer.MinPasswordLength
            ? savedPassword.Trim()
            : RelayServer.GeneratePassword(8);
        _clientHost = relay.LastConnectHost ?? string.Empty;
        _clientPort = (relay.LastConnectPort is >= 1 and <= 65535 ? relay.LastConnectPort : 48200).ToString();
        _clientFanOutBluetooth = relay.FanOutBluetoothOnClient;

        LoadDspSettings();
        LoadSpatialSettings();
        RestorePendingVolumes();
        ApplySavedSettings();
        ReloadDevices();

        _timer = new DispatcherTimer(DispatcherPriority.Render)
        {
            Interval = TimeSpan.FromMilliseconds(50)
        };
        _timer.Tick += OnTick;
        _timer.Start();
    }

    public ObservableCollection<AudioEndpointInfo> Sources { get; } = new();

    public ObservableCollection<DeviceViewModel> Devices { get; } = new();

    public ObservableCollection<ConnectedClientViewModel> ConnectedClients { get; } = new();

    public RelayCommand ShowOutputsPageCommand => _showOutputsPageCommand;

    public RelayCommand ShowSoundPageCommand => _showSoundPageCommand;

    public RelayCommand ShowNetworkPageCommand => _showNetworkPageCommand;

    public RelayCommand ShowTelemetryPageCommand => _showTelemetryPageCommand;

    public AppPage SelectedPage
    {
        get => _selectedPage;
        set
        {
            if (!Set(ref _selectedPage, value))
            {
                return;
            }

            Raise(nameof(IsOutputsPage));
            Raise(nameof(IsSoundPage));
            Raise(nameof(IsNetworkPage));
            Raise(nameof(IsTelemetryPage));
        }
    }

    public bool IsOutputsPage => _selectedPage == AppPage.Outputs;

    public bool IsSoundPage => _selectedPage == AppPage.Sound;

    public bool IsNetworkPage => _selectedPage == AppPage.Network;

    public bool IsTelemetryPage => _selectedPage == AppPage.Telemetry;

    public void NavigateTo(AppPage page) => SelectedPage = page;

    public bool HasConnectedClients => ConnectedClients.Count > 0;

    public bool NoConnectedClients => ConnectedClients.Count == 0;

    public string ConnectedClientsBadgeText => ConnectedClients.Count.ToString();

    public string ConnectedClientsSubtitle => !_relayRunning
        ? "Start the Relay Server to accept Wi-Fi phones, tablets, or PCs."
        : ConnectedClients.Count == 0
            ? "Waiting for guests to open the link and enter the password."
            : $"{ConnectedClients.Count} device{(ConnectedClients.Count == 1 ? "" : "s")} connected & synced.";

    public string ServerStatusBadgeText => _relayRunning ? "LIVE" : _clientRunning ? "JOINED" : "OFF";

    public Brush ServerStatusBadgeBrush => _relayRunning ? AccentBrush : _clientRunning ? AccentBrush2 : HintBrush;

    public string OutputsNavBadgeText => _engine.EnabledBluetoothCount > 0
        ? $"BT {_engine.EnabledBluetoothCount}/{FanOutEngine.MaxDirectBluetoothOutputs}"
        : _activeOutputsText;

    public string SoundNavBadgeText => _spatialEnabled
        ? SpatialBadgeText
        : _dspEnabled
            ? ProfileBadgeText
            : "OFF";

    public string TopStatusText
    {
        get
        {
            if (_isRunning)
            {
                return _relayRunning
                    ? $"Live · {_activeOutputsText} out · {ConnectedClients.Count} Wi-Fi"
                    : $"Live · {_activeOutputsText} output{(_activeOutputsText == "1" ? "" : "s")}";
            }

            if (_clientRunning)
            {
                return "Client connected";
            }

            return _relayRunning ? $"Relay ready · {ConnectedClients.Count} Wi-Fi" : "Ready";
        }
    }

    public Brush TopStatusBrush => _isRunning || _clientRunning
        ? AccentBrush
        : _relayRunning
            ? AccentBrush2
            : HintBrush;

    public string SystemNavBadgeText => _totalUnderruns > 0
        ? $"{_totalUnderruns}!"
        : _isRunning
            ? _bufferText
            : "OK";

    public Brush SystemNavBadgeBrush => _totalUnderruns > 0 ? WarnBrush : HintBrush;

    public static Brush AccentBrush2 { get; } = Frozen(0x38, 0xBD, 0xF8);

    public RelayCommand StartStopCommand => _startStopCommand;

    public RelayCommand RefreshCommand => _refreshCommand;

    public RelayCommand VirtualActionCommand => _virtualActionCommand;

    public RelayCommand AutoTuneCommand => _autoTuneCommand;

    public RelayCommand OpenSpatialStudioCommand => _openSpatialStudioCommand;

    public RelayCommand OpenRoomMapCommand => _openRoomMapCommand;

    public RelayCommand SelectFlatCommand => _selectFlatCommand;

    public RelayCommand SelectMusicCommand => _selectMusicCommand;

    public RelayCommand SelectMovieCommand => _selectMovieCommand;

    public RelayCommand SelectGameCommand => _selectGameCommand;

    public RelayCommand SelectVoiceNightCommand => _selectVoiceNightCommand;

    public RelayCommand SelectStereoRoomCommand => _selectStereoRoomCommand;

    public RelayCommand SelectVirtual51Command => _selectVirtual51Command;

    public RelayCommand SelectVirtual71Command => _selectVirtual71Command;

    public RelayCommand SelectVirtual714Command => _selectVirtual714Command;

    public RelayCommand ToggleNetworkStreamCommand => _toggleNetworkStreamCommand;

    public RelayCommand ToggleRelayServerCommand => _toggleRelayServerCommand;

    public RelayCommand CopyRelayUrlCommand => _copyRelayUrlCommand;

    public RelayCommand GenerateRelayPasswordCommand => _generateRelayPasswordCommand;

    public RelayCommand SetRelayHostModeCommand => _setRelayHostModeCommand;

    public RelayCommand SetRelayClientModeCommand => _setRelayClientModeCommand;

    public RelayCommand ToggleRelayClientCommand => _toggleRelayClientCommand;

    public bool IsRelayClientMode
    {
        get => _isRelayClientMode;
        set
        {
            if (!Set(ref _isRelayClientMode, value))
            {
                return;
            }

            Raise(nameof(IsRelayHostMode));
        }
    }

    public bool IsRelayHostMode => !_isRelayClientMode;

    public string ClientHost
    {
        get => _clientHost;
        set
        {
            if (Set(ref _clientHost, value))
            {
                MarkDirty();
            }
        }
    }

    public string ClientPort
    {
        get => _clientPort;
        set
        {
            if (Set(ref _clientPort, value))
            {
                MarkDirty();
            }
        }
    }

    public string ClientPassword
    {
        get => _clientPassword;
        set => Set(ref _clientPassword, value);
    }

    public bool ClientFanOutBluetooth
    {
        get => _clientFanOutBluetooth;
        set
        {
            if (Set(ref _clientFanOutBluetooth, value))
            {
                MarkDirty();
            }
        }
    }

    public bool ClientRunning
    {
        get => _clientRunning;
        private set
        {
            if (Set(ref _clientRunning, value))
            {
                Raise(nameof(ClientCanEdit));
                Raise(nameof(ClientButtonLabel));
                Raise(nameof(ServerStatusBadgeText));
                Raise(nameof(ServerStatusBadgeBrush));
                Raise(nameof(TopStatusText));
                Raise(nameof(TopStatusBrush));
            }
        }
    }

    public bool ClientCanEdit => !_clientRunning;

    public string ClientButtonLabel => _clientRunning ? "Disconnect" : "Connect & Play";

    public string ClientStatusText
    {
        get => _clientStatusText;
        private set => Set(ref _clientStatusText, value);
    }

    public string RelayPort
    {
        get => _relayPort;
        set
        {
            if (Set(ref _relayPort, value))
            {
                MarkDirty();
            }
        }
    }

    public string RelayPin
    {
        get => _relayPin;
        set
        {
            if (Set(ref _relayPin, value))
            {
                Raise(nameof(RelayPasswordHintText));
                Raise(nameof(RelayPasswordHintBrush));
                MarkDirty();
            }
        }
    }

    public string RelayPasswordHintText
    {
        get
        {
            if (_relayRunning)
            {
                return "Stop server to change the password.";
            }

            var len = (_relayPin ?? string.Empty).Trim().Length;
            if (len < RelayServer.MinPasswordLength)
            {
                return $"Need at least {RelayServer.MinPasswordLength} characters — type your own or click New.";
            }

            if (len > RelayServer.MaxPasswordLength)
            {
                return $"Password must be {RelayServer.MaxPasswordLength} characters or fewer.";
            }

            return "Ready — guests must enter this password to stream audio.";
        }
    }

    public Brush RelayPasswordHintBrush
    {
        get
        {
            if (_relayRunning)
            {
                return HintBrush;
            }

            var len = (_relayPin ?? string.Empty).Trim().Length;
            return len < RelayServer.MinPasswordLength || len > RelayServer.MaxPasswordLength
                ? WarnBrush
                : HintBrush;
        }
    }

    public bool RelayRunning
    {
        get => _relayRunning;
        private set
        {
            if (Set(ref _relayRunning, value))
            {
                Raise(nameof(RelayCanEdit));
                Raise(nameof(RelayButtonLabel));
                Raise(nameof(RelayPasswordHintText));
                Raise(nameof(RelayPasswordHintBrush));
                _copyRelayUrlCommand.RaiseCanExecuteChanged();
                _generateRelayPasswordCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public bool RelayCanEdit => !_relayRunning;

    public string RelayButtonLabel => _relayRunning ? "Stop server" : "Start Relay Server";

    public string RelayUrl
    {
        get => _relayUrl;
        private set
        {
            if (Set(ref _relayUrl, value))
            {
                _copyRelayUrlCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public string RelayStatusText
    {
        get => _relayStatusText;
        private set => Set(ref _relayStatusText, value);
    }

    public string RelayClientsText
    {
        get => _relayClientsText;
        private set => Set(ref _relayClientsText, value);
    }

    public string BluetoothBadgeText =>
        $"BT {_engine.EnabledBluetoothCount} / {FanOutEngine.MaxDirectBluetoothOutputs}";

    public Brush BluetoothBadgeBrush
    {
        get
        {
            var bt = _engine.EnabledBluetoothCount;
            return bt >= FanOutEngine.MaxDirectBluetoothOutputs
                ? ErrorBrush
                : bt == FanOutEngine.MaxDirectBluetoothOutputs - 1
                    ? WarnBrush
                    : HintBrush;
        }
    }

    public string NetworkHost
    {
        get => _networkHost;
        set
        {
            if (Set(ref _networkHost, value))
            {
                MarkDirty();
            }
        }
    }

    public string NetworkPort
    {
        get => _networkPort;
        set
        {
            if (Set(ref _networkPort, value))
            {
                MarkDirty();
            }
        }
    }

    public bool NetworkStreaming
    {
        get => _networkStreaming;
        private set
        {
            if (Set(ref _networkStreaming, value))
            {
                Raise(nameof(NetworkButtonLabel));
                Raise(nameof(NetworkCanEdit));
            }
        }
    }

    public bool NetworkCanEdit => !_networkStreaming;

    public string NetworkButtonLabel => _networkStreaming ? "Stop stream" : "Stream";

    public string NetworkStatusText
    {
        get => _networkStatusText;
        private set => Set(ref _networkStatusText, value);
    }

    public bool SpatialEnabled
    {
        get => _spatialEnabled;
        set
        {
            if (!Set(ref _spatialEnabled, value))
            {
                return;
            }

            PushSpatialSettings();
        }
    }

    public SpatialMode SelectedSpatialMode
    {
        get => _selectedSpatialMode;
        private set
        {
            if (!Set(ref _selectedSpatialMode, value))
            {
                return;
            }

            RaiseSpatialFlags();
        }
    }

    public bool IsStereoRoomMode => _selectedSpatialMode == SpatialMode.StereoRoom;

    public bool IsVirtual51Mode => _selectedSpatialMode == SpatialMode.Virtual51;

    public bool IsVirtual71Mode => _selectedSpatialMode == SpatialMode.Virtual71;

    public bool IsVirtual714Mode => _selectedSpatialMode == SpatialMode.Virtual714;

    public double RoomSize
    {
        get => _roomSize;
        set
        {
            var clamped = Math.Clamp(Math.Round(value * 20.0) / 20.0, SpatialSettings.MinRoomSize, SpatialSettings.MaxRoomSize);
            if (!Set(ref _roomSize, clamped))
            {
                return;
            }

            Raise(nameof(RoomSizeText));
            PushSpatialSettings();
        }
    }

    public string RoomSizeText => $"{_roomSize * 100:0}%";

    public string SpatialBadgeText => !_spatialEnabled
        ? "OFF"
        : _selectedSpatialMode switch
        {
            SpatialMode.StereoRoom => "2.0 ROOM",
            SpatialMode.Virtual51 => "5.1",
            SpatialMode.Virtual71 => "7.1",
            SpatialMode.Virtual714 => "7.1.4",
            _ => "OFF"
        };

    public string SpatialSummaryText => _selectedSpatialMode switch
    {
        SpatialMode.StereoRoom => "2 virtual speakers with room externalization.",
        SpatialMode.Virtual51 => "5 virtual speakers (front + center + surrounds).",
        SpatialMode.Virtual71 => "7 virtual speakers (front + side + rear surrounds).",
        SpatialMode.Virtual714 => "11 virtual speakers (7.1 ear level + 4 overhead heights).",
        _ => "Binaural spatializer disabled."
    };

    public bool DspEnabled
    {
        get => _dspEnabled;
        set
        {
            if (!Set(ref _dspEnabled, value))
            {
                return;
            }

            PushDspSettings();
        }
    }

    public AudioProfile SelectedProfile
    {
        get => _selectedProfile;
        private set
        {
            if (!Set(ref _selectedProfile, value))
            {
                return;
            }

            RaiseProfileFlags();
        }
    }

    public bool IsFlatProfile => _selectedProfile == AudioProfile.Flat;

    public bool IsMusicProfile => _selectedProfile == AudioProfile.Music;

    public bool IsMovieProfile => _selectedProfile == AudioProfile.Movie;

    public bool IsGameProfile => _selectedProfile == AudioProfile.Game;

    public bool IsVoiceNightProfile => _selectedProfile == AudioProfile.VoiceNight;

    public bool IsCustomProfile => _selectedProfile == AudioProfile.Custom;

    public double BassDb
    {
        get => _bassDb;
        set
        {
            var clamped = Math.Clamp(Math.Round(value * 2.0) / 2.0, DspSettings.MinToneDb, DspSettings.MaxToneDb);
            if (!Set(ref _bassDb, clamped))
            {
                return;
            }

            Raise(nameof(BassText));
            if (!_applyingProfile)
            {
                SelectedProfile = AudioProfile.Custom;
                PushDspSettings();
            }
        }
    }

    public double DialogueDb
    {
        get => _dialogueDb;
        set
        {
            var clamped = Math.Clamp(Math.Round(value * 2.0) / 2.0, DspSettings.MinDialogueDb, DspSettings.MaxDialogueDb);
            if (!Set(ref _dialogueDb, clamped))
            {
                return;
            }

            Raise(nameof(DialogueText));
            if (!_applyingProfile)
            {
                SelectedProfile = AudioProfile.Custom;
                PushDspSettings();
            }
        }
    }

    public double TrebleDb
    {
        get => _trebleDb;
        set
        {
            var clamped = Math.Clamp(Math.Round(value * 2.0) / 2.0, DspSettings.MinToneDb, DspSettings.MaxToneDb);
            if (!Set(ref _trebleDb, clamped))
            {
                return;
            }

            Raise(nameof(TrebleText));
            if (!_applyingProfile)
            {
                SelectedProfile = AudioProfile.Custom;
                PushDspSettings();
            }
        }
    }

    public double StereoWidth
    {
        get => _stereoWidth;
        set
        {
            var clamped = Math.Clamp(Math.Round(value * 20.0) / 20.0, DspSettings.MinStereoWidth, DspSettings.MaxStereoWidth);
            if (!Set(ref _stereoWidth, clamped))
            {
                return;
            }

            Raise(nameof(StereoWidthText));
            if (!_applyingProfile)
            {
                SelectedProfile = AudioProfile.Custom;
                PushDspSettings();
            }
        }
    }

    public bool NightMode
    {
        get => _nightMode;
        set
        {
            if (!Set(ref _nightMode, value))
            {
                return;
            }

            if (!_applyingProfile)
            {
                SelectedProfile = AudioProfile.Custom;
                PushDspSettings();
            }
        }
    }

    public string BassText => FormatDb(_bassDb);

    public string DialogueText => FormatDb(_dialogueDb);

    public string TrebleText => FormatDb(_trebleDb);

    public string StereoWidthText => $"{_stereoWidth * 100:0}%";

    public string ProfileBadgeText => !_dspEnabled
        ? "BYPASSED"
        : _selectedProfile switch
        {
            AudioProfile.VoiceNight => "NIGHT",
            _ => _selectedProfile.ToString().ToUpperInvariant()
        };

    public bool FollowDefault
    {
        get => _followDefault;
        set
        {
            if (!Set(ref _followDefault, value))
            {
                return;
            }

            _settings.FollowDefault = value;
            MarkDirty();

            if (!value)
            {
                return;
            }

            var target = Sources.FirstOrDefault(s =>
                string.Equals(s.Id, _engine.DefaultDeviceId, StringComparison.OrdinalIgnoreCase));
            if (target is not null)
            {
                SelectedSource = target;
            }
        }
    }

    public bool HasVirtualDevice => _primaryVirtual is not null;

    public bool HasSoundShareDriver => _hasDriver;

    public string VirtualDeviceName => _primaryVirtual?.Name ?? "No virtual device detected";

    public string VirtualStatusText => _hasDriver
        ? "DRIVER READY"
        : _primaryVirtual is not null ? "COMPATIBLE DEVICE" : "NOT INSTALLED";

    public Brush VirtualStatusBrush => _hasDriver
        ? AccentBrush
        : _primaryVirtual is not null ? WarnBrush : HintBrush;

    public string VirtualHint => _hasDriver
        ? "Apps can play to this speaker; SoundShare copies it to every armed output."
        : _primaryVirtual is not null
            ? $"Using {_primaryVirtual.Name} as the virtual endpoint."
            : "Install the SoundShare driver to get a dedicated speaker that every app can select.";

    public string VirtualActionLabel => _primaryVirtual is not null ? "Use & set as default" : "Driver setup";

    public AudioEndpointInfo? SelectedSource
    {
        get => _selectedSource;
        set
        {
            if (_refreshingSources || (value is null && _selectedSource is not null))
            {
                return;
            }

            if (ReferenceEquals(_selectedSource, value))
            {
                return;
            }

            var changed = !string.Equals(_selectedSource?.Id, value?.Id, StringComparison.OrdinalIgnoreCase);
            _selectedSource = value;
            Raise(nameof(SelectedSource));
            Raise(nameof(SourceSpecText));

            if (!changed)
            {
                return;
            }

            _settings.SourceId = value?.Id;
            MarkDirty();
            RebuildDevices();

            if (_followDefault && !string.Equals(value?.Id, _engine.DefaultDeviceId, StringComparison.OrdinalIgnoreCase))
            {
                FollowDefault = false;
            }

            if (!_isRunning)
            {
                return;
            }

            if (value is null)
            {
                Stop();
                return;
            }

            try
            {
                _engine.Start(value.Id);
                ErrorText = null;
            }
            catch (Exception ex)
            {
                ErrorText = "Could not switch source: " + ex.Message;
            }
        }
    }

    public bool IsRunning
    {
        get => _isRunning;
        private set
        {
            if (!Set(ref _isRunning, value))
            {
                return;
            }

            Raise(nameof(StartLabel));
            Raise(nameof(StartGlyph));
            Raise(nameof(SourceSpecText));
            Raise(nameof(CanClickSync));
            Raise(nameof(FeedbackText));
        }
    }

    public bool ClickSync
    {
        get => _clickSync;
        set
        {
            if (!Set(ref _clickSync, value))
            {
                return;
            }

            _engine.SetClickSync(value);
        }
    }

    public bool CanClickSync => _isRunning;

    public bool MuteSource
    {
        get => _muteSource;
        set
        {
            if (!Set(ref _muteSource, value))
            {
                return;
            }

            _engine.MuteSource = value;
            _settings.MuteSource = value;
            MarkDirty();
        }
    }

    public static Brush ErrorBrush { get; } = Frozen(0xFB, 0x71, 0x85);

    public static Brush HintBrush { get; } = Frozen(0x94, 0xA3, 0xB8);

    public static Brush AccentBrush { get; } = Frozen(0x5E, 0xEA, 0xD4);

    public static Brush WarnBrush { get; } = Frozen(0xFB, 0xBF, 0x24);

    private static Brush Frozen(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    public string StartLabel => _isRunning ? "Stop sharing" : "Start sharing";

    public string StartGlyph => _isRunning ? "■" : "▶";

    public double CaptureLevel
    {
        get => _captureLevel;
        private set => Set(ref _captureLevel, value);
    }

    public string? ErrorText
    {
        get => _errorText;
        private set
        {
            if (Set(ref _errorText, value))
            {
                Raise(nameof(HasError));
                Raise(nameof(FeedbackText));
                Raise(nameof(FeedbackBrush));
            }
        }
    }

    public bool HasError => !string.IsNullOrEmpty(_errorText);

    public string FeedbackText => HasError
        ? _errorText!
        : _isRunning
            ? "Audio keeps playing on the source. Every enabled output receives a synced copy."
            : "Pick the device whose audio you want to share, arm the outputs, then start.";

    public Brush FeedbackBrush => HasError ? ErrorBrush : HintBrush;

    public string ActiveOutputsText
    {
        get => _activeOutputsText;
        private set => Set(ref _activeOutputsText, value);
    }

    public string BufferText
    {
        get => _bufferText;
        private set => Set(ref _bufferText, value);
    }

    public string DriftText
    {
        get => _driftText;
        private set => Set(ref _driftText, value);
    }

    public string UnderrunsText
    {
        get => _underrunsText;
        private set => Set(ref _underrunsText, value);
    }

    public string DeviceCountText
    {
        get => _deviceCountText;
        private set => Set(ref _deviceCountText, value);
    }

    public string SourceSpecText
    {
        get
        {
            if (_isRunning)
            {
                var stats = _engine.GetEngineStats();
                if (stats.SampleRate > 0)
                {
                    return $"{stats.SampleRate / 1000.0:0.#} kHz · {stats.Channels} ch · loopback";
                }
            }

            return _selectedSource?.SpecLabel ?? "No capture device";
        }
    }

    public bool IsEmpty => Devices.Count == 0;

    public bool DemoMode { get; private set; }

    public void ArmDemo()
    {
        DemoMode = true;
        foreach (var vm in Devices)
        {
            vm.Enabled = true;
            vm.Muted = true;
            vm.Volume = 0.8;
        }

        if (!_isRunning)
        {
            ToggleStart();
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _timer.Stop();
        Persist();
        _relayClient.Dispose();
        _engine.DevicesChanged -= OnEngineDevicesChanged;
        _engine.Stopped -= OnEngineStopped;
        _engine.Dispose();
        ClearRaisedVolumes();
    }

    private void ToggleStart()
    {
        if (_isRunning)
        {
            Stop();
            return;
        }

        if (_clientRunning)
        {
            ErrorText = "Disconnect the Relay Client before starting host capture (prevents echo feedback).";
            return;
        }

        if (_selectedSource is null)
        {
            ErrorText = "Select a capture source first.";
            return;
        }

        try
        {
            _engine.Start(_selectedSource.Id);
            TrackRaisedVolumes();
            ErrorText = null;
            IsRunning = true;
            Raise(nameof(FeedbackText));
        }
        catch (Exception ex)
        {
            ErrorText = "Could not start capture: " + ex.Message;
            IsRunning = false;
        }
    }

    private void Stop()
    {
        _engine.Stop();
        ClearRaisedVolumes();
        IsRunning = false;
        ClickSync = false;
        ErrorText = null;
        Raise(nameof(FeedbackText));
    }

    private void ReloadDevices()
    {
        var preferred = _selectedSource?.Id ?? _settings.SourceId;
        _engine.RefreshDevices();
        ApplySavedSettings();
        RefreshSources(preferred);
    }

    private void ApplySavedSettings()
    {
        foreach (var device in _engine.Devices)
        {
            if (!_appliedIds.Add(device.Id))
            {
                continue;
            }

            if (!_settings.Devices.TryGetValue(device.Id, out var saved))
            {
                continue;
            }

            _engine.SetSinkVolume(device.Id, (float)saved.Volume);
            _engine.SetSinkDelay(device.Id, saved.DelayMs);
            _engine.SetSinkMuted(device.Id, saved.Muted);
            _engine.SetSinkRole(device.Id, OutputRoleInfo.ParseOrDefault(saved.Role));
            if (_settings.RoomNodes.TryGetValue($"local:{device.Id}", out var roomSaved))
            {
                _engine.SetSinkRoomPosition(device.Id, roomSaved.X, roomSaved.Y, roomSaved.Z);
            }
            _engine.SetSinkEnabled(device.Id, saved.Enabled);
        }
    }

    private void RefreshSources(string? preferredSourceId)
    {
        _refreshingSources = true;
        try
        {
            RefreshSourcesCore(preferredSourceId);
        }
        finally
        {
            _refreshingSources = false;
        }
    }

    private void RefreshSourcesCore(string? preferredSourceId)
    {
        var previous = preferredSourceId ?? _selectedSource?.Id;

        Sources.Clear();
        foreach (var device in _engine.Devices)
        {
            Sources.Add(device);
        }

        AudioEndpointInfo? pick = null;
        if (_followDefault)
        {
            pick = Sources.FirstOrDefault(s => string.Equals(s.Id, _engine.DefaultDeviceId, StringComparison.OrdinalIgnoreCase));
        }

        if (pick is null && previous is not null)
        {
            pick = Sources.FirstOrDefault(s => string.Equals(s.Id, previous, StringComparison.OrdinalIgnoreCase));
        }

        pick ??= Sources.FirstOrDefault(s => string.Equals(s.Id, _engine.DefaultDeviceId, StringComparison.OrdinalIgnoreCase));
        pick ??= Sources.FirstOrDefault();

        _selectedSource = pick;
        Raise(nameof(SelectedSource));
        Raise(nameof(SourceSpecText));

        if (pick is not null && pick.Id != _settings.SourceId)
        {
            _settings.SourceId = pick.Id;
            MarkDirty();
        }

        RebuildDevices();
    }

    private void RebuildDevices()
    {
        var sourceId = _selectedSource?.Id;
        var desired = _engine.Devices
            .Where(d => !string.Equals(d.Id, sourceId, StringComparison.OrdinalIgnoreCase))
            .ToList();
        var desiredIds = new HashSet<string>(desired.Select(d => d.Id), StringComparer.OrdinalIgnoreCase);

        for (var i = Devices.Count - 1; i >= 0; i--)
        {
            if (!desiredIds.Contains(Devices[i].Id))
            {
                Devices[i].Edited -= OnDeviceEdited;
                Devices[i].LimitBlocked -= OnDeviceLimitBlocked;
                Devices.RemoveAt(i);
            }
        }

        var existingById = Devices.ToDictionary(d => d.Id, StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < desired.Count; i++)
        {
            var info = desired[i];
            if (existingById.TryGetValue(info.Id, out var existing))
            {
                var currentIndex = Devices.IndexOf(existing);
                if (currentIndex != i && currentIndex >= 0)
                {
                    Devices.Move(currentIndex, i);
                }
            }
            else
            {
                var vm = new DeviceViewModel(_engine, info);
                vm.Edited += OnDeviceEdited;
                vm.LimitBlocked += OnDeviceLimitBlocked;
                Devices.Insert(i, vm);
            }
        }

        DeviceCountText = Devices.Count.ToString();
        Raise(nameof(IsEmpty));
        Raise(nameof(RoleSummaryText));
        Raise(nameof(BluetoothBadgeText));
        Raise(nameof(BluetoothBadgeBrush));
        RefreshVirtualState();
    }

    private void RefreshVirtualState()
    {
        var candidates = _engine.Devices.Where(VirtualOutputs.IsCompatible).ToList();
        _primaryVirtual = candidates.FirstOrDefault(VirtualOutputs.IsOurs) ?? candidates.FirstOrDefault();
        _hasDriver = candidates.Any(VirtualOutputs.IsOurs);

        Raise(nameof(HasVirtualDevice));
        Raise(nameof(HasSoundShareDriver));
        Raise(nameof(VirtualDeviceName));
        Raise(nameof(VirtualHint));
        Raise(nameof(VirtualStatusText));
        Raise(nameof(VirtualStatusBrush));
        Raise(nameof(VirtualActionLabel));
    }

    private void OpenAutoTune()
    {
        var targets = Devices.Where(d => d.Enabled).Select(d => (d.Id, d.Name)).ToList();
        if (targets.Count < 2)
        {
            ErrorText = "Arm at least two outputs before auto-tuning.";
            return;
        }

        var wasRunning = _isRunning;
        if (wasRunning)
        {
            Stop();
        }

        var window = new CalibrationWindow(targets, _engine)
        {
            Owner = Application.Current?.MainWindow
        };
        window.ShowDialog();

        ReloadDevices();

        if (wasRunning)
        {
            ToggleStart();
        }
    }

    private void OpenSpatialStudio()
    {
        var window = new SpatialSandboxWindow
        {
            Owner = Application.Current?.MainWindow
        };
        window.ShowDialog();
    }

    private void OpenRoomMap()
    {
        if (Application.Current?.Windows.OfType<RoomCalibrationWindow>().FirstOrDefault() is { } existing)
        {
            existing.Activate();
            return;
        }

        var window = new RoomCalibrationWindow(_engine, _settings, OnRoomDspOptimized, RefreshRoomClickDelays)
        {
            Owner = Application.Current?.MainWindow
        };
        window.Show();
    }

    private void RefreshRoomClickDelays()
    {
        foreach (var device in Devices)
        {
            device.RefreshDelayFromEngine();
        }
    }

    private void OnRoomDspOptimized(DspSettings updated)
    {
        _applyingProfile = true;
        try
        {
            _dspEnabled = updated.Enabled;
            _selectedProfile = updated.Profile;
            _bassDb = updated.BassDb;
            _dialogueDb = updated.DialogueDb;
            _trebleDb = updated.TrebleDb;
            _stereoWidth = updated.StereoWidth;
            _nightMode = updated.NightMode;
        }
        finally
        {
            _applyingProfile = false;
        }

        Raise(nameof(DspEnabled));
        Raise(nameof(SelectedProfile));
        Raise(nameof(BassDb));
        Raise(nameof(BassText));
        Raise(nameof(DialogueDb));
        Raise(nameof(DialogueText));
        Raise(nameof(TrebleDb));
        Raise(nameof(TrebleText));
        Raise(nameof(StereoWidth));
        Raise(nameof(StereoWidthText));
        Raise(nameof(NightMode));
        RaiseProfileFlags();
        Raise(nameof(SoundNavBadgeText));
    }

    private void HandleVirtualAction()
    {
        var device = _primaryVirtual;
        if (device is null)
        {
            OpenDriverSetup();
            return;
        }

        if (!DefaultDeviceSwitcher.TrySetDefault(device.Id, out var error))
        {
            ErrorText = "Could not set the default output: " + error;
            return;
        }

        ErrorText = null;
        _engine.RefreshDevices();
        RefreshSources(device.Id);

        if (!_isRunning)
        {
            return;
        }

        try
        {
            _engine.Start(device.Id);
        }
        catch (Exception ex)
        {
            ErrorText = "Could not capture the virtual device: " + ex.Message;
        }
    }

    private static void OpenDriverSetup()
    {
        try
        {
            var folder = FindDriverFolder();
            if (folder is not null)
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{folder}\"") { UseShellExecute = true });
                return;
            }

            Process.Start(new ProcessStartInfo("ms-settings:sound") { UseShellExecute = true });
        }
        catch
        {
        }
    }

    private static string? FindDriverFolder()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        for (var depth = 0; depth < 8 && directory is not null; depth++)
        {
            var candidate = Path.Combine(directory.FullName, "driver");
            if (Directory.Exists(candidate))
            {
                return candidate;
            }

            directory = directory.Parent;
        }

        return null;
    }

    public string RoleSummaryText
    {
        get
        {
            var armed = Devices.Where(d => d.Enabled).ToList();
            if (armed.Count == 0)
            {
                return "No active outputs.";
            }

            var discrete = armed.Count(d => d.Role is OutputRole.Front or OutputRole.Center or OutputRole.Surround or OutputRole.Height or OutputRole.Sub);
            var binaural = armed.Count(d => d.Role == OutputRole.BinauralHeadphones);
            if (discrete == 0 && binaural == 0)
            {
                return $"{armed.Count} output{(armed.Count == 1 ? "" : "s")} in mirror mode.";
            }

            var parts = new List<string>();
            if (discrete > 0) parts.Add($"{discrete} discrete speaker{(discrete == 1 ? "" : "s")}");
            if (binaural > 0) parts.Add($"{binaural} binaural 3D");
            var mirrors = armed.Count - discrete - binaural;
            if (mirrors > 0) parts.Add($"{mirrors} mirror");
            return string.Join(" · ", parts);
        }
    }

    private void OnDeviceEdited()
    {
        Raise(nameof(RoleSummaryText));
        Raise(nameof(BluetoothBadgeText));
        Raise(nameof(BluetoothBadgeBrush));
        MarkDirty();
    }

    private void OnDeviceLimitBlocked(string message)
    {
        ErrorText = message;
        Raise(nameof(BluetoothBadgeText));
        Raise(nameof(BluetoothBadgeBrush));
    }

    private void MarkDirty() => _settingsDirty = true;

    private void OnEngineDevicesChanged(object? sender, EventArgs e) =>
        Interlocked.Exchange(ref _refreshPending, 1);

    private void OnEngineStopped(object? sender, EventArgs e)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null)
        {
            return;
        }

        dispatcher.BeginInvoke(() =>
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            IsRunning = false;
            ClickSync = false;
            ErrorText = "Capture stopped because the source device went away.";
        });
    }

    private void OnTick(object? sender, EventArgs e)
    {
        if (Interlocked.Exchange(ref _refreshPending, 0) != 0)
        {
            ReloadDevices();
        }

        var engineStats = _engine.GetEngineStats();

        var captureTarget = Math.Sqrt(Math.Clamp(engineStats.CapturePeak, 0.0, 1.0));
        var captureNext = Math.Max(captureTarget, _captureLevel * 0.86);
        CaptureLevel = captureNext < 0.003 ? 0 : captureNext;

        var enabled = 0;
        var streaming = 0;
        var bufferSum = 0.0;
        var maxPpm = 0.0;
        long underruns = 0;

        foreach (var vm in Devices)
        {
            var stats = _engine.GetSinkStats(vm.Id);
            vm.ApplyStats(stats, engineStats.IsRunning);

            if (!stats.Enabled)
            {
                continue;
            }

            enabled++;
            if (stats.State == SinkState.Streaming)
            {
                streaming++;
                bufferSum += stats.BufferMs;
                maxPpm = Math.Max(maxPpm, Math.Abs(stats.RatePpm));
            }

            underruns += stats.Underruns;
        }

        ActiveOutputsText = enabled.ToString();
        BufferText = streaming > 0 ? $"{bufferSum / streaming:0} ms" : "—";
        DriftText = streaming > 0 ? $"{maxPpm:0} ppm" : "—";
        UnderrunsText = underruns.ToString();

        if (_networkStreaming)
        {
            var netStats = _engine.GetNetworkStreamStats();
            NetworkStatusText = netStats.DroppedPackets > 0
                ? $"{netStats.PacketsSent} pkts · {netStats.DroppedPackets} dropped"
                : $"{netStats.PacketsSent} pkts sent";
        }

        if (_relayRunning)
        {
            var rs = _engine.GetRelayServerStats();
            RelayClientsText = $"{rs.ClientCount} client{(rs.ClientCount == 1 ? "" : "s")}";
            RelayStatusText = rs.TotalDroppedPackets > 0
                ? $"{rs.TotalPacketsSent} pkts · {rs.TotalDroppedPackets} drops"
                : $"{rs.TotalPacketsSent} pkts relayed";
            SyncConnectedClients(rs.Clients);
        }
        else if (ConnectedClients.Count > 0)
        {
            ConnectedClients.Clear();
            RaiseConnectedClientFlags();
        }

        if (_totalUnderruns != underruns)
        {
            _totalUnderruns = underruns;
            Raise(nameof(SystemNavBadgeText));
            Raise(nameof(SystemNavBadgeBrush));
        }
        else if (_isRunning)
        {
            Raise(nameof(SystemNavBadgeText));
        }
        Raise(nameof(OutputsNavBadgeText));
        Raise(nameof(SoundNavBadgeText));
        Raise(nameof(TopStatusText));
        Raise(nameof(TopStatusBrush));

        if (_clientRunning)
        {
            var cs = _relayClient.GetStats();
            var status = cs.Connected ? $"{cs.StatusText} · {cs.PacketsReceived} pkts" : cs.StatusText;
            if (cs.PlaybackBufferMs is double bufferMs)
            {
                var estimate = cs.EstimatedDelayMs is double delayMs ? $"Est. relay delay {delayMs:0} ms · " : string.Empty;
                status += $"\n{estimate}Playback buffer {bufferMs:0} ms";
            }
            ClientStatusText = status;
            if (!_relayClient.IsRunning && !cs.Connected && cs.Error is not null)
            {
                ClientRunning = false;
            }
        }

        if (_settingsDirty && (DateTime.UtcNow - _lastSave).TotalMilliseconds > 800)
        {
            Persist();
        }
    }

    private void TrackRaisedVolumes()
    {
        _settings.RaisedVolumes = _engine.CapturedVolumes.ToDictionary(p => p.Key, p => (double)p.Value);
        _settings.Save();
    }

    private void ClearRaisedVolumes()
    {
        if (_settings.RaisedVolumes.Count == 0)
        {
            return;
        }

        _settings.RaisedVolumes.Clear();
        _settings.Save();
    }

    private void RestorePendingVolumes()
    {
        if (_settings.RaisedVolumes.Count == 0)
        {
            return;
        }

        foreach (var pair in _settings.RaisedVolumes)
        {
            _engine.RestoreEndpointVolume(pair.Key, (float)pair.Value);
        }

        _settings.RaisedVolumes.Clear();
        _settings.Save();
    }

    private void Persist()
    {
        if (DemoMode)
        {
            _settingsDirty = false;
            return;
        }

        foreach (var vm in Devices)
        {
            _settings.Devices[vm.Id] = new DeviceSetting
            {
                Enabled = vm.Enabled,
                Volume = vm.Volume,
                DelayMs = (int)vm.DelayMs,
                Muted = vm.Muted,
                Role = vm.Role.ToString()
            };
        }

        if (_selectedSource is not null)
        {
            _settings.SourceId = _selectedSource.Id;
        }

        _settings.FollowDefault = _followDefault;
        _settings.MuteSource = _muteSource;
        _settings.Dsp = DspProfileSettings.FromDspSettings(CurrentDspSettings());
        _settings.Spatial = SpatialProfileSettings.FromSpatialSettings(CurrentSpatialSettings());
        _settings.Network = new NetworkStreamSettings
        {
            Host = string.IsNullOrWhiteSpace(_networkHost) ? "127.0.0.1" : _networkHost.Trim(),
            Port = int.TryParse(_networkPort, out var port) && port is >= 1 and <= 65535 ? port : 48100,
            Role = nameof(OutputRole.Mirror)
        };
        _settings.Relay = new RelayServerSettings
        {
            Port = int.TryParse(_relayPort, out var rPort) && rPort is >= 1 and <= 65535 ? rPort : 48200,
            Password = string.IsNullOrWhiteSpace(_relayPin) ? null : _relayPin.Trim(),
            Pin = null,
            LastConnectHost = string.IsNullOrWhiteSpace(_clientHost) ? null : _clientHost.Trim(),
            LastConnectPort = int.TryParse(_clientPort, out var cPort) && cPort is >= 1 and <= 65535 ? cPort : 48200,
            FanOutBluetoothOnClient = _clientFanOutBluetooth
        };

        _settings.Save();
        _settingsDirty = false;
        _lastSave = DateTime.UtcNow;
    }

    private void LoadDspSettings()
    {
        var saved = (_settings.Dsp ?? new DspProfileSettings()).ToDspSettings();
        _applyingProfile = true;
        try
        {
            _dspEnabled = saved.Enabled;
            _selectedProfile = saved.Profile;
            _bassDb = saved.BassDb;
            _dialogueDb = saved.DialogueDb;
            _trebleDb = saved.TrebleDb;
            _stereoWidth = saved.StereoWidth;
            _nightMode = saved.NightMode;
        }
        finally
        {
            _applyingProfile = false;
        }

        _engine.SetDsp(saved);
        Raise(nameof(DspEnabled));
        Raise(nameof(SelectedProfile));
        Raise(nameof(BassDb));
        Raise(nameof(BassText));
        Raise(nameof(DialogueDb));
        Raise(nameof(DialogueText));
        Raise(nameof(TrebleDb));
        Raise(nameof(TrebleText));
        Raise(nameof(StereoWidth));
        Raise(nameof(StereoWidthText));
        Raise(nameof(NightMode));
        RaiseProfileFlags();
    }

    private void ApplyProfile(AudioProfile profile)
    {
        var preset = DspSettings.ForProfile(profile, _dspEnabled);
        _applyingProfile = true;
        try
        {
            SelectedProfile = preset.Profile;
            BassDb = preset.BassDb;
            DialogueDb = preset.DialogueDb;
            TrebleDb = preset.TrebleDb;
            StereoWidth = preset.StereoWidth;
            NightMode = preset.NightMode;
        }
        finally
        {
            _applyingProfile = false;
        }

        RaiseProfileFlags();
        PushDspSettings();
    }

    private DspSettings CurrentDspSettings() => new(
        _dspEnabled,
        _selectedProfile,
        (float)_bassDb,
        (float)_dialogueDb,
        (float)_trebleDb,
        (float)_stereoWidth,
        _nightMode);

    private void PushDspSettings()
    {
        var settings = CurrentDspSettings().Clamped();
        _engine.SetDsp(settings);
        Raise(nameof(ProfileBadgeText));
        MarkDirty();
    }

    private void RaiseProfileFlags()
    {
        Raise(nameof(IsFlatProfile));
        Raise(nameof(IsMusicProfile));
        Raise(nameof(IsMovieProfile));
        Raise(nameof(IsGameProfile));
        Raise(nameof(IsVoiceNightProfile));
        Raise(nameof(IsCustomProfile));
        Raise(nameof(ProfileBadgeText));
    }

    private static string FormatDb(double value) =>
        Math.Abs(value) < 0.05 ? "0 dB" : $"{value:+0.0;-0.0;0.0} dB";

    private void LoadSpatialSettings()
    {
        var saved = (_settings.Spatial ?? new SpatialProfileSettings()).ToSpatialSettings();
        _spatialEnabled = saved.Enabled;
        _selectedSpatialMode = saved.Mode == SpatialMode.Off ? SpatialMode.Virtual714 : saved.Mode;
        _roomSize = saved.RoomSize;

        _engine.SetSpatial(saved);
        Raise(nameof(SpatialEnabled));
        Raise(nameof(SelectedSpatialMode));
        Raise(nameof(RoomSize));
        Raise(nameof(RoomSizeText));
        RaiseSpatialFlags();
    }

    private void ApplySpatialMode(SpatialMode mode)
    {
        SelectedSpatialMode = mode;
        RaiseSpatialFlags();
        PushSpatialSettings();
    }

    private SpatialSettings CurrentSpatialSettings() =>
        new(_spatialEnabled, _selectedSpatialMode, (float)_roomSize);

    private void PushSpatialSettings()
    {
        var settings = CurrentSpatialSettings().Clamped();
        _engine.SetSpatial(settings);
        RaiseSpatialFlags();
        MarkDirty();
    }

    private void RaiseSpatialFlags()
    {
        Raise(nameof(IsStereoRoomMode));
        Raise(nameof(IsVirtual51Mode));
        Raise(nameof(IsVirtual71Mode));
        Raise(nameof(IsVirtual714Mode));
        Raise(nameof(SpatialBadgeText));
        Raise(nameof(SpatialSummaryText));
    }

    private void ToggleNetworkStream()
    {
        if (_networkStreaming)
        {
            _engine.StopNetworkStream();
            NetworkStreaming = false;
            NetworkStatusText = "Idle";
            return;
        }

        if (!int.TryParse(_networkPort, out var port) || port is < 1 or > 65535)
        {
            NetworkStatusText = "Invalid port (1-65535)";
            return;
        }

        try
        {
            _engine.StartNetworkStream(_networkHost, port, OutputRole.Mirror);
            NetworkStreaming = true;
            NetworkStatusText = $"Streaming to {_networkHost.Trim()}:{port}";
            MarkDirty();
        }
        catch (Exception ex)
        {
            NetworkStreaming = false;
            NetworkStatusText = ex.Message;
        }
    }

    private void ToggleRelayServer()
    {
        if (_relayRunning)
        {
            _engine.StopRelayServer();
            RelayRunning = false;
            RelayUrl = string.Empty;
            RelayClientsText = "0 clients";
            RelayStatusText = "Off — start to connect phones or client PCs";
            ConnectedClients.Clear();
            RaiseConnectedClientFlags();
            Raise(nameof(ServerStatusBadgeText));
            Raise(nameof(ServerStatusBadgeBrush));
            Raise(nameof(TopStatusText));
            Raise(nameof(TopStatusBrush));
            return;
        }

        if (_clientRunning)
        {
            RelayStatusText = "Disconnect the Relay Client before starting a Relay Server.";
            return;
        }

        if (!int.TryParse(_relayPort, out var port) || port is < 1 or > 65535)
        {
            RelayStatusText = "Invalid port (1-65535)";
            return;
        }

        var trimmedPwd = (_relayPin ?? string.Empty).Trim();
        if (trimmedPwd.Length < RelayServer.MinPasswordLength)
        {
            RelayStatusText = $"Password must be at least {RelayServer.MinPasswordLength} characters";
            return;
        }

        if (trimmedPwd.Length > RelayServer.MaxPasswordLength)
        {
            RelayStatusText = $"Password must be at most {RelayServer.MaxPasswordLength} characters";
            return;
        }

        try
        {
            _engine.StartRelayServer(port, trimmedPwd);
            var stats = _engine.GetRelayServerStats();
            RelayUrl = stats.Url ?? $"http://127.0.0.1:{port}";
            RelayRunning = true;
            RelayClientsText = "0 clients";
            RelayStatusText = "Protected — share URL & password with clients";
            ErrorText = null;
            Raise(nameof(ServerStatusBadgeText));
            Raise(nameof(ServerStatusBadgeBrush));
            Raise(nameof(ConnectedClientsSubtitle));
            Raise(nameof(TopStatusText));
            Raise(nameof(TopStatusBrush));
            MarkDirty();
        }
        catch (Exception ex)
        {
            RelayRunning = false;
            RelayUrl = string.Empty;
            RelayStatusText = "Failed: " + ex.Message;
        }
    }

    private void GenerateRelayPassword()
    {
        if (_relayRunning)
        {
            return;
        }

        RelayPin = RelayServer.GeneratePassword(8);
        RelayStatusText = "New password generated — start server when ready";
    }

    private void ToggleRelayClient()
    {
        if (_clientRunning)
        {
            _relayClient.Stop();
            ClientRunning = false;
            ClientStatusText = "Disconnected";
            return;
        }

        if (_isRunning || _relayRunning)
        {
            ClientStatusText = "Stop sharing and stop Relay Server before connecting as a client (prevents echo feedback).";
            return;
        }

        if (string.IsNullOrWhiteSpace(_clientHost))
        {
            ClientStatusText = "Enter the host server IP or URL first";
            return;
        }

        if (!int.TryParse(_clientPort, out var port) || port is < 1 or > 65535)
        {
            ClientStatusText = "Invalid port (1-65535)";
            return;
        }

        if (string.IsNullOrWhiteSpace(_clientPassword))
        {
            ClientStatusText = "Password is required to connect";
            return;
        }

        if (_clientPassword.Trim().Length > RelayServer.MaxPasswordLength)
        {
            ClientStatusText = $"Password must be at most {RelayServer.MaxPasswordLength} characters";
            return;
        }

        try
        {
            _relayClient.Start(_clientHost, port, _clientPassword, _clientFanOutBluetooth);
            ClientRunning = true;
            ClientStatusText = "Connecting & authenticating…";
            MarkDirty();
        }
        catch (Exception ex)
        {
            ClientRunning = false;
            ClientStatusText = ex.Message;
        }
    }

    private void CopyRelayUrl()
    {
        if (string.IsNullOrEmpty(_relayUrl))
        {
            return;
        }

        try
        {
            Clipboard.SetText(_relayUrl);
            RelayStatusText = "URL copied — open it on any phone or PC";
        }
        catch
        {
        }
    }

    private void SyncConnectedClients(IReadOnlyList<RelayClientInfo> snapshot)
    {
        var desiredIds = new HashSet<string>(snapshot.Select(c => c.Id), StringComparer.Ordinal);
        var changed = false;

        for (var i = ConnectedClients.Count - 1; i >= 0; i--)
        {
            if (!desiredIds.Contains(ConnectedClients[i].Id))
            {
                ConnectedClients.RemoveAt(i);
                changed = true;
            }
        }

        var existing = ConnectedClients.ToDictionary(c => c.Id, StringComparer.Ordinal);
        foreach (var info in snapshot)
        {
            if (existing.TryGetValue(info.Id, out var vm))
            {
                vm.Update(info);
            }
            else
            {
                ConnectedClients.Add(new ConnectedClientViewModel(
                    info,
                    PingRelayClient,
                    OpenRoomMap,
                    KickRelayClient));
                changed = true;
            }
        }

        if (changed)
        {
            RaiseConnectedClientFlags();
        }
    }

    private void RaiseConnectedClientFlags()
    {
        Raise(nameof(HasConnectedClients));
        Raise(nameof(NoConnectedClients));
        Raise(nameof(ConnectedClientsBadgeText));
        Raise(nameof(ConnectedClientsSubtitle));
        Raise(nameof(TopStatusText));
    }

    private void PingRelayClient(string clientId)
    {
        RelayStatusText = "Sending locate chirp to device…";
        _ = Task.Run(async () =>
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                var ok = await _engine.PlayChirpOnRelayClientAsync(clientId, cts.Token).ConfigureAwait(false);
                Application.Current?.Dispatcher?.BeginInvoke(() =>
                {
                    RelayStatusText = ok ? "Ping chirp played on device." : "Could not ping device (disconnected?).";
                });
            }
            catch (Exception ex)
            {
                Application.Current?.Dispatcher?.BeginInvoke(() =>
                {
                    RelayStatusText = "Ping failed: " + ex.Message;
                });
            }
        });
    }

    private void KickRelayClient(string clientId)
    {
        if (_engine.DisconnectRelayClient(clientId))
        {
            for (var i = ConnectedClients.Count - 1; i >= 0; i--)
            {
                if (string.Equals(ConnectedClients[i].Id, clientId, StringComparison.Ordinal))
                {
                    ConnectedClients.RemoveAt(i);
                    break;
                }
            }

            RelayClientsText = $"{ConnectedClients.Count} client{(ConnectedClients.Count == 1 ? "" : "s")}";
            RelayStatusText = "Device disconnected.";
            RaiseConnectedClientFlags();
        }
    }
}

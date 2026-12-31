using System.Windows.Media;
using SoundShare.App.Infrastructure;
using SoundShare.Engine.Network;
using SoundShare.Engine.Spatial;

namespace SoundShare.App.ViewModels;

public sealed class ConnectedClientViewModel : ObservableObject
{
    private readonly RelayCommand _pingCommand;
    private readonly RelayCommand _placeCommand;
    private readonly RelayCommand _kickCommand;

    private string _displayName = string.Empty;
    private string _remoteEndPoint = string.Empty;
    private OutputRole _role = OutputRole.Mirror;
    private int _syncDelayMs;
    private float _roomX;
    private float _roomY;
    private float _roomZ;
    private long _packetsSent;
    private long _droppedPackets;
    private DateTime _connectedUtc;
    private bool _isChirping;

    public ConnectedClientViewModel(
        RelayClientInfo info,
        Action<string> pingAction,
        Action placeAction,
        Action<string> kickAction)
    {
        Id = info.Id;
        _pingCommand = new RelayCommand(() => pingAction(Id), () => !_isChirping);
        _placeCommand = new RelayCommand(placeAction);
        _kickCommand = new RelayCommand(() => kickAction(Id));
        Update(info);
    }

    public string Id { get; }

    public RelayCommand PingCommand => _pingCommand;

    public RelayCommand PlaceCommand => _placeCommand;

    public RelayCommand KickCommand => _kickCommand;

    public string DisplayName
    {
        get => _displayName;
        private set
        {
            if (Set(ref _displayName, value))
            {
                Raise(nameof(TitleText));
            }
        }
    }

    public string RemoteEndPoint
    {
        get => _remoteEndPoint;
        private set
        {
            if (Set(ref _remoteEndPoint, value))
            {
                Raise(nameof(TitleText));
            }
        }
    }

    public string TitleText => string.IsNullOrWhiteSpace(_displayName)
        ? $"Guest · {ShortHost}"
        : _displayName;

    public string ShortHost
    {
        get
        {
            var ep = _remoteEndPoint ?? string.Empty;
            var idx = ep.LastIndexOf(':');
            return idx > 0 ? ep[..idx] : ep;
        }
    }

    public string RoleLabel => OutputRoleInfo.DisplayName(_role);

    public string RoleBadgeText
    {
        get
        {
            if (_role == OutputRole.Mirror)
            {
                return "MIRROR";
            }

            if (_role == OutputRole.BinauralHeadphones)
            {
                return "3D HEADPHONES";
            }

            var coord = new RoomCoordinate(_roomX, _roomY, _roomZ);
            var az = Math.Round(coord.AzimuthDeg);
            var el = Math.Round(coord.ElevationDeg);
            var baseName = _role.ToString().ToUpperInvariant();
            if (Math.Abs(el) >= 12)
            {
                return $"{baseName} · {el:+0;-0;0}° EL";
            }

            return $"{baseName} · {az:+0;-0;0}°";
        }
    }

    public Brush RoleBadgeBrush => _role switch
    {
        OutputRole.Height => MainViewModel.AccentBrush2,
        OutputRole.BinauralHeadphones => MainViewModel.AccentBrush2,
        OutputRole.Sub => MainViewModel.WarnBrush,
        _ => MainViewModel.AccentBrush
    };

    public int SyncDelayMs
    {
        get => _syncDelayMs;
        private set
        {
            if (Set(ref _syncDelayMs, value))
            {
                Raise(nameof(DelayText));
            }
        }
    }

    public string DelayText => _syncDelayMs == 0 ? "0 ms" : $"+{_syncDelayMs} ms";

    public string StatsText => _droppedPackets > 0
        ? $"{_packetsSent:N0} pkts · {_droppedPackets:N0} drops"
        : $"{_packetsSent:N0} pkts · 0 drops";

    public Brush StatsBrush => _droppedPackets > 0
        ? MainViewModel.WarnBrush
        : MainViewModel.HintBrush;

    public string UptimeText
    {
        get
        {
            var span = DateTime.UtcNow - _connectedUtc;
            if (span.TotalSeconds < 60)
            {
                return $"{Math.Max(0, (int)span.TotalSeconds)}s";
            }

            if (span.TotalMinutes < 60)
            {
                return $"{(int)span.TotalMinutes}m {span.Seconds:00}s";
            }

            return $"{(int)span.TotalHours}h {span.Minutes:00}m";
        }
    }

    public string PingLabel => _isChirping ? "Pinging…" : "Ping";

    public bool IsChirping
    {
        get => _isChirping;
        private set
        {
            if (Set(ref _isChirping, value))
            {
                Raise(nameof(PingLabel));
                _pingCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public void Update(RelayClientInfo info)
    {
        DisplayName = info.DisplayName ?? string.Empty;
        RemoteEndPoint = info.RemoteEndPoint;
        if (_role != info.Role || Math.Abs(_roomX - info.RoomX) > 0.001f || Math.Abs(_roomY - info.RoomY) > 0.001f || Math.Abs(_roomZ - info.RoomZ) > 0.001f)
        {
            _role = info.Role;
            _roomX = info.RoomX;
            _roomY = info.RoomY;
            _roomZ = info.RoomZ;
            Raise(nameof(RoleLabel));
            Raise(nameof(RoleBadgeText));
            Raise(nameof(RoleBadgeBrush));
        }

        SyncDelayMs = info.SyncDelayMs;
        if (_packetsSent != info.PacketsSent || _droppedPackets != info.DroppedPackets)
        {
            _packetsSent = info.PacketsSent;
            _droppedPackets = info.DroppedPackets;
            Raise(nameof(StatsText));
            Raise(nameof(StatsBrush));
        }

        _connectedUtc = info.ConnectedUtc;
        Raise(nameof(UptimeText));
        IsChirping = info.IsChirping;
    }
}

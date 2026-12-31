using System.Collections.ObjectModel;
using System.Windows.Threading;
using SoundShare.App.Infrastructure;
using SoundShare.App.Services;
using SoundShare.Engine.Audio;
using SoundShare.Engine.Models;
using SoundShare.Engine.Spatial;

namespace SoundShare.App.ViewModels;

public sealed class RoomNodeViewModel : ObservableObject
{
    private string _label;
    private float _x;
    private float _y;
    private float _z;
    private OutputRole _role;
    private int _delayMs;
    private double? _measuredLatencyMs;
    private string _statusText = "Ready";
    private bool _isPinging;

    public RoomNodeViewModel(
        string key,
        string rawId,
        string label,
        bool isRelayClient,
        float x,
        float y,
        float z,
        OutputRole role,
        int delayMs)
    {
        Key = key;
        RawId = rawId;
        _label = label;
        IsRelayClient = isRelayClient;
        _x = x;
        _y = y;
        _z = z;
        _role = role;
        _delayMs = delayMs;
    }

    public string Key { get; }
    public string RawId { get; }
    public bool IsRelayClient { get; }
    public string KindBadge => IsRelayClient ? "WI-FI" : "LOCAL";

    public string Label
    {
        get => _label;
        set => Set(ref _label, value);
    }

    public float X
    {
        get => _x;
        set
        {
            if (Set(ref _x, Math.Clamp(value, -1f, 1f)))
            {
                Raise(nameof(AngleSummary));
            }
        }
    }

    public float Y
    {
        get => _y;
        set
        {
            if (Set(ref _y, Math.Clamp(value, -1f, 1f)))
            {
                Raise(nameof(AngleSummary));
            }
        }
    }

    public float Z
    {
        get => _z;
        set
        {
            if (Set(ref _z, Math.Clamp(value, -1f, 1f)))
            {
                Raise(nameof(AngleSummary));
            }
        }
    }

    public OutputRole Role
    {
        get => _role;
        set
        {
            if (Set(ref _role, value))
            {
                Raise(nameof(RoleLabel));
            }
        }
    }

    public string RoleLabel => OutputRoleInfo.DisplayName(_role);

    public int DelayMs
    {
        get => _delayMs;
        set => Set(ref _delayMs, Math.Clamp(value, 0, RoomPlacementHelper.MaxSyncDelayMs));
    }

    public double? MeasuredLatencyMs
    {
        get => _measuredLatencyMs;
        set
        {
            if (Set(ref _measuredLatencyMs, value))
            {
                Raise(nameof(MeasuredText));
            }
        }
    }

    public string MeasuredText => _measuredLatencyMs.HasValue ? $"{_measuredLatencyMs.Value:0} ms" : "—";

    public string StatusText
    {
        get => _statusText;
        set => Set(ref _statusText, value);
    }

    public bool IsPinging
    {
        get => _isPinging;
        set => Set(ref _isPinging, value);
    }

    public string AngleSummary
    {
        get
        {
            var c = new RoomCoordinate(_x, _y, _z).Clamped();
            if (c.Z >= 0.45f) return "Overhead / Height";
            if (c.Z <= -0.45f) return "Floor / Subwoofer";
            if (MathF.Sqrt(c.X * c.X + c.Y * c.Y) < 0.22f) return "Center (Mirror)";
            return $"{c.AzimuthDeg:+0;-0;0}° · {(c.Y >= 0 ? "Front" : "Rear")}";
        }
    }
}

public sealed class RoomCalibrationViewModel : ObservableObject, IDisposable
{
    private readonly FanOutEngine _engine;
    private readonly AppSettings _settings;
    private readonly LatencyMeasurer _measurer = new();
    private readonly DispatcherTimer _refreshTimer;
    private readonly DispatcherTimer _saveTimer;
    private readonly HashSet<RoomNodeViewModel> _dirtySaves = new();
    private CancellationTokenSource? _activeCts;

    private RoomNodeViewModel? _selectedNode;
    private AudioInputInfo? _selectedMic;
    private bool _isBusy;
    private string _statusText = "Drag devices onto corners around you, click Ping to identify each one, or run Auto-Tune All.";

    public RoomCalibrationViewModel(FanOutEngine engine, AppSettings settings)
    {
        _engine = engine;
        _settings = settings;

        Nodes = new ObservableCollection<RoomNodeViewModel>();
        Mics = new ObservableCollection<AudioInputInfo>();

        AutoTuneAllCommand = new RelayCommand(StartAutoTuneAll, () => !_isBusy && Nodes.Count > 0 && _selectedMic is not null);
        StopCommand = new RelayCommand(CancelActive, () => _isBusy);
        PingSelectedCommand = new RelayCommand(PingSelected, () => !_isBusy && _selectedNode is not null);
        RefreshCommand = new RelayCommand(RefreshNodes);

        NudgeMinus10Command = new RelayCommand(() => NudgeSelectedDelay(-10), () => _selectedNode is not null);
        NudgeMinus1Command = new RelayCommand(() => NudgeSelectedDelay(-1), () => _selectedNode is not null);
        NudgePlus1Command = new RelayCommand(() => NudgeSelectedDelay(1), () => _selectedNode is not null);
        NudgePlus10Command = new RelayCommand(() => NudgeSelectedDelay(10), () => _selectedNode is not null);

        SetFrontLeftCommand = new RelayCommand(() => ApplyZonePreset(RoomZone.FrontLeft), () => _selectedNode is not null);
        SetFrontRightCommand = new RelayCommand(() => ApplyZonePreset(RoomZone.FrontRight), () => _selectedNode is not null);
        SetCenterCommand = new RelayCommand(() => ApplyZonePreset(RoomZone.Center), () => _selectedNode is not null);
        SetSideLeftCommand = new RelayCommand(() => ApplyZonePreset(RoomZone.SideLeft), () => _selectedNode is not null);
        SetSideRightCommand = new RelayCommand(() => ApplyZonePreset(RoomZone.SideRight), () => _selectedNode is not null);
        SetRearLeftCommand = new RelayCommand(() => ApplyZonePreset(RoomZone.RearLeft), () => _selectedNode is not null);
        SetRearRightCommand = new RelayCommand(() => ApplyZonePreset(RoomZone.RearRight), () => _selectedNode is not null);
        SetHeightLeftCommand = new RelayCommand(() => ApplyZonePreset(RoomZone.HeightLeft), () => _selectedNode is not null);
        SetHeightRightCommand = new RelayCommand(() => ApplyZonePreset(RoomZone.HeightRight), () => _selectedNode is not null);
        SetSubCommand = new RelayCommand(() => ApplyZonePreset(RoomZone.Sub), () => _selectedNode is not null);
        SetMirrorCommand = new RelayCommand(() => ApplyZonePreset(RoomZone.FullMirror), () => _selectedNode is not null);

        LoadMics();
        RefreshNodes();

        _refreshTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.2) };
        _refreshTimer.Tick += (_, _) =>
        {
            if (!_isBusy)
            {
                RefreshNodes();
            }
        };
        _refreshTimer.Start();

        _saveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
        _saveTimer.Tick += (_, _) => FlushPendingSaves();
    }

    public ObservableCollection<RoomNodeViewModel> Nodes { get; }
    public ObservableCollection<AudioInputInfo> Mics { get; }

    public RelayCommand AutoTuneAllCommand { get; }
    public RelayCommand StopCommand { get; }
    public RelayCommand PingSelectedCommand { get; }
    public RelayCommand RefreshCommand { get; }

    public RelayCommand NudgeMinus10Command { get; }
    public RelayCommand NudgeMinus1Command { get; }
    public RelayCommand NudgePlus1Command { get; }
    public RelayCommand NudgePlus10Command { get; }

    public RelayCommand SetFrontLeftCommand { get; }
    public RelayCommand SetFrontRightCommand { get; }
    public RelayCommand SetCenterCommand { get; }
    public RelayCommand SetSideLeftCommand { get; }
    public RelayCommand SetSideRightCommand { get; }
    public RelayCommand SetRearLeftCommand { get; }
    public RelayCommand SetRearRightCommand { get; }
    public RelayCommand SetHeightLeftCommand { get; }
    public RelayCommand SetHeightRightCommand { get; }
    public RelayCommand SetSubCommand { get; }
    public RelayCommand SetMirrorCommand { get; }

    public RoomNodeViewModel? SelectedNode
    {
        get => _selectedNode;
        set
        {
            if (Set(ref _selectedNode, value))
            {
                RaiseSelectionCommands();
            }
        }
    }

    public AudioInputInfo? SelectedMic
    {
        get => _selectedMic;
        set
        {
            if (Set(ref _selectedMic, value))
            {
                AutoTuneAllCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (Set(ref _isBusy, value))
            {
                AutoTuneAllCommand.RaiseCanExecuteChanged();
                StopCommand.RaiseCanExecuteChanged();
                PingSelectedCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public string StatusText
    {
        get => _statusText;
        private set => Set(ref _statusText, value);
    }

    public void OnNodeDragged(RoomNodeViewModel node, float x, float y)
    {
        SelectedNode = node;
        node.X = x;
        node.Y = y;
        var inferred = RoomPlacementHelper.InferRole(new RoomCoordinate(x, y, node.Z));
        node.Role = inferred;
        if (!node.IsRelayClient)
        {
            _engine.SetSinkRole(node.RawId, node.Role);
        }
        StatusText = $"Moving {node.Label} → {node.AngleSummary} ({node.RoleLabel})";
    }

    public void OnNodeDragCompleted(RoomNodeViewModel node)
    {
        ApplyNodeToEngine(node);
        ScheduleSave(node);
        StatusText = $"Placed {node.Label} → {node.AngleSummary} ({node.RoleLabel})";
    }

    public void ApplySelectedLabel(string label)
    {
        if (_selectedNode is null)
        {
            return;
        }

        _selectedNode.Label = string.IsNullOrWhiteSpace(label) ? _selectedNode.RawId : label.Trim();
        if (_selectedNode.IsRelayClient)
        {
            _engine.SetRelayClientLabel(_selectedNode.RawId, _selectedNode.Label);
        }
        SaveNode(_selectedNode);
    }

    public void ApplySelectedDelay(int delayMs)
    {
        if (_selectedNode is null)
        {
            return;
        }

        _selectedNode.DelayMs = Math.Clamp(delayMs, 0, RoomPlacementHelper.MaxSyncDelayMs);
        ApplyNodeToEngine(_selectedNode);
        ScheduleSave(_selectedNode);
    }

    private void NudgeSelectedDelay(int delta)
    {
        if (_selectedNode is null)
        {
            return;
        }

        ApplySelectedDelay(_selectedNode.DelayMs + delta);
        StatusText = $"Synced {_selectedNode.Label} delay to {_selectedNode.DelayMs} ms";
    }

    private void ApplyZonePreset(RoomZone zone)
    {
        if (_selectedNode is null)
        {
            return;
        }

        var (pos, role) = RoomPlacementHelper.Preset(zone);
        _selectedNode.X = pos.X;
        _selectedNode.Y = pos.Y;
        _selectedNode.Z = pos.Z;
        _selectedNode.Role = role;
        ApplyNodeToEngine(_selectedNode);
        SaveNode(_selectedNode);
        StatusText = $"Placed {_selectedNode.Label} at {RoomPlacementHelper.ZoneLabel(zone)} ({_selectedNode.RoleLabel})";
    }

    private void ApplyNodeToEngine(RoomNodeViewModel node)
    {
        if (node.IsRelayClient)
        {
            _engine.SetRelayClientSpatial(node.RawId, node.Role, node.X, node.Y, node.Z);
            _engine.SetRelayClientSyncDelay(node.RawId, node.DelayMs);
        }
        else
        {
            _engine.SetSinkRole(node.RawId, node.Role);
            _engine.SetSinkDelay(node.RawId, node.DelayMs);
        }
    }

    private void ScheduleSave(RoomNodeViewModel node)
    {
        _dirtySaves.Add(node);
        _saveTimer.Stop();
        _saveTimer.Start();
    }

    private void FlushPendingSaves()
    {
        _saveTimer.Stop();
        if (_dirtySaves.Count == 0)
        {
            return;
        }

        foreach (var node in _dirtySaves)
        {
            WriteNodeSetting(node);
        }
        _dirtySaves.Clear();
        _settings.Save();
    }

    private void SaveNode(RoomNodeViewModel node)
    {
        WriteNodeSetting(node);
        _settings.Save();
    }

    private void WriteNodeSetting(RoomNodeViewModel node)
    {
        var profileKey = node.IsRelayClient ? $"wifi:{node.Label}" : $"local:{node.RawId}";
        _settings.RoomNodes[profileKey] = new RoomNodeSetting
        {
            Label = node.Label,
            X = node.X,
            Y = node.Y,
            Z = node.Z,
            Role = node.Role.ToString(),
            DelayMs = node.DelayMs
        };

        if (!node.IsRelayClient && _settings.Devices.TryGetValue(node.RawId, out var dev))
        {
            dev.Role = node.Role.ToString();
            dev.DelayMs = node.DelayMs;
        }
    }

    private void LoadMics()
    {
        Mics.Clear();
        var inputs = AudioDeviceCatalog.EnumerateCaptureDevices(out var defaultMicId);
        foreach (var input in inputs)
        {
            Mics.Add(input);
        }

        SelectedMic = Mics.FirstOrDefault(m => string.Equals(m.Id, defaultMicId, StringComparison.OrdinalIgnoreCase))
            ?? Mics.FirstOrDefault();
    }

    private void RefreshNodes()
    {
        var existing = Nodes.ToDictionary(n => n.Key, StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);

        // Local PC outputs (enabled ones).
        foreach (var dev in _engine.Devices)
        {
            var stats = _engine.GetSinkStats(dev.Id);
            if (!stats.Enabled)
            {
                continue;
            }

            var key = $"local:{dev.Id}";
            seen.Add(key);
            if (existing.ContainsKey(key))
            {
                continue;
            }

            _settings.RoomNodes.TryGetValue(key, out var saved);
            _settings.Devices.TryGetValue(dev.Id, out var devSaved);
            var role = OutputRoleInfo.ParseOrDefault(saved?.Role ?? devSaved?.Role);
            var delay = saved?.DelayMs ?? devSaved?.DelayMs ?? 0;
            Nodes.Add(new RoomNodeViewModel(
                key,
                dev.Id,
                saved?.Label is { Length: > 0 } ? saved.Label : dev.Name,
                isRelayClient: false,
                x: saved?.X ?? 0f,
                y: saved?.Y ?? 0f,
                z: saved?.Z ?? 0f,
                role: role,
                delayMs: delay));
        }

        // Connected Wi-Fi relay clients.
        var relayStats = _engine.GetRelayServerStats();
        foreach (var client in relayStats.Clients)
        {
            var key = $"wifi:{client.Id}";
            seen.Add(key);
            var label = !string.IsNullOrWhiteSpace(client.DisplayName)
                ? client.DisplayName!
                : client.RemoteEndPoint.Split(':')[0];

            if (existing.TryGetValue(key, out var vm))
            {
                if (!string.IsNullOrWhiteSpace(client.DisplayName) && vm.Label != client.DisplayName)
                {
                    vm.Label = client.DisplayName!;
                }
                continue;
            }

            var savedProfile = _settings.RoomNodes.TryGetValue($"wifi:{label}", out var p) ? p : null;
            var node = new RoomNodeViewModel(
                key,
                client.Id,
                label,
                isRelayClient: true,
                x: savedProfile?.X ?? client.RoomX,
                y: savedProfile?.Y ?? client.RoomY,
                z: savedProfile?.Z ?? client.RoomZ,
                role: savedProfile is not null ? OutputRoleInfo.ParseOrDefault(savedProfile.Role) : client.Role,
                delayMs: savedProfile?.DelayMs ?? client.SyncDelayMs);

            // Auto-reapply saved profile on reconnect!
            if (savedProfile is not null)
            {
                ApplyNodeToEngine(node);
            }

            Nodes.Add(node);
        }

        for (var i = Nodes.Count - 1; i >= 0; i--)
        {
            if (!seen.Contains(Nodes[i].Key))
            {
                if (ReferenceEquals(SelectedNode, Nodes[i]))
                {
                    SelectedNode = null;
                }
                Nodes.RemoveAt(i);
            }
        }

        if (SelectedNode is null && Nodes.Count > 0)
        {
            SelectedNode = Nodes[0];
        }

        AutoTuneAllCommand.RaiseCanExecuteChanged();
    }

    private async void PingSelected()
    {
        var node = _selectedNode;
        if (node is null || _isBusy)
        {
            return;
        }

        CancelActive();
        var cts = new CancellationTokenSource();
        _activeCts = cts;
        IsBusy = true;
        node.IsPinging = true;
        node.StatusText = "Playing test chirp…";
        StatusText = $"Identifying {node.Label} — listen for the short chirp!";

        try
        {
            if (node.IsRelayClient)
            {
                await _engine.PlayChirpOnRelayClientAsync(node.RawId, cts.Token);
            }
            else if (_selectedMic is not null)
            {
                await _measurer.MeasureOnceAsync(node.RawId, _selectedMic.Id, cts.Token, warmUpMs: 80);
            }
            else
            {
                StatusText = "Select a microphone to ping local outputs.";
            }

            if (!cts.IsCancellationRequested)
            {
                StatusText = $"Finished chirp on {node.Label}. Drag it to where you heard it!";
            }
        }
        catch (Exception ex)
        {
            StatusText = "Ping failed: " + ex.Message;
        }
        finally
        {
            node.IsPinging = false;
            node.StatusText = "Ready";
            IsBusy = false;
            cts.Dispose();
            if (ReferenceEquals(_activeCts, cts))
            {
                _activeCts = null;
            }
        }
    }

    private async void StartAutoTuneAll()
    {
        if (_isBusy || _selectedMic is null || Nodes.Count == 0)
        {
            return;
        }

        CancelActive();
        var cts = new CancellationTokenSource();
        _activeCts = cts;
        IsBusy = true;

        var micId = _selectedMic.Id;
        var targets = Nodes.ToList();
        var measured = new List<RoomNodeMeasurement>();

        try
        {
            var index = 0;
            foreach (var node in targets)
            {
                if (cts.IsCancellationRequested)
                {
                    break;
                }

                index++;
                SelectedNode = node;
                node.IsPinging = true;
                node.StatusText = "Measuring…";
                StatusText = $"Measuring {node.Label} ({index}/{targets.Count})… keep room quiet.";

                LatencyMeasurement result = node.IsRelayClient
                    ? await _measurer.MeasureRelayClientAsync(_engine.RelayServer, node.RawId, node.Label, micId, cts.Token)
                    : await _measurer.MeasureAsync(node.RawId, micId, cts.Token, repetitions: 2, maxAttempts: 4);

                node.IsPinging = false;
                if (result.Success)
                {
                    node.MeasuredLatencyMs = result.LatencyMs;
                    node.StatusText = $"{result.LatencyMs:0} ms";
                    measured.Add(new RoomNodeMeasurement(node.Key, result.LatencyMs));
                }
                else
                {
                    node.StatusText = result.Error ?? "Not heard";
                }
            }

            if (!cts.IsCancellationRequested && measured.Count > 0)
            {
                var delays = RoomPlacementHelper.ComputeSyncDelays(measured);
                foreach (var node in targets)
                {
                    if (delays.TryGetValue(node.Key, out var d))
                    {
                        node.DelayMs = d;
                        ApplyNodeToEngine(node);
                        SaveNode(node);
                    }
                }

                var slowest = measured.Max(m => m.LatencyMs);
                StatusText = $"Auto-tuned {measured.Count}/{targets.Count} device(s)! Slowest anchor: {slowest:0} ms.";
            }
            else if (!cts.IsCancellationRequested)
            {
                StatusText = "No chirps were heard by the mic. Turn volume up slightly and retry.";
            }
        }
        catch (OperationCanceledException)
        {
            StatusText = "Auto-tune cancelled.";
        }
        catch (Exception ex)
        {
            StatusText = "Auto-tune error: " + ex.Message;
        }
        finally
        {
            foreach (var n in targets)
            {
                n.IsPinging = false;
            }
            IsBusy = false;
            cts.Dispose();
            if (ReferenceEquals(_activeCts, cts))
            {
                _activeCts = null;
            }
        }
    }

    private void CancelActive() => _activeCts?.Cancel();

    private void RaiseSelectionCommands()
    {
        PingSelectedCommand.RaiseCanExecuteChanged();
        NudgeMinus10Command.RaiseCanExecuteChanged();
        NudgeMinus1Command.RaiseCanExecuteChanged();
        NudgePlus1Command.RaiseCanExecuteChanged();
        NudgePlus10Command.RaiseCanExecuteChanged();
        SetFrontLeftCommand.RaiseCanExecuteChanged();
        SetFrontRightCommand.RaiseCanExecuteChanged();
        SetCenterCommand.RaiseCanExecuteChanged();
        SetSideLeftCommand.RaiseCanExecuteChanged();
        SetSideRightCommand.RaiseCanExecuteChanged();
        SetRearLeftCommand.RaiseCanExecuteChanged();
        SetRearRightCommand.RaiseCanExecuteChanged();
        SetHeightLeftCommand.RaiseCanExecuteChanged();
        SetHeightRightCommand.RaiseCanExecuteChanged();
        SetSubCommand.RaiseCanExecuteChanged();
        SetMirrorCommand.RaiseCanExecuteChanged();
    }

    public void Dispose()
    {
        _refreshTimer.Stop();
        FlushPendingSaves();
        CancelActive();
    }
}

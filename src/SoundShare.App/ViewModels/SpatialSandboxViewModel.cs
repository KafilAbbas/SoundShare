using System.Collections.ObjectModel;
using System.IO;
using System.Windows.Threading;
using Microsoft.Win32;
using NAudio.Wave;
using SoundShare.App.Infrastructure;
using SoundShare.Engine.Spatial;

namespace SoundShare.App.ViewModels;

public sealed class SpatialObjectViewModel : ObservableObject
{
    private readonly Action _onEdited;
    private string _name;
    private double _x;
    private double _y;
    private double _z;
    private double _gain;
    private double _size;
    private bool _muted;

    public SpatialObjectViewModel(SpatialObjectState state, Action onEdited)
    {
        _onEdited = onEdited;
        Id = state.Id;
        _name = state.Name;
        _x = state.X;
        _y = state.Y;
        _z = state.Z;
        _gain = state.Gain;
        _size = state.Size;
        _muted = state.Muted;
    }

    public string Id { get; }

    public string Name
    {
        get => _name;
        set
        {
            if (Set(ref _name, value))
            {
                _onEdited();
            }
        }
    }

    public double X
    {
        get => _x;
        set
        {
            var c = Math.Clamp(value, -1.0, 1.0);
            if (Set(ref _x, c))
            {
                Raise(nameof(CoordSummary));
                _onEdited();
            }
        }
    }

    public double Y
    {
        get => _y;
        set
        {
            var c = Math.Clamp(value, -1.0, 1.0);
            if (Set(ref _y, c))
            {
                Raise(nameof(CoordSummary));
                _onEdited();
            }
        }
    }

    public double Z
    {
        get => _z;
        set
        {
            var c = Math.Clamp(value, -1.0, 1.0);
            if (Set(ref _z, c))
            {
                Raise(nameof(CoordSummary));
                Raise(nameof(ElevationText));
                _onEdited();
            }
        }
    }

    public double Gain
    {
        get => _gain;
        set
        {
            var c = Math.Clamp(value, 0.0, 1.5);
            if (Set(ref _gain, c))
            {
                Raise(nameof(GainText));
                _onEdited();
            }
        }
    }

    public double Size
    {
        get => _size;
        set
        {
            var c = Math.Clamp(value, 0.0, 1.0);
            if (Set(ref _size, c))
            {
                Raise(nameof(SizeText));
                _onEdited();
            }
        }
    }

    public bool Muted
    {
        get => _muted;
        set
        {
            if (Set(ref _muted, value))
            {
                _onEdited();
            }
        }
    }

    public string ElevationText => $"{_z:+0.00;-0.00;0.00}";

    public string GainText => $"{_gain * 100:0}%";

    public string SizeText => $"{_size * 100:0}%";

    public string CoordSummary
    {
        get
        {
            var sph = ToState().ToSpherical();
            return $"az {sph.AzimuthDeg:0}° · el {sph.ElevationDeg:0}° · d {sph.Distance:0.00}";
        }
    }

    public SpatialObjectState ToState() =>
        new SpatialObjectState(Id, _name, (float)_x, (float)_y, (float)_z, (float)_gain, (float)_size, _muted).Clamped();
}

public sealed class SpatialSandboxViewModel : ObservableObject, IDisposable
{
    private readonly ObjectRenderer _renderer = new(48000);
    private readonly DispatcherTimer _orbitTimer;
    private WasapiOut? _auditionOut;
    private SpatialObjectViewModel? _selectedObject;
    private bool _orbiting;
    private bool _auditioning;
    private double _roomSize = 0.35;
    private double _orbitPhase;
    private string _statusText = "Drag objects on the stage, adjust Z elevation, or export ADM XML.";
    private int _nextId = 4;
    private int _disposed;

    public SpatialSandboxViewModel()
    {
        var initial = SpatialSceneDocument.CreateDefault();
        foreach (var obj in initial.Objects)
        {
            Objects.Add(new SpatialObjectViewModel(obj, SyncRenderer));
        }
        _selectedObject = Objects.FirstOrDefault();

        AddObjectCommand = new RelayCommand(AddObject, () => Objects.Count < SpatialObjectState.MaxObjects);
        RemoveObjectCommand = new RelayCommand(RemoveSelectedObject, () => _selectedObject is not null);
        ToggleAuditionCommand = new RelayCommand(ToggleAudition);
        ExportAdmCommand = new RelayCommand(ExportAdmXml);
        ImportAdmCommand = new RelayCommand(ImportAdmXml);

        _orbitTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(40) };
        _orbitTimer.Tick += OnOrbitTick;

        SyncRenderer();
    }

    public ObservableCollection<SpatialObjectViewModel> Objects { get; } = new();

    public RelayCommand AddObjectCommand { get; }

    public RelayCommand RemoveObjectCommand { get; }

    public RelayCommand ToggleAuditionCommand { get; }

    public RelayCommand ExportAdmCommand { get; }

    public RelayCommand ImportAdmCommand { get; }

    public SpatialObjectViewModel? SelectedObject
    {
        get => _selectedObject;
        set
        {
            if (Set(ref _selectedObject, value))
            {
                Raise(nameof(HasSelection));
                RemoveObjectCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public bool HasSelection => _selectedObject is not null;

    public bool Orbiting
    {
        get => _orbiting;
        set
        {
            if (!Set(ref _orbiting, value))
            {
                return;
            }

            if (value) _orbitTimer.Start();
            else _orbitTimer.Stop();
        }
    }

    public bool Auditioning
    {
        get => _auditioning;
        private set
        {
            if (Set(ref _auditioning, value))
            {
                Raise(nameof(AuditionLabel));
            }
        }
    }

    public string AuditionLabel => _auditioning ? "Stop test tones" : "Audition in 3D";

    public double RoomSize
    {
        get => _roomSize;
        set
        {
            var clamped = Math.Clamp(value, 0.0, 1.0);
            if (Set(ref _roomSize, clamped))
            {
                _renderer.RoomSize = (float)clamped;
                Raise(nameof(RoomSizeText));
            }
        }
    }

    public string RoomSizeText => $"{_roomSize * 100:0}%";

    public string StatusText
    {
        get => _statusText;
        private set => Set(ref _statusText, value);
    }

    public string ObjectCountText => $"{Objects.Count} / {SpatialObjectState.MaxObjects}";

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _orbitTimer.Stop();
        StopAudition();
    }

    private void SyncRenderer()
    {
        _renderer.SetObjects(Objects.Select(o => o.ToState()).ToList());
        Raise(nameof(ObjectCountText));
    }

    private void AddObject()
    {
        if (Objects.Count >= SpatialObjectState.MaxObjects)
        {
            return;
        }

        var id = $"obj-{_nextId++}";
        var angle = (Objects.Count * 73) % 360 * Math.PI / 180.0;
        var state = new SpatialObjectState(
            id,
            $"Object {Objects.Count + 1}",
            (float)(Math.Sin(angle) * 0.65),
            (float)(Math.Cos(angle) * 0.65),
            0.0f);
        var vm = new SpatialObjectViewModel(state, SyncRenderer);
        Objects.Add(vm);
        SelectedObject = vm;
        SyncRenderer();
        AddObjectCommand.RaiseCanExecuteChanged();
        StatusText = $"Added {vm.Name}.";
    }

    private void RemoveSelectedObject()
    {
        if (_selectedObject is null)
        {
            return;
        }

        var name = _selectedObject.Name;
        Objects.Remove(_selectedObject);
        SelectedObject = Objects.FirstOrDefault();
        SyncRenderer();
        AddObjectCommand.RaiseCanExecuteChanged();
        StatusText = $"Removed {name}.";
    }

    private void ToggleAudition()
    {
        if (_auditioning)
        {
            StopAudition();
            StatusText = "Audition stopped.";
            return;
        }

        try
        {
            var output = new WasapiOut(NAudio.CoreAudioApi.AudioClientShareMode.Shared, 40);
            output.Init(new ObjectWaveProvider(_renderer));
            output.Play();
            _auditionOut = output;
            Auditioning = true;
            StatusText = "Playing live binaural 3D test tones on default output.";
        }
        catch (Exception ex)
        {
            StatusText = "Could not start audition: " + ex.Message;
        }
    }

    private void StopAudition()
    {
        var output = _auditionOut;
        _auditionOut = null;
        Auditioning = false;
        if (output is null)
        {
            return;
        }

        try
        {
            output.Stop();
        }
        catch
        {
        }
        output.Dispose();
    }

    private void OnOrbitTick(object? sender, EventArgs e)
    {
        if (_selectedObject is null)
        {
            return;
        }

        _orbitPhase += 0.06;
        _selectedObject.X = Math.Round(Math.Sin(_orbitPhase) * 0.8, 2);
        _selectedObject.Y = Math.Round(Math.Cos(_orbitPhase) * 0.8, 2);
        _selectedObject.Z = Math.Round(Math.Sin(_orbitPhase * 0.5) * 0.75, 2);
    }

    private void ExportAdmXml()
    {
        var dlg = new SaveFileDialog
        {
            Title = "Export ADM Scene XML",
            Filter = "ADM XML (*.xml)|*.xml|JSON Scene (*.json)|*.json",
            FileName = "soundshare-scene.xml"
        };

        if (dlg.ShowDialog() != true)
        {
            return;
        }

        try
        {
            var doc = new SpatialSceneDocument("SoundShare 3D Scene", 48000, Objects.Select(o => o.ToState()).ToList());
            var content = dlg.FileName.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
                ? doc.ToJson()
                : doc.ToAdmXml();
            File.WriteAllText(dlg.FileName, content);
            StatusText = $"Exported {Objects.Count} objects to {Path.GetFileName(dlg.FileName)}.";
        }
        catch (Exception ex)
        {
            StatusText = "Export failed: " + ex.Message;
        }
    }

    private void ImportAdmXml()
    {
        var dlg = new OpenFileDialog
        {
            Title = "Import ADM Scene",
            Filter = "Scene files (*.xml;*.json)|*.xml;*.json|All files (*.*)|*.*"
        };

        if (dlg.ShowDialog() != true)
        {
            return;
        }

        try
        {
            var text = File.ReadAllText(dlg.FileName);
            SpatialSceneDocument? doc;
            var ok = dlg.FileName.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
                ? SpatialSceneDocument.TryFromJson(text, out doc)
                : SpatialSceneDocument.TryFromAdmXml(text, out doc);

            if (!ok || doc is null)
            {
                StatusText = "Could not parse scene file.";
                return;
            }

            Objects.Clear();
            foreach (var obj in doc.Objects)
            {
                Objects.Add(new SpatialObjectViewModel(obj, SyncRenderer));
            }
            SelectedObject = Objects.FirstOrDefault();
            SyncRenderer();
            AddObjectCommand.RaiseCanExecuteChanged();
            StatusText = $"Loaded {Objects.Count} objects from {Path.GetFileName(dlg.FileName)}.";
        }
        catch (Exception ex)
        {
            StatusText = "Import failed: " + ex.Message;
        }
    }

    private sealed class ObjectWaveProvider : IWaveProvider
    {
        private readonly ObjectRenderer _renderer;
        private readonly float[] _floatScratch = new float[8192];

        public ObjectWaveProvider(ObjectRenderer renderer)
        {
            _renderer = renderer;
            WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(renderer.SampleRate, 2);
        }

        public WaveFormat WaveFormat { get; }

        public int Read(byte[] buffer, int offset, int count)
        {
            var frames = count / 8;
            if (frames <= 0)
            {
                return 0;
            }

            var written = 0;
            while (written < frames)
            {
                var chunk = Math.Min(frames - written, _floatScratch.Length / 2);
                _renderer.RenderAuditionBuffer(_floatScratch, chunk);
                Buffer.BlockCopy(_floatScratch, 0, buffer, offset + written * 8, chunk * 8);
                written += chunk;
            }

            return frames * 8;
        }
    }
}

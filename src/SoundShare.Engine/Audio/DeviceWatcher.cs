using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;

namespace SoundShare.Engine.Audio;

internal sealed class DeviceWatcher : IMMNotificationClient, IDisposable
{
    private const int DebounceMs = 250;

    private readonly MMDeviceEnumerator _enumerator;
    private readonly object _gate = new();
    private Timer? _debounceTimer;
    private bool _disposed;

    public DeviceWatcher(MMDeviceEnumerator enumerator)
    {
        _enumerator = enumerator;
        _enumerator.RegisterEndpointNotificationCallback(this);
    }

    public event EventHandler? Changed;

    public void OnDeviceStateChanged(string deviceId, DeviceState newState) => ScheduleRaise();

    public void OnDeviceAdded(string pwstrDeviceId) => ScheduleRaise();

    public void OnDeviceRemoved(string deviceId) => ScheduleRaise();

    public void OnDefaultDeviceChanged(DataFlow flow, Role role, string defaultDeviceId)
    {
        if (flow == DataFlow.Render)
        {
            ScheduleRaise();
        }
    }

    public void OnPropertyValueChanged(string pwstrDeviceId, PropertyKey key)
    {
    }

    private void ScheduleRaise()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            if (_debounceTimer is null)
            {
                _debounceTimer = new Timer(OnTimerFired, null, DebounceMs, Timeout.Infinite);
            }
            else
            {
                _debounceTimer.Change(DebounceMs, Timeout.Infinite);
            }
        }
    }

    private void OnTimerFired(object? state)
    {
        EventHandler? handler;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            handler = Changed;
        }

        handler?.Invoke(this, EventArgs.Empty);
    }

    public void Dispose()
    {
        Timer? timer;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            timer = _debounceTimer;
            _debounceTimer = null;
        }

        timer?.Dispose();

        try
        {
            _enumerator.UnregisterEndpointNotificationCallback(this);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[DeviceWatcher] unregister failed: {ex.Message}");
        }
    }
}

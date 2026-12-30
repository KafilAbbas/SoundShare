using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;

namespace SoundShare.Engine.Audio;

internal sealed class DeviceWatcher : IMMNotificationClient, IDisposable
{
    private readonly MMDeviceEnumerator _enumerator;
    private DateTime _lastRaised = DateTime.MinValue;
    private bool _disposed;

    public DeviceWatcher(MMDeviceEnumerator enumerator)
    {
        _enumerator = enumerator;
        _enumerator.RegisterEndpointNotificationCallback(this);
    }

    public event EventHandler? Changed;

    public void OnDeviceStateChanged(string deviceId, DeviceState newState) => Raise();

    public void OnDeviceAdded(string pwstrDeviceId) => Raise();

    public void OnDeviceRemoved(string deviceId) => Raise();

    public void OnDefaultDeviceChanged(DataFlow flow, Role role, string defaultDeviceId)
    {
        if (flow == DataFlow.Render)
        {
            Raise();
        }
    }

    public void OnPropertyValueChanged(string pwstrDeviceId, PropertyKey key) => Raise();

    private void Raise()
    {
        if (_disposed)
        {
            return;
        }

        var now = DateTime.UtcNow;
        if ((now - _lastRaised).TotalMilliseconds < 250)
        {
            return;
        }

        _lastRaised = now;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        try
        {
            _enumerator.UnregisterEndpointNotificationCallback(this);
        }
        catch
        {
        }
    }
}

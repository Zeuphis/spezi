using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;

namespace Spezi.Core.Recording;

// One app-wide IMMNotificationClient. Windows calls it on arbitrary MTA threads, so the callbacks only
// poke a debouncer; all real work happens once, about 500 ms after the last notification. No polling.
internal sealed class AudioDeviceWatcher
{
    public static AudioDeviceWatcher Instance { get; } = new();

    readonly object _gate = new();
    readonly Debouncer _debounce;
    MMDeviceEnumerator? _enumerator;
    Client? _client;
    bool _registrationFailed;
    Action? _changed;

    AudioDeviceWatcher() => _debounce = new Debouncer(TimeSpan.FromMilliseconds(500), Raise);

    public void Subscribe(Action handler)
    {
        lock (_gate)
        {
            _changed += handler;
            if (_client != null || _registrationFailed) return;
            try
            {
                _enumerator = new MMDeviceEnumerator();
                _client = new Client(_debounce.Trigger);
                _enumerator.RegisterEndpointNotificationCallback(_client);
            }
            catch (Exception ex)
            {
                _registrationFailed = true;
                AppLog.Error("Audio device notifications are unavailable.", ex);
            }
        }
    }

    public void Unsubscribe(Action handler)
    {
        lock (_gate) _changed -= handler;
    }

    void Raise()
    {
        Action? handlers;
        lock (_gate) handlers = _changed;
        if (handlers == null) return;
        foreach (var handler in handlers.GetInvocationList().Cast<Action>())
        {
            try { handler(); }
            catch (Exception ex) { AppLog.Error("Audio device change handler failed.", ex); }
        }
    }

    sealed class Client(Action poke) : IMMNotificationClient
    {
        public void OnDeviceStateChanged(string deviceId, DeviceState newState) => poke();
        public void OnDeviceAdded(string deviceId) => poke();
        public void OnDeviceRemoved(string deviceId) => poke();
        public void OnDefaultDeviceChanged(DataFlow flow, Role role, string defaultDeviceId)
        {
            // Only the roles Spezi uses; the communications default does not move the recording.
            if (role != Role.Communications) poke();
        }
        public void OnPropertyValueChanged(string deviceId, PropertyKey key) { }
    }
}

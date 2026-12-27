using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;
using NAudio.Wave;

namespace Spezi.Core.Recording;

internal sealed class AudioEngine : IDisposable
{
    const int Rate = AacEncoder.SampleRate;
    static readonly Guid IeeeFloatSubformat = new("00000003-0000-0010-8000-00aa00389b71");
    readonly object _gate = new();
    readonly AutoResetEvent _mixWake = new(false);
    readonly List<CaptureSlot> _slots = [];
    CaptureSlot[] _activeSlots = [];
    // Device changes: the watcher debounces Windows notifications; Rebind swaps only the affected captures.
    readonly object _rebindGate = new();
    readonly Action _deviceHandler;
    AppSettings? _settings;
    AudioDeviceSelection? _selection;
    Timer? _retryTimer;
    int _rebindAttempt;
    long _lastFaultTick;
    Thread? _mixThread;
    Thread? _applicationThread;
    CancellationTokenSource? _applicationStop;
    ConcurrentDictionary<string, double>? _applicationGains;
    volatile bool _applicationMode;
    volatile bool _running;
    long _mixedFrames;
    MediaClock? _clock;
    bool _silenceOnly;
    long _lastAudible = long.MinValue;
    string _modeText = "";
    string[] _selectedApps = [];
    // Push to talk: virtual key that opens the microphone, 0 = off. Read once per 20 ms mix block.
    volatile int _pushToTalkKey;
    long _pushToTalkUntil = long.MinValue;
    float _pushToTalkLevel = 1;
    // The mix runs about 100 ms behind capture, so keep the mic open a little after release.
    const long PushToTalkRelease = 200 * TimeSpan.TicksPerMillisecond;

    AudioTrackKind[] _tracks = AudioTrackLayout.MixOnly;

    // (track index, 16-bit stereo PCM, timestamp). Every track is raised for every block, silent or not.
    // The buffer is reused for the next block.
    public event Action<int, byte[], long>? PcmReady;
    // (message, isWarning): a device was switched or lost while recording.
    public event Action<string, bool>? DeviceSwitched;
    public event Action<string>? ApplicationUnavailable;
    public IReadOnlyList<AudioLevel> Levels { get; private set; } = [];

    // Media-clock time of the newest mixed block that was not digital silence; MinValue = none yet.
    public long LastAudibleAt => Volatile.Read(ref _lastAudible);
    // True when settings ask for any audio (system/app audio or microphone).
    public bool ExpectsAudio { get; private set; }

    // One-line summary of the configured audio mode and the sources currently attached (for the log).
    public string DescribeSources()
    {
        var active = Volatile.Read(ref _activeSlots).Select(s => (s.Microphone ? "mic " : s.Id.StartsWith("app:", StringComparison.Ordinal) ? "app " : "output ") + s.Name).ToArray();
        return $"{_modeText}; active: {(active.Length == 0 ? "none" : string.Join(", ", active))}";
    }

    public AudioEngine()
    {
        _deviceHandler = OnDevicesChanged;
        AudioDeviceWatcher.Instance.Subscribe(_deviceHandler);
    }

    public static IReadOnlyList<AudioDeviceEntry> ListDevices()
    {
        using var enumerator = new MMDeviceEnumerator();
        var list = new List<AudioDeviceEntry>();
        string? defaultRender = null;
        string? defaultCapture = null;
        try { defaultRender = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia).ID; } catch { /* no device */ }
        try { defaultCapture = enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Multimedia).ID; } catch { /* no device */ }

        foreach (var device in enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
        {
            list.Add(new AudioDeviceEntry
            {
                Id = device.ID,
                Name = device.FriendlyName,
                IsMicrophone = false,
                IsDefault = device.ID == defaultRender
            });
            device.Dispose();
        }

        foreach (var device in enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active))
        {
            list.Add(new AudioDeviceEntry
            {
                Id = device.ID,
                Name = device.FriendlyName,
                IsMicrophone = true,
                IsDefault = device.ID == defaultCapture
            });
            device.Dispose();
        }

        return list;
    }

    public void Start(AppSettings settings, MediaClock clock, CaptureSelection? captureSelection = null)
    {
        Stop();
        if (settings.CaptureSystemAudio != false && settings.AudioMode == AudioCaptureMode.Applications && !ProcessLoopbackCapture.IsSupported)
            throw new NotSupportedException("App audio requires Windows 11 or Windows build 20348 or later. Use all system audio on this PC.");
        _clock = clock;
        _tracks = AudioTrackLayout.Resolve(settings);
        _applicationMode = settings.AudioMode == AudioCaptureMode.Applications;
        _pushToTalkKey = PushToTalkKeyOf(settings);
        _pushToTalkUntil = long.MinValue;
        _pushToTalkLevel = _pushToTalkKey == 0 ? 1 : 0;
        Volatile.Write(ref _lastAudible, long.MinValue);
        ExpectsAudio = settings.CaptureSystemAudio != false || settings.RecordMicrophone;
        _selectedApps = settings.AudioApplicationIds.ToArray();
        _modeText = (settings.CaptureSystemAudio == false ? "system audio off"
            : _applicationMode ? "selected apps [" + string.Join(", ", _selectedApps) + "]" : "all output devices")
            + ", microphone " + (settings.RecordMicrophone ? (_pushToTalkKey != 0 ? $"push to talk (key 0x{_pushToTalkKey:X2})" : "on") : "off");
        _silenceOnly = Environment.GetEnvironmentVariable("SPEZI_SILENCE") == "1";
        if (_silenceOnly)
        {
            _running = true;
            _mixedFrames = 0;
            _mixThread = new Thread(MixLoop) { IsBackground = true, Name = "Spezi Audio" };
            _mixThread.Start();
            return;
        }
        _settings = settings;
        _selection = AudioDeviceSelection.From(settings);
        foreach (var wanted in AudioDeviceResolver.Resolve(ListDevices(), _selection))
            AddSlot(wanted.Entry, wanted.Microphone, settings.GainFor(wanted.Entry.Id));

        foreach (var slot in _slots) slot.Mono = settings.MicrophoneMono;
        if (settings.RecordMicrophone && !_slots.Any(s => s.Microphone))
            AppLog.Info("Audio: microphone is on but no microphone could be opened.");
        AppLog.Info("Audio sources: " + DescribeSources());
        _running = true;
        _mixedFrames = 0;
        _mixThread = new Thread(MixLoop) { IsBackground = true, Name = "Spezi Audio" };
        _mixThread.Start();
        if (settings.CaptureSystemAudio != false && settings.AudioMode == AudioCaptureMode.Applications)
        {
            var selection = settings.AudioApplicationIds.ToArray();
            var gains = new ConcurrentDictionary<string, double>(selection.ToDictionary(id => id, settings.GainFor, StringComparer.OrdinalIgnoreCase), StringComparer.OrdinalIgnoreCase);
            _applicationGains = gains;
            _applicationStop = new CancellationTokenSource();
            var cancellation = _applicationStop.Token;
            // Discovery and activation stay off the UI and mix threads. New app processes
            // are attached automatically; they never trigger whole-device capture.
            _applicationThread = new Thread(() => WatchApplications(selection, gains, clock, captureSelection, cancellation))
                { IsBackground = true, Name = "Spezi Audio Apps" };
            _applicationThread.SetApartmentState(ApartmentState.MTA);
            _applicationThread.Start();
        }
    }

    static int PushToTalkKeyOf(AppSettings settings) =>
        settings.RecordMicrophone && settings.PushToTalk && settings.PushToTalkKey is > 0 and < 256 ? settings.PushToTalkKey : 0;

    // Microphone gain for this block: 1 while the key is held (plus a short release tail), else 0.
    float PushToTalkTarget(long now)
    {
        var key = _pushToTalkKey;
        if (key == 0) return 1;
        if ((GetAsyncKeyState(key) & 0x8000) != 0) _pushToTalkUntil = now + PushToTalkRelease;
        return now <= _pushToTalkUntil ? 1 : 0;
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    static extern short GetAsyncKeyState(int virtualKey);

    public void UpdateGains(AppSettings settings)
    {
        _pushToTalkKey = PushToTalkKeyOf(settings);
        lock (_gate)
        {
            if (_applicationGains != null)
                foreach (var id in _applicationGains.Keys) _applicationGains[id] = settings.GainFor(id);
            foreach (var slot in _slots)
            {
                slot.Gain = settings.GainFor(slot.GainId);
                slot.Mono = settings.MicrophoneMono;
            }
        }
    }

    public void RemoveDevice(string deviceId)
    {
        CaptureSlot? removed = null;
        lock (_gate)
        {
            removed = _slots.FirstOrDefault(s => s.Id == deviceId);
            if (removed != null)
            {
                _slots.Remove(removed);
                Volatile.Write(ref _activeSlots, _slots.ToArray());
            }
        }
        if (removed != null)
            ThreadPool.QueueUserWorkItem(_ => removed.Dispose());
    }

    bool AddSlot(AudioDeviceEntry entry, bool microphone, double gain)
    {
        MMDevice? device = null;
        IWaveIn? capture = null;
        try
        {
            // A short-lived enumerator: Windows device objects must not be shared with the UI thread's apartment.
            using (var enumerator = new MMDeviceEnumerator()) device = enumerator.GetDevice(entry.Id);
            capture = microphone ? new WasapiCapture(device) : new WasapiLoopbackCapture(device);
            var slot = new CaptureSlot(entry.Id, entry.Name, microphone, gain, capture.WaveFormat)
                { Track = AudioTrackLayout.IndexFor(_tracks, microphone, entry.Id) };
            capture.DataAvailable += (_, args) =>
            {
                var stamp = _clock?.Now() ?? 0;
                var duration = args.BytesRecorded * 10_000_000L / Math.Max(1, slot.SourceFormat.AverageBytesPerSecond);
                slot.Append(args.Buffer, args.BytesRecorded, stamp - duration);
            };
            capture.RecordingStopped += (_, args) =>
            {
                // AUDCLNT_E_DEVICE_INVALIDATED (unplugged, disabled, format changed) ends the stream with an exception.
                if (args.Exception == null || slot.IsDisposed) return;
                slot.Faulted = true;
                AppLog.Error("Audio device stopped: " + entry.Name, args.Exception);
                ScheduleRebind();
            };
            capture.StartRecording();
            slot.Capture = capture;
            slot.Device = device;
            device = null;
            lock (_gate)
            {
                _slots.Add(slot);
                Volatile.Write(ref _activeSlots, _slots.ToArray());
            }
            return true;
        }
        catch (Exception ex)
        {
            capture?.Dispose();
            device?.Dispose();
            AppLog.Error("Audio device could not be opened: " + entry.Name, ex);
            return false;
        }
    }

    // Debounced device notification: the worker (timer pool thread) re-evaluates the devices once.
    void OnDevicesChanged()
    {
        if (!_running || _silenceOnly) return;
        _rebindAttempt = 0;
        Rebind();
    }

    // Retry after a failed rebind or a broken stream, with bounded backoff (see RebindBackoff).
    void ScheduleRebind()
    {
        lock (_rebindGate)
        {
            if (!_running) return;
            var now = Environment.TickCount64;
            if (now - _lastFaultTick > 60_000) _rebindAttempt = 0;
            _lastFaultTick = now;
            _rebindAttempt++;
            if (RebindBackoff.Delay(_rebindAttempt) is not { } delay)
            {
                AppLog.Info("Audio devices: giving up after repeated failures; waiting for the next device change.");
                return;
            }
            _retryTimer ??= new Timer(_ => { if (_running) Rebind(); }, null, Timeout.Infinite, Timeout.Infinite);
            _retryTimer.Change(delay, Timeout.InfiniteTimeSpan);
        }
    }

    void Rebind()
    {
        lock (_rebindGate)
        {
            if (!_running || _silenceOnly || _selection == null || _settings == null) return;
            IReadOnlyList<AudioDeviceEntry> devices;
            try { devices = ListDevices(); }
            catch (Exception ex)
            {
                AppLog.Error("Audio devices could not be listed.", ex);
                ScheduleRebind();
                return;
            }

            CaptureSlot[] current;
            lock (_gate) current = _slots.Where(s => !s.Id.StartsWith("app:", StringComparison.Ordinal)).ToArray();
            var (add, remove) = AudioDeviceResolver.Diff(current.Select(s => (s.Id, s.Faulted)), AudioDeviceResolver.Resolve(devices, _selection));
            if (add.Count == 0 && remove.Count == 0) return;

            // Remove first, then open the replacement. The mix keeps running: a slot without data contributes
            // silence, and new data is placed by its media-clock timestamp, so the timeline stays continuous.
            var removedNames = current.Where(s => remove.Contains(s.Id)).Select(s => (s.Name, s.Microphone)).ToList();
            foreach (var id in remove) RemoveDevice(id);
            var failed = false;
            var switched = new List<string>();
            foreach (var wanted in add)
            {
                if (AddSlot(wanted.Entry, wanted.Microphone, _settings.GainFor(wanted.Entry.Id)))
                {
                    AppLog.Info(wanted.Microphone ? $"Microphone -> {wanted.Entry.Name}" : $"Audio device changed: output -> {wanted.Entry.Name}");
                    switched.Add(wanted.Entry.Name);
                }
                else failed = true;
            }

            if (switched.Count > 0)
                DeviceSwitched?.Invoke($"Audio device switched to {string.Join(", ", switched)}.", false);
            else if (removedNames.Count > 0)
            {
                var names = string.Join(", ", removedNames.Select(n => n.Name).Distinct());
                AppLog.Info($"Audio device removed: {names}; recording continues without it until a device is available.");
                DeviceSwitched?.Invoke($"The audio device “{names}” is no longer available. Recording will continue without it.", true);
            }
            if (failed) ScheduleRebind();
        }
    }

    void WatchApplications(string[] selection, ConcurrentDictionary<string, double> gains, MediaClock clock, CaptureSelection? captureSelection, CancellationToken cancellation)
    {
        var trackGame = selection.Contains(AudioApplicationEntry.GameId, StringComparer.OrdinalIgnoreCase);
        var gameId = 0;
        string? gameName = null;
        var retryAt = new Dictionary<string, long>();
        var notified = new HashSet<string>();
        var lastLoggedGame = -1;
        var rejected = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (!cancellation.IsCancellationRequested)
        {
            try
            {
                var processes = ApplicationAudioCatalog.Snapshot();
                var currentGame = trackGame ? GameTitles.DetectProcessId(captureSelection) : 0;
                if (currentGame != 0) { gameId = currentGame; gameName = processes.FirstOrDefault(p => p.Id == gameId)?.Name; }
                else if (trackGame)
                {
                    // Not in front yet (or the front window is not recognised): a known game that is already running still counts.
                    if (gameId == 0 && processes.FirstOrDefault(p => GameTitles.IsKnownGameProcess(p.Name)) is { } known) { gameId = known.Id; gameName = known.Name; }
                    // Diagnostics: say once per name why the front window was not taken as the game (capped).
                    else if (gameId == 0 && rejected.Count < 8 && GameTitles.ForegroundProcessName(captureSelection) is { } front && rejected.Add(front))
                        AppLog.Info($"Game audio: front window '{front}' is not treated as a game (needs a known game or a fullscreen window).");
                }
                if (!processes.Any(p => p.Id == gameId && p.Name == gameName)) gameId = 0;
                if (trackGame && gameId != lastLoggedGame)
                {
                    lastLoggedGame = gameId;
                    AppLog.Info(gameId == 0 ? "Game audio: no game detected." : $"Game audio: following {gameName} (PID {gameId}).");
                }
                var targets = ApplicationAudioCatalog.ResolveTargets(selection, processes, gameId);
                var desired = targets.Select(t => t.SlotId).ToHashSet();
                CaptureSlot[] existing;
                lock (_gate) existing = _slots.Where(s => s.Id.StartsWith("app:", StringComparison.Ordinal)).ToArray();
                foreach (var old in existing) if (!desired.Contains(old.Id)) RemoveDevice(old.Id);
                foreach (var stale in retryAt.Keys.Where(key => !desired.Contains(key)).ToArray()) { retryAt.Remove(stale); notified.Remove(stale); }
                foreach (var target in targets)
                {
                    if (cancellation.IsCancellationRequested) break;
                    lock (_gate) if (_slots.Any(s => s.Id == target.SlotId)) continue;
                    if (retryAt.TryGetValue(target.SlotId, out var retry) && Environment.TickCount64 < retry) continue;
                    if (!AddApplicationSlot(target, gains.GetValueOrDefault(target.SourceId, 1), clock, cancellation))
                    {
                        retryAt[target.SlotId] = Environment.TickCount64 + 10_000;
                        if (!cancellation.IsCancellationRequested && notified.Add(target.SlotId)) ApplicationUnavailable?.Invoke(target.Name);
                    }
                    else retryAt.Remove(target.SlotId);
                }
            }
            catch (Exception ex) { AppLog.Error("Audio app discovery failed.", ex); }
            if (cancellation.IsCancellationRequested) break;
            cancellation.WaitHandle.WaitOne(2000);
        }
    }

    bool AddApplicationSlot(ApplicationAudioCatalog.AudioProcessTarget target, double gain, MediaClock clock, CancellationToken cancellation)
    {
        var capture = new ProcessLoopbackCapture(target.Id, clock);
        var slot = new CaptureSlot(target.SlotId, target.Name, false, gain, capture.WaveFormat, target.SourceId)
            { Capture = capture, Track = AudioTrackLayout.IndexFor(_tracks, false, target.SourceId) };
        capture.PacketAvailable += (buffer, count, timestamp) => slot.Append(buffer, count, timestamp);
        capture.RecordingStopped += (_, args) =>
        {
            if (args.Exception == null || cancellation.IsCancellationRequested) return;
            AppLog.Error("Audio app stopped: " + target.Name, args.Exception);
            RemoveDevice(slot.Id);
        };
        try
        {
            capture.StartRecording();
            lock (_gate)
            {
                if (cancellation.IsCancellationRequested) { slot.Dispose(); return false; }
                _slots.Add(slot);
                Volatile.Write(ref _activeSlots, _slots.ToArray());
            }
            AppLog.Info($"App audio attached: {target.Name}, PID={target.Id}");
            return true;
        }
        catch (Exception ex) { slot.Dispose(); AppLog.Error("Audio app could not be captured: " + target.Name, ex); return false; }
    }

    void MixLoop()
    {
        using var timer = new CaptureTimer(_mixWake);
        const int frames = 960;
        // WASAPI delivers completed blocks after their position on the media clock.
        // Read a short distance behind capture instead of repeatedly reading future data.
        const long captureLatency = 100 * TimeSpan.TicksPerMillisecond;
        var mixes = _tracks.Select(_ => new float[frames * 2]).ToArray();
        var mixed = mixes[0];
        var channel = new float[frames * 2];
        var pcm = new byte[frames * 2 * 2];
        var levels = new List<AudioLevel>();
        while (_running)
        {
            var start = _mixedFrames * 10_000_000L / Rate;
            var readyAt = start + frames * 10_000_000L / Rate + captureLatency;
            while (_running && (_clock?.Now() ?? readyAt) < readyAt)
                timer.WaitFor(readyAt - (_clock?.Now() ?? readyAt));
            if (!_running)
                break;
            try
            {
            foreach (var mix in mixes) Array.Clear(mix);
            levels.Clear();
            var slots = Volatile.Read(ref _activeSlots);
            // Push to talk: ramp the microphone over one block instead of switching hard (no clicks).
            var talkFrom = _pushToTalkLevel;
            var talkTo = PushToTalkTarget(_clock?.Now() ?? 0);
            _pushToTalkLevel = talkTo;

            foreach (var slot in slots)
            {
                var got = slot.Read(start, frames, channel);
                var peak = 0f;
                var muted = slot.Microphone && talkFrom == 0 && talkTo == 0;
                if (got && !muted)
                {
                    var gain = (float)slot.Gain;
                    var own = slot.Track > 0 && slot.Track < mixes.Length ? mixes[slot.Track] : null;
                    var ramp = slot.Microphone && talkFrom != talkTo;
                    for (var i = 0; i < mixed.Length; i++)
                    {
                        var level = ramp ? talkFrom + (talkTo - talkFrom) * (i / (float)mixed.Length) : slot.Microphone ? talkTo : 1f;
                        var sample = channel[i] * gain * level;
                        mixed[i] += sample;
                        if (own != null) own[i] += sample;
                        var abs = Math.Abs(sample);
                        if (abs > peak)
                            peak = abs;
                    }
                }
                slot.Peak = Math.Max(peak, slot.Peak * 0.82f);
                levels.Add(new AudioLevel
                {
                    DeviceId = slot.GainId,
                    Name = slot.Name,
                    IsMicrophone = slot.Microphone,
                    Peak = Math.Clamp(slot.Peak, 0, 1),
                    Active = got
                });
            }

            Levels = levels.ToArray();
            for (var track = 0; track < mixes.Length; track++)
            {
                var audible = ToPcm16(mixes[track], pcm);
                if (audible && track == 0) Volatile.Write(ref _lastAudible, start);
                PcmReady?.Invoke(track, pcm, start);
            }
            }
            catch (Exception ex)
            {
                // An unhandled exception on this background thread would terminate the whole app.
                AppLog.Error("Audio mix failed; skipping one block.", ex);
            }
            _mixedFrames += frames;

            var target = _clock?.Now() ?? start;
            var ahead = start + frames * 10_000_000L / Rate - target;
            if (ahead > 2_0000)
                Thread.Sleep((int)Math.Min(30, ahead / 10_000));
        }
    }

    // Soft-limits and converts one block; returns whether it contains more than digital silence.
    static bool ToPcm16(float[] mixed, byte[] pcm)
    {
        var audible = false;
        for (var i = 0; i < mixed.Length; i++)
        {
            // Silent isolated tracks are common, and Tanh(0) is 0.
            var sample = mixed[i] == 0 ? 0 : Math.Tanh(mixed[i]);
            var value = (short)Math.Clamp((int)Math.Round(sample * 32767f), short.MinValue, short.MaxValue);
            if (value is > 3 or < -3) audible = true;
            pcm[i * 2] = (byte)value;
            pcm[i * 2 + 1] = (byte)(value >> 8);
        }
        return audible;
    }

    public void Stop()
    {
        _applicationStop?.Cancel();
        _applicationThread?.Join(TimeSpan.FromSeconds(6));
        _applicationThread = null;
        _applicationStop?.Dispose();
        _applicationStop = null;
        _applicationGains = null;
        _running = false;
        lock (_rebindGate)  // waits for a rebind in flight, so no slot is added after the teardown below
        {
            _retryTimer?.Dispose();
            _retryTimer = null;
        }
        _mixWake.Set();
        _mixThread?.Join(TimeSpan.FromSeconds(1));
        _mixThread = null;
        List<CaptureSlot> slots;
        lock (_gate)
        {
            slots = _slots.ToList();
            _slots.Clear();
            Volatile.Write(ref _activeSlots, []);
        }
        foreach (var slot in slots)
            slot.Dispose();
        Levels = [];
    }

    public void Dispose()
    {
        Stop();
        AudioDeviceWatcher.Instance.Unsubscribe(_deviceHandler);
        _mixWake.Dispose();
    }

    sealed class CaptureSlot : IDisposable
    {
        readonly object _bufferGate = new();
        float[] _samples = new float[Rate * 2];
        float[] _converted = [];
        int _count;
        long _origin = long.MinValue;
        float _resamplePhase;
        float _lastLeft;
        float _lastRight;

        public string Id { get; }
        public string GainId { get; }
        public string Name { get; }
        public bool Microphone { get; }
        // Isolated track this source also goes to; 0 = mix only.
        public int Track { get; init; }
        public double Gain;
        public volatile bool Mono = true;
        public float Peak;
        public WaveFormat SourceFormat { get; }
        public IWaveIn? Capture;
        public MMDevice? Device;

        public CaptureSlot(string id, string name, bool microphone, double gain, WaveFormat format, string? gainId = null)
        {
            Id = id;
            GainId = gainId ?? id;
            Name = name;
            Microphone = microphone;
            Gain = gain;
            SourceFormat = format;
        }

        public void Append(byte[] buffer, int count, long timestamp)
        {
            if (_disposed)
                return;
            lock (_bufferGate)
            {
                var converted = ToStereo48(buffer, count);
                if (_origin == long.MinValue)
                    _origin = timestamp;
                else
                {
                    var expected = _origin + _count * 10_000_000L / Rate;
                    var gapFrames = (int)((timestamp - expected) * Rate / 10_000_000L);
                    // Loopback can stop sending buffers while an endpoint is silent.
                    // A new burst must retain its real position, even after a long pause.
                    if (gapFrames > Rate)
                    {
                        _origin = timestamp;
                        _count = 0;
                    }
                    else if (gapFrames > Rate / 100)
                        AppendSilence(gapFrames);
                    else if (gapFrames < -converted.Length / 2)
                        return;
                }

                Ensure(_count + converted.Length / 2);
                converted.CopyTo(_samples.AsSpan(_count * 2));
                _count += converted.Length / 2;
                if (_count > Rate * 5)
                {
                    var drop = _count - Rate * 2;
                    Buffer.BlockCopy(_samples, drop * 2 * sizeof(float), _samples, 0, (_count - drop) * 2 * sizeof(float));
                    _count -= drop;
                    _origin += drop * 10_000_000L / Rate;
                }
            }
        }

        public bool Read(long timestamp, int frames, float[] destination)
        {
            lock (_bufferGate)
            {
                Array.Clear(destination);
                if (_origin == long.MinValue || _count == 0)
                    return false;
                var index = (int)((timestamp - _origin) * Rate / 10_000_000L);
                var destinationOffset = Math.Max(0, -index);
                if (destinationOffset >= frames)
                    return false;
                index = Math.Max(0, index);
                if (index >= _count)
                    return false;
                var available = Math.Min(frames - destinationOffset, _count - index);
                Buffer.BlockCopy(_samples, index * 2 * sizeof(float), destination, destinationOffset * 2 * sizeof(float), available * 2 * sizeof(float));
                var consumed = index + available;
                Buffer.BlockCopy(_samples, consumed * 2 * sizeof(float), _samples, 0, (_count - consumed) * 2 * sizeof(float));
                _count -= consumed;
                _origin += consumed * 10_000_000L / Rate;
                return available > 0;
            }
        }

        void AppendSilence(int frames)
        {
            Ensure(_count + frames);
            Array.Clear(_samples, _count * 2, frames * 2);
            _count += frames;
        }

        void Ensure(int frames)
        {
            if (_samples.Length >= frames * 2)
                return;
            var next = new float[Math.Max(frames * 2, _samples.Length * 2)];
            Buffer.BlockCopy(_samples, 0, next, 0, _count * 2 * sizeof(float));
            _samples = next;
        }

        ReadOnlySpan<float> ToStereo48(byte[] buffer, int count)
        {
            var format = SourceFormat;
            var bytesPerSample = Math.Max(1, format.BitsPerSample / 8);
            var channels = Math.Max(1, format.Channels);
            var frameSize = bytesPerSample * channels;
            var frames = count / frameSize;
            var isFloat = format.Encoding == WaveFormatEncoding.IeeeFloat ||
                format is WaveFormatExtensible extensible && extensible.SubFormat == IeeeFloatSubformat;
            var mono = Microphone && Mono;
            if (!mono && format.SampleRate == Rate && channels == 2 && bytesPerSample == 4 && isFloat)
                return MemoryMarshal.Cast<byte, float>(buffer.AsSpan(0, frames * frameSize));
            var capacity = checked(((int)Math.Ceiling(frames * (double)Rate / Math.Max(1, format.SampleRate)) + 4) * 2);
            if (_converted.Length < capacity) Array.Resize(ref _converted, Math.Max(capacity, _converted.Length * 2));
            var written = 0;
            var step = format.SampleRate / (float)Rate;
            for (var i = 0; i < frames; i++)
            {
                var left = ReadSample(buffer, i * frameSize, bytesPerSample, format);
                var right = channels > 1 ? ReadSample(buffer, i * frameSize + bytesPerSample, bytesPerSample, format) : left;
                if (mono && channels > 1)
                {
                    // Interfaces often expose a single mic as stereo with one
                    // silent channel. Center the mic before resampling/mixing;
                    // system and application audio keep their stereo image.
                    var sum = left + right;
                    for (var channel = 2; channel < channels; channel++)
                        sum += ReadSample(buffer, i * frameSize + channel * bytesPerSample, bytesPerSample, format);
                    left = right = sum / channels;
                }
                var position = _resamplePhase;
                if (format.SampleRate == Rate)
                {
                    _converted[written++] = left;
                    _converted[written++] = right;
                }
                else
                {
                    while (position < 1f)
                    {
                        var t = position;
                        _converted[written++] = _lastLeft + (left - _lastLeft) * t;
                        _converted[written++] = _lastRight + (right - _lastRight) * t;
                        position += step;
                    }
                    _resamplePhase = position - 1f;
                    _lastLeft = left;
                    _lastRight = right;
                }
            }
            return _converted.AsSpan(0, written);
        }

        static float ReadSample(byte[] buffer, int offset, int bytes, WaveFormat format)
        {
            if (offset + bytes > buffer.Length)
                return 0;
            var isFloat = format.Encoding == WaveFormatEncoding.IeeeFloat ||
                format is WaveFormatExtensible extensible && extensible.SubFormat == IeeeFloatSubformat;
            if (isFloat && bytes >= 4)
                return BitConverter.ToSingle(buffer, offset);
            if (bytes == 1)
                return (buffer[offset] - 128) / 128f;
            if (bytes == 2)
                return BitConverter.ToInt16(buffer, offset) / 32768f;
            if (bytes == 3)
                return ((buffer[offset] | buffer[offset + 1] << 8 | buffer[offset + 2] << 16) << 8 >> 8) / 8388608f;
            if (bytes == 4)
                return BitConverter.ToInt32(buffer, offset) / 2147483648f;
            return 0;
        }

        volatile bool _disposed;
        public volatile bool Faulted;
        public bool IsDisposed => _disposed;

        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;
            try { Capture?.StopRecording(); } catch { /* already stopped */ }
            Capture?.Dispose();
            Device?.Dispose();
        }
    }
}

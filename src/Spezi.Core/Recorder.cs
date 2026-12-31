using System.Diagnostics;
using System.Runtime.InteropServices;
using Vortice.Direct3D11;
using Vortice.MediaFoundation;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Spezi.Core.Recording;

namespace Spezi.Core;

public sealed partial class Recorder : IDisposable
{
    readonly object _gate = new();
    readonly ReplayBuffer _replay = new();
    readonly AudioEngine _audio = new();
    readonly string _sessionRoot;
    GraphicsDevice? _graphics;
    ColorConverter? _converter;
    H264Encoder? _videoEncoder;
    // One encoder per audio track; index 0 is the full mix.
    AacEncoder[] _audioEncoders = [];
    FramePump? _pump;
    SegmentedSession? _session;
    Task<string?>? _sessionStopTask;
    MediaClock? _clock;
    FrameStats? _frameStats;
    RecordingRequest? _request;
    bool _replayEnabled;
    bool _sessionEnabled;
    bool _audioTest;
    bool _pipeline;
    long _sessionStart;
    long _encodedFrames;
    long _captureWindowStart;
    int _captureWindowCount;
    int _encodedWindowCount;
    double _captureFps;
    double _encodedFps;
    bool _diskWarned;
    readonly Action _deviceChanged;
    string? _replayGameTitle;
    long _gameLastSeen;

    public event EventHandler<RecorderNotice>? Notice;
    // Windows audio devices changed (debounced, raised on a pool thread): device lists in the UI are stale.
    public event Action? AudioDevicesChanged;

    public Recorder() : this(null) { }

    internal Recorder(string? sessionRoot)
    {
        _sessionRoot = sessionRoot ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Spezi", "sessions");
        MfBootstrap.Ensure();
        _audio.PcmReady += OnPcm;
        _audio.DeviceSwitched += (message, warning) => Raise(warning ? NoticeKind.AudioDeviceLost : NoticeKind.Information, message);
        _deviceChanged = () => AudioDevicesChanged?.Invoke();
        AudioDeviceWatcher.Instance.Subscribe(_deviceChanged);
        _stallTimer = new Timer(_ => CheckPicture(), null, 1000, 1000);
        _audio.ApplicationUnavailable += name => Raise(NoticeKind.AudioDeviceLost, $"Audio from “{name}” could not be started. Spezi will retry.");
    }

    public IReadOnlyList<EncoderDescription> DetectEncoders()
    {
        var displays = CaptureSources.ListDisplays();
        uint vendor = 0;
        if (displays.Count > 0)
        {
            using var device = GraphicsDevice.CreateForMonitor(displays[0].MonitorHandle);
            vendor = device.VendorId;
        }
        return EncoderCatalog.Detect(vendor);
    }

    public bool SoftwareEncoderAvailable() => EncoderCatalog.HasSoftwareEncoder();

    public IReadOnlyList<AudioDeviceEntry> ListAudioDevices() => AudioEngine.ListDevices();
    public IReadOnlyList<AudioApplicationEntry> ListAudioApplications(IEnumerable<string>? selected = null) => ApplicationAudioCatalog.ListApplications(selected);
    public bool ApplicationAudioSupported => ProcessLoopbackCapture.IsSupported;
    public IReadOnlyList<DisplayEntry> ListDisplays() => CaptureSources.ListDisplays();
    public IReadOnlyList<WindowEntry> ListWindows() => CaptureSources.ListWindows();

    public void StartReplay(RecordingRequest request)
    {
        if (GetSnapshot().AudioTestActive) StopAudioTest();
        StartGuarded(() =>
        {
            EnsureCompatible(request);
            _request = request;
            _replay.Configure(request.ReplayDuration, request.Settings.VideoBitrateKbps);
            if (!_pipeline)
                StartPipeline(request);
            _replayGameTitle = request.GameTitle;
            _gameLastSeen = _clock?.Now() ?? 0;
            _replayEnabled = true;
        });
        Raise(NoticeKind.ReplayStarted, $"Replay is on. Clip length: {AppSettings.ReplayDurationText(request.Settings.ReplaySeconds)}");
    }

    public void StopReplay()
    {
        var stopPipeline = false;
        lock (_gate)
        {
            _replayEnabled = false;
            _replay.Clear();
            stopPipeline = _pipeline && !_sessionEnabled && !_audioTest;
        }
        if (stopPipeline)
            StopPipeline();
        Raise(NoticeKind.ReplayStopped, "Replay stopped.");
    }

    public Task<string?> SaveClipAsync(string? gameTitle = null)
    {
        EncodedPacket[] video;
        EncodedPacket[] audio;
        TimeSpan buffered;
        IMFMediaType? videoType;
        IMFMediaType? audioType;
        string directory;
        FrameStats? stats;
        long audibleAt;
        bool expectsAudio;
        string audioSources;
        string[] trackNames;
        lock (_gate)
        {
            if (!_replayEnabled)
                throw new InvalidOperationException("Replay is not active.");
            trackNames = _trackNames;
            (video, audio, buffered) = _replay.Snapshot();
            videoType = CloneType(_videoEncoder?.OutputType);
            audioType = CloneType(_audioEncoders.FirstOrDefault()?.OutputType);
            stats = _frameStats;
            audibleAt = _audio.LastAudibleAt;
            expectsAudio = _audio.ExpectsAudio;
            audioSources = _audio.DescribeSources();
            directory = _request?.Settings.OutputDirectory ?? SettingsStore.Load().OutputDirectory;
            gameTitle ??= video.Length > 0 && _gameLastSeen >= video[0].Timestamp ? _replayGameTitle : null;
        }

        if (video.Length == 0 || videoType == null)
        {
            videoType?.Dispose();
            audioType?.Dispose();
            throw new InvalidOperationException("There is no picture in the replay buffer yet. Wait a moment and try again.");
        }

        return Task.Run(() =>
        {
            using (videoType)
            using (audioType)
            {
                directory = ClipLibrary.GameDirectory(directory, gameTitle);
                EnsureWritable(directory);
                var path = Path.Combine(directory, RecordingNames.Create("Clip", gameTitle));
                var pendingPath = PendingPath(path);
                WritePackets(pendingPath, videoType, audioType, video, audio, trackNames);
                File.Move(pendingPath, path);
                AppLog.Info(DescribeClip(video, stats));
                // Audio newer than the clip start means at least one audible block is inside the clip.
                var silent = expectsAudio && (audio.Length == 0 || audibleAt < video[0].Timestamp);
                if (silent) AppLog.Warn("Clip has no audible audio. " + audioSources);
                Raise(NoticeKind.ClipSaved, $"Clip saved ({FormatDuration(buffered)})." + (silent ? " No audio was captured. Check Settings › Audio." : ""), path);
                return (string?)path;
            }
        });
    }

    public void StartSession(RecordingRequest request)
    {
        if (GetSnapshot().AudioTestActive) StopAudioTest();
        var started = false;
        StartGuarded(() =>
        {
            EnsureCompatible(request);
            if (!_sessionEnabled)
            {
                _diskWarned = false;
                EnsureSessionDisk(request.Settings.OutputDirectory, starting: true);
            }
            _request = request;
            if (!_pipeline)
                StartPipeline(request);
            if (_sessionEnabled)
                return;
            var folder = Path.Combine(_sessionRoot,
                DateTime.Now.ToString("yyyyMMdd_HHmmss_fff") + "_" + Guid.NewGuid().ToString("N"));
            var recentGame = _replayEnabled && (_clock?.Now() ?? 0) - _gameLastSeen <= request.ReplayDuration.Ticks ? _replayGameTitle : null;
            _session = new SegmentedSession(folder, request.GameTitle ?? recentGame, Math.Max(1, _audioEncoders.Length), _trackNames);
            if (_videoEncoder?.OutputType != null)
                _session.SetTypes(_videoEncoder.OutputType, _audioEncoders.FirstOrDefault()?.OutputType);
            _sessionEnabled = true;
            _sessionStart = _clock?.Now() ?? 0;
            _videoEncoder?.RequestKeyframe();
            started = true;
        });
        if (started)
            Raise(NoticeKind.SessionStarted, "Recording started.");
    }

    public Task<string?> StopSessionAsync()
    {
        lock (_gate)
        {
            if (_sessionStopTask is { IsCompleted: false })
                return _sessionStopTask;
            _sessionStopTask = Task.Run(StopSession);
            return _sessionStopTask;
        }
    }

    string[] _trackNames = [];

    string? StopSession()
    {
        bool stopPipeline;
        lock (_gate)
            stopPipeline = _sessionEnabled && _pipeline && !_replayEnabled && !_audioTest;
        // Keep the session attached until both encoders have delivered queued samples.
        if (stopPipeline)
            StopPipeline();
        SegmentedSession? session;
        string directory;
        lock (_gate)
        {
            if (!_sessionEnabled || _session == null)
                return null;
            session = _session;
            _session = null;
            _sessionEnabled = false;
            directory = _request?.Settings.OutputDirectory ?? SettingsStore.Load().OutputDirectory;
        }

            string? path = null;
            try
            {
                var parts = session.Finish();
                if (parts.Count == 0)
                    throw new InvalidOperationException("The recording has no video frames yet. Wait briefly after starting and check the capture source.");
                directory = ClipLibrary.GameDirectory(directory, session.GameTitle);
                EnsureWritable(directory);
                var destination = Path.Combine(directory, RecordingNames.Create("Recording", session.GameTitle));
                var pendingPath = PendingPath(destination);
                SegmentedSession.Remux(parts, pendingPath, SegmentedSession.ReadTrackNames(session.DirectoryPath));
                File.Move(pendingPath, destination);
                path = destination;
                try { System.IO.Directory.Delete(session.DirectoryPath, true); } catch (Exception ex) { AppLog.Error("Session folder could not be removed; parts are kept.", ex); }
            }
            catch (Exception ex)
            {
                AppLog.Error("Session finalize failed.", ex);
                Raise(NoticeKind.Error, "The recording could not be fully saved. Existing parts are in the local session folder. " + ex.Message);
            }
            finally
            {
                session.Dispose();
            }

            if (path != null)
                Raise(NoticeKind.SessionStopped, "Recording saved.", path);
            return path;
    }

    public void StartAudioTest(AppSettings settings)
    {
        lock (_gate)
        {
            if (_pipeline)
                throw new InvalidOperationException("Audio testing is not needed while recording. The level meters are already active.");
            _clock = new MediaClock();
            _audio.Start(settings, _clock);
            _audioTest = true;
            _pipeline = true;
        }
    }

    public void StopAudioTest()
    {
        var stop = false;
        lock (_gate)
        {
            _audioTest = false;
            stop = _pipeline && !_replayEnabled && !_sessionEnabled;
        }
        if (stop)
            StopPipeline();
    }

    public void UpdateReplayDuration(int seconds, int bitrateKbps)
    {
        lock (_gate)
        {
            var duration = TimeSpan.FromSeconds(AppSettings.ValidReplaySeconds(seconds));
            if (_request != null) _request.ReplayDuration = duration;
            _replay.Configure(duration, bitrateKbps);
        }
    }

    public void UpdateGains(AppSettings settings) => _audio.UpdateGains(settings);

    public void UpdateGameTitle(string? title)
    {
        if (string.IsNullOrWhiteSpace(title)) return;
        lock (_gate)
        {
            _replayGameTitle = title;
            _gameLastSeen = _clock?.Now() ?? 0;
            _session?.SetGameTitle(title);
        }
    }

    public IReadOnlyList<string> RecoverInterrupted(string outputDirectory)
    {
        var recovered = SessionRecovery.Recover(_sessionRoot, outputDirectory);
        if (recovered.Count > 0)
            Raise(NoticeKind.RecoveredRecording, recovered.Count == 1
                ? "An interrupted recording was recovered."
                : $"{recovered.Count} interrupted recordings were recovered.");
        return recovered;
    }

    public RecorderSnapshot GetSnapshot()
    {
        lock (_gate)
        {
            var elapsed = _sessionEnabled && _clock != null
                ? TimeSpan.FromTicks(Math.Max(0, _clock.Now() - _sessionStart))
                : TimeSpan.Zero;
            return new RecorderSnapshot
            {
                PipelineRunning = _pipeline && !_audioTest,
                ReplayActive = _replayEnabled,
                SessionActive = _sessionEnabled,
                AudioTestActive = _audioTest,
                UsingSoftwareEncoder = _videoEncoder is { IsHardware: false },
                EncoderName = _videoEncoder?.Name ?? "",
                SessionElapsed = elapsed,
                ReplayBuffered = _replayEnabled ? _replay.Buffered : TimeSpan.Zero,
                ReplaySeconds = _request?.Settings.ReplaySeconds ?? 0,
                CaptureFps = _captureFps,
                EncodedFps = _encodedFps,
                DroppedFrames = _videoEncoder?.DroppedFrames ?? 0,
                ReplayBytes = _replay.Bytes,
                Levels = _audio.Levels
            };
        }
    }

    public bool IsBusy
    {
        get { lock (_gate) return _pipeline && !_audioTest; }
    }

    // Runs a start under the gate. When the pipeline fails halfway, everything it already
    // started (microphone, encoders) is stopped again. That happens outside the gate,
    // because stopping joins threads whose callbacks take the gate.
    void StartGuarded(Action start)
    {
        var halfStarted = false;
        try
        {
            lock (_gate)
            {
                try { start(); }
                catch
                {
                    // Also true when the pipeline runs but creating the session failed: nobody would stop it.
                    halfStarted = _pipeline
                        ? !_replayEnabled && !_sessionEnabled && !_audioTest
                        : _graphics != null || _videoEncoder != null || _audioEncoders.Length > 0 || _pump != null;
                    throw;
                }
            }
        }
        catch
        {
            if (halfStarted) StopPipeline();
            throw;
        }
    }

    void StartPipeline(RecordingRequest request)
    {
        EnsureWritable(request.Settings.OutputDirectory);
        EnsureDisk(request.Settings.OutputDirectory, starting: true);
        var hardware = EncoderCatalog.Detect(0);
        if (hardware.Count == 0 && !request.Settings.AllowSoftwareEncoder)
            throw new InvalidOperationException("No hardware encoder found. Enable software encoding only if you accept the additional CPU usage.");

        var (window, monitor) = OpenGraphics(request);
        _clock = new MediaClock();
        _frameStats = new FrameStats();
        var tracks = AudioTrackLayout.Resolve(request.Settings);
        _trackNames = AudioTrackLayout.Names(tracks);
        _audioEncoders = tracks.Select((_, track) => new AacEncoder(track)).ToArray();
        foreach (var encoder in _audioEncoders)
        {
            encoder.Packet += OnAudioPacket;
            encoder.Start();
        }
        AppLog.Info("Audio tracks: " + string.Join(", ", tracks));
        StartVideoEncoder(request);
        _session?.SetTypes(_videoEncoder!.OutputType!, _audioEncoders[0].OutputType);
        var isolate = Environment.GetEnvironmentVariable("SPEZI_ISOLATE") ?? "all";
        AppLog.Info("Isolate=" + isolate);
        if (isolate is "all" or "audio")
            _audio.Start(request.Settings, _clock, request.Capture);
        if (isolate is "all" or "video")
            StartPump(request, window, monitor);
        _pipeline = true;
        _encodedFrames = 0;
        _captureWindowStart = Environment.TickCount64;
        AppLog.Info("Pipeline started. Encoder=" + _videoEncoder!.Name);
    }

    (nint Window, nint Monitor) OpenGraphics(RecordingRequest request)
    {
        if (TestPicture != null) return default;
        DisplayEntry display;
        nint window = 0;
        if (request.Capture.Kind == CaptureKind.Window)
        {
            window = request.Capture.Handle;
            if (window == 0)
                throw new InvalidOperationException("The selected window is no longer available.");
            display = CaptureSources.ResolveMonitor(request.Settings.MonitorDeviceName);
        }
        else
        {
            display = CaptureSources.ResolveMonitor(request.Capture.MonitorDeviceName);
        }

        _graphics = GraphicsDevice.CreateForMonitor(display.MonitorHandle);
        _converter = new ColorConverter(_graphics.Device, _graphics.Context);
        return (window, display.MonitorHandle);
    }

    void StartVideoEncoder(RecordingRequest request)
    {
        _videoEncoder = new H264Encoder();
        _videoEncoder.Packet += OnVideoPacket;
        _videoEncoder.Start(
            _graphics?.Device!,
            request.Settings.Width,
            request.Settings.Height,
            request.Settings.FrameRate,
            request.Settings.VideoBitrateKbps,
            request.Settings.AllowSoftwareEncoder,
            _graphics?.VendorId ?? 0);
    }

    void StartPump(RecordingRequest request, nint window, nint monitor)
    {
        if (TestPicture != null) { StartTestPump(request, _videoEncoder!, _clock!); return; }
        _pump = new FramePump(_graphics!, _converter!, _videoEncoder!, _clock!, _frameStats!, request, OnSourceClosed, () => Interlocked.Increment(ref _captureWindowCount));
        _pump.Start(window, monitor);
    }

    void StopPipeline()
    {
        FramePump? pump;
        H264Encoder? video;
        AacEncoder[] audioEncoders;
        ColorConverter? converter;
        GraphicsDevice? graphics;
        FrameStats? stats;
        lock (_gate)
        {
            pump = _pump;
            video = _videoEncoder;
            audioEncoders = _audioEncoders;
            converter = _converter;
            graphics = _graphics;
            stats = _frameStats;
            _pump = null;
            _frameStats = null;
            _videoEncoder = null;
            _audioEncoders = [];
            _converter = null;
            _graphics = null;
            _pipeline = false;
            _audioTest = false;
        }

        try { pump?.Dispose(); } catch (Exception ex) { AppLog.Error("Capture stop failed.", ex); }
        try { _audio.Stop(); } catch (Exception ex) { AppLog.Error("Audio stop failed.", ex); }
        try { video?.DrainAndStop(); } catch (Exception ex) { AppLog.Error("Encoder drain failed.", ex); }
        if (video != null && stats != null)
        {
            var totals = stats.Totals;
            AppLog.Info($"Capture stats: encoder dropped {video.DroppedFrames} frames, {totals.Duplicated} duplicated, {totals.Late} late.");
        }
        foreach (var audioEncoder in audioEncoders)
        {
            try { audioEncoder.DrainAndStop(); } catch (Exception ex) { AppLog.Error("Audio encoder drain failed.", ex); }
            try { audioEncoder.Dispose(); } catch (Exception ex) { AppLog.Error("Audio encoder dispose failed.", ex); }
        }
        try { converter?.Dispose(); } catch (Exception ex) { AppLog.Error("Color converter dispose failed.", ex); }
        try { graphics?.Dispose(); } catch (Exception ex) { AppLog.Error("Graphics dispose failed.", ex); }
        video?.Dispose();
    }

    void OnVideoPacket(EncodedPacket packet)
    {
        Interlocked.Increment(ref _encodedFrames);
        var now = Environment.TickCount64;
        if (now - _captureWindowStart >= 1000)
        {
            var seconds = Math.Max(0.001, (now - _captureWindowStart) / 1000.0);
            _encodedFps = _encodedWindowCount / seconds;
            _captureFps = _captureWindowCount / seconds;
            _encodedWindowCount = 0;
            _captureWindowCount = 0;
            _captureWindowStart = now;
        }
        _encodedWindowCount++;

        if (_replayEnabled)
            _replay.Add(packet);
        SegmentedSession? session;
        string? directory;
        lock (_gate)
        {
            session = _sessionEnabled ? _session : null;
            directory = _request?.Settings.OutputDirectory;
        }
        if (session != null)
        {
            try
            {
                if (packet.IsKeyframe && _videoEncoder?.OutputType is { } currentVideoType)
                    session.SetTypes(currentVideoType, _audioEncoders.FirstOrDefault()?.OutputType);
                session.Write(packet);
                if (directory != null && packet.IsKeyframe)
                    EnsureSessionDisk(directory, starting: false);
            }
            catch (Exception ex)
            {
                AppLog.Error("Writing the session failed.", ex);
                Raise(NoticeKind.Error, "The recording could not continue saving: " + ex.Message);
                _ = Task.Run(StopSessionAsync);
            }
        }
    }

    void OnAudioPacket(EncodedPacket packet)
    {
        if (_replayEnabled)
            _replay.Add(packet);
        SegmentedSession? session;
        lock (_gate)
            session = _sessionEnabled ? _session : null;
        try
        {
            session?.Write(packet);
        }
        catch (Exception ex)
        {
            AppLog.Error("Writing session audio failed.", ex);
            Raise(NoticeKind.Error, "The recording audio could not continue saving: " + ex.Message);
            _ = Task.Run(StopSessionAsync);
        }
    }

    static readonly bool SkipEncode = Environment.GetEnvironmentVariable("SPEZI_SKIP_ENCODE") == "1";

    void OnPcm(int track, byte[] pcm, long timestamp)
    {
        try
        {
            if (SkipEncode)
                return;
            var encoders = _audioEncoders;
            if (track < encoders.Length)
                encoders[track].WritePcm16(pcm, timestamp);
        }
        catch (Exception ex)
        {
            AppLog.Error("Audio encode failed.", ex);
        }
    }

    void OnSourceClosed()
    {
        Raise(NoticeKind.CaptureSourceLost, "The capture source is no longer available. The window was closed or the display was disconnected.");
        // Replay first: the session stop then shuts the pipeline down, because nothing else needs it.
        if (_replayEnabled)
            StopReplay();
        if (_sessionEnabled)
            _ = StopSessionAsync();
    }

    void EnsureCompatible(RecordingRequest request)
    {
        if (request.Settings.CaptureSystemAudio != false && request.Settings.AudioMode == AudioCaptureMode.Applications && !ProcessLoopbackCapture.IsSupported)
            throw new NotSupportedException("App audio requires Windows 11 or Windows build 20348 or later.");
        if (_sessionStopTask is { IsCompleted: false })
            throw new InvalidOperationException("The previous recording is still being saved. Wait a moment.");
        if (!_pipeline || _request == null || _audioTest)
            return;
        var same = _request.Capture.Kind == request.Capture.Kind &&
                   _request.Capture.Handle == request.Capture.Handle &&
                   string.Equals(_request.Capture.MonitorDeviceName, request.Capture.MonitorDeviceName, StringComparison.OrdinalIgnoreCase) &&
                   _request.Settings.Width == request.Settings.Width &&
                   _request.Settings.Height == request.Settings.Height &&
                   _request.Settings.FrameRate == request.Settings.FrameRate;
        if (!same)
            throw new InvalidOperationException("A recording with a different source or quality is already running. Stop it first.");
    }

    void EnsureWritable(string directory)
    {
        try
        {
            System.IO.Directory.CreateDirectory(directory);
            var probe = Path.Combine(directory, ".spezi-write-test-" + Guid.NewGuid().ToString("N"));
            using var stream = new FileStream(probe, FileMode.CreateNew, FileAccess.Write,
                FileShare.None, 1, FileOptions.DeleteOnClose);
            stream.WriteByte(0);
        }
        catch (Exception ex)
        {
            AppLog.Error("Output folder is not writable.", ex);
            throw new InvalidOperationException("Cannot write to the save folder. Choose another folder in Settings.");
        }
    }

    // Session parts are written to the local session folder first and copied to the clip
    // folder at the end, so both drives need free space.
    void EnsureSessionDisk(string directory, bool starting)
    {
        if (EnsureDisk(_sessionRoot, starting) && !SameDrive(_sessionRoot, directory))
            EnsureDisk(directory, starting);
    }

    static bool SameDrive(string a, string b) => string.Equals(
        Path.GetPathRoot(Path.GetFullPath(a)), Path.GetPathRoot(Path.GetFullPath(b)), StringComparison.OrdinalIgnoreCase);

    // False when the disk is full and the running session is being stopped.
    bool EnsureDisk(string directory, bool starting)
    {
        var root = Path.GetPathRoot(Path.GetFullPath(directory));
        if (string.IsNullOrWhiteSpace(root))
            return true;
        var free = new DriveInfo(root).AvailableFreeSpace;
        if (free < 1024L * 1024 * 1024)
        {
            if (starting)
                throw new InvalidOperationException($"There is not enough disk space on {root} to record. At least 1 GB of free space is required.");
            Raise(NoticeKind.DiskFull, $"Drive {root} is almost full. The recording is being stopped and saved.");
            _ = StopSessionAsync();
            return false;
        }

        if (free < 8L * 1024 * 1024 * 1024 && !_diskWarned)
        {
            _diskWarned = true;
            Raise(NoticeKind.DiskLow, $"Disk space on {root} is running low. Less than 8 GB is available.");
        }
        return true;
    }

    void Raise(NoticeKind kind, string message, string? path = null) =>
        Notice?.Invoke(this, new RecorderNotice { Kind = kind, Message = message, FilePath = path });

    static string FormatDuration(TimeSpan duration)
    {
        if (duration.TotalHours >= 1)
            return duration.ToString(@"h\:mm\:ss");
        return duration.ToString(@"m\:ss");
    }

    public void Dispose()
    {
        _stallTimer.Dispose();
        try
        {
            if (_sessionEnabled)
                StopSessionAsync().GetAwaiter().GetResult();
        }
        catch { /* shutting down */ }
        StopPipeline();
        AudioDeviceWatcher.Instance.Unsubscribe(_deviceChanged);
        _audio.Dispose();
    }
}

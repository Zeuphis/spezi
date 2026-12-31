using Spezi.Core.Recording;

namespace Spezi.Core;

// Keeps the picture alive: graphics drivers can stop delivering without reporting an error.
public sealed partial class Recorder
{
    readonly StallWatch _stall = new();
    readonly Timer _stallTimer;
    int _stallCheck;
    int _failedRestarts;

    void CheckPicture()
    {
        // A restart can take longer than one tick.
        if (Interlocked.Exchange(ref _stallCheck, 1) != 0) return;
        try
        {
            bool recording;
            lock (_gate) recording = _pipeline && !_audioTest && _request != null;
            if (_stall.Tick(recording, Interlocked.Read(ref _encodedFrames))) RestartVideo();
        }
        catch (Exception ex) { AppLog.Error("Picture check failed.", ex); }
        finally { Volatile.Write(ref _stallCheck, 0); }
    }

    // Replaces capture and encoder while sound, clock, replay buffer and a running recording continue.
    void RestartVideo()
    {
        FramePump? pump;
        H264Encoder? encoder;
        ColorConverter? converter;
        GraphicsDevice? graphics;
        Exception? error = null;
        lock (_gate)
        {
            if (!_pipeline || _audioTest || _request is not { } request || _clock == null) return;
            (pump, encoder, converter, graphics) = (_pump, _videoEncoder, _converter, _graphics);
            (_pump, _videoEncoder, _converter, _graphics) = (null, null, null, null);
            AppLog.Warn($"No picture for {StallWatch.QuietSeconds} s, restarting it. Encoder={encoder?.Name}, waiting={encoder?.Pending}, dropped={encoder?.DroppedFrames}");
            if (encoder != null) encoder.Packet -= OnVideoPacket;
            try
            {
                var (window, monitor) = OpenGraphics(request);
                StartVideoEncoder(request);
                StartPump(request, window, monitor);
            }
            catch (Exception ex)
            {
                error = ex;
                var (newPump, newEncoder, newConverter, newGraphics) = (_pump, _videoEncoder, _converter, _graphics);
                (_pump, _videoEncoder, _converter, _graphics) = (null, null, null, null);
                Release(newPump, newEncoder, newConverter, newGraphics);
            }
        }
        // Never waited for: the old driver objects may hang.
        Release(pump, encoder, converter, graphics);
        if (error == null)
        {
            _failedRestarts = 0;
            AppLog.Info("The picture was restarted.");
            Raise(NoticeKind.Information, "The picture had stopped and was restarted. Clips from this moment may show a short freeze.");
            return;
        }
        // Every 3 seconds at first, later at the slower normal pace.
        if (_failedRestarts < 10) _stall.Retry();
        AppLog.Error("The picture could not be restarted, trying again.", error);
        if (_failedRestarts++ == 0) Raise(NoticeKind.Error, "The picture stopped and could not be restarted yet. Spezi keeps trying. " + error.Message);
    }

    static void Release(FramePump? pump, H264Encoder? encoder, ColorConverter? converter, GraphicsDevice? graphics) =>
        new Thread(() =>
        {
            try
            {
                var free = pump?.Abandon() != false;
                free &= encoder?.Abandon() != false;
                if (!free) { AppLog.Warn("The old picture objects do not answer and are left behind."); return; }
                converter?.Dispose();
                graphics?.Dispose();
            }
            catch (Exception ex) { AppLog.Error("The old picture objects could not be released.", ex); }
        }) { IsBackground = true, Name = "Spezi Release" }.Start();

    // Tests on machines without a graphics card: pictures from memory (given the time) instead of the screen.
    internal Func<long, byte[]>? TestPicture;
    internal bool TestRestartFails;

    void StartTestPump(RecordingRequest request, H264Encoder encoder, MediaClock clock)
    {
        if (TestRestartFails) throw new InvalidOperationException("Test: no graphics card.");
        new Thread(() =>
        {
            for (var next = clock.Now(); ReferenceEquals(Volatile.Read(ref _videoEncoder), encoder); next += TimeSpan.TicksPerSecond / request.Settings.FrameRate)
            {
                encoder.SubmitNv12(TestPicture!(next), next, false);
                Thread.Sleep((int)Math.Max(0, (next - clock.Now()) / TimeSpan.TicksPerMillisecond + 1000 / request.Settings.FrameRate));
            }
        }) { IsBackground = true, Name = "Spezi test pictures" }.Start();
    }

    // Tests: the encoder stops answering, like the driver did.
    internal void FreezePicture() { lock (_gate) { if (_videoEncoder != null) _videoEncoder.Frozen = true; } }
}

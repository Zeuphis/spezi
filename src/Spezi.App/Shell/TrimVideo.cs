using System.Diagnostics;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Spezi.Core;
using Spezi.Core.Trim;

namespace Spezi.App;

// Preview picture on a thread of its own: exact single frames, and playback that skips pictures rather than falling behind.
sealed class TrimVideo : IDisposable
{
    readonly object _gate = new();
    readonly AutoResetEvent _wake = new(false);
    readonly Dispatcher _dispatcher;
    readonly System.Windows.Controls.Image _image;
    readonly Stopwatch _clock = new();
    long _base;
    long? _request;
    bool _playing, _disposed;
    double _maxWidth = 640, _maxHeight = 360;
    WriteableBitmap? _bitmap;
    byte[] _front = [], _back = [];
    int _presenting;

    // The wanted picture is on screen; during playback the clock runs from here. Raised in the window thread.
    public event Action<long>? Arrived;
    public event Action<Exception>? Failed;

    public TrimVideo(string path, System.Windows.Controls.Image image, long start)
    {
        (_image, _dispatcher, _request, _base) = (image, image.Dispatcher, start, start);
        new Thread(() => Run(path)) { IsBackground = true, Name = "Spezi preview", Priority = ThreadPriority.BelowNormal }.Start();
    }

    public long Position { get { lock (_gate) return _base + _clock.Elapsed.Ticks; } }

    // Shown pixels, so a small window also needs little work.
    public void Resize(double width, double height)
    {
        lock (_gate)
        {
            if (width < 2 || height < 2 || (Math.Abs(width - _maxWidth) < 1 && Math.Abs(height - _maxHeight) < 1)) return;
            (_maxWidth, _maxHeight) = (width, height);
            if (!_playing) _request ??= _base;
        }
        _wake.Set();
    }

    public void Seek(long time)
    {
        lock (_gate) { _request = _base = time; _clock.Reset(); }
        _wake.Set();
    }

    public void Play() { lock (_gate) { if (_playing) return; _playing = true; _request ??= _base; } _wake.Set(); }

    public void Pause()
    {
        lock (_gate) { if (!_playing) return; _playing = false; _base += _clock.Elapsed.Ticks; _clock.Reset(); }
        _wake.Set();
    }

    void Run(string path)
    {
        try
        {
            using var reader = new FrameReader(path);
            while (true)
            {
                long? request;
                bool playing;
                lock (_gate)
                {
                    if (_disposed) return;
                    (request, playing, _request) = (_request, _playing, null);
                }
                if (request is { } time) Show(reader, time);
                else if (playing && !reader.Ended) Continue(reader);
                else _wake.WaitOne();
            }
        }
        catch (Exception ex)
        {
            AppLog.Error("The preview stopped.", ex);
            _dispatcher.BeginInvoke(() => { if (!_disposed) Failed?.Invoke(ex); });
        }
        finally { _wake.Dispose(); }
    }

    bool Interrupted { get { lock (_gate) return _disposed || _request != null; } }

    void Show(FrameReader reader, long time)
    {
        // Reading on is faster than jumping back to the last keyframe when the time lies just ahead.
        if (reader.Time < 0 || reader.Ended || time < reader.Time + reader.FrameLength / 2 || time > reader.Time + TimeSpan.TicksPerSecond) reader.Seek(time);
        bool Reached(long frame) => frame + reader.FrameLength / 2 > time;
        while (reader.Next(frame => Reached(frame) || Interrupted))
        {
            if (Reached(reader.Time)) break;
            // The user is already somewhere else: show something on the way, then follow.
            if (Interrupted) { Present(reader); return; }
        }
        Present(reader, force: true);
        lock (_gate)
        {
            if (_disposed || _request != null) return;
            if (_playing) _clock.Restart();
        }
        _dispatcher.BeginInvoke(DispatcherPriority.Render, () => { if (!_disposed) Arrived?.Invoke(time); });
    }

    void Continue(FrameReader reader)
    {
        if (!reader.Next(frame => frame + reader.FrameLength >= Position)) return;
        var late = Position - reader.Time;
        if (late > reader.FrameLength) return;
        while (late < 0)
        {
            _wake.WaitOne(TimeSpan.FromTicks(Math.Clamp(-late, TimeSpan.TicksPerMillisecond, TimeSpan.TicksPerSecond / 10)));
            lock (_gate) if (_disposed || _request != null || !_playing) return;
            late = Position - reader.Time;
        }
        Present(reader);
    }

    void Present(FrameReader reader, bool force = false)
    {
        // The window has not taken the last picture yet: during playback the next one will do.
        for (var waited = 0; Interlocked.CompareExchange(ref _presenting, 1, 0) != 0; waited++)
        {
            if (!force || waited > 200) return;
            lock (_gate) if (_disposed) return;
            Thread.Sleep(2);
        }
        int width, height;
        lock (_gate) (width, height) = reader.Fit(_maxWidth, _maxHeight);
        if (_back.Length != width * height * 4) _back = new byte[width * height * 4];
        if (!reader.Draw(_back, width, height)) { Volatile.Write(ref _presenting, 0); return; }
        (_front, _back) = (_back, _front);
        _dispatcher.BeginInvoke(DispatcherPriority.Render, () =>
        {
            try
            {
                if (_disposed) return;
                if (_bitmap == null || _bitmap.PixelWidth != width || _bitmap.PixelHeight != height)
                    _image.Source = _bitmap = new WriteableBitmap(width, height, 96, 96, PixelFormats.Bgr32, null);
                _bitmap.WritePixels(new System.Windows.Int32Rect(0, 0, width, height), _front, width * 4, 0);
            }
            finally { Volatile.Write(ref _presenting, 0); }
        });
    }

    public void Dispose()
    {
        lock (_gate) { if (_disposed) return; _disposed = true; _playing = false; }
        _image.Source = null;
        try { _wake.Set(); } catch (ObjectDisposedException) { /* the thread is already gone */ }
    }
}

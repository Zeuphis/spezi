using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using Spezi.Core.Trim;
using Brush = System.Windows.Media.Brush;
using Color = System.Windows.Media.Color;
using MouseEventArgs = System.Windows.Input.MouseEventArgs;
using Pen = System.Windows.Media.Pen;
using Point = System.Windows.Point;

namespace Spezi.App;

// Ruler, pictures and one waveform per audio track, drawn as a single light element.
public sealed class TrimTimeline : FrameworkElement
{
    public const double RulerHeight = 34, FilmHeight = 44, LanePitch = 36, LaneHeight = 30;
    const double Edge = 7, Grip = 8;
    static readonly Typeface Face = new("Segoe UI");
    static readonly Brush Background = Frozen(0x1E, 0x21, 0x26), Dim = Frozen(0x1E, 0x21, 0x26, 0xDB), Muted = Frozen(0x9A, 0xA3, 0xAD), Tick = Frozen(0x59, 0x61, 0x6C), Empty = Frozen(0x2C, 0x31, 0x38);
    static readonly Dictionary<string, Brush> LaneBrushes = new() { ["Game"] = Frozen(0x6F, 0xD3, 0xA8), ["Voice"] = Frozen(0x86, 0xBD, 0xF0), ["Mic"] = Frozen(0xB9, 0xA3, 0xEC) };
    static readonly Brush[] Others = [Frozen(0x6F, 0xD3, 0xA8), Frozen(0x86, 0xBD, 0xF0), Frozen(0xB9, 0xA3, 0xEC), Frozen(0xF0, 0xAC, 0x6A)];
    static readonly Brush Silent = Frozen(0x55, 0x5D, 0x67);

    static Brush Frozen(byte r, byte g, byte b, byte a = 255) { var brush = new SolidColorBrush(Color.FromArgb(a, r, g, b)); brush.Freeze(); return brush; }

    TrimEdit? _edit;
    ClipTrack[] _lanes = [];
    float[]?[] _peaks = [];
    IReadOnlyList<ImageSource> _film = [];
    long _position, _viewStart, _viewLength;
    enum Drag { None, Seek, Start, End }
    Drag _drag;

    public event Action<long>? Seek;
    public event Action? SeekFinished;
    public long Position { get => _position; set { if (_position == value) return; _position = value; InvalidateVisual(); } }
    public bool IsZoomed => _edit != null && _viewLength < _edit.Duration;

    public void Show(TrimEdit? edit, ClipTrack[] lanes)
    {
        if (_edit != null) _edit.Changed -= InvalidateVisual;
        _edit = edit;
        if (edit != null) edit.Changed += InvalidateVisual;
        _lanes = lanes;
        _peaks = new float[]?[lanes.Length];
        _film = [];
        _position = _viewStart = 0;
        _viewLength = edit?.Duration ?? 0;
        InvalidateMeasure();
        InvalidateVisual();
    }

    public void SetPeaks(int lane, float[] peaks) { if (lane < _peaks.Length) { _peaks[lane] = peaks; InvalidateVisual(); } }
    public void SetFilm(IReadOnlyList<ImageSource> film) { _film = film; InvalidateVisual(); }

    protected override System.Windows.Size MeasureOverride(System.Windows.Size available) =>
        new(double.IsInfinity(available.Width) ? 400 : available.Width, RulerHeight + FilmHeight + 6 + _lanes.Length * LanePitch);

    double Inner => Math.Max(1, ActualWidth - Edge * 2);
    double X(long time) => Edge + (time - _viewStart) / (double)Math.Max(1, _viewLength) * Inner;
    long Time(double x) => Math.Clamp(_viewStart + (long)((x - Edge) / Inner * _viewLength), 0, _edit?.Duration ?? 0);

    protected override void OnRender(DrawingContext dc)
    {
        dc.DrawRectangle(Background, null, new Rect(0, 0, ActualWidth, ActualHeight));
        if (_edit is not { } edit || _viewLength <= 0) return;
        dc.PushClip(new RectangleGeometry(new Rect(0, 0, ActualWidth, ActualHeight)));
        DrawRuler(dc);
        var from = X(0);
        var to = X(edit.Duration);
        var film = new Rect(from, RulerHeight, Math.Max(1, to - from), FilmHeight);
        dc.PushClip(new RectangleGeometry(film, 4, 4));
        dc.DrawRectangle(Empty, null, film);
        DrawFilm(dc, film);
        dc.Pop();
        for (var i = 0; i < _lanes.Length; i++) DrawLane(dc, i, edit.State.Tracks[i]);

        var bottom = ActualHeight;
        var state = edit.State;
        var line = new Pen(Background, 3);
        var brushes = (Brush)FindResource("Accent");
        foreach (var scene in state.Scenes)
        {
            if (scene.Removed) dc.DrawRectangle(Dim, null, Box(scene.Start, scene.End, bottom));
            if (scene.Start > 0) dc.DrawLine(line, new Point(X(scene.Start), RulerHeight), new Point(X(scene.Start), bottom));
        }
        if (state.Start > 0) dc.DrawRectangle(Dim, null, Box(0, state.Start, bottom));
        if (state.End < edit.Duration) dc.DrawRectangle(Dim, null, Box(state.End, edit.Duration, bottom));
        var cut = new Pen(brushes, 2);
        foreach (var time in new[] { state.Start, state.End }) dc.DrawLine(cut, new Point(X(time), RulerHeight), new Point(X(time), bottom));
        var now = X(_position);
        dc.DrawLine(new Pen(System.Windows.Media.Brushes.White, 1), new Point(now, RulerHeight - 6), new Point(now, bottom));
        dc.DrawEllipse(System.Windows.Media.Brushes.White, null, new Point(now, RulerHeight - 7), 5, 5);
        dc.Pop();
    }

    Rect Box(long start, long end, double bottom) => new(new Point(X(start), RulerHeight), new Point(Math.Max(X(start), X(end)), bottom));

    void DrawRuler(DrawingContext dc)
    {
        var seconds = _viewLength / (double)TimeSpan.TicksPerSecond;
        double[] steps = [0.1, 0.25, 0.5, 1, 2, 5, 10, 15, 30, 60, 120, 300, 600, 1800, 3600];
        var step = steps.FirstOrDefault(s => s / seconds * Inner >= 58, 7200);
        var small = step / 5;
        var first = Math.Floor(_viewStart / (double)TimeSpan.TicksPerSecond / small);
        var pen = new Pen(Tick, 1);
        var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        for (var n = first; ; n++)
        {
            var time = (long)(n * small * TimeSpan.TicksPerSecond);
            if (time > _viewStart + _viewLength || time > _edit!.Duration) break;
            var x = Math.Round(X(time)) + 0.5;
            if (x < 0) continue;
            var major = n % 5 == 0;
            dc.DrawLine(pen, new Point(x, RulerHeight - 12), new Point(x, RulerHeight - (major ? 20 : 16)));
            if (!major) continue;
            var span = TimeSpan.FromTicks(time);
            var text = new FormattedText(Format(span, step < 1), CultureInfo.InvariantCulture, System.Windows.FlowDirection.LeftToRight, Face, 11, Muted, dpi);
            dc.DrawText(text, new Point(Math.Clamp(x - text.Width / 2, 0, Math.Max(0, ActualWidth - text.Width)), 0));
        }
    }

    internal static string Format(TimeSpan time, bool tenths = false) =>
        (time.TotalHours >= 1 ? time.ToString(@"h\:mm\:ss") : time.ToString(@"m\:ss")) + (tenths ? "." + time.Milliseconds / 100 : "");

    void DrawFilm(DrawingContext dc, Rect film)
    {
        if (_film.Count == 0) return;
        // Tiles keep the shape of the video and show the nearest picture that was read.
        var ratio = _film[0].Width / _film[0].Height;
        var tiles = Math.Max(1, (int)Math.Round(film.Width / (FilmHeight * ratio)));
        var width = film.Width / tiles;
        for (var i = 0; i < tiles; i++)
        {
            var x = film.X + i * width;
            if (x > ActualWidth || x + width < 0) continue;
            dc.DrawImage(_film[Math.Clamp((int)((i + 0.5) / tiles * _film.Count), 0, _film.Count - 1)], new Rect(x, film.Y, width + 0.5, FilmHeight));
        }
    }

    void DrawLane(DrawingContext dc, int lane, TrimTrack track)
    {
        var top = RulerHeight + FilmHeight + 6 + lane * LanePitch;
        var middle = top + LaneHeight / 2;
        var brush = track.Muted ? Silent : LaneBrushes.GetValueOrDefault(_lanes[lane].Name) ?? Others[lane % Others.Length];
        var pen = new Pen(brush, 1.4) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
        var peaks = _peaks[lane];
        if (peaks == null || peaks.Length == 0) { dc.DrawLine(new Pen(Empty, 1), new Point(Math.Max(0, X(0)), middle), new Point(Math.Min(ActualWidth, X(_edit!.Duration)), middle)); return; }
        var geometry = new StreamGeometry();
        using (var draw = geometry.Open())
        {
            for (var x = Edge; x < ActualWidth - Edge; x += 3)
            {
                var a = (int)(Time(x) / (double)_edit!.Duration * peaks.Length);
                var b = Math.Max(a + 1, (int)(Time(x + 3) / (double)_edit.Duration * peaks.Length));
                float peak = 0;
                for (var i = a; i < b && i < peaks.Length; i++) peak = Math.Max(peak, peaks[i]);
                // Quiet parts stay visible: the height follows the ear rather than the raw value.
                var height = Math.Clamp(Math.Sqrt(peak * (track.Muted ? 1 : track.Volume)) * LaneHeight / 2, 0.5, LaneHeight / 2);
                draw.BeginFigure(new Point(x, middle - height), false, false);
                draw.LineTo(new Point(x, middle + height), true, false);
            }
        }
        geometry.Freeze();
        dc.DrawGeometry(null, pen, geometry);
    }

    Drag Hit(Point point)
    {
        if (_edit == null || point.Y < RulerHeight) return Drag.Seek;
        var start = Math.Abs(point.X - X(_edit.State.Start));
        var end = Math.Abs(point.X - X(_edit.State.End));
        if (Math.Min(start, end) > Grip) return Drag.Seek;
        return start <= end ? Drag.Start : Drag.End;
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        if (_edit == null) return;
        _drag = Hit(e.GetPosition(this));
        CaptureMouse();
        Move(e.GetPosition(this).X);
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        var point = e.GetPosition(this);
        if (_drag == Drag.None) { Cursor = Hit(point) == Drag.Seek ? System.Windows.Input.Cursors.Arrow : System.Windows.Input.Cursors.SizeWE; return; }
        Move(point.X);
    }

    void Move(double x)
    {
        var time = Time(x);
        if (_drag == Drag.Start) { _edit!.SetStart(time, commit: false); time = _edit.State.Start; }
        else if (_drag == Drag.End) { _edit!.SetEnd(time, commit: false); time = _edit.State.End; }
        Position = time;
        Seek?.Invoke(time);
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e) { if (_drag == Drag.None) return; ReleaseMouseCapture(); e.Handled = true; }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        if (_drag == Drag.None) return;
        _drag = Drag.None;
        _edit?.Commit();
        SeekFinished?.Invoke();
    }

    // Wheel zooms at the pointer, with Shift it moves the visible part.
    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        if (_edit == null) return;
        e.Handled = true;
        if ((Keyboard.Modifiers & ModifierKeys.Shift) != 0) { SetView(_viewStart - (long)(e.Delta / 120.0 * _viewLength / 8), _viewLength); return; }
        ZoomAt(e.GetPosition(this).X, e.Delta > 0 ? 0.7 : 1 / 0.7);
    }

    internal void ZoomAt(double x, double factor)
    {
        var anchor = Time(x);
        var length = (long)Math.Clamp(_viewLength * factor, Math.Min(_edit!.Duration, TimeSpan.TicksPerSecond), _edit.Duration);
        SetView(anchor - (long)((x - Edge) / Inner * length), length);
    }

    void SetView(long start, long length)
    {
        _viewLength = length;
        _viewStart = Math.Clamp(start, 0, Math.Max(0, _edit!.Duration - length));
        InvalidateVisual();
    }

    // Keeps the playhead in view while playing or stepping through a zoomed clip.
    public void Follow() { if (_drag == Drag.None && IsZoomed && (_position < _viewStart || _position > _viewStart + _viewLength)) SetView(_position - _viewLength / 10, _viewLength); }
}

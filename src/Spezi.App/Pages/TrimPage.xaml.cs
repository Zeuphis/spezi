using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Spezi.Core;
using Spezi.Core.Recording;
using Spezi.Core.Trim;
using WpfButton = System.Windows.Controls.Button;

namespace Spezi.App;

// What was open in the tab. Outlives the page, which is only created while the tab is visible.
sealed class TrimSession
{
    public List<string> Chosen { get; } = [];
    public List<string> Added { get; } = [];
    public string? Current { get; set; }
}

public partial class TrimPage : System.Windows.Controls.UserControl
{
    readonly AppController _controller;
    readonly TrimSession _session;
    readonly TrimRunner _runner;
    readonly DispatcherTimer _clock = new(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(25) };
    readonly DispatcherTimer _draft = new() { Interval = TimeSpan.FromMilliseconds(150) };
    readonly CancellationTokenSource _closed = new();
    CancellationTokenSource? _loading;
    List<TrimClip> _library = [];
    readonly List<LineIcon> _laneIcons = [];
    string? _clip, _openFolder;
    TrimEdit? _edit;
    ClipTracks _tracks = new([], false, 0);
    TrimAudio? _audio;
    TrimVideo? _video;
    long _bytes, _frame = TimeSpan.TicksPerSecond / 60, _position, _nextSync;
    bool _playing, _resumeAfterDrag, _wide, _ready, _draftPending;
    int _volumeLane;

    static readonly Geometry PlayShape = Geometry.Parse("M7,4 L19,12 L7,20 Z"), PauseShape = Geometry.Parse("M6,5 H10 V19 H6 Z M14,5 H18 V19 H14 Z"),
        RemoveShape = Geometry.Parse("M4.5,7 H19.5 M9.5,7 V4.5 H14.5 V7 M6.5,7 L7.5,19.5 H16.5 L17.5,7 M10.5,11 V16 M13.5,11 V16"),
        RestoreShape = Geometry.Parse("M5,9 H14.5 A5,5 0 0 1 14.5,19 H8 M8.5,5.5 L5,9 L8.5,12.5"),
        GameShape = Geometry.Parse("M7.5,8 H16.5 A4.5,4.5 0 0 1 21,12.5 V15 A2.5,2.5 0 0 1 16.5,16.2 L15.5,15 H8.5 L7.5,16.2 A2.5,2.5 0 0 1 3,15 V12.5 A4.5,4.5 0 0 1 7.5,8 Z M8.5,10.3 V13.1 M7.1,11.7 H9.9 M15.5,11.7 H15.6"),
        VoiceShape = Geometry.Parse("M5,5.5 H19 V15.5 H11.5 L7.5,19 V15.5 H5 Z"),
        MicShape = Geometry.Parse("M12,4 A2.6,2.6 0 0 1 14.6,6.6 V11 A2.6,2.6 0 0 1 9.4,11 V6.6 A2.6,2.6 0 0 1 12,4 Z M6.5,11 A5.5,5.5 0 0 0 17.5,11 M12,16.5 V20"),
        SoundShape = Geometry.Parse("M4,9.5 H7.5 L12,5.5 V18.5 L7.5,14.5 H4 Z M15.5,9 A4.5,4.5 0 0 1 15.5,15 M18,6.5 A8,8 0 0 1 18,17.5");

    internal TrimPage(AppController controller, TrimSession session, TrimRunner runner)
    {
        InitializeComponent();
        (_controller, _session, _runner) = (controller, session, runner);
        _clock.Tick += (_, _) => Tick();
        _draft.Tick += (_, _) => SaveDraft();
        Timeline.Seek += time => { if (_playing) { _resumeAfterDrag = true; Pause(); } ShowPosition(time, seek: true); };
        Timeline.SeekFinished += () => { if (_resumeAfterDrag) { _resumeAfterDrag = false; Play(); } };
        _runner.Changed += ShowStatus;
        _runner.Releasing += Release;
        _runner.Saved += AfterSave;
        PreviewKeyDown += Keys;
        WideLayout.Watch(this, ApplyWide);
        Loaded += (_, _) => { if (Environment.GetEnvironmentVariable("SPEZI_VARIANT") != "nofocus") Focus(); LoadLibrary(); ShowStatus(); };
        ShowEditor(false);
    }

    // Everything the tab holds (player, decoders, pictures) is given back when it is left.
    internal void Close()
    {
        SaveDraft();
        _runner.Changed -= ShowStatus;
        _runner.Releasing -= Release;
        _runner.Saved -= AfterSave;
        _closed.Cancel();
        CloseClip();
        SavePanel.IsOpen = VolumePanel.IsOpen = false;
        StripList.ItemsSource = null;
        FolderList.Children.Clear();
    }

    internal TrimEdit? Edit => _edit;
    internal bool Ready => _ready;
    internal bool Playing => _playing;
    internal long Position => _position;
    internal ClipTracks Tracks => _tracks;

    // ---- Clips ----

    async void LoadLibrary()
    {
        var root = _controller.Settings.OutputDirectory;
        var added = _session.Added.ToArray();
        try
        {
            _library = await Task.Run(() =>
            {
                var clips = ClipLibrary.VideoFiles(root).Select(path => new FileInfo(path)).OrderByDescending(file => file.LastWriteTimeUtc).Take(400).Select(file => new TrimClip(file, root)).ToList();
                clips.AddRange(added.Where(File.Exists).Select(path => new TrimClip(new FileInfo(path), null)));
                return clips;
            }, _closed.Token);
        }
        catch (OperationCanceledException) { return; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { AppLog.Error("Clips for trimming could not be listed.", ex); return; }
        if (_closed.IsCancellationRequested) return;
        ShowClips();
        if (_session.Current is { } current && File.Exists(current)) Open(current);
        else ShowEditor(false);
    }

    IEnumerable<TrimClip> StripClips()
    {
        // The clips chosen in the Gallery; without a choice the latest ones.
        var chosen = _session.Chosen.Concat(_session.Added).Distinct(StringComparer.OrdinalIgnoreCase).Select(path => _library.FirstOrDefault(c => Same(c.Path, path))).OfType<TrimClip>().ToList();
        if (_session.Chosen.Count == 0) chosen.AddRange(_library.Where(c => !chosen.Contains(c)).Take(12));
        if (_session.Current != null && !chosen.Any(c => Same(c.Path, _session.Current)) && _library.FirstOrDefault(c => Same(c.Path, _session.Current)) is { } current) chosen.Insert(0, current);
        return chosen;
    }

    static bool Same(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    void ShowClips()
    {
        foreach (var clip in _library) clip.IsCurrent = Same(clip.Path, _session.Current);
        List<TrimClip> shown;
        if (_wide)
        {
            StripList.ItemsSource = null;
            shown = BuildFolders();
        }
        else
        {
            FolderList.Children.Clear();
            shown = [.. StripClips()];
            StripList.ItemsSource = shown;
        }
        LoadThumbnails(shown);
    }

    const string OtherVideos = "Other videos";

    List<TrimClip> BuildFolders()
    {
        FolderList.Children.Clear();
        var shown = new List<TrimClip>();
        _openFolder ??= _library.FirstOrDefault(c => c.IsCurrent)?.Folder ?? _library.FirstOrDefault()?.Folder;
        foreach (var group in _library.GroupBy(c => c.Folder, StringComparer.OrdinalIgnoreCase).OrderBy(g => g.Key == OtherVideos).ThenBy(g => g.Key, StringComparer.OrdinalIgnoreCase))
        {
            var open = Same(group.Key, _openFolder);
            var row = new Grid();
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition());
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var arrow = new TextBlock { Text = open ? "\uE70D" : "\uE76C", FontFamily = new System.Windows.Media.FontFamily("Segoe MDL2 Assets"), FontSize = 9, Foreground = (System.Windows.Media.Brush)FindResource("Muted"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
            var name = new TextBlock { Text = group.Key, FontSize = 13, FontWeight = open ? FontWeights.SemiBold : FontWeights.Normal, TextWrapping = TextWrapping.NoWrap, TextTrimming = TextTrimming.CharacterEllipsis };
            var count = new TextBlock { Text = group.Count().ToString(), FontSize = 12, Foreground = (System.Windows.Media.Brush)FindResource("Muted"), Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(name, 1); Grid.SetColumn(count, 2);
            row.Children.Add(arrow); row.Children.Add(name); row.Children.Add(count);
            var button = new WpfButton { Style = (Style)FindResource("SideItem"), HorizontalContentAlignment = System.Windows.HorizontalAlignment.Stretch, Content = row };
            System.Windows.Automation.AutomationProperties.SetName(button, $"{group.Key} ({group.Count()})");
            var key = group.Key;
            button.Click += (_, _) => { _openFolder = Same(key, _openFolder) ? "" : key; ShowClips(); };
            FolderList.Children.Add(button);
            if (!open) continue;
            // The rest of a very large folder is found through the Gallery.
            var clips = group.Take(60).ToList();
            FolderList.Children.Add(new ItemsControl { ItemsSource = clips, ItemTemplate = (DataTemplate)FindResource("ClipLine") });
            shown.AddRange(clips);
        }
        return shown;
    }

    int _thumbnailRun;
    async void LoadThumbnails(List<TrimClip> clips)
    {
        var run = ++_thumbnailRun;
        foreach (var clip in clips)
        {
            if (clip.Thumbnail != null) continue;
            try
            {
                var details = await ClipCache.GetDetailsAsync(clip.Path, (int)Math.Ceiling(200 * VisualTreeHelper.GetDpi(this).DpiScaleX), _closed.Token);
                clip.DurationText = ClipText.FormatDuration(details.Duration);
                clip.Thumbnail = details.Thumbnail;
            }
            catch (OperationCanceledException) { return; }
            catch (Exception ex) { AppLog.Error("Could not load clip: " + clip.Path, ex); }
            if (run != _thumbnailRun) return;
        }
    }

    void ChooseClip(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is TrimClip clip) Open(clip.Path);
        Focus();
    }

    void AddVideo(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog { Title = "Add video", Filter = "Videos|*.mp4;*.m4v;*.mov;*.mkv;*.avi;*.wmv|All files|*.*", Multiselect = true };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
        foreach (var path in dialog.FileNames)
            if (!_session.Added.Contains(path, StringComparer.OrdinalIgnoreCase) && !_library.Any(c => Same(c.Path, path))) _session.Added.Add(path);
        _session.Current = dialog.FileNames[0];
        _openFolder = null;
        LoadLibrary();
    }

    void ScrollStrip(object sender, MouseWheelEventArgs e) { StripScroll.ScrollToHorizontalOffset(StripScroll.HorizontalOffset - e.Delta); e.Handled = true; }

    void ApplyWide(bool wide)
    {
        _wide = wide;
        FolderSide.Visibility = WideLayout.Shown(wide);
        Strip.Visibility = WideLayout.Shown(!wide);
        Main.Margin = wide ? new Thickness(28, 20, 28, 14) : new Thickness(18, 14, 18, 10);
        if (_library.Count > 0) ShowClips();
    }

    // ---- One clip ----

    internal async void Open(string path)
    {
        if (Same(path, _clip) && _edit != null) return;
        SaveDraft();
        CloseClip();
        _session.Current = _clip = path;
        foreach (var clip in _library) clip.IsCurrent = Same(clip.Path, path);
        ShowEditor(true);
        PreviewNote.Visibility = Visibility.Collapsed;
        var loading = _loading = CancellationTokenSource.CreateLinkedTokenSource(_closed.Token);
        try
        {
            var (tracks, duration, info, bytes) = await Task.Run(() =>
            {
                var length = MediaInspector.GetDuration(path);
                return (ClipTracks.Read(path), length, MediaInspector.Describe(path), new FileInfo(path).Length);
            }, loading.Token);
            if (loading.IsCancellationRequested) return;
            if (duration.Ticks < TrimEdit.MinimumLength * 2 || info.Width <= 0) throw new InvalidOperationException("The video has no readable picture.");
            _tracks = tracks;
            _bytes = bytes;
            _frame = (long)(TimeSpan.TicksPerSecond / (info.FrameRate is > 1 and <= 240 ? info.FrameRate : 60));
            var restored = TrimDrafts.Load(path, duration.Ticks, tracks.Lanes.Length);
            _edit = restored ?? new TrimEdit(duration.Ticks, tracks.Lanes.Length);
            _edit.Changed += EditChanged;
            Timeline.Show(_edit, tracks.Lanes);
            BuildLanes();
            TotalText.Text = " / " + TrimTimeline.Format(duration);
            ShowPosition(_edit.State.Start, seek: false);
            ShowEdit();
            RestoredNote.Visibility = WideLayout.Shown(restored != null);
            if (restored != null) _ = HideLater(RestoredNote, loading.Token);
            _video = new TrimVideo(path, Picture, _position);
            _video.Arrived += PictureArrived;
            _video.Failed += PreviewFailed;
            SizePreview();
            _ready = true;
            _ = LoadPictures(path, duration.Ticks, tracks, loading.Token);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            AppLog.Error("Could not open for trimming: " + path, ex);
            if (loading.IsCancellationRequested) return;
            PreviewNote.Text = "This video can not be opened here. " + ex.Message;
            PreviewNote.Visibility = Visibility.Visible;
            Transport.Visibility = TimelineRow.Visibility = Tools.Visibility = Visibility.Collapsed;
        }
    }

    static async Task HideLater(UIElement element, CancellationToken cancel)
    {
        try { await Task.Delay(3500, cancel); element.Visibility = Visibility.Collapsed; } catch (OperationCanceledException) { }
    }

    // Waveforms first, then the pictures: one after the other at low priority, stored for next time.
    async Task LoadPictures(string path, long duration, ClipTracks tracks, CancellationToken cancel)
    {
        try
        {
            var buckets = (int)Math.Clamp(duration / TimeSpan.TicksPerSecond * 50, 600, 24000);
            for (var i = 0; i < tracks.Lanes.Length; i++)
            {
                var lane = i;
                var peaks = await InBackground(() => ClipVisuals.Peaks(path, tracks.Lanes[lane].Ordinal, duration, buckets, cancel), cancel);
                Timeline.SetPeaks(lane, peaks);
            }
            Timeline.SetFilm(await InBackground(() => ClipVisuals.Film(path, duration, cancel), cancel));
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { AppLog.Error("Timeline pictures are incomplete: " + path, ex); }
    }

    static Task<T> InBackground<T>(Func<T> work, CancellationToken cancel)
    {
        var result = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        new Thread(() =>
        {
            try { cancel.ThrowIfCancellationRequested(); result.SetResult(work()); }
            catch (OperationCanceledException) { result.SetCanceled(cancel); }
            catch (Exception ex) { result.SetException(ex); }
        }) { IsBackground = true, Priority = ThreadPriority.Lowest, Name = "Spezi timeline" }.Start();
        return result.Task;
    }

    void CloseClip()
    {
        Pause();
        _loading?.Cancel();
        _loading = null;
        _ready = false;
        _audio?.Dispose();
        _audio = null;
        _video?.Dispose();
        _video = null;
        if (_edit != null) _edit.Changed -= EditChanged;
        _edit = null;
        _clip = null;
        Timeline.Show(null, []);
    }

    void Release(string clip)
    {
        if (!Same(clip, _clip)) return;
        _draft.Stop();
        _draftPending = false;
        CloseClip();
    }

    void ShowEditor(bool on)
    {
        EmptyState.Visibility = WideLayout.Shown(!on);
        PreviewFrame.Visibility = Transport.Visibility = TimelineRow.Visibility = Tools.Visibility = WideLayout.Shown(on);
    }

    void PreviewSized(object sender, SizeChangedEventArgs e)
    {
        PreviewFrame.Clip = new RectangleGeometry(new Rect(e.NewSize), 12, 12);
        SizePreview();
    }

    void SizePreview()
    {
        var scale = VisualTreeHelper.GetDpi(this);
        _video?.Resize(PreviewFrame.ActualWidth * scale.DpiScaleX, PreviewFrame.ActualHeight * scale.DpiScaleY);
    }

    // ---- Playback: TrimVideo shows the picture and keeps the time, TrimAudio follows with the chosen tracks ----

    // After a start or a jump the sound begins together with the first picture.
    void PictureArrived(long time)
    {
        if (!_playing) return;
        _nextSync = Environment.TickCount64 + 500;
        _audio?.Seek(time);
        _audio?.Play();
    }

    void PreviewFailed(Exception error)
    {
        Pause();
        PreviewNote.Text = "No preview for this video on this PC. Trimming and saving still work.";
        PreviewNote.Visibility = Visibility.Visible;
    }

    void Play()
    {
        if (_edit is not { } edit || _clip == null) return;
        var from = edit.NextKept(_position);
        if (from == null || from >= edit.Kept[^1].End - _frame) from = edit.Kept[0].Start;
        if (_audio == null) OpenAudio(_clip);
        _playing = true;
        ShowPosition(from.Value, seek: true);
        _video?.Play();
        _clock.Start();
        ShowPlaying();
    }

    // Opened with the first playback and away from the window thread: Media Foundation objects created
    // there would have to wait for the window every time the sound thread uses them.
    bool _openingAudio;
    async void OpenAudio(string clip)
    {
        if (_openingAudio || _tracks.Lanes.Length == 0) return;
        _openingAudio = true;
        try
        {
            var (tracks, gains) = (_tracks, _edit!.State.Tracks.Select(t => t.Gain).ToArray());
            var audio = await Task.Run(() => new TrimAudio(clip, tracks, gains));
            if (!Same(clip, _clip) || _edit == null || _closed.IsCancellationRequested) { audio.Dispose(); return; }
            _audio = audio;
            audio.SetGains(_edit.State.Tracks.Select(t => t.Gain));
            if (!_playing) return;
            _nextSync = Environment.TickCount64 + 500;
            audio.Seek(_video?.Position ?? _position);
            audio.Play();
        }
        catch (Exception ex) { AppLog.Error("The preview plays without sound.", ex); }
        finally { _openingAudio = false; }
    }

    void Pause()
    {
        _clock.Stop();
        if (!_playing) return;
        _playing = false;
        _video?.Pause();
        _audio?.Pause();
        ShowPlaying();
    }

    void ShowPlaying()
    {
        PlayIcon.Data = _playing ? PauseShape : PlayShape;
        PlayButton.ToolTip = _playing ? "Pause (Space)" : "Play (Space)";
        System.Windows.Automation.AutomationProperties.SetName(PlayButton, _playing ? "Pause" : "Play");
    }

    void Tick()
    {
        if (!_playing || _video == null || _edit is not { } edit) return;
        var time = _video.Position;
        var next = edit.NextKept(time);
        if (next == null) { Pause(); ShowPosition(edit.Kept[^1].End, seek: true); return; }
        if (next > time + _frame) { ShowPosition(next.Value, seek: true); return; }
        ShowPosition(time, seek: false);
        if (_audio != null && Environment.TickCount64 >= _nextSync && Math.Abs(_audio.Position - time) > TimeSpan.TicksPerMillisecond * 90)
        {
            _audio.Seek(time);
            _nextSync = Environment.TickCount64 + 500;
        }
    }

    void ShowPosition(long time, bool seek)
    {
        if (_edit == null) return;
        _position = Math.Clamp(time, 0, _edit.Duration);
        Timeline.Position = _position;
        Timeline.Follow();
        NowText.Text = TrimTimeline.Format(TimeSpan.FromTicks(_position), tenths: true);
        if (seek)
        {
            _audio?.Pause();
            _video?.Seek(_position);
        }
        ShowScene();
    }

    void TogglePlay(object? sender = null, RoutedEventArgs? e = null) { if (_playing) Pause(); else Play(); }
    void Step(int frames) { Pause(); ShowPosition(_position + frames * _frame, seek: true); }
    void StepBack(object sender, RoutedEventArgs e) => Step(-1);
    void StepForward(object sender, RoutedEventArgs e) => Step(1);

    // ---- Editing ----

    void EditChanged()
    {
        ShowEdit();
        _audio?.SetGains(_edit!.State.Tracks.Select(t => t.Gain));
        _draftPending = true;
        _draft.Stop();
        _draft.Start();
    }

    void SaveDraft()
    {
        _draft.Stop();
        if (!_draftPending || _edit == null || _clip == null) return;
        _draftPending = false;
        TrimDrafts.Save(_clip, _edit);
    }

    void ShowEdit()
    {
        if (_edit is not { } edit) return;
        UndoButton.IsEnabled = edit.CanUndo;
        RedoButton.IsEnabled = edit.CanRedo;
        LengthText.Text = TrimTimeline.Format(TimeSpan.FromTicks(edit.KeptLength), tenths: edit.KeptLength < TimeSpan.TicksPerMinute);
        SizeText.Text = $"   {Math.Max(1, _bytes * (edit.KeptLength / (double)edit.Duration) / 1048576):0} MB";
        for (var i = 0; i < _laneIcons.Count; i++)
        {
            var track = edit.State.Tracks[i];
            var button = (WpfButton)_laneIcons[i].Parent;
            _laneIcons[i].Struck = track.Muted;
            button.SetValue(ForegroundProperty, FindResource(track.Muted ? "Muted" : "Ink"));
            var volume = track.Muted ? "off" : $"{track.Volume * 100:0} %";
            button.ToolTip = $"{_tracks.Lanes[i].Name}: {volume}\nClick to turn {(track.Muted ? "on" : "off")}, right-click for the volume";
            System.Windows.Automation.AutomationProperties.SetName(button, $"{_tracks.Lanes[i].Name}, {volume}");
        }
        ShowScene();
    }

    void ShowScene()
    {
        if (_edit is not { } edit) return;
        SplitButton.IsEnabled = edit.CanSplit(_position);
        var scene = edit.SceneAt(_position);
        var removed = edit.State.Scenes[scene].Removed;
        SceneButton.IsEnabled = edit.CanToggle(scene);
        var shape = removed ? RestoreShape : RemoveShape;
        if (ReferenceEquals(SceneIcon.Data, shape)) return;
        SceneIcon.Data = shape;
        SceneButton.ToolTip = removed ? "Restore scene (Del)" : "Remove scene (Del)";
        System.Windows.Automation.AutomationProperties.SetName(SceneButton, removed ? "Restore scene" : "Remove scene");
    }

    void BuildLanes()
    {
        LaneButtons.Children.Clear();
        _laneIcons.Clear();
        LaneButtons.Margin = new Thickness(-8, TrimTimeline.RulerHeight + TrimTimeline.FilmHeight + 6, 0, 0);
        for (var i = 0; i < _tracks.Lanes.Length; i++)
        {
            var lane = i;
            var icon = new LineIcon { Width = 18, Height = 18, Thickness = 1.7, Data = _tracks.Lanes[i].Name switch { "Game" => GameShape, "Voice" => VoiceShape, "Mic" => MicShape, _ => SoundShape } };
            var button = new WpfButton { Style = (Style)FindResource("TrimTool"), Width = 32, MinWidth = 32, Height = TrimTimeline.LaneHeight, Margin = new Thickness(0, 0, 0, TrimTimeline.LanePitch - TrimTimeline.LaneHeight), HorizontalAlignment = System.Windows.HorizontalAlignment.Left, Content = icon };
            button.Click += (_, _) => _edit?.ToggleMute(lane);
            button.MouseRightButtonUp += (_, e) => { OpenVolume(lane, button); e.Handled = true; };
            _laneIcons.Add(icon);
            LaneButtons.Children.Add(button);
        }
    }

    void OpenVolume(int lane, UIElement target)
    {
        if (_edit == null) return;
        _volumeLane = -1;
        VolumeSlider.Value = _edit.State.Tracks[lane].Volume;
        VolumeText.Text = $"{VolumeSlider.Value * 100:0} %";
        _volumeLane = lane;
        VolumePanel.PlacementTarget = target;
        VolumePanel.IsOpen = true;
    }

    void VolumeMoved(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!VolumePanel.IsOpen || _volumeLane < 0 || _edit == null) return;
        // 100 % is easy to hit again.
        var value = Math.Abs(e.NewValue - 1) < 0.04 ? 1 : e.NewValue;
        VolumeText.Text = $"{value * 100:0} %";
        _edit.SetVolume(_volumeLane, value, commit: false);
    }

    void VolumeDone(object sender, RoutedEventArgs e) => _edit?.Commit();

    void StartHere(object? sender = null, RoutedEventArgs? e = null) => _edit?.SetStart(_position);
    void EndHere(object? sender = null, RoutedEventArgs? e = null) => _edit?.SetEnd(_position);
    void Split(object? sender = null, RoutedEventArgs? e = null) => _edit?.Split(_position);
    void ToggleScene(object? sender = null, RoutedEventArgs? e = null) => _edit?.ToggleScene(_edit.SceneAt(_position));
    void Undo(object? sender = null, RoutedEventArgs? e = null) => _edit?.Undo();
    void Redo(object? sender = null, RoutedEventArgs? e = null) => _edit?.Redo();

    void Keys(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (_edit == null || e.OriginalSource is Slider or System.Windows.Controls.TextBox) return;
        var control = Keyboard.Modifiers == ModifierKeys.Control;
        Action? action = e.Key switch
        {
            Key.Z when control => () => Undo(),
            Key.Y when control => () => Redo(),
            Key.Z when Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Shift) => () => Redo(),
            Key.S when control => OpenSavePanel,
            _ when Keyboard.Modifiers is not (ModifierKeys.None or ModifierKeys.Shift) => null,
            Key.Space => () => TogglePlay(),
            Key.Left => () => Step(Keyboard.Modifiers == ModifierKeys.Shift ? -10 : -1),
            Key.Right => () => Step(Keyboard.Modifiers == ModifierKeys.Shift ? 10 : 1),
            Key.Home => () => ShowPosition(_edit.State.Start, true),
            Key.End => () => ShowPosition(_edit.State.End, true),
            Key.I => () => StartHere(),
            Key.O => () => EndHere(),
            Key.S => () => Split(),
            Key.Delete => () => ToggleScene(),
            _ => null
        };
        if (action == null) return;
        action();
        e.Handled = true;
    }

    // ---- Saving ----

    void OpenSave(object sender, RoutedEventArgs e) => OpenSavePanel();

    void OpenSavePanel()
    {
        if (_edit == null || _runner.Busy) return;
        Pause();
        ExplainCut();
        SavePanel.IsOpen = true;
    }

    // The user's choice for one piece; with removed scenes the switch is only shown as on.
    bool _exact, _showingExact;
    void ExactChanged(object sender, RoutedEventArgs e)
    {
        if (_showingExact) return;
        _exact = ExactBox.IsChecked == true;
        ExplainCut();
    }

    async void ExplainCut()
    {
        if (_edit is not { } edit || _clip is not { } clip) return;
        var pieces = edit.Kept.Count;
        ExactBox.IsEnabled = pieces == 1;
        _showingExact = true;
        ExactBox.IsChecked = pieces > 1 || _exact;
        _showingExact = false;
        if (pieces > 1) { ExactText.Text = "Scenes were removed: the video is encoded again. Takes longer."; return; }
        if (ExactBox.IsChecked == true) { ExactText.Text = "Cuts exactly where you set it. The video is encoded again, which takes longer."; return; }
        var start = edit.Kept[0].Start;
        ExactText.Text = "Fast and without quality loss.";
        if (start == 0) return;
        try
        {
            var real = await Task.Run(() => TrimExport.CopyStart(clip, start));
            if (ExactBox.IsChecked == true || start - real < TimeSpan.TicksPerSecond / 20) return;
            ExactText.Text = $"Fast and without quality loss. Starts {(start - real) / (double)TimeSpan.TicksPerSecond:0.0} s earlier.";
        }
        catch (Exception ex) { AppLog.Error("The keyframe could not be found.", ex); }
    }

    void SaveNew(object? sender = null, RoutedEventArgs? e = null) => Save(false);
    void SaveReplacing(object sender, RoutedEventArgs e) => Save(true);

    internal void Save(bool replace)
    {
        SavePanel.IsOpen = false;
        if (_edit is not { } edit || _clip is not { } clip) return;
        SaveDraft();
        _ = _runner.Start(clip, edit, _tracks, _exact, replace);
    }

    void AfterSave(string clip, string result, bool replaced)
    {
        if (replaced) _library.RemoveAll(c => Same(c.Path, clip));
        else if (_session.Chosen.Count > 0) _session.Chosen.Add(result);
        if (replaced && Same(_session.Current, clip)) _session.Current = result;
        LoadLibrary();
    }

    void ShowStatus()
    {
        var shown = _runner.Busy || _runner.Message.Length > 0;
        StatusRow.Visibility = WideLayout.Shown(shown);
        SaveProgress.Visibility = WideLayout.Shown(_runner.Busy);
        SaveProgress.Value = _runner.Progress;
        StatusText.Text = _runner.Busy ? $"{_runner.Message} {_runner.Progress * 100:0} %" : _runner.Message;
        StatusText.SetResourceReference(TextBlock.ForegroundProperty, _runner.Failed ? "Warn" : "Muted");
        StatusButton.Content = _runner.Busy ? "Cancel" : "Show";
        StatusButton.Visibility = WideLayout.Shown(_runner.Busy || _runner.Result != null);
        SaveButton.IsEnabled = !_runner.Busy;
    }

    void StatusAction(object sender, RoutedEventArgs e)
    {
        if (_runner.Busy) { _runner.Cancel(); return; }
        if (_runner.Result is { } path) System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
    }

    public sealed class TrimClip : INotifyPropertyChanged
    {
        readonly GalleryPage.ClipRow _row;
        ImageSource? _thumbnail;
        string _duration = "";
        bool _current;

        internal TrimClip(FileInfo file, string? root)
        {
            _row = new GalleryPage.ClipRow(file, root);
            Folder = root == null ? OtherVideos : _row.Game;
            ShortText = root == null ? Path_(file) : _row.TimeText;
        }

        static string Path_(FileInfo file) => System.IO.Path.GetFileNameWithoutExtension(file.Name);
        public string Path => _row.Path;
        public string Folder { get; }
        public string ShortText { get; }
        public string DisplayName => _row.DisplayName;
        public string DetailText => _row.DetailText;
        public string? CurrentTag => _current ? "on" : null;
        public bool IsCurrent { get => _current; set { if (_current == value) return; _current = value; Raise(nameof(IsCurrent)); Raise(nameof(CurrentTag)); } }
        public string DurationText { get => _duration; set { _duration = value; Raise(nameof(DurationText)); } }
        public ImageSource? Thumbnail { get => _thumbnail; set { _thumbnail = value; Raise(nameof(Thumbnail)); } }
        void Raise(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        public event PropertyChangedEventHandler? PropertyChanged;
    }
}

// Waveforms and timeline pictures, computed once per clip and kept next to the thumbnails.
static class ClipVisuals
{
    const int Pictures = 16, PictureHeight = 88;

    public static float[] Peaks(string path, int ordinal, long duration, int buckets, CancellationToken cancel)
    {
        var cache = ClipCache.FileFor(path) + $".wave{ordinal}";
        try { if (File.Exists(cache) && File.ReadAllBytes(cache) is { } stored && stored.Length == buckets) return [.. stored.Select(b => b / 255f)]; }
        catch (IOException) { /* computed again */ }
        var peaks = PcmTrack.Peaks(path, ordinal, duration, buckets, cancel);
        Store(cache, stream => stream.Write(peaks.Select(p => (byte)Math.Clamp(p * 255, 0, 255)).ToArray()));
        return peaks;
    }

    public static IReadOnlyList<ImageSource> Film(string path, long duration, CancellationToken cancel)
    {
        var cache = ClipCache.FileFor(path) + ".film.jpg";
        BitmapSource strip;
        try
        {
            using var stream = File.OpenRead(cache);
            strip = BitmapFrame.Create(stream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
        }
        catch (Exception ex) when (ex is IOException or NotSupportedException or FileFormatException)
        {
            var frames = ClipFilm.Read(path, duration, Pictures, PictureHeight, cancel);
            if (frames.Count == 0) return [];
            var (_, width, height) = frames[0];
            var sheet = new WriteableBitmap(width * frames.Count, height, 96, 96, PixelFormats.Bgr32, null);
            for (var i = 0; i < frames.Count; i++) sheet.WritePixels(new Int32Rect(i * width, 0, width, height), frames[i].Pixels, width * 4, 0);
            strip = sheet;
            Store(cache, stream => { var encoder = new JpegBitmapEncoder { QualityLevel = 82 }; encoder.Frames.Add(BitmapFrame.Create(sheet)); encoder.Save(stream); });
        }
        var info = MediaInspector.Describe(path);
        var tile = Math.Max(1, info.Width > 0 && info.Height > 0 ? Math.Max(1, info.Width * Math.Min(PictureHeight, info.Height) / info.Height) : strip.PixelWidth / Pictures);
        var result = new List<ImageSource>();
        for (var x = 0; x + tile <= strip.PixelWidth; x += tile)
        {
            var picture = new CroppedBitmap(strip, new Int32Rect(x, 0, tile, strip.PixelHeight));
            var pixels = new byte[tile * 4 * strip.PixelHeight];
            new FormatConvertedBitmap(picture, PixelFormats.Bgr32, null, 0).CopyPixels(pixels, tile * 4, 0);
            var copy = BitmapSource.Create(tile, strip.PixelHeight, 96, 96, PixelFormats.Bgr32, null, pixels, tile * 4);
            copy.Freeze();
            result.Add(copy);
        }
        return result;
    }

    static void Store(string file, Action<Stream> write)
    {
        var temporary = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(ClipCache.Directory);
            using (var stream = File.Create(temporary)) write(stream);
            File.Move(temporary, file, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { AppLog.Error("Timeline pictures could not be cached.", ex); }
    }
}

using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Spezi.Core;

namespace Spezi.App;

public partial class SettingsPage : System.Windows.Controls.UserControl
{
    readonly AppController _controller;
    readonly DispatcherTimer _levels;
    readonly Spezi.Core.ViewModels.NotificationSettingsViewModel _notifications;
    bool _loading = true;
    internal event Action<bool>? HotkeyEditingChanged;
    internal bool IsHotkeyEditing => ReplayHotkey.IsKeyboardFocusWithin || RecordHotkey.IsKeyboardFocusWithin;

    public SettingsPage(AppController controller)
    {
        InitializeComponent();
        MakeSectionsCollapsible();
        InitializeWideLayout();
        SettingsScroll.PreviewMouseWheel += ChainWheel;
        _controller = controller;
        VersionText.Text = "Spezi v" + AppVersionText();
        _notifications = new(() => _controller.Settings, _controller.Save);
        ToastBox.DataContext = QuietFullscreenBox.DataContext = ToastDurationText.DataContext = ToastDurationSlider.DataContext = UpdateCheckBox.DataContext = _notifications;
        Unloaded += (_, _) => HotkeyEditingChanged?.Invoke(false);
        Unloaded += (_, _) => { if (_gainSave?.IsEnabled == true) { _gainSave.Stop(); _controller.Save(); } };
        FpsBox.ItemsSource = new[] { "30", "60", "120" };
        _levels = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
        _levels.Tick += (_, _) => PaintLevels();
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible) Reload();
            UpdateLevels();
        };
        Loaded += (_, _) => _controller.AudioDevicesChanged += OnAudioDevicesChanged;
        Unloaded += (_, _) => _controller.AudioDevicesChanged -= OnAudioDevicesChanged;
        Loaded += (_, _) => { _host = Window.GetWindow(this); if (_host != null) _host.StateChanged += HostStateChanged; UpdateLevels(); };
        Unloaded += (_, _) => { if (_host != null) _host.StateChanged -= HostStateChanged; _host = null; UpdateLevels(); };
    }

    // Every setting card becomes a collapsible section (header row + chevron). Always starts collapsed.
    readonly List<Action> _sectionToggles = new();
    internal void ToggleSection(int index) => _sectionToggles[index]();

    void MakeSectionsCollapsible()
    {
        var cardStyle = (Style)FindResource("SettingCard");
        if (SettingsScroll.Content is not StackPanel root) return;
        foreach (var card in root.Children.OfType<Border>().Where(b => ReferenceEquals(b.Style, cardStyle)).ToList())
        {
            if (card.Child is not StackPanel panel || panel.Children.Count < 2 || panel.Children[0] is not FrameworkElement header) continue;
            var gap = header.Margin.Bottom;
            panel.Children.RemoveAt(0);
            var body = new StackPanel { Margin = new Thickness(0, gap, 0, 0) };
            while (panel.Children.Count > 0) { var child = panel.Children[0]; panel.Children.RemoveAt(0); body.Children.Add(child); }
            header.Margin = new Thickness(0);
            var chevron = new TextBlock
            {
                Text = "\uE70D", FontFamily = new System.Windows.Media.FontFamily("Segoe MDL2 Assets"), FontSize = 12,
                Foreground = (System.Windows.Media.Brush)FindResource("Muted"), VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(10, 0, 2, 0)
            };
            var row = new Grid();
            row.ColumnDefinitions.Add(new ColumnDefinition());
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.Children.Add(header);
            Grid.SetColumn(chevron, 1);
            row.Children.Add(chevron);
            var title = header is TextBlock t ? t.Text : FindTitle(header) ?? "Section";
            // The whole header strip is the hit target: it extends over the card's 16 px padding,
            // so clicks anywhere on the collapsed card (not just the title or chevron) toggle it.
            var pad = card.Padding;
            var hit = new Border
            {
                Child = row, Background = System.Windows.Media.Brushes.Transparent, Cursor = System.Windows.Input.Cursors.Hand,
                Focusable = true, FocusVisualStyle = null,
                Margin = new Thickness(-pad.Left, -pad.Top, -pad.Right, -pad.Bottom), Padding = pad,
                CornerRadius = new CornerRadius(Math.Max(0, card.CornerRadius.TopLeft - 1))
            };
            var hover = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(0x14, 0xFF, 0xFF, 0xFF));
            hover.Freeze();
            void Highlight() => hit.Background = hit.IsMouseOver || hit.IsKeyboardFocused ? hover : System.Windows.Media.Brushes.Transparent;
            hit.MouseEnter += (_, _) => Highlight();
            hit.MouseLeave += (_, _) => Highlight();
            hit.GotKeyboardFocus += (_, _) => Highlight();
            hit.LostKeyboardFocus += (_, _) => Highlight();
            System.Windows.Automation.AutomationProperties.SetName(hit, title + " (collapsed)");
            var host = new Border { ClipToBounds = true, Child = body, Visibility = Visibility.Collapsed };
            panel.Children.Add(hit);
            panel.Children.Add(host);
            var expanded = false;
            void Toggle()
            {
                expanded = !expanded;
                if (body.IsAncestorOf(ApplicationAudioPanel)) { _audioExpanded = expanded; if (expanded) BuildApplications(); UpdateLevels(); }
                System.Windows.Automation.AutomationProperties.SetName(hit, title + (expanded ? " (expanded)" : " (collapsed)"));
                var radius = Math.Max(0, card.CornerRadius.TopLeft - 1);
                hit.CornerRadius = expanded ? new CornerRadius(radius, radius, 0, 0) : new CornerRadius(radius);
                var duration = new Duration(TimeSpan.FromMilliseconds(180));
                var ease = new System.Windows.Media.Animation.CubicEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut };
                chevron.Text = expanded ? "\uE70E" : "\uE70D";
                chevron.BeginAnimation(OpacityProperty, new System.Windows.Media.Animation.DoubleAnimation(0.3, 1, duration));
                double from;
                if (expanded)
                {
                    host.Visibility = Visibility.Visible;
                    host.Height = 0;
                    from = 0;
                }
                else from = host.ActualHeight;
                body.Measure(new System.Windows.Size(host.ActualWidth > 0 ? host.ActualWidth : panel.ActualWidth, double.PositiveInfinity));
                var to = expanded ? body.DesiredSize.Height : 0;
                var animation = new System.Windows.Media.Animation.DoubleAnimation(from, to, duration) { EasingFunction = ease };
                var opening = expanded;
                animation.Completed += (_, _) =>
                {
                    if (opening != expanded) return;
                    host.BeginAnimation(HeightProperty, null);
                    host.Height = double.NaN;
                    if (!opening) host.Visibility = Visibility.Collapsed;
                };
                host.BeginAnimation(HeightProperty, animation);
            }
            _sectionToggles.Add(Toggle);
            _sections.Add(new Section
            {
                Title = title, Glyph = FindGlyph(header) ?? "\uE713", Card = card, Hit = hit, Chevron = chevron, Panel = panel, Host = host, Body = body,
                Expanded = () => expanded,
                SetExpanded = open =>
                {
                    // Without animation: used when the layout changes or the wide menu switches sections.
                    host.BeginAnimation(HeightProperty, null);
                    host.Height = double.NaN;
                    if (open != expanded)
                    {
                        expanded = open;
                        if (ReferenceEquals(body, _audioBody ??= FindAudioBody(body))) { _audioExpanded = open; if (open) BuildApplications(); UpdateLevels(); }
                        System.Windows.Automation.AutomationProperties.SetName(hit, title + (expanded ? " (expanded)" : " (collapsed)"));
                        chevron.Text = expanded ? "\uE70E" : "\uE70D";
                        var corner = Math.Max(0, card.CornerRadius.TopLeft - 1);
                        hit.CornerRadius = expanded ? new CornerRadius(corner, corner, 0, 0) : new CornerRadius(corner);
                    }
                    host.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
                }
            });
            hit.MouseLeftButtonUp += (_, e) => { if (e.OriginalSource is DependencyObject d && IsInsideButton(d, hit)) return; Toggle(); e.Handled = true; };
            hit.KeyDown += (_, e) => { if (e.Key is System.Windows.Input.Key.Enter or System.Windows.Input.Key.Space) { Toggle(); e.Handled = true; } };
        }
    }

    // The page owns the wheel: a closed ComboBox (which would otherwise change its selection) or a nested
    // scroll region that is already at its end must not swallow it. Open dropdown lists keep scrolling themselves.
    void ChainWheel(object sender, System.Windows.Input.MouseWheelEventArgs e)
    {
        for (var d = e.OriginalSource as DependencyObject; d != null && d != SettingsScroll; d = TreeParent(d))
        {
            if (d is System.Windows.Controls.ComboBox combo)
            {
                if (combo.IsDropDownOpen) return;
                break;
            }
            if (d is ScrollViewer inner && inner.ScrollableHeight > 0)
            {
                var atEnd = e.Delta > 0 ? inner.VerticalOffset <= 0 : inner.VerticalOffset >= inner.ScrollableHeight;
                if (!atEnd) return;
                break;
            }
        }
        e.Handled = true;
        SettingsScroll.ScrollToVerticalOffset(SettingsScroll.VerticalOffset - e.Delta * 0.5);
    }

    static DependencyObject? TreeParent(DependencyObject d) =>
        d is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(d) ?? LogicalTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d);

    static bool IsInsideButton(DependencyObject source, DependencyObject stop)
    {
        for (var d = source; d != null && d != stop; d = VisualTreeHelper.GetParent(d))
            if (d is System.Windows.Controls.Primitives.ButtonBase) return true;
        return false;
    }

    // The audio section moves its children between columns, so it is remembered once.
    StackPanel? _audioBody;
    StackPanel? FindAudioBody(StackPanel body) => body.IsAncestorOf(ApplicationAudioPanel) ? body : null;

    static string? FindGlyph(DependencyObject root)
    {
        if (root is TextBlock { Text.Length: 1 } t && t.Text[0] >= '\uE000') return t.Text;
        foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
            if (FindGlyph(child) is string found) return found;
        return null;
    }

    static string? FindTitle(DependencyObject root)
    {
        if (root is TextBlock t && t.FontWeight.ToOpenTypeWeight() >= 600 && !string.IsNullOrWhiteSpace(t.Text)) return t.Text;
        foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
            if (FindTitle(child) is string found) return found;
        return null;
    }

    public void Reload()
    {
        _loading = true;
        var settings = _controller.Settings;
        FolderBox.Text = settings.OutputDirectory;
        var free = _controller.FreeBytes();
        DiskText.Text = free <= 0
            ? "Free disk space is unavailable."
            : $"Free: {free / 1024d / 1024 / 1024:0.0} GB" + (free < 8L * 1024 * 1024 * 1024 ? "  ·  Disk space is running low." : "");
        QualityText.Text = $"{ProfileName(settings.Profile)}   {settings.Width}×{settings.Height}   {settings.FrameRate} FPS   {settings.VideoBitrateKbps} kbps";
        EconomyButton.Tag = settings.Profile == QualityProfile.Economy ? "on" : null;
        BalancedButton.Tag = settings.Profile == QualityProfile.Balanced ? "on" : null;
        HighButton.Tag = settings.Profile == QualityProfile.High ? "on" : null;
        var currentResolution = $"{settings.Width}×{settings.Height}";
        var resolutions = new List<string> { "1280×720", "1600×900", "1920×1080", "2560×1440" };
        if (!resolutions.Contains(currentResolution))
            resolutions.Insert(0, currentResolution);
        ResolutionBox.ItemsSource = resolutions;
        ResolutionBox.SelectedItem = currentResolution;
        FpsBox.SelectedItem = settings.FrameRate.ToString();
        SoftwareBox.IsChecked = settings.AllowSoftwareEncoder;
        SystemAudioBox.IsChecked = settings.CaptureSystemAudio != false;
        MicBox.IsChecked = settings.RecordMicrophone;
        MicMonoBox.IsChecked = settings.MicrophoneMono;
        MicMonoBox.IsEnabled = settings.RecordMicrophone;
        PushToTalkBox.IsChecked = settings.PushToTalk;
        PushToTalkBox.IsEnabled = settings.RecordMicrophone;
        PushToTalkKeyBox.Text = HotkeyText.FormatKey(settings.PushToTalkKey);
        PushToTalkKeyBox.IsEnabled = settings.RecordMicrophone && settings.PushToTalk;
        SeparateTracksBox.IsChecked = settings.SeparateAudioTracks;
        BetaBox.IsChecked = settings.WantsBetaUpdates(AppVersion.Current);
        SeparateTracksText.Text = "For editing, also in the Trim tab: track 1 is always the full mix, then apps or system audio, voice chat and microphone on their own tracks. The last track repeats the mix for Windows players. "
            + "Voice chat is separate only with \u201CSelected apps only\u201D. Applies the next time replay or recording starts.";
        ReplayDuration.Seconds = settings.ReplaySeconds;
        ReplayMemoryText.Text = AppSettings.ReplayMemoryText(settings.ReplaySeconds, settings.VideoBitrateKbps);
        AudioModeBox.SelectedIndex = settings.AudioMode == AudioCaptureMode.Applications ? 1 : 0;
        AudioModeBox.IsEnabled = settings.CaptureSystemAudio != false;
        ApplicationsModeItem.IsEnabled = _controller.ApplicationAudioSupported;
        ApplicationAudioSupportText.Visibility = _controller.ApplicationAudioSupported ? Visibility.Collapsed : Visibility.Visible;
        ApplicationAudioSupportText.Text = "App-specific audio requires Windows 11. You can capture all system audio on this PC.";
        CursorBox.IsChecked = settings.CaptureCursor;
        ReplayHotkey.Text = HotkeyText.Format(settings.ReplayHotkey);
        RecordHotkey.Text = HotkeyText.Format(settings.RecordHotkey);
        HotkeyError.Text = _controller.HotkeyErrorText;
        StartupBox.IsChecked = settings.StartWithWindows;
        AutoBox.IsChecked = settings.AutoReplayWhenPlaying;
        CleanupBox.IsChecked = settings.AutoDeleteOldClips;
        CleanupDaysBox.SelectedIndex = Array.IndexOf(AppSettings.CleanupDayChoices, AppSettings.ValidCleanupDays(settings.DeleteClipsOlderThanDays));
        CleanupDaysBox.IsEnabled = settings.AutoDeleteOldClips;
        LimitBox.IsChecked = settings.LimitClipStorage;
        LimitSizeBox.SelectedIndex = Array.IndexOf(AppSettings.StorageLimitChoicesGb, AppSettings.ValidStorageLimitGb(settings.ClipStorageLimitGb));
        LimitSizeBox.IsEnabled = settings.LimitClipStorage;
        _notifications.Load();
        PaintAccentChoice();
        BuildAudio();
        BuildApplications();
        _loading = false;
        _controller.NoteDiskSpace();
        _ = LoadSlowPartsAsync(++_reloadGeneration);
    }

    // Slow Windows queries (encoder probe child process, window/display enumeration) run off the UI thread,
    // so switching to Settings is instant. Stale results from an older Reload are dropped.
    int _reloadGeneration, _audioGeneration, _appGeneration;
    bool _audioExpanded;
    Window? _host;
    bool _levelsIdle;
    void HostStateChanged(object? sender, EventArgs e) => UpdateLevels();
    // Meters live only in the Audio card: tick only while it is open and the window is on screen.
    void UpdateLevels()
    {
        if (IsVisible && _audioExpanded && _host?.WindowState != WindowState.Minimized) { if (!_levels.IsEnabled) { _levelsIdle = false; _levels.Start(); } }
        else _levels.Stop();
    }

    async Task LoadSlowPartsAsync(int generation)
    {
        IReadOnlyList<EncoderDescription> hardware;
        IReadOnlyList<DisplayEntry> displays;
        List<WindowEntry> windows;
        try
        {
            (hardware, displays, windows) = await Task.Run(() => (_controller.Encoders(), _controller.Displays(), _controller.Windows().Take(40).ToList()));
        }
        catch (Exception ex) { AppLog.Error("Settings: loading sources/encoders failed.", ex); return; }
        if (generation != _reloadGeneration) return;
        var wasLoading = _loading;
        _loading = true;
        try
        {
            LoadSources(displays, windows);
            ApplyEncoders(hardware);
        }
        finally { _loading = wasLoading; }
    }

    void ApplyEncoders(IReadOnlyList<EncoderDescription> hardware)
    {
        var settings = _controller.Settings;
        EncoderText.Text = hardware.Count == 0
            ? "No hardware encoder detected. Enable software encoding below to record."
            : "Detected hardware encoder: " + string.Join(", ", hardware.Select(e => e.Name));
        if (hardware.Count == 0)
        {
            // Make the missing encoder obvious instead of a muted footnote.
            EncoderBox.Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x4A, 0x2E, 0x1E));
            EncoderText.Foreground = System.Windows.Media.Brushes.Orange;
            EncoderText.Text = settings.AllowSoftwareEncoder
                ? "No hardware encoder detected. Spezi records with the software encoder, which uses much more CPU."
                : "No hardware encoder detected. Recording will not start until you enable software encoding under Advanced options.";
            AdvancedOptions.IsExpanded = true;
        }
    }

    // Headset plugged in, default output changed, device disabled: refresh the lists while the page is shown.
    void OnAudioDevicesChanged() => Dispatcher.BeginInvoke(() =>
    {
        if (!IsVisible) return;  // the next Reload rebuilds the lists anyway
        BuildAudio();
        if (_audioExpanded) BuildApplications();
    });

    async void BuildAudio()
    {
        var generation = ++_audioGeneration;
        IReadOnlyList<AudioDeviceEntry> devices;
        try { devices = await Task.Run(_controller.AudioDevices); }
        catch (Exception ex) { AppLog.Error("Settings: audio device scan failed.", ex); return; }
        if (generation != _audioGeneration) return;
        ApplyAudio(devices);
    }

    void ApplyAudio(IReadOnlyList<AudioDeviceEntry> devices)
    {
        AudioList.Children.Clear();
        MicList.Children.Clear();
        var settings = _controller.Settings;
        var selected = settings.OutputDeviceIds.ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var device in devices.Where(d => d.IsMicrophone || settings.AudioMode == AudioCaptureMode.System))
        {
            var isChecked = device.IsMicrophone
                ? settings.RecordMicrophone && (settings.MicrophoneId == device.Id || settings.MicrophoneId == null && device.IsDefault)
                : selected.Count == 0 ? device.IsDefault : selected.Contains(device.Id);
            var enabled = device.IsMicrophone || settings.CaptureSystemAudio != false;
            (device.IsMicrophone ? MicList : AudioList).Children.Add(DeviceRow(device.Name + (device.IsDefault ? "  (default)" : ""), device, device.Id, isChecked, enabled, AudioToggled));
        }
    }

    // One compact row per source: checkbox + name, volume slider, level meter.
    Border DeviceRow(string name, object tag, string id, bool isChecked, bool enabled, RoutedEventHandler toggled, string? detail = null)
    {
        var row = new Grid();
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(130) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(40) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(56) });
        var label = new StackPanel();
        label.Children.Add(new TextBlock { Text = name, FontSize = 11.5, TextWrapping = TextWrapping.NoWrap, TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = name });
        if (detail != null)
        {
            var status = new TextBlock { Text = detail, FontSize = 10, TextWrapping = TextWrapping.NoWrap, Margin = new Thickness(0, 2, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis };
            status.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
            label.Children.Add(status);
        }
        var toggle = new System.Windows.Controls.CheckBox { Content = label, Tag = tag, IsChecked = isChecked, IsEnabled = enabled, VerticalAlignment = VerticalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center, HorizontalContentAlignment = System.Windows.HorizontalAlignment.Stretch };
        toggle.Checked += toggled;
        toggle.Unchecked += toggled;
        var slider = new Slider { Minimum = 0, Maximum = 200, Value = _controller.Settings.GainFor(id) * 100, Tag = id, IsEnabled = enabled,
            VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 6, 0), ToolTip = "Recording volume (double-click for 100%)",
            SmallChange = 5, LargeChange = 10, IsMoveToPointEnabled = true };
        System.Windows.Automation.AutomationProperties.SetName(slider, name + " volume");
        var percent = new TextBlock { Text = $"{slider.Value:0}%", FontSize = 10.5, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = System.Windows.HorizontalAlignment.Right, Margin = new Thickness(0, 0, 8, 0) };
        percent.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        slider.ValueChanged += (_, _) => percent.Text = $"{slider.Value:0}%";
        slider.ValueChanged += GainChanged;
        slider.MouseDoubleClick += (_, _) => slider.Value = 100;
        Grid.SetColumn(slider, 1);
        Grid.SetColumn(percent, 2);
        var meter = new System.Windows.Controls.ProgressBar { Height = 6, Maximum = 1, Tag = id, VerticalAlignment = VerticalAlignment.Center };
        meter.SetResourceReference(System.Windows.Controls.ProgressBar.ForegroundProperty, "Accent");
        Grid.SetColumn(meter, 3);
        row.Children.Add(toggle);
        row.Children.Add(slider);
        row.Children.Add(percent);
        row.Children.Add(meter);
        var wrapper = new Border { CornerRadius = new CornerRadius(8), Padding = new Thickness(10, 7, 10, 7), Margin = new Thickness(0, 0, 0, 5), Child = row };
        wrapper.SetResourceReference(Border.BackgroundProperty, "Field");
        return wrapper;
    }

    void PaintLevels()
    {
        var levels = _controller.Snapshot().Levels;
        // No audio running: meters were zeroed once, skip the tree walk until levels return.
        if (levels.Count == 0) { if (_levelsIdle) return; _levelsIdle = true; }
        else _levelsIdle = false;
        foreach (var row in AudioList.Children.OfType<Border>().Concat(MicList.Children.OfType<Border>()).Concat(ApplicationAudioList.Children.OfType<Border>()).Select(b => b.Child).OfType<Grid>())
        {
            var meter = row.Children.OfType<System.Windows.Controls.ProgressBar>().FirstOrDefault();
            if (meter?.Tag is not string id)
                continue;
            meter.Value = Math.Min(1, levels.Where(item => item.DeviceId == id).Sum(item => item.Peak));
        }
    }

    void BrowseFolder(object sender, RoutedEventArgs e)
    {
        var dialog = new System.Windows.Forms.FolderBrowserDialog
        {
            Description = "Clip save location",
            SelectedPath = _controller.Settings.OutputDirectory,
            UseDescriptionForTitle = true
        };
        if (dialog.ShowDialog() != System.Windows.Forms.DialogResult.OK)
            return;
        _controller.Settings.OutputDirectory = dialog.SelectedPath;
        _controller.Save();
        Reload();
    }

    void UseEconomy(object sender, RoutedEventArgs e) => Apply(QualityProfile.Economy);
    void UseBalanced(object sender, RoutedEventArgs e) => Apply(QualityProfile.Balanced);
    void UseHigh(object sender, RoutedEventArgs e) => Apply(QualityProfile.High);

    void Apply(QualityProfile profile)
    {
        _controller.ApplyProfile(profile);
        Reload();
    }

    void ResolutionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || ResolutionBox.SelectedItem is not string text)
            return;
        var parts = text.Split('×');
        if (parts.Length != 2 || !int.TryParse(parts[0], out var width) || !int.TryParse(parts[1], out var height))
            return;
        _controller.Settings.Width = width;
        _controller.Settings.Height = height;
        _controller.Settings.Profile = QualityProfile.Custom;
        _controller.Save();
        Reload();
    }

    void LoadSources(IReadOnlyList<DisplayEntry> displays, IReadOnlyList<WindowEntry> windows)
    {
        SourceBox.Items.Clear();
        foreach (var display in displays)
        {
            var choice = new SourceChoice(display.Name + $"  {display.Width}×{display.Height}", display, null);
            SourceBox.Items.Add(choice);
            if (_controller.Capture.Kind == CaptureKind.Monitor &&
                display.DeviceName.Equals(_controller.Capture.MonitorDeviceName, StringComparison.OrdinalIgnoreCase))
                SourceBox.SelectedItem = choice;
        }
        foreach (var window in windows)
        {
            var choice = new SourceChoice(window.Title + "  ·  " + window.ProcessName, null, window);
            SourceBox.Items.Add(choice);
            if (_controller.Capture.Kind == CaptureKind.Window && _controller.Capture.Handle == window.Handle)
                SourceBox.SelectedItem = choice;
        }
        if (SourceBox.SelectedIndex < 0 && SourceBox.Items.Count > 0)
            SourceBox.SelectedIndex = 0;
    }

    void SourceChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || SourceBox.SelectedItem is not SourceChoice choice)
            return;
        if (choice.Display != null)
            _controller.SelectMonitor(choice.Display);
        else if (choice.Window != null)
            _controller.SelectWindow(choice.Window);
    }

    sealed record SourceChoice(string Label, DisplayEntry? Display, WindowEntry? Window)
    {
        public override string ToString() => Label;
    }

    void FpsChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || FpsBox.SelectedItem is not string text || !int.TryParse(text, out var fps))
            return;
        _controller.Settings.FrameRate = fps;
        _controller.Settings.Profile = QualityProfile.Custom;
        _controller.Save();
        Reload();
    }

    void SoftwareChanged(object sender, RoutedEventArgs e)
    {
        if (_loading)
            return;
        _controller.Settings.AllowSoftwareEncoder = SoftwareBox.IsChecked == true;
        _controller.Save();
    }

    void CursorChanged(object sender, RoutedEventArgs e)
    {
        if (_loading)
            return;
        _controller.Settings.CaptureCursor = CursorBox.IsChecked == true;
        _controller.Save();
    }

    void HotkeyFocused(object sender, System.Windows.Input.KeyboardFocusChangedEventArgs e) => HotkeyEditingChanged?.Invoke(true);

    void HotkeyUnfocused(object sender, System.Windows.Input.KeyboardFocusChangedEventArgs e)
    {
        if (ReferenceEquals(e.NewFocus, ReplayHotkey) || ReferenceEquals(e.NewFocus, RecordHotkey)) return;
        HotkeyEditingChanged?.Invoke(false);
    }

    void CaptureReplayHotkey(object sender, System.Windows.Input.KeyEventArgs e)
    {
        e.Handled = true;
        if (e.IsRepeat) return;
        if (!HotkeyText.TryFromKey(e, out var binding))
            return;
        _controller.Settings.ReplayHotkey = binding;
        _controller.Save();
        if (Window.GetWindow(this) is MainWindow window)
            window.RebindHotkeys();
        Reload();
    }

    void CaptureRecordHotkey(object sender, System.Windows.Input.KeyEventArgs e)
    {
        e.Handled = true;
        if (e.IsRepeat) return;
        if (!HotkeyText.TryFromKey(e, out var binding))
            return;
        _controller.Settings.RecordHotkey = binding;
        _controller.Save();
        if (Window.GetWindow(this) is MainWindow window)
            window.RebindHotkeys();
        Reload();
    }

    void AudioToggled(object sender, RoutedEventArgs e)
    {
        if (_loading || sender is not System.Windows.Controls.CheckBox box || box.Tag is not AudioDeviceEntry device)
            return;
        if (device.IsMicrophone)
        {
            _controller.Settings.RecordMicrophone = box.IsChecked == true;
            _controller.Settings.MicrophoneId = device.Id;
        }
        else
        {
            var ids = _controller.Settings.OutputDeviceIds;
            if (ids.Count == 0)
                ids.AddRange(_controller.AudioDevices().Where(d => !d.IsMicrophone && d.IsDefault).Select(d => d.Id));
            if (box.IsChecked == true)
            {
                if (!ids.Contains(device.Id))
                    ids.Add(device.Id);
            }
            else
            {
                ids.RemoveAll(id => id.Equals(device.Id, StringComparison.OrdinalIgnoreCase));
                if (ids.Count == 0)
                    _controller.Settings.CaptureSystemAudio = false;
            }
        }
        _controller.Save();
        Reload();
    }

    void MicMonoChanged(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _controller.Settings.MicrophoneMono = MicMonoBox.IsChecked == true;
        _controller.Save();  // applied live to a running mixer
    }

    void PushToTalkChanged(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _controller.Settings.PushToTalk = PushToTalkBox.IsChecked == true;
        PushToTalkKeyBox.IsEnabled = _controller.Settings.PushToTalk;
        _controller.Save();  // applied live to a running mixer
    }

    void BetaChanged(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _controller.Settings.ReceiveBetaUpdates = BetaBox.IsChecked == true;
        _controller.Save();
    }

    void SeparateTracksChanged(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _controller.Settings.SeparateAudioTracks = SeparateTracksBox.IsChecked == true;
        _controller.Settings.SeparateTracksDefaultApplied = true;
        _controller.Save();
    }

    void CapturePushToTalkKey(object sender, System.Windows.Input.KeyEventArgs e)
    {
        var key = e.Key == System.Windows.Input.Key.System ? e.SystemKey : e.Key;
        if (key is System.Windows.Input.Key.Tab or System.Windows.Input.Key.Escape) return;  // keep keyboard navigation
        e.Handled = true;
        if (e.IsRepeat) return;
        var virtualKey = System.Windows.Input.KeyInterop.VirtualKeyFromKey(key);
        if (virtualKey is <= 0 or >= 256) return;
        SetPushToTalkKey(virtualKey);
    }

    void CapturePushToTalkButton(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        // Side buttons only: left/right click must keep working on the field.
        var virtualKey = e.ChangedButton switch
        {
            System.Windows.Input.MouseButton.XButton1 => 0x05,
            System.Windows.Input.MouseButton.XButton2 => 0x06,
            System.Windows.Input.MouseButton.Middle => 0x04,
            _ => 0
        };
        if (virtualKey == 0) return;
        e.Handled = true;
        SetPushToTalkKey(virtualKey);
    }

    void SetPushToTalkKey(int virtualKey)
    {
        _controller.Settings.PushToTalkKey = virtualKey;
        _controller.Save();
        PushToTalkKeyBox.Text = HotkeyText.FormatKey(virtualKey);
    }

    void MicChanged(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _controller.Settings.RecordMicrophone = MicBox.IsChecked == true;
        _controller.Save();
        Reload();
    }

    bool _checkingUpdates;
    // On-demand check, independent of the startup toggle. One request at a time.
    async void CheckUpdatesNow(object sender, RoutedEventArgs e)
    {
        if (_checkingUpdates) return;
        _checkingUpdates = true;
        UpdateLink.IsEnabled = false;
        UpdateStatus.Visibility = Visibility.Collapsed;
        UpdateLinkText.Text = "Checking\u2026";
        var status = "Couldn't check";
        try
        {
            using var http = UpdateChecker.CreateClient();
            var (ok, update) = await UpdateChecker.CheckDetailedAsync(http, AppVersion.Current, _controller.Settings.WantsBetaUpdates(AppVersion.Current));
            if (!ok) { /* keep "Couldn't check" */ }
            else if (update == null) status = "You're up to date";
            else
            {
                status = $"{update.Release.DisplayName} available";
                (Window.GetWindow(this) as MainWindow)?.ShowUpdateBanner(update);
            }
        }
        catch (Exception ex) { AppLog.Error("Manual update check failed.", ex); }
        finally
        {
            UpdateLinkText.Text = "Check for updates";
            UpdateStatus.Text = "  \u00B7  " + status;
            UpdateStatus.Visibility = Visibility.Visible;
            UpdateLink.IsEnabled = true;
            _checkingUpdates = false;
        }
    }

    void OpenLink(object sender, System.Windows.Navigation.RequestNavigateEventArgs e)
    {
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true }); }
        catch (Exception ex) { AppLog.Error("Could not open link", ex); }
        e.Handled = true;
    }

    void OpenLog(object sender, RoutedEventArgs e)
    {
        try
        {
            var path = AppLog.FilePath;
            if (File.Exists(path))
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
            else
            {
                Directory.CreateDirectory(AppLog.DirectoryPath);
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", AppLog.DirectoryPath) { UseShellExecute = true });
            }
        }
        catch (Exception ex) { AppLog.Error("Could not open the log.", ex); }
    }

    void SystemAudioChanged(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _controller.Settings.CaptureSystemAudio = SystemAudioBox.IsChecked == true;
        _controller.Save();
        BuildAudio();
        AudioModeBox.IsEnabled = _controller.Settings.CaptureSystemAudio != false;
        BuildApplications();
    }

    void ReplayDurationChanged(object sender, RoutedPropertyChangedEventArgs<int> e)
    {
        if (_loading) return;
        _controller.Settings.ReplaySeconds = ReplayDuration.Seconds;
        ReplayMemoryText.Text = AppSettings.ReplayMemoryText(ReplayDuration.Seconds, _controller.Settings.VideoBitrateKbps);
        _controller.Save();
    }

    void AudioModeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || AudioModeBox.SelectedIndex < 0) return;
        _controller.Settings.AudioMode = AudioModeBox.SelectedIndex == 1 ? AudioCaptureMode.Applications : AudioCaptureMode.System;
        _controller.Save();
        BuildAudio();
        BuildApplications();
    }

    // Self-tests: fill the audio/app lists and sources synchronously.
    internal void LoadAudioNow()
    {
        _audioExpanded = true; UpdateLevels();
        ++_audioGeneration; ++_appGeneration;
        ApplyAudio(_controller.AudioDevices());
        if (_controller.Settings.AudioMode == AudioCaptureMode.Applications) ApplyApplications(_controller.AudioApplications());
        ++_reloadGeneration;
        var wasLoading = _loading; _loading = true;
        try { LoadSources(_controller.Displays(), _controller.Windows().Take(40).ToList()); ApplyEncoders(_controller.Encoders()); }
        finally { _loading = wasLoading; }
    }

    void RefreshAudioApplications(object sender, RoutedEventArgs e) => BuildApplications();

    // The app list is only scanned while the (collapsed by default) Audio card is open.
    async void BuildApplications()
    {
        var generation = ++_appGeneration;
        ApplicationAudioPanel.Visibility = _controller.Settings.AudioMode == AudioCaptureMode.Applications ? Visibility.Visible : Visibility.Collapsed;
        if (ApplicationAudioPanel.Visibility != Visibility.Visible) { ApplicationAudioList.Children.Clear(); return; }
        if (!_audioExpanded) return;
        IReadOnlyList<AudioApplicationEntry> apps;
        try { apps = await Task.Run(_controller.AudioApplications); }
        catch (Exception ex) { AppLog.Error("Settings: audio app scan failed.", ex); return; }
        if (generation != _appGeneration) return;
        ApplyApplications(apps);
    }

    void ApplyApplications(IReadOnlyList<AudioApplicationEntry> apps)
    {
        ApplicationAudioList.Children.Clear();
        var enabled = _controller.Settings.CaptureSystemAudio != false && _controller.ApplicationAudioSupported;
        foreach (var app in apps)
        {
            var detail = app.Id == AudioApplicationEntry.GameId ? "Follows your game, even when you switch back to Spezi."
                : app.IsRunning ? "App is running" : "Capture starts when the app is running.";
            ApplicationAudioList.Children.Add(DeviceRow(app.Name, app, app.Id,
                _controller.Settings.AudioApplicationIds.Contains(app.Id, StringComparer.OrdinalIgnoreCase), enabled, ApplicationAudioToggled, detail));
        }
        UpdateApplicationHint();
    }

    void ApplicationAudioToggled(object sender, RoutedEventArgs e)
    {
        if (_loading || sender is not System.Windows.Controls.CheckBox { Tag: AudioApplicationEntry app } toggle) return;
        var ids = _controller.Settings.AudioApplicationIds;
        if (toggle.IsChecked == true) { if (!ids.Contains(app.Id, StringComparer.OrdinalIgnoreCase)) ids.Add(app.Id); }
        else ids.RemoveAll(id => id.Equals(app.Id, StringComparison.OrdinalIgnoreCase));
        _controller.Save();
        UpdateApplicationHint();
    }

    void UpdateApplicationHint() => ApplicationSelectionHint.Text = _controller.Settings.AudioApplicationIds.Count == 0
        ? "No apps selected: app audio will not be recorded."
        : "Only selected apps are recorded. Other apps and Windows notifications are excluded.";

    void GainChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_loading || sender is not Slider slider || slider.Tag is not string id)
            return;
        _controller.Settings.DeviceGains[id] = Math.Round(slider.Value) / 100d;
        // Apply live to the running mix; write settings once the slider rests.
        _controller.ApplyGains();
        _gainSave ??= CreateGainSave();
        _gainSave.Stop();
        _gainSave.Start();
    }

    System.Windows.Threading.DispatcherTimer? _gainSave;
    System.Windows.Threading.DispatcherTimer CreateGainSave()
    {
        var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
        timer.Tick += (_, _) => { timer.Stop(); _controller.Save(); };
        return timer;
    }

    void StartupChanged(object sender, RoutedEventArgs e)
    {
        if (_loading)
            return;
        _controller.Settings.StartWithWindows = StartupBox.IsChecked == true;
        _controller.Save();
    }

    void AutoChanged(object sender, RoutedEventArgs e)
    {
        if (_loading)
            return;
        _controller.Settings.AutoReplayWhenPlaying = AutoBox.IsChecked == true;
        _controller.Save();
        _controller.StartAutoReplay();
    }

    void CleanupChanged(object sender, RoutedEventArgs e)
    {
        if (_loading || CleanupDaysBox == null || CleanupBox == null)
            return;
        var enabled = CleanupBox.IsChecked == true;
        CleanupDaysBox.IsEnabled = enabled;
        _controller.Settings.AutoDeleteOldClips = enabled;
        if (CleanupDaysBox.SelectedItem is System.Windows.Controls.ComboBoxItem { Tag: string tag } && int.TryParse(tag, out var days))
            _controller.Settings.DeleteClipsOlderThanDays = days;
        _controller.Save();
        if (enabled) ClipCleanup.RunIfDue(_controller.Settings, force: true);
    }

    void LimitChanged(object sender, RoutedEventArgs e)
    {
        if (_loading || LimitSizeBox == null || LimitBox == null)
            return;
        var enabled = LimitBox.IsChecked == true;
        LimitSizeBox.IsEnabled = enabled;
        _controller.Settings.LimitClipStorage = enabled;
        if (LimitSizeBox.SelectedItem is System.Windows.Controls.ComboBoxItem { Tag: string tag } && int.TryParse(tag, out var gb))
            _controller.Settings.ClipStorageLimitGb = gb;
        _controller.Save();
        if (enabled) ClipCleanup.EnforceSizeLimit(_controller.Settings);
    }

    void ChooseAccent(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button { CommandParameter: string color }) SetAccent(color);
    }

    void ChooseCustomAccent(object sender, RoutedEventArgs e)
    {
        var color = AppTheme.Parse(_controller.Settings.AccentColor);
        var picker = new ColorPickerWindow(color) { Owner = Window.GetWindow(this) };
        if (picker.ShowDialog() == true)
            SetAccent(picker.SelectedHex);
    }

    void SetAccent(string color)
    {
        _controller.Settings.AccentColor = color;
        _controller.Save();
        PaintAccentChoice();
    }

    void PaintAccentChoice()
    {
        var selected = _controller.Settings.AccentColor;
        AccentName.Text = "Custom color";
        foreach (var choice in AccentPalette.Children.OfType<System.Windows.Controls.Button>())
        {
            var active = string.Equals(choice.CommandParameter as string, selected, StringComparison.OrdinalIgnoreCase);
            choice.Tag = active ? "on" : null;
            if (active) AccentName.Text = choice.ToolTip?.ToString() ?? "Custom color";
        }
    }

    static string AppVersionText()
    {
        var info = System.Reflection.Assembly.GetEntryAssembly()?.GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
            .OfType<System.Reflection.AssemblyInformationalVersionAttribute>().FirstOrDefault()?.InformationalVersion;
        return string.IsNullOrWhiteSpace(info) ? typeof(SettingsPage).Assembly.GetName().Version?.ToString(3) ?? "?" : info.Split('+')[0];
    }

    static string ProfileName(QualityProfile profile) => profile switch
    {
        QualityProfile.Economy => "Efficient",
        QualityProfile.Balanced => "Balanced",
        QualityProfile.High => "High quality",
        _ => "Custom"
    };
}

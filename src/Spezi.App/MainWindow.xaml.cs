using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using Spezi.Core;

namespace Spezi.App;

public partial class MainWindow : Window
{
    readonly AppController _controller;
    readonly HotkeyHost _hotkeys = new();
    readonly TrayHost _tray = new();
    ToastWindow? _toast;
    readonly CapturePage _capture;
    readonly GalleryPage _gallery;
    readonly SettingsPage _settings;
    readonly TrimSession _trimSession = new();
    readonly TrimRunner _trimRunner = new();
    TrimPage? _trim;
    bool _exiting;
    bool _toldAboutTray;
    bool _editingHotkey;

    public MainWindow(AppController controller)
    {
        InitializeComponent();
        Loaded += (_, _) => KeepOnScreen();
        _controller = controller;
        _capture = new CapturePage(controller);
        _gallery = new GalleryPage(controller);
        _settings = new SettingsPage(controller);
        _gallery.TrimRequested += paths =>
        {
            _trimSession.Chosen.Clear();
            _trimSession.Chosen.AddRange(paths);
            _trimSession.Current = paths[0];
            CloseTrim();
            ShowTrim(this, new RoutedEventArgs());
        };
        _trimRunner.Saved += (_, _, _) =>
        {
            _capture.RefreshClips();
            if (Body.Content == _gallery) _gallery.NotifyLibraryChanged();
        };
        _settings.HotkeyEditingChanged += editing =>
        {
            if (editing && IsActive) BeginHotkeyEdit();
            else EndHotkeyEdit();
        };
        Activated += (_, _) => { if (_settings.IsVisible && _settings.IsHotkeyEditing) BeginHotkeyEdit(); };
        Deactivated += (_, _) => EndHotkeyEdit();
        _controller.Notice += OnNotice;
        _controller.LibraryChanged += () => Dispatcher.BeginInvoke(() =>
        {
            _capture.RefreshClips();
            if (Body.Content == _gallery) _gallery.RefreshList();
        });
        _controller.StateChanged += () => Dispatcher.BeginInvoke(RefreshNav);
        _hotkeys.Pressed += id => Dispatcher.BeginInvoke(() => _controller.HandleHotkey(id));
        _tray.OpenRequested += () => Dispatcher.BeginInvoke(BringForward);
        _tray.ExitRequested += () => Dispatcher.BeginInvoke(ExitApp);
        _capture.OpenGallery += (_, _) => ShowGallery(this, new RoutedEventArgs());
        _capture.OpenSettings += (_, _) => ShowSettings(this, new RoutedEventArgs());
        StateChanged += (_, _) =>
        {
            MaximizeButton.Content = WindowState == WindowState.Maximized ? "\uE923" : "\uE922";
            // Pages stop their level meters and status timers when not visible.
            Body.Visibility = WindowState == WindowState.Minimized ? Visibility.Hidden : Visibility.Visible;
            MaximizeButton.ToolTip = WindowState == WindowState.Maximized ? "Restore" : "Maximize";
        };
        _controller.BindHotkeys(_hotkeys);
        ShowCapture(this, new RoutedEventArgs());
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var handle = new WindowInteropHelper(this).Handle;
        int dark = 1;
        DwmSetWindowAttribute(handle, 20, ref dark, sizeof(int));
        int caption = 0x0016110E;
        int border = 0x0016110E;
        int text = 0x00F6F4F4;
        DwmSetWindowAttribute(handle, 35, ref caption, sizeof(int));
        DwmSetWindowAttribute(handle, 34, ref border, sizeof(int));
        DwmSetWindowAttribute(handle, 36, ref text, sizeof(int));
    }

    public void BringForward()
    {
        Show();
        WindowState = WindowState.Normal;
        KeepOnScreen();
        Activate();
    }

    // A window restored partly off-screen (e.g. after a monitor change) looked like clipped content.
    void KeepOnScreen()
    {
        if (WindowState != WindowState.Normal || double.IsNaN(Left) || double.IsNaN(Top)) return;
        var left = SystemParameters.VirtualScreenLeft; var top = SystemParameters.VirtualScreenTop;
        var right = left + SystemParameters.VirtualScreenWidth; var bottom = top + SystemParameters.VirtualScreenHeight;
        var width = ActualWidth > 0 ? ActualWidth : Width; var height = ActualHeight > 0 ? ActualHeight : Height;
        if (double.IsNaN(width) || double.IsNaN(height)) return;
        Left = Math.Max(left, Math.Min(Left, right - width));
        Top = Math.Max(top, Math.Min(Top, bottom - height));
    }

    public void RebindHotkeys()
    {
        if (!_exiting) _controller.BindHotkeys(_hotkeys, !_editingHotkey);
    }

    void BeginHotkeyEdit()
    {
        if (_editingHotkey) return;
        _editingHotkey = true;
        RebindHotkeys();
    }

    void EndHotkeyEdit()
    {
        if (!_editingHotkey) return;
        _editingHotkey = false;
        RebindHotkeys();
    }

    public void Toast(string message, string? path = null)
    {
        var text = string.IsNullOrWhiteSpace(path) ? message : message + " " + path;
        if (KeepQuiet(text)) return;
        ShowToast(toast => toast.ShowMessage(text, _controller.Settings));
    }

    // A fullscreen game or app in front: log the message and show it in the tray tooltip instead.
    bool KeepQuiet(string message)
    {
        if (!_controller.Settings.QuietDuringFullscreen || !FullscreenDetector.IsFullscreenInFront())
            return false;
        AppLog.Info("Notification kept quiet (fullscreen app in front): " + message);
        RefreshTray(message);
        return true;
    }

    // The toast window can be closed behind our back (Alt+F4, shutdown, owner close).
    // Recreate it on demand and never let a toast failure reach the error dialog.
    internal void ShowToast(Action<ToastWindow> show)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                if (_toast == null)
                {
                    var created = new ToastWindow();
                    created.Closed += (_, _) => { if (ReferenceEquals(_toast, created)) _toast = null; };
                    _toast = created;
                }
                show(_toast);
                return;
            }
            catch (Exception ex)
            {
                AppLog.Error("Notification could not be shown.", ex);
                var broken = _toast;
                _toast = null;
                try { broken?.Close(); } catch (InvalidOperationException) { }
            }
        }
    }

    void OnNotice(RecorderNotice notice)
    {
        Dispatcher.BeginInvoke(() =>
        {
            var status = notice.Kind is NoticeKind.ReplayStarted or NoticeKind.ReplayStopped or NoticeKind.ClipSaved
                or NoticeKind.SessionStarted or NoticeKind.SessionStopped;
            if (notice.Kind is NoticeKind.ClipSaved or NoticeKind.SessionStopped or NoticeKind.RecoveredRecording)
            {
                _capture.RefreshClips();
                if (Body.Content == _gallery) _gallery.NotifyLibraryChanged();
                if (notice.Kind == NoticeKind.ClipSaved) ClipCleanup.RunIfDue(_controller.Settings);
                if (notice.Kind is NoticeKind.ClipSaved or NoticeKind.SessionStopped) ClipCleanup.EnforceSizeLimit(_controller.Settings);
            }
            if (status && !_controller.Settings.StatusToasts)
            {
                AppLog.Info($"Notification skipped (notifications are off): {notice.Kind}.");
                RefreshTray();
                return;
            }
            if (KeepQuiet(notice.Message)) return;
            ShowToast(toast => toast.ShowNotice(notice, _controller.Capture, _controller.Settings));
            RefreshTray();
        });
    }

    void ShowCapture(object sender, RoutedEventArgs e)
    {
        Tabs.Visibility = Visibility.Visible;
        CloseTrim();
        Body.Content = _capture;
        Mark(CaptureNav);
        _capture.Refresh();
        _capture.RefreshClips();
        RefreshTray();
    }

    void ShowGallery(object sender, RoutedEventArgs e)
    {
        CloseTrim();
        Body.Content = _gallery;
        Mark(GalleryNav);
        _gallery.RefreshList();
    }

    // Built when the tab is opened and dropped when it is left, so it costs nothing the rest of the time.
    void ShowTrim(object sender, RoutedEventArgs e)
    {
        if (_trim != null) return;
        Body.Content = _trim = new TrimPage(_controller, _trimSession, _trimRunner);
        Mark(TrimNav);
    }

    void CloseTrim()
    {
        _trim?.Close();
        _trim = null;
    }

    void ShowSettings(object sender, RoutedEventArgs e)
    {
        CloseTrim();
        Body.Content = _settings;
        Mark(SettingsNav);
        _settings.Reload();
    }

    void Mark(System.Windows.Controls.Button selected)
    {
        foreach (var button in new[] { CaptureNav, GalleryNav, TrimNav, SettingsNav })
            button.Tag = ReferenceEquals(button, selected) ? "on" : null;
    }

    void RefreshNav()
    {
        if (Body.Content == _capture)
            _capture.Refresh();
        RefreshTray();
    }

    void RefreshTray(string? lastMessage = null)
    {
        var snapshot = _controller.Snapshot();
        var status = snapshot.SessionActive
            ? "Spezi · Recording"
            : snapshot.ReplayActive ? "Spezi · Replay" : "Spezi";
        _tray.SetStatus(string.IsNullOrWhiteSpace(lastMessage) ? status : status + " · " + lastMessage);
    }

    // In the tray with nothing capturing: return freed UI memory (thumbnails, visuals) to Windows once.
    // Never while capturing, so the encoder pipeline does not page-fault its working set back in.
    internal void TrimWhenIdle()
    {
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.ApplicationIdle, () =>
        {
            if (IsVisible || _controller.Snapshot().PipelineRunning) return;
            System.Runtime.GCSettings.LargeObjectHeapCompactionMode = System.Runtime.GCLargeObjectHeapCompactionMode.CompactOnce;
            GC.Collect(2, GCCollectionMode.Optimized, false);
            SetProcessWorkingSetSize(new IntPtr(-1), -1, -1);
        });
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    static extern bool SetProcessWorkingSetSize(IntPtr process, nint minimum, nint maximum);

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_exiting)
        {
            e.Cancel = true;
            Hide();
            // In the tray the player and its decoders are not needed; the edit is stored and comes back.
            if (_trim != null) ShowCapture(this, new RoutedEventArgs());
            TrimWhenIdle();
            if (!_toldAboutTray)
            {
                _toldAboutTray = true;
                Toast("Spezi is still running in the system tray. Use the tray menu to exit.");
            }
            return;
        }
        CloseTrim();
        _trimRunner.Dispose();
        _hotkeys.Dispose();
        _tray.Dispose();
        var toast = _toast; _toast = null; toast?.Close();
        base.OnClosing(e);
    }

    void MinimizeWindow(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    void ToggleMaximize(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    void CloseWindow(object sender, RoutedEventArgs e) => Close();

    void ExitApp()
    {
        _exiting = true;
        System.Windows.Application.Current.Shutdown();
    }

    [DllImport("dwmapi.dll")]
    static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
}

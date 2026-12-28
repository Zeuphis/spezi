using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Threading;
using Spezi.Core;
using WpfButton = System.Windows.Controls.Button;
using WpfBrush = System.Windows.Media.Brush;
using WpfProgressBar = System.Windows.Controls.ProgressBar;

namespace Spezi.App;

// Non-intrusive "update available" banner at the bottom of the main window.
public partial class MainWindow
{
    static readonly TimeSpan UpdateInterval = TimeSpan.FromHours(12);
    Border? _updateBanner;
    DispatcherTimer? _updateTimer;
    // "Later" hides this version until the next start.
    string? _postponedUpdate;

    internal void CheckForUpdatesOnStartup()
    {
        CheckForUpdates();
        _updateTimer = new DispatcherTimer(UpdateInterval, DispatcherPriority.Background, (_, _) => CheckForUpdates(), Dispatcher);
        _updateTimer.Start();
    }

    async void CheckForUpdates()
    {
        if (!_controller.Settings.CheckForUpdatesOnStartup || _updateBanner != null) return;
        try
        {
            using var http = UpdateChecker.CreateClient();
            var update = await UpdateChecker.CheckAsync(http, AppVersion.Current, _controller.Settings.WantsBetaUpdates(AppVersion.Current));
            if (update != null && update.Tag != _postponedUpdate) ShowUpdateBanner(update);
        }
        catch (Exception ex) { AppLog.Error("Update check failed.", ex); }
    }

    internal void ShowUpdateBanner(AvailableUpdate update)
    {
        if (_updateBanner != null || Content is not Grid root) return;
        WpfBrush Res(string key) => (WpfBrush)FindResource(key);
        var name = "Spezi " + update.Release.DisplayName;
        var text = new TextBlock { Text = name + " is available.", Foreground = Res("Ink"), FontSize = 12, TextWrapping = TextWrapping.Wrap };
        var labels = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        labels.Children.Add(text);
        if (update.Page != null)
        {
            var link = new Hyperlink(new Run("What's new")) { NavigateUri = update.Page };
            link.SetResourceReference(TextElement.ForegroundProperty, "AccentText");
            link.RequestNavigate += (_, e) =>
            {
                try { Process.Start(new ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true }); }
                catch (Exception ex) { AppLog.Error("Could not open the release page.", ex); }
                e.Handled = true;
            };
            labels.Children.Add(new TextBlock(link) { FontSize = 11, Margin = new Thickness(0, 3, 0, 0) });
        }
        var progress = new WpfProgressBar { Height = 3, Maximum = 1, BorderThickness = new Thickness(0), Margin = new Thickness(0, 8, 0, 0), Background = Res("Field"), Visibility = Visibility.Collapsed };
        progress.SetResourceReference(ForegroundProperty, "Accent");
        labels.Children.Add(progress);
        var updateButton = new WpfButton { Content = "Update", Style = (Style)FindResource("SmallButton"), Margin = new Thickness(10, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center };
        var laterButton = new WpfButton { Content = "Later", Style = (Style)FindResource("SmallButton"), VerticalAlignment = VerticalAlignment.Center };
        var panel = new Grid();
        panel.ColumnDefinitions.Add(new ColumnDefinition());
        panel.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        panel.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(updateButton, 1); Grid.SetColumn(laterButton, 2);
        panel.Children.Add(labels); panel.Children.Add(updateButton); panel.Children.Add(laterButton);
        _updateBanner = new Border
        {
            Background = Res("Card"), BorderBrush = Res("Line"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(10),
            Padding = new Thickness(14, 10, 10, 10), Margin = new Thickness(16), MaxWidth = 560,
            VerticalAlignment = VerticalAlignment.Bottom, Child = panel,
        };
        System.Windows.Automation.AutomationProperties.SetName(_updateBanner, "Update available");
        Grid.SetRow(_updateBanner, 2);
        System.Windows.Controls.Panel.SetZIndex(_updateBanner, 10);
        root.Children.Add(_updateBanner);
        laterButton.Click += (_, _) =>
        {
            _postponedUpdate = update.Tag;
            root.Children.Remove(_updateBanner);
            _updateBanner = null;
        };

        string? file = null;
        updateButton.Click += async (_, _) =>
        {
            if (file != null)
            {
                InstallUpdate(update, file, text);
                return;
            }
            updateButton.IsEnabled = laterButton.IsEnabled = false;
            text.Text = $"Downloading {name}\u2026";
            progress.Value = 0;
            progress.Visibility = Visibility.Visible;
            try
            {
                using var http = UpdateChecker.CreateClient();
                // Downloading does not disturb replay or a recording; only the restart does.
                file = await UpdateChecker.DownloadVerifiedAsync(http, update, Path.Combine(Path.GetTempPath(), "Spezi", "update"),
                    new Progress<double>(value => progress.Value = value));
                text.Text = $"{name} is ready. Spezi restarts to install it.";
                updateButton.Content = "Restart";
            }
            catch (Exception ex)
            {
                AppLog.Error("Update download failed.", ex);
                text.Text = "The update could not be downloaded or verified. Try again later.";
            }
            progress.Visibility = Visibility.Collapsed;
            updateButton.IsEnabled = laterButton.IsEnabled = true;
        };
    }

    void InstallUpdate(AvailableUpdate update, string file, TextBlock text)
    {
        var state = _controller.Snapshot();
        if (state.SessionActive || state.ReplayActive)
        {
            text.Text = $"The update is ready. Stop {(state.SessionActive ? "the recording" : "replay")} first, then click Restart.";
            return;
        }
        var start = new ProcessStartInfo(file) { UseShellExecute = false };
        if (update.CanInstallSilently)
            foreach (var argument in UpdateChecker.SilentArguments(AppContext.BaseDirectory)) start.ArgumentList.Add(argument);
        AppLog.Info($"Starting verified update {file}");
        App.UpdateOnExit = start;
        ExitApp();
    }
}

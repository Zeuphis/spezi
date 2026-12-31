using System.Windows;
using System.Windows.Controls;
using Spezi.Core;
using Spezi.Core.Recording;
using WpfButton = System.Windows.Controls.Button;

namespace Spezi.App;

// Wide layout: game folders on the left, clips in the middle, the chosen clip with its actions on the right.
public partial class GalleryPage
{
    public static readonly DependencyProperty ClipColumnsProperty =
        DependencyProperty.Register(nameof(ClipColumns), typeof(int), typeof(GalleryPage), new PropertyMetadata(3));
    public int ClipColumns { get => (int)GetValue(ClipColumnsProperty); set => SetValue(ClipColumnsProperty, value); }

    bool _wide;
    int PageSize => _wide ? ClipColumns * 4 : 12;
    ClipRow? _detail;
    string? _detailPath;
    int _detailGeneration;
    DateTime _lastClick;

    internal ClipRow? DetailRow => _detail;

    void InitializeWideLayout() => WideLayout.Watch(this, ApplyWide, width =>
    {
        var columns = _wide ? Math.Clamp((int)((width - 224 - 320) / 210), 2, 7) : 3;
        if (columns == ClipColumns) return;
        ClipColumns = columns;
        if (_all.Count > 0) ApplyFilter();
    });

    void ApplyWide(bool wide)
    {
        _wide = wide;
        FolderSide.Visibility = DetailSide.Visibility = WideLayout.Shown(wide);
        GalleryTitle.Visibility = WideLayout.Shown(!wide);
        GalleryMain.MaxWidth = wide ? double.PositiveInfinity : 620;
        GalleryMain.Margin = wide ? new Thickness(24, 18, 24, 12) : new Thickness(18, 20, 18, 12);
        if (_all.Count == 0) { ShowDetails(null); return; }
        BuildChips();
        ApplyFilter();
    }

    void BuildFolders(IReadOnlyList<(string Label, string? Filter, int Count)> entries)
    {
        FolderList.Children.Clear();
        foreach (var (label, filter, count) in entries)
        {
            var row = new Grid();
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition());
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var icon = new TextBlock { Text = filter == FavoritesFilter ? "\uE734" : "\uE8B7", FontFamily = new System.Windows.Media.FontFamily("Segoe MDL2 Assets"), FontSize = 14, Foreground = (System.Windows.Media.Brush)FindResource("Muted"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0) };
            var name = new TextBlock { Text = label, FontSize = 13, TextWrapping = TextWrapping.NoWrap, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
            var number = new TextBlock { Text = count.ToString(), FontSize = 12, Foreground = (System.Windows.Media.Brush)FindResource("Muted"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) };
            Grid.SetColumn(name, 1); Grid.SetColumn(number, 2);
            row.Children.Add(icon); row.Children.Add(name); row.Children.Add(number);
            var button = new WpfButton
            {
                Content = row, Style = (Style)FindResource("SideItem"), HorizontalContentAlignment = System.Windows.HorizontalAlignment.Stretch,
                Tag = string.Equals(filter, _gameFilter, StringComparison.OrdinalIgnoreCase) ? "on" : null
            };
            System.Windows.Automation.AutomationProperties.SetName(button, $"{label} ({count})");
            button.Click += (_, _) =>
            {
                if (string.Equals(filter, _gameFilter, StringComparison.OrdinalIgnoreCase)) return;
                _gameFilter = filter; _page = 1;
                BuildChips();
                ApplyFilter();
            };
            FolderList.Children.Add(button);
        }
    }

    // Wide: one click shows the details, a second click on the same clip plays it.
    bool HandleWideClick(ClipRow row)
    {
        if (!_wide) return false;
        var again = ReferenceEquals(row, _detail) && DateTime.UtcNow - _lastClick < TimeSpan.FromMilliseconds(600);
        _lastClick = DateTime.UtcNow;
        if (again) return false;
        ShowDetails(row);
        return true;
    }

    // After every scan the rows are new objects: follow the chosen clip by its path.
    void SyncDetails()
    {
        if (!_wide) { if (_detail != null) _detail.IsCurrent = false; return; }
        ShowDetails(_filtered.FirstOrDefault(row => string.Equals(row.Path, _detailPath, StringComparison.OrdinalIgnoreCase)) ?? _filtered.FirstOrDefault());
    }

    async void ShowDetails(ClipRow? row)
    {
        if (_detail != null) _detail.IsCurrent = false;
        var samePath = row != null && string.Equals(row.Path, _detailPath, StringComparison.OrdinalIgnoreCase);
        _detail = row;
        _detailPath = row?.Path;
        DetailContent.DataContext = row;
        DetailContent.Visibility = WideLayout.Shown(row != null);
        if (row == null) return;
        row.IsCurrent = true;
        if (samePath && DetailImage.Source != null) return;
        var generation = ++_detailGeneration;
        DetailImage.Source = null;
        DetailLength.Text = DetailQuality.Text = DetailAudio.Text = "\u2026";
        try
        {
            var details = await ClipCache.GetDetailsAsync(row.Path);
            if (generation != _detailGeneration) return;
            DetailImage.Source = details.Thumbnail;
            DetailLength.Text = ClipText.FormatDuration(details.Duration);
            var info = await Task.Run(() => MediaInspector.Describe(row.Path));
            if (generation != _detailGeneration) return;
            DetailQuality.Text = info.Height <= 0 ? "Unknown" : info.FrameRate > 0 ? $"{info.Height}p, {info.FrameRate:0} FPS" : $"{info.Height}p";
            DetailAudio.Text = info.AudioText;
        }
        catch (Exception ex)
        {
            AppLog.Error("Could not load clip details: " + row.Path, ex);
            if (generation == _detailGeneration) DetailQuality.Text = DetailAudio.Text = "Unknown";
        }
    }
}

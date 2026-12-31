using System.Windows;
using System.Windows.Controls;
using Spezi.Core;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using Orientation = System.Windows.Controls.Orientation;
using WpfProgressBar = System.Windows.Controls.ProgressBar;

namespace Spezi.App;

// Wide layout: replay, levels and the two main buttons form one banner, recent clips fill the rest.
public partial class CapturePage
{
    public static readonly DependencyProperty RecentColumnsProperty =
        DependencyProperty.Register(nameof(RecentColumns), typeof(int), typeof(CapturePage), new PropertyMetadata(4));
    public int RecentColumns { get => (int)GetValue(RecentColumnsProperty); set => SetValue(RecentColumnsProperty, value); }

    public static readonly DependencyProperty IsWideProperty =
        DependencyProperty.Register(nameof(IsWide), typeof(bool), typeof(CapturePage), new PropertyMetadata(false));
    public bool IsWide { get => (bool)GetValue(IsWideProperty); set => SetValue(IsWideProperty, value); }

    int RecentCount => IsWide ? RecentColumns * 2 : 8;
    readonly Dictionary<string, (Grid Row, WpfProgressBar Bar)> _levelRows = new(StringComparer.Ordinal);

    // The banner needs a little more room than the other pages for status, audio and buttons side by side.
    const double BannerWidth = 1020;

    void InitializeWideLayout() => WideLayout.Watch(this, ApplyWide, width =>
    {
        var columns = IsWide ? Math.Clamp((int)(width / 250), 4, 8) : 4;
        if (columns == RecentColumns) return;
        RecentColumns = columns;
        if (IsVisible) RefreshClips();
    }, BannerWidth);

    void ApplyWide(bool wide)
    {
        IsWide = wide;
        PageStack.MaxWidth = wide ? 1800 : 760;
        FooterGrid.MaxWidth = wide ? 1800 : 932;
        CaptureScroll.Padding = wide ? new Thickness(28, 24, 28, 8) : new Thickness(18, 14, 18, 8);

        HeroCard.MinHeight = wide ? 164 : 286;
        HeroContent.Orientation = wide ? Orientation.Horizontal : Orientation.Vertical;
        HeroContent.Margin = wide ? new Thickness(28, 18, 28, 18) : new Thickness(16, 22, 16, 22);
        HeroLabels.Margin = wide ? new Thickness(24, 0, 0, 0) : new Thickness(0);
        HeroLabels.VerticalAlignment = VerticalAlignment.Center;
        StatusText.Margin = new Thickness(0, wide ? 0 : 16, 0, 0);
        var align = wide ? HorizontalAlignment.Left : HorizontalAlignment.Center;
        StatusText.HorizontalAlignment = StatusSub.HorizontalAlignment = HeroChips.HorizontalAlignment = align;

        // The buttons sit on top of the banner, not inside it: the banner itself is the replay switch.
        Move(ActionGrid, wide ? HeroSide : ActionHost);
        ActionGrid.Margin = new Thickness(0);
        ActionGrid.Width = wide ? 230 : double.NaN;
        ActionGrid.RowDefinitions.Clear();
        if (wide)
        {
            ActionGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            ActionGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(10) });
            ActionGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        }
        Grid.SetRow(RecordButton, wide ? 2 : 0);
        Grid.SetColumn(RecordButton, wide ? 0 : 2);
        foreach (var element in new UIElement[] { ClipGlowPlate, ClipButton, RecordButton }) Grid.SetColumnSpan(element, wide ? 3 : 1);

        Move(AudioRow, wide ? HeroAudio : AudioHost);
        AudioRow.Margin = new Thickness(0);
        MicLevel.Width = wide ? 0 : 44;
        HeroSide.Visibility = HeroAudio.Visibility = WideLayout.Shown(wide);
        LevelRows.Visibility = WideLayout.Shown(wide);
        if (!wide) ClearLevels();
        if (IsVisible) { RefreshStatus(); RefreshClips(); }
    }

    static void Move(FrameworkElement element, System.Windows.Controls.Panel target)
    {
        if (ReferenceEquals(element.Parent, target)) return;
        ((System.Windows.Controls.Panel)element.Parent).Children.Remove(element);
        target.Children.Insert(0, element);
    }

    void ClearLevels() { LevelRows.Children.Clear(); _levelRows.Clear(); }

    // One quiet meter per recorded source, at most four; empty while nothing is captured.
    void ApplyLevels(RecorderSnapshot snapshot)
    {
        if (!IsWide) return;
        var levels = snapshot.Levels.OrderBy(level => level.IsMicrophone).Take(4).ToList();
        if (_levelRows.Count != levels.Count || levels.Any(level => !_levelRows.ContainsKey(level.DeviceId)))
        {
            ClearLevels();
            foreach (var level in levels)
            {
                if (_levelRows.ContainsKey(level.DeviceId)) continue;
                var row = new Grid { Height = 24 };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(112) });
                row.ColumnDefinitions.Add(new ColumnDefinition());
                row.Children.Add(new TextBlock { Text = level.Name, FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis, TextWrapping = TextWrapping.NoWrap, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0), ToolTip = level.Name });
                var bar = new WpfProgressBar { Height = 4, Maximum = 1, BorderThickness = new Thickness(0), VerticalAlignment = VerticalAlignment.Center, Background = (System.Windows.Media.Brush)FindResource("Line") };
                bar.SetResourceReference(ForegroundProperty, "Accent");
                System.Windows.Automation.AutomationProperties.SetName(bar, level.Name + " level");
                Grid.SetColumn(bar, 1);
                row.Children.Add(bar);
                LevelRows.Children.Add(row);
                _levelRows[level.DeviceId] = (row, bar);
            }
        }
        foreach (var level in levels) _levelRows[level.DeviceId].Bar.Value = Math.Min(1, level.Peak);
    }
}

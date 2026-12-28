using System.Windows;
using System.Windows.Controls;
using WpfButton = System.Windows.Controls.Button;

namespace Spezi.App;

// Wide layout: section menu on the left, one section at a time on the right, long ones in two columns.
public partial class SettingsPage
{
    sealed class Section
    {
        public required string Title;
        public required string Glyph;
        public required Border Card;
        public required Border Hit;
        public required TextBlock Chevron;
        public required StackPanel Panel;
        public required Border Host;
        public required StackPanel Body;
        public required Func<bool> Expanded;
        public required Action<bool> SetExpanded;
        public WpfButton? Nav;
        public StackPanel? Second;
        public bool ExpandedBefore;
    }

    readonly List<Section> _sections = [];
    bool _wide;
    int _selectedSection;

    void InitializeWideLayout()
    {
        foreach (var section in _sections)
        {
            var content = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal };
            var icon = new TextBlock { Text = section.Glyph, FontFamily = new System.Windows.Media.FontFamily("Segoe MDL2 Assets"), FontSize = 15, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0) };
            var label = new TextBlock { Text = section.Title, FontSize = 13, VerticalAlignment = VerticalAlignment.Center };
            content.Children.Add(icon);
            content.Children.Add(label);
            var button = new WpfButton { Content = content, Style = (Style)FindResource("SideItem") };
            System.Windows.Automation.AutomationProperties.SetName(button, section.Title);
            button.Click += (_, _) => SelectSection(_sections.IndexOf(section));
            section.Nav = button;
            SectionList.Children.Add(button);
        }
        WideLayout.Watch(this, ApplyWide);
    }

    internal void SelectSection(int index)
    {
        _selectedSection = Math.Clamp(index, 0, _sections.Count - 1);
        if (!_wide) return;
        for (var i = 0; i < _sections.Count; i++)
        {
            var section = _sections[i];
            var on = i == _selectedSection;
            section.Nav!.Tag = on ? "on" : null;
            section.Card.Visibility = WideLayout.Shown(on);
            // Closed sections stop their level meters.
            section.SetExpanded(on);
        }
        SettingsScroll.ScrollToTop();
    }

    void ApplyWide(bool wide)
    {
        _wide = wide;
        SectionNav.Visibility = WideLayout.Shown(wide);
        SettingsHeader.Visibility = WideLayout.Shown(!wide);
        SettingsStack.MaxWidth = wide ? 1100 : 760;
        SettingsStack.Margin = wide ? new Thickness(36, 24, 36, 20) : new Thickness(18, 20, 18, 20);
        SettingsStack.HorizontalAlignment = wide ? System.Windows.HorizontalAlignment.Left : System.Windows.HorizontalAlignment.Stretch;
        foreach (var section in _sections)
        {
            section.Hit.IsHitTestVisible = section.Hit.Focusable = !wide;
            section.Chevron.Visibility = WideLayout.Shown(!wide);
            if (wide)
            {
                section.ExpandedBefore = section.Expanded();
                section.Card.Background = System.Windows.Media.Brushes.Transparent;
                section.Card.BorderThickness = new Thickness(0);
                Split(section);
            }
            else
            {
                Join(section);
                section.Card.ClearValue(Border.BackgroundProperty);
                section.Card.ClearValue(Border.BorderThicknessProperty);
                section.Card.Visibility = Visibility.Visible;
                section.SetExpanded(section.ExpandedBefore);
            }
        }
        if (wide) SelectSection(_selectedSection);
    }

    // First element of the second column; sections without an entry stay in one column.
    FrameworkElement? SplitPoint(Section section)
    {
        foreach (var candidate in new FrameworkElement[] { ToastBox, MicBox, CleanupBox })
            if (section.Body.IsAncestorOf(candidate)) return candidate;
        return null;
    }

    void Split(Section section)
    {
        if (section.Second != null) return;
        section.Host.Child = null;
        var grid = new Grid();
        section.Host.Child = grid;
        var split = section.Body.Children.OfType<FrameworkElement>().ToList();
        var point = SplitPoint(section);
        var index = point == null ? -1 : split.FindIndex(child => ReferenceEquals(child, point) || child.IsAncestorOf(point));
        grid.Children.Add(section.Body);
        if (index <= 0)
        {
            // A single column keeps a readable line length.
            section.Body.MaxWidth = 620;
            section.Body.HorizontalAlignment = System.Windows.HorizontalAlignment.Left;
            section.Body.MinWidth = 480;
            section.Second = new StackPanel();
            return;
        }
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MaxWidth = 500 });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(48) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MaxWidth = 500 });
        var second = new StackPanel();
        // A divider directly before the split has nothing to divide any more, but is kept for joining.
        foreach (var child in split.Skip(index)) { section.Body.Children.Remove(child); second.Children.Add(child); }
        if (section.Body.Children.Count > 0 && section.Body.Children[^1] is Border { Height: 1 } divider) divider.Visibility = Visibility.Hidden;
        Grid.SetColumn(second, 2);
        grid.Children.Add(second);
        section.Second = second;
    }

    void Join(Section section)
    {
        if (section.Second is not { } second) return;
        if (section.Body.Children.Count > 0 && section.Body.Children[^1] is Border { Height: 1 } divider) divider.Visibility = Visibility.Visible;
        foreach (var child in second.Children.OfType<FrameworkElement>().ToList()) { second.Children.Remove(child); section.Body.Children.Add(child); }
        section.Second = null;
        section.Body.ClearValue(MaxWidthProperty);
        section.Body.ClearValue(MinWidthProperty);
        section.Body.ClearValue(HorizontalAlignmentProperty);
        (section.Host.Child as Grid)?.Children.Clear();
        section.Host.Child = section.Body;
    }
}

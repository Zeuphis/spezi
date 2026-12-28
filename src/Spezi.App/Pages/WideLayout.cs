using System.Windows;

namespace Spezi.App;

// Every page has two layouts: the compact one for the default window, and a wide one that
// uses the space of a large or maximized window. The page's own width decides.
static class WideLayout
{
    public const double Threshold = 900;

    public static void Watch(FrameworkElement page, Action<bool> apply, Action<double>? resized = null, double threshold = Threshold)
    {
        bool? wide = null;
        page.SizeChanged += (_, e) =>
        {
            var next = e.NewSize.Width >= threshold;
            if (next != wide) apply((wide = next).Value);
            resized?.Invoke(e.NewSize.Width);
        };
    }

    public static Visibility Shown(bool value) => value ? Visibility.Visible : Visibility.Collapsed;
}

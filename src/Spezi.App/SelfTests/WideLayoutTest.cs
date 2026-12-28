using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Spezi.Core;

namespace Spezi.App;

static partial class SelfTest
{
    // Switches every page between the compact and the wide layout and checks positions, not just visibility.
    // The body is scaled down so that a small CI screen still gives the pages the width of a large monitor.
    public static int RunWideLayout(string directory)
    {
        directory = Path.GetFullPath(directory);
        Directory.CreateDirectory(directory);
        var report = new List<string>();
        var failed = 0;
        MainWindow? window = null;
        void Check(bool value, string text) { report.Add((value ? "PASS " : "FAIL ") + text); if (!value) failed++; }
        void Settle() { window!.UpdateLayout(); PumpUntil(() => false, TimeSpan.FromMilliseconds(500)); window.UpdateLayout(); }
        void Capture(string name)
        {
            var bitmap = new RenderTargetBitmap((int)Math.Ceiling(window!.ActualWidth * 1.7), (int)Math.Ceiling(window.ActualHeight * 1.7), 96 * 1.7, 96 * 1.7, PixelFormats.Pbgra32);
            bitmap.Render(window);
            var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using var stream = File.Create(Path.Combine(directory, name)); encoder.Save(stream);
        }
        void Click(string name) => ((System.Windows.Controls.Button)window!.FindName(name)).RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
        try
        {
            var library = Path.Combine(directory, "library");
            for (var i = 0; i < 30; i++)
            {
                var folder = Path.Combine(library, i % 3 == 0 ? "Overwatch" : i % 3 == 1 ? "Rainbow Six Siege" : "Minecraft");
                Directory.CreateDirectory(folder);
                var file = Path.Combine(folder, $"Clip {i:00}.mp4");
                File.WriteAllBytes(file, new byte[4096]);
                File.SetLastWriteTime(file, DateTime.Now.AddMinutes(-i));
            }
            using var controller = new AppController(new AppSettings
            {
                OutputDirectory = library, AutoReplayWhenPlaying = false, StatusToasts = false,
                ReplayHotkey = new(0, 0x7C), RecordHotkey = new(0, 0x7D)
            }, false, false);
            window = new MainWindow(controller); window.Show();
            var body = (ContentControl)window.FindName("Body");
            void Wide(bool on)
            {
                body.LayoutTransform = on ? new ScaleTransform(0.55, 0.55) : Transform.Identity;
                window!.Width = on ? 940 : 460;
                window.Height = on ? 700 : 780;
                Settle();
            }
            FrameworkElement Page() => (FrameworkElement)body.Content;
            FrameworkElement Part(string name) => (FrameworkElement)Page().FindName(name);
            Rect Bounds(string name) { var part = Part(name); return part.TransformToAncestor(Page()).TransformBounds(new Rect(part.RenderSize)); }
            string Where(params string[] names) => " [" + string.Join("; ", names.Select(n => { var r = Bounds(n); return $"{n} {r.X:0},{r.Y:0} {r.Width:0}x{r.Height:0}"; })) + "]";

            // Recording
            Click("CaptureNav"); Settle();
            var compact = Where("HeroCard", "StatusText", "ClipButton", "RecordButton", "AudioRow", "RecentList");
            Capture("recording-compact.png");
            Wide(true);
            ((CapturePage)Page()).PreviewReplayOn(); Settle();
            Capture("recording-wide.png");
            var hero = Bounds("HeroCard");
            Check(Page().ActualWidth > 1200, $"test page is wide ({Page().ActualWidth:0})");
            Check(hero.Contains(Bounds("ClipButton")) && hero.Contains(Bounds("RecordButton")) && hero.Contains(Bounds("AudioRow")) && hero.Contains(Bounds("StatusSub")), "banner contains status, audio and buttons" + Where("HeroCard", "StatusSub", "AudioRow", "ClipButton", "RecordButton"));
            Check(Bounds("StatusSub").Right < Bounds("AudioRow").Left && Bounds("AudioRow").Right < Bounds("ClipButton").Left, "banner parts do not overlap");
            Check(Bounds("RecordButton").Top >= Bounds("ClipButton").Bottom && Math.Abs(Bounds("RecordButton").Width - Bounds("ClipButton").Width) < 2, "buttons are stacked with equal width");
            Check(((ItemsControl)Part("RecentList")).Items.Count == ((CapturePage)Page()).RecentColumns * 2, $"two rows of recent clips ({((CapturePage)Page()).RecentColumns} columns)" + Where("RecentList"));
            ((CapturePage)Page()).PreviewReplayOn(false);
            Wide(false);
            Check(Where("HeroCard", "StatusText", "ClipButton", "RecordButton", "AudioRow", "RecentList") == compact, "recording returns to exactly the same compact layout" + compact);
            body.LayoutTransform = new ScaleTransform(0.55, 0.55); window.Width = 564; Settle();
            Check(((CapturePage)Page()).IsWide, "banner is used at this width");
            Check(Bounds("StatusSub").Right < Bounds("AudioRow").Left, $"no overlap just above the threshold ({Page().ActualWidth:0})" + Where("StatusSub", "AudioRow", "ClipButton"));
            Capture("recording-threshold.png");

            // Gallery
            Wide(false);
            Click("GalleryNav");
            var gallery = (GalleryPage)Page();
            PumpUntil(() => gallery.FilteredRows.Count == 30, TimeSpan.FromSeconds(10)); Settle();
            compact = Where("GalleryMain", "Hero", "Clips");
            Capture("gallery-compact.png");
            Wide(true);
            Capture("gallery-wide.png");
            Check(Bounds("FolderSide").Right <= Bounds("GalleryMain").Left && Bounds("GalleryMain").Right <= Bounds("DetailSide").Left, "folders, clips and details side by side" + Where("FolderSide", "GalleryMain", "DetailSide"));
            Check(((System.Windows.Controls.Panel)Part("FolderList")).Children.Count == 4, "one folder entry per game plus all clips");
            Check(gallery.DetailRow != null && Part("Hero").Visibility == Visibility.Collapsed, "first clip is chosen for the details");
            ((System.Windows.Controls.Button)((System.Windows.Controls.Panel)Part("FolderList")).Children[1]).RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent)); Settle();
            Check(gallery.FilteredRows.Count == 10 && gallery.FilteredRows.Contains(gallery.DetailRow!), "a folder shows only its game");
            ((System.Windows.Controls.Button)((System.Windows.Controls.Panel)Part("FolderList")).Children[0]).RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent)); Settle();
            Wide(false);
            Check(Where("GalleryMain", "Hero", "Clips") == compact, "gallery returns to exactly the same compact layout" + compact);

            // Settings
            Click("SettingsNav"); Settle();
            var settings = (SettingsPage)Page();
            var height = ((ScrollViewer)Part("SettingsScroll")).ExtentHeight;
            Capture("settings-compact.png");
            Wide(true);
            var count = ((System.Windows.Controls.Panel)Part("SectionList")).Children.Count;
            Check(count == 7, $"section menu lists every section ({count})");
            for (var i = 0; i < count; i++)
            {
                settings.SelectSection(i); Settle();
                var scroll = (ScrollViewer)Part("SettingsScroll");
                Check(scroll.ExtentHeight > 80 && scroll.ExtentWidth <= scroll.ViewportWidth + 1, $"section {i} is shown, content {scroll.ExtentHeight:0} of {scroll.ViewportHeight:0} high");
                Capture($"settings-wide-{i}.png");
            }
            Wide(false);
            Check(Math.Abs(((ScrollViewer)Part("SettingsScroll")).ExtentHeight - height) < 1, "settings return to the same collapsed list");
            for (var i = 0; i < count; i++) settings.ToggleSection(i);
            Settle();
            var expanded = ((ScrollViewer)Part("SettingsScroll")).ExtentHeight;
            Wide(true); Wide(false);
            Check(Math.Abs(((ScrollViewer)Part("SettingsScroll")).ExtentHeight - expanded) < 1, $"opened sections survive the wide layout ({expanded:0})");
        }
        catch (Exception ex) { report.Add("FAIL " + ex); failed++; }
        finally
        {
            if (window != null)
            {
                typeof(MainWindow).GetField("_exiting", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.SetValue(window, true);
                window.Close();
            }
            report.Add(failed == 0 ? "WIDE_LAYOUT_OK" : $"WIDE_LAYOUT_FAILED {failed}");
            File.WriteAllLines(Path.Combine(directory, "result.txt"), report);
        }
        return failed == 0 ? 0 : 1;
    }
}

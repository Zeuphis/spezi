using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Spezi.Core;
using Spezi.Core.Recording;
using Spezi.Core.Trim;
using Vortice.MediaFoundation;

namespace Spezi.App;

static partial class SelfTest
{
    // Opens a real clip in the Trim tab, edits it, saves through the separate process and replaces the original.
    public static int RunTrim(string directory)
    {
        directory = Path.GetFullPath(directory);
        Directory.CreateDirectory(directory);
        var report = new List<string>();
        var failed = 0;
        MainWindow? window = null;
        // Written at once, so a test that hangs still shows how far it came.
        void Note(string line) { report.Add(line); File.AppendAllText(Path.Combine(directory, "result.txt"), line + Environment.NewLine); }
        void Check(bool value, string text) { Note((value ? "PASS " : "FAIL ") + text); if (!value) failed++; }
        void Settle(int milliseconds = 400) { window!.UpdateLayout(); PumpUntil(() => false, TimeSpan.FromMilliseconds(milliseconds)); window.UpdateLayout(); }
        void Capture(string name)
        {
            var bitmap = new RenderTargetBitmap((int)Math.Ceiling(window!.ActualWidth * 1.7), (int)Math.Ceiling(window.ActualHeight * 1.7), 96 * 1.7, 96 * 1.7, PixelFormats.Pbgra32);
            bitmap.Render(window);
            var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using var stream = File.Create(Path.Combine(directory, name)); encoder.Save(stream);
        }
        // TEMPDIAG2
        var dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
        var log = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var clock = System.Diagnostics.Stopwatch.StartNew();
        const System.Reflection.BindingFlags Private = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        var method = typeof(System.Windows.Threading.DispatcherOperation).GetField("_method", Private);
        string Name(System.Windows.Threading.DispatcherOperation op) { var d = (Delegate?)method?.GetValue(op); return $"{op.Priority} {d?.Method.DeclaringType?.FullName}.{d?.Method.Name}"; }
        void Log(string text) { log.Enqueue($"{clock.ElapsedMilliseconds} {text}"); while (log.Count > 60) log.TryDequeue(out _); }
        dispatcher.Hooks.OperationPosted += (_, a) => Log("post  " + Name(a.Operation) + " from " + Environment.CurrentManagedThreadId);
        dispatcher.Hooks.OperationStarted += (_, a) => Log("start " + Name(a.Operation));
        dispatcher.Hooks.OperationCompleted += (_, a) => Log("done  " + Name(a.Operation));
        dispatcher.Hooks.DispatcherInactive += (_, _) => Log("inactive");
        System.Windows.Interop.ComponentDispatcher.ThreadFilterMessage += (ref System.Windows.Interop.MSG m, ref bool _) => Log($"msg {m.hwnd:x} {m.message:x} {m.wParam:x}");
        new Thread(() =>
        {
            Thread.Sleep(38000);
            var lines = log.ToList();
            foreach (var name in new[] { "_postedProcessingType", "_disableProcessingCount", "_frameDepth", "_isTSFMessagePumpEnabled", "_dueTimeInTicks", "_dueTimeFound", "_isWin32TimerSet", "_hasRequestProcessingFailed" })
                lines.Add(name + " = " + typeof(System.Windows.Threading.Dispatcher).GetField(name, Private)?.GetValue(dispatcher));
            File.AppendAllLines(Path.Combine(directory, "result.txt"), lines.Select(l => "STACK " + l));
        }) { IsBackground = true }.Start();
        try
        {
            var folder = Path.Combine(directory, "library", "Overwatch");
            Directory.CreateDirectory(folder);
            var clip = Path.Combine(folder, "Overwatch_Clip_2026-12-28_12-00-00-000.mp4");
            // Not on the window thread: the encoder would wait for it.
            Task.Run(() => WriteSample(clip, 8)).Wait();
            Check(File.Exists(clip), "sample clip written");
            var second = Path.Combine(folder, "Second.mp4");
            File.Copy(clip, second);
            using var controller = new AppController(new AppSettings
            {
                OutputDirectory = Path.Combine(directory, "library"), AutoReplayWhenPlaying = false, StatusToasts = false,
                ReplayHotkey = new(0, 0x7C), RecordHotkey = new(0, 0x7D)
            }, false, false);
            window = new MainWindow(controller); window.Show();
            var body = (ContentControl)window.FindName("Body");
            void Click(string name) => ((System.Windows.Controls.Button)window!.FindName(name)).RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            TrimPage Page() => (TrimPage)body.Content;
            FrameworkElement Part(string name) => (FrameworkElement)Page().FindName(name);
            Rect Bounds(string name) { var part = Part(name); return part.TransformToAncestor(Page()).TransformBounds(new Rect(part.RenderSize)); }
            void Press(string name) => ((System.Windows.Controls.Button)Part(name)).RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));

            if (Environment.GetEnvironmentVariable("SPEZI_VARIANT") == "galleryfirst") { Settle(3000); Note("INFO before"); Click("GalleryNav"); Note("INFO left"); Settle(1500); throw new Exception("variant done"); }
            Click("TrimNav"); Settle();
            Check(Part("EmptyState").Visibility == Visibility.Visible && ((ItemsControl)Part("StripList")).Items.Count == 2, "without a choice the latest clips are offered");
            Capture("trim-empty.png");
            Page().Open(clip);
            PumpUntil(() => Page().Ready, TimeSpan.FromSeconds(20)); Settle(4000);
            Check(Page().Ready && Page().Tracks.Lanes.Select(l => l.Name).SequenceEqual(["Game", "Voice", "Mic"]), "the clip opens with its three named tracks");
            int Brightness() { var source = (BitmapSource)((System.Windows.Controls.Image)Part("Picture")).Source; var pixel = new byte[4]; source.CopyPixels(new Int32Rect(source.PixelWidth / 2, source.PixelHeight / 2, 1, 1), pixel, 4, 0); return pixel[1]; }
            // The sample moves four brightness levels per picture, so every single step has to be visible.
            var seen = new List<int> { Brightness() };
            for (var i = 0; i < 4; i++) { Press("ForwardButton"); Settle(500); seen.Add(Brightness()); }
            Check(seen.Zip(seen.Skip(1)).All(p => Math.Abs((p.Second - p.First + 160) % 160 - 4 * 255 / 219) <= 3), "the preview steps picture by picture: " + string.Join(", ", seen));
            var from = Page().Position;
            var watch = System.Diagnostics.Stopwatch.StartNew();
            Press("PlayButton"); Settle(2000);
            var played = (Page().Position - from) / (double)TimeSpan.TicksPerSecond;
            Check(Page().Playing && played > 1.2 && played <= watch.Elapsed.TotalSeconds, $"playback runs in real time: {played:0.00} s in {watch.Elapsed.TotalSeconds:0.00} s");
            Press("PlayButton"); Settle();
            Check(!Page().Playing, "playback pauses");
            string[] rows = ["Strip", "PreviewFrame", "Transport", "TimelineRow", "Tools"];
            for (var i = 1; i < rows.Length; i++) if (Bounds(rows[i]).Top < Bounds(rows[i - 1]).Bottom - 0.5) Check(false, rows[i] + " overlaps");
            Check(Bounds("Tools").Bottom <= Page().ActualHeight + 0.5 && Bounds("PreviewFrame").Height > 150, $"everything fits into the small window, preview {Bounds("PreviewFrame").Width:0}x{Bounds("PreviewFrame").Height:0} of {Page().ActualHeight:0}");
            var timeline = (TrimTimeline)Part("Timeline");
            var lanes = (System.Windows.Controls.Panel)Part("LaneButtons");
            Check(Math.Abs(lanes.Children[0].TransformToAncestor(Page()).Transform(new()).Y - (timeline.TransformToAncestor(Page()).Transform(new()).Y + TrimTimeline.RulerHeight + TrimTimeline.FilmHeight + 6)) < 1, "track symbols line up with their waveforms");

            var edit = Page().Edit!;
            edit.Split(2 * TimeSpan.TicksPerSecond); edit.Split(5 * TimeSpan.TicksPerSecond); edit.ToggleScene(1); edit.ToggleMute(1);
            Settle();
            var variant = Environment.GetEnvironmentVariable("SPEZI_VARIANT") ?? ""; // TEMPDIAG
            if (variant != "nocapture") Capture("trim-edited.png");
            if (variant == "wait") Settle(1500);
            Check(TrimDrafts.Exists(clip), "the edit is stored without saving");
            // The same as after a crash: the page is gone, a new one starts from the file.
            Note("INFO before leaving"); Click(variant == "settings" ? "SettingsNav" : variant == "capturepage" ? "CaptureNav" : "GalleryNav"); Note("INFO left"); Settle(1500); Note("INFO settled");
            if (variant != "") throw new Exception("variant done"); // TEMPDIAG
            Check(body.Content is not TrimPage, "leaving the tab drops the page");
            Click("TrimNav");
            PumpUntil(() => Page().Ready, TimeSpan.FromSeconds(20)); Settle();
            Check(!ReferenceEquals(Page().Edit, edit) && Page().Edit!.Kept.SequenceEqual(edit.Kept) && Page().Edit!.CanUndo && Part("RestoredNote").Visibility == Visibility.Visible, "the edit is restored with undo");

            body.LayoutTransform = new ScaleTransform(0.55, 0.55); window.Width = 940; window.Height = 700; Settle(1500);
            Check(Part("FolderSide").Visibility == Visibility.Visible && Part("Strip").Visibility == Visibility.Collapsed && Bounds("FolderSide").Right <= Bounds("PreviewFrame").Left, "large window shows the folders");
            Capture("trim-wide.png");
            body.LayoutTransform = Transform.Identity; window.Width = 460; window.Height = 780; Settle();

            Page().Save(replace: false);
            PumpUntil(() => ((System.Windows.Controls.Button)Part("SaveButton")).IsEnabled, TimeSpan.FromSeconds(90)); Settle();
            var status = ((TextBlock)Part("StatusText")).Text;
            var saved = Path.Combine(folder, Path.GetFileNameWithoutExtension(clip) + "_trim.mp4");
            Check(File.Exists(saved) && File.Exists(clip), "saved as a new clip through its own process: " + status);
            if (File.Exists(saved))
            {
                Check(Math.Abs(MediaInspector.GetDuration(saved).TotalSeconds - 5) < 0.2, $"new clip is {MediaInspector.GetDuration(saved).TotalSeconds:0.00} s long");
                Check(ClipTracks.Read(saved).Lanes.Select(l => l.Name).SequenceEqual(["Game", "Mic"]), "the muted track is gone");
            }

            // Leaving in the middle of playback, over and over: nothing may block.
            for (var i = 0; i < 5; i++)
            {
                Press("PlayButton"); Settle(150 + i * 120);
                Click("GalleryNav"); Settle(100);
                Click("TrimNav"); PumpUntil(() => Page().Ready, TimeSpan.FromSeconds(20));
            }
            Check(Page().Ready, "the tab can be left and reopened during playback");

            // Replacing while preview and decoders have the file open.
            Page().Open(second);
            PumpUntil(() => Page().Ready, TimeSpan.FromSeconds(20)); Settle(1500);
            Press("PlayButton"); Settle(1200);
            Page().Edit!.SetEnd(4 * TimeSpan.TicksPerSecond);
            ((System.Windows.Controls.CheckBox)Part("ExactBox")).IsChecked = false;
            Page().Save(replace: true);
            PumpUntil(() => ((System.Windows.Controls.Button)Part("SaveButton")).IsEnabled, TimeSpan.FromSeconds(60)); Settle(1500);
            Check(Math.Abs(MediaInspector.GetDuration(second).TotalSeconds - 4) < 0.2 && !File.Exists(Path.Combine(folder, "Second_trim.mp4")), "the original is replaced: " + ((TextBlock)Part("StatusText")).Text);
            Check(!TrimDrafts.Exists(second) && Directory.GetDirectories(folder).Length == 0, "nothing is left behind");
            Capture("trim-saved.png");
            foreach (var path in new[] { clip, second }) TrimDrafts.Delete(path);
        }
        catch (Exception ex) { Note("FAIL " + ex); failed++; }
        finally
        {
            if (window != null)
            {
                typeof(MainWindow).GetField("_exiting", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.SetValue(window, true);
                window.Close();
            }
            Note(failed == 0 ? "TRIM_OK" : $"TRIM_FAILED {failed}");
        }
        return failed == 0 ? 0 : 1;
    }

    static void WriteSample(string path, int seconds)
    {
        const int width = 640, height = 360, fps = 30;
        var video = new List<EncodedPacket>();
        var audio = new List<EncodedPacket>();
        IMFMediaType? videoType = null, audioType = null;
        static IMFMediaType Clone(IMFMediaType source) { var copy = MediaFactory.MFCreateMediaType(); source.CopyAllItems(copy); return copy; }
        using (var encoder = new H264Encoder())
        {
            encoder.Packet += packet => { lock (video) { videoType ??= Clone(encoder.OutputType!); video.Add(packet); } };
            encoder.Start(null!, width, height, fps, 3000, allowSoftware: true, vendorId: 0);
            for (var i = 0; i < seconds * fps; i++)
            {
                var frame = new byte[width * height * 3 / 2];
                Array.Fill(frame, (byte)128);
                for (var y = 0; y < height; y++)
                    for (var x = 0; x < width; x++) frame[y * width + x] = (byte)(40 + (x + i * 4) % 160);
                while (encoder.Pending >= 2) Thread.Sleep(1);
                encoder.SubmitNv12(frame, i * 10_000_000L / fps, i % fps == 0);
            }
            encoder.DrainAndStop();
        }
        for (var track = 0; track < 4; track++)
        {
            using var encoder = new AacEncoder(track);
            encoder.Packet += audio.Add;
            encoder.Start();
            var pcm = new byte[960 * 4];
            for (var block = 0; block < seconds * 50; block++)
            {
                for (var i = 0; i < 960; i++)
                {
                    var time = (block * 960 + i) / 48000d;
                    var value = (short)(Math.Sin(2 * Math.PI * 220 * (track + 1) * time) * 9000 * Math.Abs(Math.Sin(time * (track + 1))));
                    BitConverter.TryWriteBytes(pcm.AsSpan(i * 4), value); BitConverter.TryWriteBytes(pcm.AsSpan(i * 4 + 2), value);
                }
                encoder.WritePcm16(pcm, block * 200_000L);
            }
            encoder.DrainAndStop();
            audioType ??= Clone(encoder.OutputType!);
        }
        Recorder.WritePackets(path, videoType!, audioType, [.. video], [.. audio], ["Mix", "Game", "Voice", "Mic"]);
        videoType!.Dispose(); audioType!.Dispose();
    }
}

using Spezi.Core;
using Spezi.Core.Recording;

namespace Spezi.App;

static partial class SelfTest
{
    // Real capture: the encoder stops answering in the middle of replay and recording, both have to go on.
    public static int RunStall(string directory)
    {
        directory = Path.GetFullPath(directory);
        Directory.CreateDirectory(directory);
        var file = Path.Combine(directory, "result.txt");
        var failed = 0;
        void Note(string line) => File.AppendAllText(file, line + Environment.NewLine);
        void Check(bool value, string text) { Note((value ? "PASS " : "FAIL ") + text); if (!value) failed++; }
        try
        {
            using var recorder = new Recorder(Path.Combine(directory, "sessions"));
            recorder.Notice += (_, notice) => Note($"INFO {notice.Kind}: {notice.Message}");
            var settings = new AppSettings { OutputDirectory = Path.Combine(directory, "clips"), AllowSoftwareEncoder = true, Width = 640, Height = 360, FrameRate = 30, VideoBitrateKbps = 2000, ReplaySeconds = 60, CaptureSystemAudio = true };
            var display = recorder.ListDisplays()[0];
            var request = new RecordingRequest { Settings = settings, Capture = new CaptureSelection { Kind = CaptureKind.Monitor, MonitorDeviceName = display.DeviceName }, ReplayDuration = TimeSpan.FromSeconds(60) };
            recorder.StartReplay(request);
            recorder.StartSession(request);
            Thread.Sleep(6000);
            var before = recorder.GetSnapshot();
            Check(before.ReplayBuffered.TotalSeconds > 3, $"capture runs: {before.EncoderName}, {before.ReplayBuffered.TotalSeconds:0.0} s buffered");
            recorder.FreezePicture();
            Thread.Sleep(3000);
            var frozen = recorder.GetSnapshot().ReplayBuffered;
            Thread.Sleep(9000);
            var after = recorder.GetSnapshot().ReplayBuffered;
            Check(after > frozen + TimeSpan.FromSeconds(6), $"the picture comes back by itself: {frozen.TotalSeconds:0.0} s, then {after.TotalSeconds:0.0} s");
            var clip = recorder.SaveClipAsync().Result!;
            var recording = recorder.StopSessionAsync().Result!;
            recorder.StopReplay();
            foreach (var path in new[] { clip, recording })
            {
                var length = MediaInspector.GetDuration(path).TotalSeconds;
                var info = MediaInspector.Describe(path);
                Check(info.Width == 640 && length is > 12 and < 24, $"{Path.GetFileName(path).Split('_')[1]} is {length:0.0} s long");
                var times = new List<double>();
                ClipExport.ReadFrames(path, TimeSpan.Zero, 0, default, (_, _, _, time) => { times.Add(time.TotalSeconds); return true; });
                Check(times.Count > 100 && times[^1] > length - 1.5, $"pictures up to the end: {times.Count}, last at {times[^1]:0.0} s, longest freeze {times.Zip(times.Skip(1), (a, b) => b - a).Max():0.0} s");
            }
        }
        catch (Exception ex) { Note("FAIL " + ex); failed++; }
        Note(failed == 0 ? "STALL_OK" : $"STALL_FAILED {failed}");
        return failed == 0 ? 0 : 1;
    }
}

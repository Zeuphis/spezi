using System.Security.Cryptography;
using Spezi.Core;
using Spezi.Core.Recording;
using Spezi.Core.Trim;
using Vortice.MediaFoundation;
using Xunit;

namespace Spezi.Tests;

public class TrimEditTests
{
    const long S = TimeSpan.TicksPerSecond;

    [Fact]
    public void RemovedMiddleLeavesTwoPieces()
    {
        var edit = new TrimEdit(10 * S, 3);
        Assert.True(edit.Split(3 * S));
        Assert.True(edit.Split(6 * S));
        Assert.True(edit.ToggleScene(edit.SceneAt(4 * S)));
        edit.SetStart(1 * S);
        edit.SetEnd(9 * S);
        Assert.Equal([new TrimRange(1 * S, 3 * S), new TrimRange(6 * S, 9 * S)], edit.Kept);
        Assert.Equal(5 * S, edit.KeptLength);
        Assert.Equal(6 * S, edit.NextKept(4 * S));
        Assert.Null(edit.NextKept(9 * S));
    }

    [Fact]
    public void SplitAloneChangesNothingInTheResult()
    {
        var edit = new TrimEdit(10 * S, 1);
        edit.Split(5 * S);
        Assert.Equal([new TrimRange(0, 10 * S)], edit.Kept);
        Assert.False(edit.Split(5 * S));
        Assert.False(edit.Split(S / 100));
    }

    [Fact]
    public void SomethingAlwaysRemains()
    {
        var edit = new TrimEdit(10 * S, 1);
        Assert.False(edit.ToggleScene(0));
        edit.Split(5 * S);
        Assert.True(edit.ToggleScene(0));
        Assert.False(edit.ToggleScene(1));
        edit.SetEnd(4 * S); // would leave only the removed part
        Assert.Equal(10 * S, edit.State.End);
        Assert.Equal(5 * S, edit.KeptLength);
    }

    [Fact]
    public void ADragIsOneUndoStep()
    {
        var edit = new TrimEdit(10 * S, 2);
        for (var i = 1; i <= 20; i++) edit.SetStart(i * S / 10, commit: false);
        edit.Commit();
        Assert.Equal(2 * S, edit.State.Start);
        edit.ToggleMute(1);
        edit.Undo();
        Assert.False(edit.State.Tracks[1].Muted);
        edit.Undo();
        Assert.Equal(0, edit.State.Start);
        Assert.False(edit.CanUndo);
        edit.Redo(); edit.Redo();
        Assert.True(edit.State.Tracks[1].Muted);
        edit.Undo();
        edit.SetEnd(8 * S);
        Assert.False(edit.CanRedo);
    }

    [Fact]
    public void AnInterruptedEditComesBackWithItsHistory()
    {
        var folder = Path.Combine(Path.GetTempPath(), "SpeziUnit", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var clip = Path.Combine(folder, "clip.mp4");
            File.WriteAllText(clip, "video");
            var edit = new TrimEdit(10 * S, 2);
            edit.Split(4 * S); edit.ToggleScene(0); edit.SetVolume(1, 0.5); edit.Undo();
            TrimDrafts.Save(clip, edit, folder);
            var restored = TrimDrafts.Load(clip, 10 * S, 2, folder)!;
            Assert.Equal(edit.Kept, restored.Kept);
            Assert.True(restored.CanUndo && restored.CanRedo);
            restored.Redo();
            Assert.Equal(0.5, restored.State.Tracks[1].Volume);
            // A different file, a different track count or a damaged draft must never be applied.
            Assert.Null(TrimDrafts.Load(clip, 10 * S, 3, folder));
            File.AppendAllText(clip, "changed");
            Assert.Null(TrimDrafts.Load(clip, 10 * S, 2, folder));
            File.WriteAllText(clip, "video");
            TrimDrafts.Save(clip, edit, folder);
            File.WriteAllText(Directory.GetFiles(folder, "*.json").Single(), "{\"Version\":1,\"Histo");
            Assert.Null(TrimDrafts.Load(clip, 10 * S, 2, folder));
        }
        finally { Directory.Delete(folder, true); }
    }
}

// Real files, cut with the Windows software encoders.
public sealed class TrimExportTests : IDisposable
{
    const long S = TimeSpan.TicksPerSecond;
    static readonly string[] Names = ["Mix", "Game", "Voice", "Mic"];
    readonly string _folder = Path.Combine(Path.GetTempPath(), "SpeziUnit", Guid.NewGuid().ToString("N"));
    public TrimExportTests() => Directory.CreateDirectory(_folder);
    public void Dispose() { try { Directory.Delete(_folder, true); } catch (IOException) { } }

    // Track 1..3 carry one tone each, the mix all of them. Everything is silent until second 3.
    static double Signal(int track, double time) => time < 3 ? 0 : track == 0
        ? (Tone(1, time) + Tone(2, time) + Tone(3, time)) / 3 : Tone(track, time) / 3;
    static double Tone(int track, double time) => Math.Sin(2 * Math.PI * 400 * (track + 1) * time);

    string Clip(bool separate = true, int seconds = 8)
    {
        using var media = MultiTrackFileTests.Encode(seconds, Signal);
        var path = Path.Combine(_folder, "Game_Clip_2026-12-28_12-00-00-000.mp4");
        Recorder.WritePackets(path, media.VideoType, media.AudioType, media.Video, separate ? media.Audio : [.. media.Audio.Where(p => p.Track == 0)], Names);
        return path;
    }

    string Save(string clip, TrimEdit edit, bool exact)
    {
        var target = TrimFiles.WorkFile(_folder);
        TrimExport.Run(TrimJob.Create(clip, target, edit, ClipTracks.Read(clip), exact), null, default);
        return target;
    }

    static double Level(string path, int ordinal, int track, double from, double length)
    {
        using var pcm = new PcmTrack(path, ordinal);
        pcm.Seek((long)(from * S));
        var data = new short[(int)(length * PcmTrack.Rate) * 2];
        pcm.Read(data);
        double sin = 0, cos = 0;
        for (var i = 0; i < data.Length / 2; i++)
        {
            var angle = 2 * Math.PI * 400 * (track + 1) * i / PcmTrack.Rate;
            sin += data[i * 2] * Math.Sin(angle); cos += data[i * 2] * Math.Cos(angle);
        }
        return Math.Sqrt(sin * sin + cos * cos) / (data.Length / 2) * 2;
    }

    static double Onset(string path, int ordinal)
    {
        using var pcm = new PcmTrack(path, ordinal);
        var data = new short[20 * PcmTrack.Rate * 2];
        pcm.Read(data);
        return Array.FindIndex(data, v => Math.Abs((int)v) > 700) / 2 / (double)PcmTrack.Rate;
    }

    // The test picture gets brighter with every frame, so its brightness tells the source frame.
    static List<(double Time, double Luma)> Frames(string path)
    {
        var frames = new List<(double, double)>();
        ClipExport.ReadFrames(path, TimeSpan.Zero, 0, default, (pixels, w, h, time) =>
        {
            var at = (h / 2 * w + w / 2) * 4;
            frames.Add((time.TotalSeconds, pixels[at + 1]));
            return true;
        });
        return frames;
    }

    [Fact]
    public void TracksAreNamedAndTheMixIsHidden()
    {
        var tracks = ClipTracks.Read(Clip());
        Assert.True(tracks.Separate);
        Assert.Equal(["Game", "Voice", "Mic"], tracks.Lanes.Select(l => l.Name));
        var single = ClipTracks.Read(Clip(separate: false));
        Assert.False(single.Separate);
        Assert.Single(single.Lanes);
    }

    [Fact]
    public void CopyStartsAtTheKeyframeAndKeepsEverythingInSync()
    {
        var clip = Clip();
        var edit = new TrimEdit(MediaInspector.GetDuration(clip).Ticks, 3);
        edit.SetStart((long)(2.4 * S));
        edit.SetEnd(6 * S);
        var from = TrimExport.CopyStart(clip, edit.State.Start) / (double)S;
        Assert.InRange(from, 0.3, 2.4001);
        var result = Save(clip, edit, exact: false);
        Assert.InRange(MediaInspector.GetDuration(result).TotalSeconds, 6 - from - 0.1, 6 - from + 0.15);
        Assert.Equal(["Game", "Voice", "Mic"], ClipTracks.Read(result).Lanes.Select(l => l.Name));
        AssertClose(Onset(clip, 0) - from, Onset(result, 0), 0.025, "sound");
        AssertClose(Frames(clip).First(f => f.Time >= from - 0.001).Luma, Frames(result)[0].Luma, 1.5, "first picture");
    }

    [Fact]
    public void RemovedMiddleIsExactInPictureAndSound()
    {
        var clip = Clip();
        var edit = new TrimEdit(MediaInspector.GetDuration(clip).Ticks, 3);
        edit.Split(1 * S); edit.Split((long)(2.5 * S)); edit.ToggleScene(1);
        var result = Save(clip, edit, exact: true);
        Assert.InRange(MediaInspector.GetDuration(result).TotalSeconds, 6.4, 6.65);
        AssertClose(Onset(clip, 0) - 1.5, Onset(result, 0), 0.03, "sound");
        var source = Frames(clip);
        var cut = Frames(result);
        AssertClose(source.Count - 45, cut.Count, 2, "number of pictures");
        foreach (var time in new[] { 0.5, 0.9, 1.1, 2.0, 5.0 })
            AssertClose(source.MinBy(f => Math.Abs(f.Time - (time < 1 ? time : time + 1.5))).Luma, cut.MinBy(f => Math.Abs(f.Time - time)).Luma, 5, $"picture at {time}");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MutedTrackIsGoneFromTheMixToo(bool exact)
    {
        var clip = Clip();
        var edit = new TrimEdit(MediaInspector.GetDuration(clip).Ticks, 3);
        edit.SetStart(1 * S);
        edit.ToggleMute(1);
        edit.SetVolume(2, 0.5);
        var result = Save(clip, edit, exact);
        Assert.Equal(["Game", "Mic"], ClipTracks.Read(result).Lanes.Select(l => l.Name));
        var loud = Level(clip, 0, 1, 4, 1);
        AssertClose(1, Level(result, 0, 1, 4, 1) / loud, 0.1, "game in the mix");
        AssertClose(0, Level(result, 0, 2, 4, 1) / loud, 0.05, "voice in the mix");
        AssertClose(0.5, Level(result, 0, 3, 4, 1) / loud, 0.1, "mic in the mix");
        AssertClose(0.5, Level(result, 2, 3, 4, 1) / loud, 0.1, "mic track");
    }

    [Fact]
    public void AllMutedSavesASilentVideo()
    {
        var clip = Clip(separate: false, seconds: 4);
        var edit = new TrimEdit(MediaInspector.GetDuration(clip).Ticks, 1);
        edit.ToggleMute(0);
        Assert.Equal(0, MediaInspector.Describe(Save(clip, edit, exact: false)).AudioTracks);
    }

    [Fact]
    public void AnAbortedSaveLeavesTheOriginalAndNothingElse()
    {
        var clip = Clip();
        var before = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(clip)));
        var edit = new TrimEdit(MediaInspector.GetDuration(clip).Ticks, 3);
        edit.Split(4 * S);
        var target = TrimFiles.WorkFile(_folder);
        using var cancel = new CancellationTokenSource();
        var job = TrimJob.Create(clip, target, edit, ClipTracks.Read(clip), exact: true);
        Assert.Throws<OperationCanceledException>(() => TrimExport.Run(job, new Direct(value => { if (value > 0.4) cancel.Cancel(); }), cancel.Token));
        Assert.False(File.Exists(target));
        // The same after a crash, when nobody could tidy up.
        File.WriteAllText(target, "half a video");
        Assert.Equal([clip], ClipLibrary.VideoFiles(_folder));
        Assert.Equal(1, TrimFiles.CleanUp(_folder));
        Assert.Equal([clip], Directory.GetFileSystemEntries(_folder));
        Assert.Equal(before, Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(clip))));
        Assert.Throws<InvalidOperationException>(() => TrimExport.Run(job with { Target = clip }, null, default));
    }

    sealed class Direct(Action<double> report) : IProgress<double> { public void Report(double value) => report(value); }

    [Fact]
    public void ReplacingRecyclesOnlyAfterTheNewFileIsComplete()
    {
        var clip = Path.Combine(_folder, "clip.mp4");
        File.WriteAllText(clip, "old");
        var work = TrimFiles.WorkFile(_folder);
        File.WriteAllText(work, "new");
        var result = TrimFiles.PublishReplacing(work, clip, path =>
        {
            Assert.Equal("new", File.ReadAllText(Path.Combine(_folder, "clip_trim.mp4")));
            File.Delete(path);
        });
        Assert.Equal(clip, result);
        Assert.Equal("new", File.ReadAllText(clip));
        // Recycling refused: both files stay.
        work = TrimFiles.WorkFile(_folder);
        File.WriteAllText(work, "newer");
        Assert.Equal(Path.Combine(_folder, "clip_trim.mp4"), TrimFiles.PublishReplacing(work, clip, _ => { }));
        Assert.Equal("new", File.ReadAllText(clip));
    }

    static void AssertClose(double expected, double actual, double tolerance, string what) =>
        Assert.True(Math.Abs(expected - actual) <= tolerance, $"DIAG {what}: expected {expected:0.000}, got {actual:0.000}");
}

public sealed partial class FrameReaderTests : IDisposable
{
    readonly string _path = Path.Combine(Path.GetTempPath(), "SpeziUnit-" + Guid.NewGuid().ToString("N") + ".mp4");
    public void Dispose() => File.Delete(_path);

    [Fact]
    public void ShowsTheSamePictureAsTheExport()
    {
        using (var media = MultiTrackFileTests.Encode(3))
            Recorder.WritePackets(_path, media.VideoType, media.AudioType, media.Video, media.Audio);
        var expected = new Dictionary<long, byte>();
        ClipExport.ReadFrames(_path, TimeSpan.Zero, 0, default, (pixels, w, h, time) => { expected[time.Ticks] = pixels[(h / 2 * w + w / 2) * 4 + 1]; return true; });
        using var reader = new FrameReader(_path);
        Assert.Equal((640, 360), (reader.Width, reader.Height));
        var (width, height) = reader.Fit(200, 200);
        Assert.Equal(200, width);
        var target = new byte[width * height * 4];
        foreach (var start in new[] { 0L, 2 * TimeSpan.TicksPerSecond, TimeSpan.TicksPerSecond })
        {
            reader.Seek(start);
            Assert.True(reader.Next(_ => true) && reader.Next(_ => false) && reader.Next(_ => true));
            Assert.True(reader.Time <= start + TimeSpan.TicksPerSecond / 5);
            Assert.True(reader.Draw(target, width, height));
            foreach (var y in new[] { 2, height / 2, height - 3 })
            {
                var at = (y * width + width / 2) * 4;
                Assert.InRange(target[at + 1], expected[reader.Time] - 3, expected[reader.Time] + 3);
                // A grey picture: a wrong color plane would show up as a tint.
                Assert.InRange(target[at], target[at + 1] - 4, target[at + 1] + 4);
                Assert.InRange(target[at + 2], target[at + 1] - 4, target[at + 1] + 4);
            }
        }
    }
}

using Spezi.Core.Recording;
using Xunit;

namespace Spezi.Tests;

public class StallTests
{
    const long S = TimeSpan.TicksPerSecond;

    static void Feed(ReplayBuffer buffer, double from, double to, bool video)
    {
        for (var t = (long)(from * 10); t < to * 10; t++)
        {
            if (video) buffer.Add(new EncodedPacket { Timestamp = t * S / 10, IsKeyframe = t % 20 == 0, Data = new byte[100] });
            for (var track = 0; track < 3; track++) buffer.Add(new EncodedPacket { IsAudio = true, Track = track, Timestamp = t * S / 10, Data = new byte[10] });
        }
    }

    // What happened on 30 December: the picture stopped at 17:01, a clip saved at 18:46 was 1:46 h long.
    [Fact]
    public void SoundDoesNotPileUpWhenThePictureStops()
    {
        var buffer = new ReplayBuffer();
        buffer.Configure(TimeSpan.FromMinutes(2), 22000);
        Feed(buffer, 0, 300, video: true);
        Feed(buffer, 300, 330, video: false);
        var (video, audio, _) = buffer.Snapshot();
        Assert.InRange(audio[^1].Timestamp - video[0].Timestamp, 0, 121 * S);
        Assert.True(audio[^1].Timestamp <= video[^1].Timestamp + S / 2);
        Feed(buffer, 330, 6700, video: false);
        (video, _, _) = buffer.Snapshot();
        // Rather no clip than one with a picture from an hour ago.
        Assert.Empty(video);
        Assert.True(buffer.Bytes < 121 * 10 * 3 * 10 + 1000);
        // The picture is back: a normal clip again.
        Feed(buffer, 6700, 7000, video: true);
        (video, audio, var buffered) = buffer.Snapshot();
        Assert.InRange(buffered.TotalSeconds, 117, 120);
        Assert.True(audio[0].Timestamp >= video[0].Timestamp && audio[^1].Timestamp - video[0].Timestamp <= 121 * S);
    }

    [Fact]
    public void StallIsNoticedOnceAndRetriedLater()
    {
        var watch = new StallWatch();
        for (var i = 0; i < 20; i++) Assert.False(watch.Tick(true, i * 60));
        var first = Enumerable.Range(1, 60).First(_ => watch.Tick(true, 19 * 60));
        Assert.Equal(StallWatch.QuietSeconds, first);
        // A new encoder gets time to start before the next attempt.
        Assert.InRange(Enumerable.Range(1, 60).First(_ => watch.Tick(true, 19 * 60)), 10, 15);
        Assert.False(watch.Tick(false, 0));
        for (var i = 0; i < 30; i++) Assert.False(watch.Tick(false, 0));
        for (var i = 0; i < 8; i++) Assert.False(watch.Tick(true, 0));
    }
}

public class SessionGapTests
{
    // A recording whose picture is missing for five seconds keeps its length, and sound stays where it was.
    [Fact]
    public void InterruptedPictureKeepsTheTimeline()
    {
        const long S = TimeSpan.TicksPerSecond;
        var folder = Path.Combine(Path.GetTempPath(), "SpeziUnit", Guid.NewGuid().ToString("N"));
        try
        {
            using var media = MultiTrackFileTests.Encode(30, (_, time) => time is >= 20 and < 21 ? Math.Sin(2 * Math.PI * 880 * time) : 0);
            using var session = new SegmentedSession(Path.Combine(folder, "session"));
            session.SetTypes(media.VideoType, media.AudioType);
            // The picture is gone between second 9 and the first keyframe after second 14.
            var back = media.Video.First(p => p.IsKeyframe && p.Timestamp >= 14 * S).Timestamp;
            foreach (var packet in media.Video.Where(p => p.Timestamp < 9 * S || p.Timestamp >= back).Concat(media.Audio.Where(p => p.Track == 0)).OrderBy(p => p.Timestamp)) session.Write(packet);
            var parts = session.Finish();
            Assert.True(parts.Count >= 2);
            var result = Path.Combine(folder, "joined.mp4");
            SegmentedSession.Remux(parts, result);
            Assert.InRange(MediaInspector.GetDuration(result).TotalSeconds, 29.7, 30.3);
            var times = new List<double>();
            ClipExport.ReadFrames(result, TimeSpan.Zero, 0, default, (_, _, _, time) => { times.Add(time.TotalSeconds); return true; });
            Assert.InRange(times.Zip(times.Skip(1), (a, b) => b - a).Max(), back / (double)S - 9.1, back / (double)S - 8.9);
            using var pcm = new Spezi.Core.Trim.PcmTrack(result, 0);
            var data = new short[29 * 48000 * 2];
            pcm.Read(data);
            Assert.InRange(Array.FindIndex(data, v => Math.Abs((int)v) > 1000) / 96000d, 19.9, 20.1);
        }
        finally { try { Directory.Delete(folder, true); } catch (IOException) { } }
    }
}

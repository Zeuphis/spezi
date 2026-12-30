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

using Spezi.Core;
using Spezi.Core.Recording;
using Vortice.MediaFoundation;
using Xunit;

namespace Spezi.Tests;

public class AudioTrackLayoutTests
{
    static string Tracks(AppSettings s) => string.Join(",", AudioTrackLayout.Resolve(s));

    [Fact]
    public void OffByDefault() => Assert.Equal("Mix", Tracks(new AppSettings { RecordMicrophone = true }));

    [Theory]
    [InlineData(AudioCaptureMode.System, true, true, "Mix,Apps,Microphone")]
    [InlineData(AudioCaptureMode.Applications, true, true, "Mix,Apps,VoiceChat,Microphone")]
    [InlineData(AudioCaptureMode.Applications, true, false, "Mix,Apps,VoiceChat")]
    [InlineData(AudioCaptureMode.System, true, false, "Mix")]
    [InlineData(AudioCaptureMode.System, false, true, "Mix")]
    public void FollowsTheRecordedSources(AudioCaptureMode mode, bool system, bool microphone, string expected) =>
        Assert.Equal(expected, Tracks(new AppSettings
        {
            SeparateAudioTracks = true, AudioMode = mode, CaptureSystemAudio = system, RecordMicrophone = microphone,
            AudioApplicationIds = [AudioApplicationEntry.GameId, AudioApplicationEntry.DiscordId]
        }));

    [Fact]
    public void SourcesGoToTheirOwnTrack()
    {
        AudioTrackKind[] all = [AudioTrackKind.Mix, AudioTrackKind.Apps, AudioTrackKind.VoiceChat, AudioTrackKind.Microphone];
        Assert.Equal(1, AudioTrackLayout.IndexFor(all, false, AudioApplicationEntry.GameId));
        Assert.Equal(2, AudioTrackLayout.IndexFor(all, false, AudioApplicationEntry.DiscordId));
        Assert.Equal(2, AudioTrackLayout.IndexFor(all, false, AudioApplicationEntry.TeamSpeakId));
        Assert.Equal(3, AudioTrackLayout.IndexFor(all, true, "device"));
        Assert.Equal(0, AudioTrackLayout.IndexFor(AudioTrackLayout.MixOnly, true, "device"));
    }
}

// Writes real MP4 files with the Windows software encoders (no GPU or audio device needed) and
// checks that every audio track arrives complete, in order and unmixed.
public sealed class MultiTrackFileTests : IDisposable
{
    const int TrackCount = 4;
    readonly string _folder = Path.Combine(Path.GetTempPath(), "SpeziUnit", Guid.NewGuid().ToString("N"));

    public MultiTrackFileTests() => Directory.CreateDirectory(_folder);
    public void Dispose() { try { Directory.Delete(_folder, true); } catch (IOException) { } }

    [Fact]
    public void ReplayClipKeepsAllTracks()
    {
        using var media = Encode(seconds: 3);
        var path = Path.Combine(_folder, "clip.mp4");
        Recorder.WritePackets(path, media.VideoType, media.AudioType, media.Video, media.Audio);
        AssertTracks(path, media, media.Audio.Length / TrackCount - 2);
        Assert.True(MediaInspector.Probe(path).HasVideo);
    }

    [Fact]
    public void SingleTrackClipStaysSingle()
    {
        using var media = Encode(seconds: 1);
        var path = Path.Combine(_folder, "single.mp4");
        Recorder.WritePackets(path, media.VideoType, media.AudioType, media.Video, media.Audio.Where(p => p.Track == 0).ToArray());
        Assert.Single(ReadAudioStreams(path));
    }

    [Fact]
    public void JoinedRecordingKeepsAllTracks()
    {
        // Longer than one 8 s segment, so the parts are really joined.
        using var media = Encode(seconds: 20);
        using var session = new SegmentedSession(Path.Combine(_folder, "session"), null, TrackCount);
        session.SetTypes(media.VideoType, media.AudioType);
        foreach (var packet in media.Video.Concat(media.Audio).OrderBy(p => p.Timestamp).ThenBy(p => p.Track))
            session.Write(packet);
        var parts = session.Finish();
        Assert.True(parts.Count > 1, $"Expected several parts, got {parts.Count}");
        var path = Path.Combine(_folder, "joined.mp4");
        SegmentedSession.Remux(parts, path);
        // At most a block or two may fall on each segment cut.
        AssertTracks(path, media, media.Audio.Length / TrackCount - 2 * parts.Count - 2);
        Assert.InRange(MediaInspector.GetDuration(path).TotalSeconds, 19, 21);
    }

    static void AssertTracks(string path, Media media, int minimumPackets)
    {
        var streams = ReadAudioStreams(path);
        Assert.Equal(TrackCount, streams.Count);
        // Which source track each stream in the file really holds, by majority of its packets.
        var order = streams.Select(stream => Enumerable.Range(0, TrackCount)
            .MaxBy(track => { var own = media.Audio.Where(p => p.Track == track).Select(p => Convert.ToHexString(p.Data)).ToHashSet(); return stream.Count(own.Contains); }));
        Assert.Equal("0,1,2,3", string.Join(",", order));
        for (var track = 0; track < TrackCount; track++)
        {
            Assert.InRange(streams[track].Count, minimumPackets, int.MaxValue);
            // Packets are copied through unchanged, so content identifies the source track.
            var source = media.Audio.Where(p => p.Track == track).Select(p => Convert.ToHexString(p.Data)).ToHashSet();
            var others = media.Audio.Where(p => p.Track != track).Select(p => Convert.ToHexString(p.Data)).ToHashSet();
            Assert.All(streams[track], data => Assert.Contains(data, source));
            Assert.Contains(streams[track], data => !others.Contains(data));
        }
    }

    static List<List<string>> ReadAudioStreams(string path)
    {
        var result = new List<List<string>>();
        using var reader = MediaFactory.MFCreateSourceReaderFromURL(path, null!);
        for (var index = 0; index < 8; index++)
        {
            IMFMediaType native;
            try { native = reader.GetNativeMediaType(index, 0); } catch { break; }
            using (native)
            {
                native.GetGUID(MediaTypeAttributeKeys.MajorType, out var major);
                if (major != MediaTypeGuids.Audio) continue;
            }
            reader.SetStreamSelection((int)SourceReaderIndex.AllStreams, false);
            reader.SetStreamSelection(index, true);
            reader.SetCurrentPosition(0);
            var packets = new List<string>();
            while (true)
            {
                using var sample = reader.ReadSample(index, SourceReaderControlFlag.None, out _, out var flags, out _);
                if (sample != null)
                {
                    using var buffer = sample.ConvertToContiguousBuffer();
                    packets.Add(Convert.ToHexString(H264Encoder.ReadBuffer(buffer)));
                }
                if (flags.HasFlag(SourceReaderFlag.EndOfStream) || flags.HasFlag(SourceReaderFlag.Error)) break;
            }
            result.Add(packets);
        }
        return result;
    }

    sealed record Media(EncodedPacket[] Video, EncodedPacket[] Audio, IMFMediaType VideoType, IMFMediaType AudioType) : IDisposable
    {
        public void Dispose() { VideoType.Dispose(); AudioType.Dispose(); }
    }

    static Media Encode(int seconds)
    {
        const int width = 640, height = 360, fps = 30;
        var video = new List<EncodedPacket>();
        IMFMediaType? videoType = null;
        using (var encoder = new H264Encoder())
        {
            encoder.Packet += packet =>
            {
                lock (video)
                {
                    videoType ??= Clone(encoder.OutputType!);
                    video.Add(packet);
                }
            };
            encoder.Start(null!, width, height, fps, 2000, allowSoftware: true, vendorId: 0);
            var frame = new byte[width * height * 3 / 2];
            Array.Fill(frame, (byte)128);
            for (var i = 0; i < seconds * fps; i++)
            {
                Array.Fill(frame, (byte)(16 + i % 200), 0, width * height);
                while (encoder.Pending >= 2) Thread.Sleep(1);
                Assert.True(encoder.SubmitNv12((byte[])frame.Clone(), i * 10_000_000L / fps, i % fps == 0));
            }
            encoder.DrainAndStop();
        }

        var audio = new List<EncodedPacket>();
        IMFMediaType? audioType = null;
        for (var track = 0; track < TrackCount; track++)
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
                    var value = (short)(Math.Sin(2 * Math.PI * 220 * (track + 1) * time) * 8000);
                    for (var channel = 0; channel < 2; channel++)
                        BitConverter.TryWriteBytes(pcm.AsSpan(i * 4 + channel * 2), value);
                }
                encoder.WritePcm16(pcm, block * 200_000L);
            }
            encoder.DrainAndStop();
            audioType ??= Clone(encoder.OutputType!);
        }
        return new Media([.. video], [.. audio], videoType!, audioType!);
    }

    static IMFMediaType Clone(IMFMediaType source)
    {
        var copy = MediaFactory.MFCreateMediaType();
        source.CopyAllItems(copy);
        return copy;
    }
}

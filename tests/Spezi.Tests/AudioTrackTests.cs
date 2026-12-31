using Spezi.Core;
using Spezi.Core.Recording;
using Vortice.MediaFoundation;
using Xunit;

namespace Spezi.Tests;

public class AudioTrackLayoutTests
{
    static string Tracks(AppSettings s) => string.Join(",", AudioTrackLayout.Resolve(s));

    [Fact]
    public void OnByDefaultAndSwitchedOffForGood()
    {
        Assert.Equal("Mix,Apps,Microphone", Tracks(new AppSettings { RecordMicrophone = true }));
        // 1.6.0 stored "off" because that was the default; it is switched on once, a later choice stays.
        Assert.True(SettingsStore.Deserialize("""{"SeparateAudioTracks":false}""").SeparateAudioTracks);
        Assert.False(SettingsStore.Deserialize("""{"SeparateAudioTracks":false,"SeparateTracksDefaultApplied":true}""").SeparateAudioTracks);
    }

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
        Assert.Equal(TrackCount + 1, streams.Count);
        Assert.Equal(streams[0], streams[^1]);
        var own = Enumerable.Range(0, TrackCount).Select(track => media.Audio.Where(p => p.Track == track).Select(p => Convert.ToHexString(p.Data)).ToHashSet()).ToArray();
        int Identify(List<string> packets) => Enumerable.Range(0, TrackCount).MaxBy(track => packets.Count(own[track].Contains));
        var tracks = Mp4Tracks(path);
        var actual = $"file={string.Join(",", tracks.Select(t => Identify(t.Packets)))} reader={string.Join(",", streams.Select(Identify))}"
            + $" flags={string.Join(",", tracks.Select(t => t.Flags))} group={string.Join(",", tracks.Select(t => t.Group))}";
        // Most players take the first or the enabled track, Windows takes the last one: all get the full mix.
        Assert.True(actual == "file=0,1,2,3,0 reader=0,1,2,3,0 flags=3,2,2,2,2 group=1,1,1,1,1", "DIAG " + actual);
        Assert.True(DefaultTracks(path) == TrackCount.ToString(), "DIAG Windows default selection: " + DefaultTracks(path));
        Assert.Equal(tracks.Count, tracks.Select(t => t.Id).Distinct().Count());
        // The Discord export takes the full mix.
        var exported = ClipExport.ReadAudio(path, out var type, out _);
        type?.Dispose();
        Assert.Equal(0, Identify(exported.Select(p => Convert.ToHexString(p.Data)).ToList()));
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

    // Tracks (in file order) that Windows selects when a player opens the file without a choice.
    static string DefaultTracks(string path)
    {
        using var reader = MediaFactory.MFCreateSourceReaderFromURL(path, null!);
        return string.Join(",", Mp4AudioTracks.ReaderIndexes(reader)
            .Select((index, track) => (Selected: (bool)reader.GetStreamSelection(index), track)).Where(t => t.Selected).Select(t => t.track));
    }

    // Audio tracks in the order they are stored in the MP4 itself, which is what players and editors show.
    static List<(int Id, int Flags, int Group, List<string> Packets)> Mp4Tracks(string path)
    {
        var data = File.ReadAllBytes(path);
        uint U32(int at) => System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(at));
        long U64(int at) => System.Buffers.Binary.BinaryPrimitives.ReadInt64BigEndian(data.AsSpan(at));
        IEnumerable<(string Type, int Start, int End)> Boxes(int start, int end)
        {
            while (start + 8 <= end)
            {
                long size = U32(start);
                var header = 8;
                if (size == 1) { size = U64(start + 8); header = 16; }
                if (size == 0) size = end - start;
                yield return (System.Text.Encoding.ASCII.GetString(data, start + 4, 4), start + header, (int)(start + size));
                start = (int)(start + size);
            }
        }
        (string Type, int Start, int End) Child((string Type, int Start, int End) box, string type) => Boxes(box.Start, box.End).First(b => b.Type == type);
        var result = new List<(int, int, int, List<string>)>();
        var moov = Boxes(0, data.Length).First(b => b.Type == "moov");
        foreach (var trak in Boxes(moov.Start, moov.End).Where(b => b.Type == "trak"))
        {
            var mdia = Child(trak, "mdia");
            if (System.Text.Encoding.ASCII.GetString(data, Child(mdia, "hdlr").Start + 8, 4) != "soun") continue;
            var tkhd = Child(trak, "tkhd").Start;
            var wide = data[tkhd] == 1;
            var stbl = Child(Child(mdia, "minf"), "stbl");
            var stsz = Child(stbl, "stsz").Start;
            var offsets = Boxes(stbl.Start, stbl.End).First(b => b.Type is "stco" or "co64");
            var at = offsets.Type == "stco" ? U32(offsets.Start + 8) : U64(offsets.Start + 8);
            // The first chunk's leading packets are enough to identify the track.
            var perChunk = (int)U32(Child(stbl, "stsc").Start + 12);
            var packets = new List<string>();
            for (var i = 0; i < perChunk; i++)
            {
                var size = U32(stsz + 4) is var same and > 0 ? same : U32(stsz + 12 + i * 4);
                packets.Add(Convert.ToHexString(data.AsSpan((int)at, (int)size)));
                at += size;
            }
            result.Add(((int)U32(tkhd + (wide ? 20 : 12)), (int)(U32(tkhd) & 0xFFFFFF),
                System.Buffers.Binary.BinaryPrimitives.ReadInt16BigEndian(data.AsSpan(tkhd + (wide ? 46 : 34))), packets));
        }
        return result;
    }

    static List<List<string>> ReadAudioStreams(string path)
    {
        var result = new List<List<string>>();
        using var reader = MediaFactory.MFCreateSourceReaderFromURL(path, null!);
        foreach (var index in Mp4AudioTracks.ReaderIndexes(reader))
        {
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

    internal sealed record Media(EncodedPacket[] Video, EncodedPacket[] Audio, IMFMediaType VideoType, IMFMediaType AudioType) : IDisposable
    {
        public void Dispose() { VideoType.Dispose(); AudioType.Dispose(); }
    }

    internal static Media Encode(int seconds, Func<int, double, double>? signal = null)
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
                    var value = (short)((signal?.Invoke(track, time) ?? Math.Sin(2 * Math.PI * 220 * (track + 1) * time)) * 8000);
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

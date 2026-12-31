using System.Diagnostics;
using System.Runtime.InteropServices;
using Vortice.Direct3D11;
using Vortice.MediaFoundation;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Spezi.Core.Recording;

namespace Spezi.Core;

// MP4 writing helpers for saved replay clips (split out of Recorder.cs, unchanged).
public sealed partial class Recorder
{
    internal static void WritePackets(string path, IMFMediaType videoType, IMFMediaType? audioType, EncodedPacket[] video, EncodedPacket[] audio, IReadOnlyList<string>? trackNames = null)
    {
        using var attributes = SegmentedSession.CreateWriterAttributes();
        var writer = MediaFactory.MFCreateSinkWriterFromURL(path, null!, attributes);
        try
        {
            var videoStream = writer.AddStream(videoType);
            writer.SetInputMediaType(videoStream, videoType, null!);
            // Track order in the file follows the track index, so the full mix is always the first audio track.
            var audioStreams = new Dictionary<int, int>();
            if (audioType != null)
            {
                foreach (var track in audio.Select(p => p.Track).Distinct().Order())
                {
                    var stream = writer.AddStream(audioType);
                    writer.SetInputMediaType(stream, audioType, null!);
                    audioStreams[track] = stream;
                }
            }
            writer.BeginWriting();
            var origin = video[0].Timestamp;
            var merged = new List<(EncodedPacket Packet, int Stream)>(video.Length + audio.Length);
            foreach (var packet in video)
                merged.Add((packet, videoStream));
            foreach (var packet in audio)
                if (audioStreams.TryGetValue(packet.Track, out var audioStream))
                    merged.Add((packet, audioStream));
            // Ties go in stream order: tracks share timestamps, and a stable
            // order keeps the interleaving identical for every clip.
            merged.Sort((a, b) => a.Packet.Timestamp != b.Packet.Timestamp
                ? a.Packet.Timestamp.CompareTo(b.Packet.Timestamp) : a.Stream.CompareTo(b.Stream));
            var last = new long[8];
            for (var i = 0; i < last.Length; i++)
                last[i] = -1;
            foreach (var item in merged)
            {
                var time = item.Packet.Timestamp - origin;
                if (time < 0 || item.Stream >= last.Length || time <= last[item.Stream])
                    continue;
                last[item.Stream] = time;
                WriteOne(writer, item.Stream, item.Packet, time);
            }
            writer.Finalize();
        }
        finally
        {
            writer.Dispose();
        }
        if (audio.Any(p => p.Track > 0)) Mp4AudioTracks.PublishMix(path, trackNames);
    }

    // One log line per saved clip. "dropped" counts missing frame slots between
    // timestamps (late capture or a full encoder queue); "dup" counts frames that
    // repeated the previous image because Windows delivered no new one in time.
    static string DescribeClip(EncodedPacket[] video, FrameStats? stats)
    {
        var frameDuration = video.Length > 0 && video[0].Duration > 0 ? video[0].Duration : TimeSpan.TicksPerSecond / 60;
        long maxGap = 0;
        long dropped = 0;
        for (var i = 1; i < video.Length; i++)
        {
            var gap = video[i].Timestamp - video[i - 1].Timestamp;
            if (gap <= 0)
                continue;
            maxGap = Math.Max(maxGap, gap);
            if (gap > frameDuration * 3 / 2)
                dropped += (gap + frameDuration / 2) / frameDuration - 1;
        }
        var (duplicated, late, encoderDropped) = video.Length > 0 && stats != null
            ? stats.Sum(video[0].Timestamp, video[^1].Timestamp)
            : (0, 0, 0);
        return $"Clip stats: {video.Length} frames, {duplicated} dup, {dropped} dropped ({late} late, {encoderDropped} encoder), max gap {maxGap / (double)TimeSpan.TicksPerMillisecond:0} ms";
    }

    static IMFMediaType? CloneType(IMFMediaType? source)
    {
        if (source == null)
            return null;
        var clone = MediaFactory.MFCreateMediaType();
        source.CopyAllItems(clone);
        return clone;
    }

    static string PendingPath(string path)
    {
        var directory = Path.Combine(Path.GetDirectoryName(path)!, ".spezi-pending");
        System.IO.Directory.CreateDirectory(directory);
        return Path.Combine(directory, Path.GetFileName(path));
    }

    static void WriteOne(IMFSinkWriter writer, int stream, EncodedPacket packet, long timestamp)
    {
        var buffer = MediaFactory.MFCreateMemoryBuffer(packet.Data.Length);
        H264Encoder.WriteBuffer(buffer, packet.Data);
        var sample = MediaFactory.MFCreateSample();
        sample.AddBuffer(buffer);
        buffer.Dispose();
        sample.SampleTime = timestamp;
        sample.SampleDuration = Math.Max(1, packet.Duration);
        if (packet.IsKeyframe)
            sample.Set(SampleAttributeKeys.CleanPoint, 1u);
        writer.WriteSample(stream, sample);
        sample.Dispose();
    }
}

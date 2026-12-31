using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.MediaFoundation;

namespace Spezi.Core.Recording;

public sealed record DiscordExportResult(string Path, long Bytes, TimeSpan Start, TimeSpan Length, int Width, int Height, int VideoKbps);

// Offline exports of a saved clip. Everything runs on the caller's (background) thread with
// the same Media Foundation pieces the recorder uses: no ffmpeg, no extra runtime.
public static class ClipExport
{
    public const long DiscordLimitBytes = 10_000_000;
    const long TargetBytes = 9_400_000;
    const int MinVideoKbps = 600;
    const int MaxVideoKbps = 8000;

    // Calls onFrame with opaque BGRA pixels for frames at or after start, about `fps` frames per
    // second (frames in between are skipped). Return false from onFrame to stop early.
    public static int ReadFrames(string path, TimeSpan start, double fps, CancellationToken cancel, Func<byte[], int, int, TimeSpan, bool> onFrame, bool fromKeyframe = false)
    {
        MfBootstrap.Ensure();
        using var attributes = MediaFactory.MFCreateAttributes(1);
        attributes.Set(SourceReaderAttributeKeys.EnableVideoProcessing, 1u);
        using var reader = MediaFactory.MFCreateSourceReaderFromURL(path, attributes);
        reader.SetStreamSelection((int)SourceReaderIndex.AllStreams, false);
        reader.SetStreamSelection((int)SourceReaderIndex.FirstVideoStream, true);
        using (var type = MediaFactory.MFCreateMediaType())
        {
            type.Set(MediaTypeAttributeKeys.MajorType, MediaTypeGuids.Video);
            type.Set(MediaTypeAttributeKeys.Subtype, MfGuids.Rgb32);
            reader.SetCurrentMediaType((int)SourceReaderIndex.FirstVideoStream, type);
        }
        int width, height, stride;
        using (var current = reader.GetCurrentMediaType((int)SourceReaderIndex.FirstVideoStream))
        {
            MediaFactory.MFGetAttributeSize(current, MediaTypeAttributeKeys.FrameSize, out var w, out var h);
            width = (int)w;
            height = (int)h;
            stride = checked(width * 4);
            try
            {
                if (current.GetUInt32(MfGuids.DefaultStride, out var storedStride).Success)
                    stride = unchecked((int)storedStride);
            }
            catch (SharpGen.Runtime.SharpGenException) { /* RGB32 defaults to width * 4 */ }
        }
        if (width <= 0 || height <= 0)
            throw new InvalidOperationException("The clip has no readable video.");
        if (start > TimeSpan.Zero)
        {
            try { reader.SetCurrentPosition(start.Ticks); } catch { /* read from the beginning */ }
        }

        var step = fps > 0 ? (long)(TimeSpan.TicksPerSecond / fps) : 0;
        var next = start.Ticks;
        var rowBytes = width * 4;
        var count = 0;
        while (true)
        {
            cancel.ThrowIfCancellationRequested();
            var sample = reader.ReadSample((int)SourceReaderIndex.FirstVideoStream, SourceReaderControlFlag.None, out _, out var flags, out var timestamp);
            using (sample)
            {
                if (flags.HasFlag(SourceReaderFlag.Error))
                    throw new InvalidOperationException("The clip could not be fully read.");
                if (sample == null)
                {
                    if (flags.HasFlag(SourceReaderFlag.EndOfStream)) break;
                    continue;
                }
                // Keep a frame when it reaches the next slot on the output grid (a quarter frame early is fine).
                if ((!fromKeyframe && timestamp < start.Ticks) || (step > 0 && timestamp < next - step / 4))
                    continue;
                if (step > 0)
                {
                    while (next <= timestamp + step / 4) next += step;
                }
                using var buffer = sample.ConvertToContiguousBuffer();
                var bytes = H264Encoder.ReadBuffer(buffer, checked(Math.Max(rowBytes, Math.Abs(stride)) * ((height + 63) & ~63)));
                if (bytes.Length < checked(Math.Abs(stride) * height))
                    continue;
                var pixels = new byte[rowBytes * height];
                for (var row = 0; row < height; row++)
                {
                    var sourceRow = stride < 0 ? height - 1 - row : row;
                    Buffer.BlockCopy(bytes, sourceRow * Math.Abs(stride), pixels, row * rowBytes, rowBytes);
                }
                for (var i = 3; i < pixels.Length; i += 4)
                    pixels[i] = 255;
                count++;
                if (!onFrame(pixels, width, height, TimeSpan.FromTicks(timestamp)))
                    break;
            }
            if (flags.HasFlag(SourceReaderFlag.EndOfStream)) break;
        }
        return count;
    }

    public static string UniquePath(string clip, string suffix, string extension)
    {
        var folder = Path.GetDirectoryName(clip) ?? ".";
        var stem = Path.GetFileNameWithoutExtension(clip) + suffix;
        var candidate = Path.Combine(folder, stem + extension);
        for (var n = 2; File.Exists(candidate); n++)
            candidate = Path.Combine(folder, $"{stem} ({n}){extension}");
        return candidate;
    }

    // Re-encodes the clip to an H.264/AAC MP4 under 10 MB. The video bitrate follows from the clip
    // length; very long clips keep only their end so the picture stays watchable.
    public static DiscordExportResult ExportForDiscord(string clip, IProgress<double>? progress, CancellationToken cancel)
    {
        MfBootstrap.Ensure();
        var duration = MediaInspector.GetDuration(clip);
        if (duration <= TimeSpan.FromSeconds(0.5))
            throw new InvalidOperationException("The clip length could not be read.");

        var audio = ReadAudio(clip, out var audioType, out var audioKbps);
        try
        {
            var seconds = duration.TotalSeconds;
            var budgetKbps = TargetBytes * 8 * 0.97 / seconds / 1000;
            var videoKbps = (int)(budgetKbps - audioKbps);
            var start = TimeSpan.Zero;
            if (videoKbps < MinVideoKbps)
            {
                var keep = TargetBytes * 8 * 0.97 / ((MinVideoKbps + audioKbps) * 1000.0);
                start = duration - TimeSpan.FromSeconds(Math.Floor(keep));
                videoKbps = MinVideoKbps;
            }
            videoKbps = Math.Min(videoKbps, MaxVideoKbps);
            var target = UniquePath(clip, "_discord", ".mp4");
            for (var attempt = 0; ; attempt++)
            {
                var (width, height) = Encode(clip, target, start, duration, videoKbps, audioType, audio, progress, cancel);
                var bytes = new FileInfo(target).Length;
                if (bytes <= DiscordLimitBytes || attempt > 0)
                {
                    if (bytes > DiscordLimitBytes)
                        AppLog.Info($"Discord export ended at {bytes / 1e6:0.0} MB, slightly over the limit.");
                    var result = new DiscordExportResult(target, bytes, start, duration - start, width, height, videoKbps);
                    AppLog.Info($"Exported for Discord: {Path.GetFileName(target)}, {width}x{height}, {videoKbps} kbps video, {bytes / 1e6:0.0} MB, from {start:mm\\:ss}");
                    return result;
                }
                // The encoder overshot: try once more with the bitrate scaled to the miss.
                videoKbps = Math.Max(300, (int)(videoKbps * (TargetBytes / (double)bytes) * 0.9));
                File.Delete(target);
            }
        }
        finally
        {
            audioType?.Dispose();
        }
    }

    static (int Width, int Height) Encode(string clip, string target, TimeSpan start, TimeSpan duration, int videoKbps,
        IMFMediaType? audioType, List<EncodedPacket> audio, IProgress<double>? progress, CancellationToken cancel)
    {
        var fps = videoKbps >= 4000 ? 60 : 30;
        var lines = videoKbps >= 3500 ? 1080 : videoKbps >= 1800 ? 720 : 480;
        using var graphics = GraphicsDevice.CreateForMonitor(0);
        using var converter = new ColorConverter(graphics.Device, graphics.Context);
        using var encoder = new H264Encoder();
        var video = new List<EncodedPacket>();
        IMFMediaType? videoType = null;
        var gate = new object();
        encoder.Packet += packet =>
        {
            lock (gate)
            {
                videoType ??= CloneType(encoder.OutputType);
                video.Add(packet);
            }
        };
        ID3D11Texture2D? upload = null;
        int dstWidth = 0, dstHeight = 0;
        try
        {
            var span = Math.Max(1, (duration - start).Ticks);
            ReadFrames(clip, start, fps, cancel, (pixels, width, height, time) =>
            {
                if (upload == null)
                {
                    dstHeight = AppSettings.MakeEven(Math.Min(lines, height));
                    dstWidth = AppSettings.MakeEven((int)Math.Round(width * (dstHeight / (double)height)));
                    upload = graphics.Device.CreateTexture2D(new Texture2DDescription
                    {
                        Width = (uint)width,
                        Height = (uint)height,
                        MipLevels = 1,
                        ArraySize = 1,
                        Format = Format.B8G8R8A8_UNorm,
                        SampleDescription = new SampleDescription(1, 0),
                        Usage = ResourceUsage.Default,
                        BindFlags = BindFlags.ShaderResource,
                    });
                    converter.Ensure(width, height, dstWidth, dstHeight);
                    encoder.Start(graphics.Device, dstWidth, dstHeight, fps, videoKbps, allowSoftware: true, graphics.VendorId);
                }
                unsafe
                {
                    fixed (byte* data = pixels)
                        graphics.Context.UpdateSubresource(upload, 0, null, (nint)data, (uint)(width * 4), 0);
                }
                var nv12 = converter.Convert(upload);
                var timestamp = time.Ticks - start.Ticks;
                var waited = 0;
                while (encoder.Pending >= 3)
                {
                    if (++waited > 5000)
                        throw new InvalidOperationException("The encoder stopped responding.");
                    Thread.Sleep(2);
                }
                if (encoder.IsHardware)
                    encoder.SubmitTexture(nv12, timestamp, false);
                else
                {
                    var bytes = converter.ReadNv12(nv12);
                    nv12.Dispose();
                    encoder.SubmitNv12(bytes, timestamp, false);
                }
                progress?.Report(Math.Clamp(timestamp / (double)span, 0, 0.98));
                return true;
            });
            if (upload == null)
                throw new InvalidOperationException("The clip has no readable frames.");
            encoder.DrainAndStop();
            EncodedPacket[] videoPackets;
            lock (gate)
                videoPackets = [.. video];
            if (videoPackets.Length == 0 || videoType == null)
                throw new InvalidOperationException("The encoder produced no video.");
            var audioPackets = audio
                .Where(p => p.Timestamp >= start.Ticks)
                .Select(p => new EncodedPacket { IsAudio = true, Timestamp = p.Timestamp - start.Ticks, Duration = p.Duration, Data = p.Data })
                .ToArray();
            try
            {
                Recorder.WritePackets(target, videoType, audioType, videoPackets, audioPackets);
            }
            catch
            {
                try { File.Delete(target); } catch { /* nothing written */ }
                throw;
            }
            progress?.Report(1);
            return (dstWidth, dstHeight);
        }
        finally
        {
            upload?.Dispose();
            videoType?.Dispose();
        }
    }

    // Compressed AAC packets of the clip, copied through unchanged (no second audio encode).
    internal static List<EncodedPacket> ReadAudio(string clip, out IMFMediaType? type, out int kbps)
    {
        var packets = new List<EncodedPacket>();
        type = null;
        kbps = 0;
        try
        {
            using var reader = MediaFactory.MFCreateSourceReaderFromURL(clip, null!);
            reader.SetStreamSelection((int)SourceReaderIndex.AllStreams, false);
            // Clips with separate tracks: export the full mix, which is the first track in the file.
            var mix = Mp4AudioTracks.ReaderIndexes(reader) is [var first, ..] ? first : (int)SourceReaderIndex.FirstAudioStream;
            reader.SetStreamSelection(mix, true);
            type = reader.GetCurrentMediaType(mix);
            long bytes = 0;
            while (true)
            {
                var sample = reader.ReadSample(mix, SourceReaderControlFlag.None, out _, out var flags, out var timestamp);
                using (sample)
                {
                    if (flags.HasFlag(SourceReaderFlag.Error)) break;
                    if (sample != null)
                    {
                        using var buffer = sample.ConvertToContiguousBuffer();
                        var data = H264Encoder.ReadBuffer(buffer);
                        long length = 0;
                        try { length = sample.SampleDuration; } catch { /* derived from the next packet */ }
                        packets.Add(new EncodedPacket { IsAudio = true, Timestamp = timestamp, Duration = length, Data = data });
                        bytes += data.Length;
                    }
                }
                if (flags.HasFlag(SourceReaderFlag.EndOfStream)) break;
            }
            if (packets.Count > 1)
            {
                var span = (packets[^1].Timestamp - packets[0].Timestamp) / (double)TimeSpan.TicksPerSecond;
                kbps = span > 0 ? (int)Math.Ceiling(bytes * 8 / span / 1000) : 192;
            }
        }
        catch (Exception ex)
        {
            AppLog.Info($"Export continues without audio: {ex.Message}");
            packets.Clear();
            type?.Dispose();
            type = null;
            kbps = 0;
        }
        if (packets.Count == 0)
        {
            type?.Dispose();
            type = null;
            kbps = 0;
        }
        return packets;
    }

    static IMFMediaType? CloneType(IMFMediaType? source)
    {
        if (source == null) return null;
        var copy = MediaFactory.MFCreateMediaType();
        source.CopyAllItems(copy);
        return copy;
    }
}

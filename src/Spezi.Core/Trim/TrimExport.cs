using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using Spezi.Core.Recording;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.MediaFoundation;

namespace Spezi.Core.Trim;

public sealed record TrimJobTrack(int Ordinal, string Name, double Gain);

// Everything the export needs, as plain data: it runs in a process of its own.
public sealed record TrimJob(string Source, string Target, TrimRange[] Ranges, TrimJobTrack[] Tracks, bool Separate, int FileTracks, bool Exact)
{
    public static TrimJob Create(string source, string target, TrimEdit edit, ClipTracks tracks, bool exact) => new(source, target, [.. edit.Kept],
        [.. tracks.Lanes.Select((lane, i) => new TrimJobTrack(lane.Ordinal, lane.Name, edit.State.Tracks[i].Gain))], tracks.Separate, tracks.FileTracks, exact);

    public bool AudioUnchanged => Tracks.All(t => t.Gain == 1);
    // One piece can be copied without touching the picture; removed scenes always need a new encode.
    public bool Copies => !Exact && Ranges.Length == 1;
}

// Saves an edit as a new MP4. The source is only ever read.
public static class TrimExport
{
    public static void Run(TrimJob job, IProgress<double>? progress, CancellationToken cancel)
    {
        MfBootstrap.Ensure();
        if (job.Ranges.Length == 0) throw new InvalidOperationException("Nothing is left to save.");
        if (string.Equals(Path.GetFullPath(job.Source), Path.GetFullPath(job.Target), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The original clip is never overwritten.");
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(job.Target))!);
        CheckSpace(job);
        try
        {
            var expected = job.Copies ? Copy(job, progress, cancel) : Encode(job, progress, cancel);
            Verify(job.Target, expected);
            progress?.Report(1);
        }
        catch
        {
            try { File.Delete(job.Target); } catch (IOException) { /* removed at the next start */ }
            throw;
        }
    }

    public static long EstimateBytes(string source, long kept, long duration) =>
        duration <= 0 ? 0 : (long)(new FileInfo(source).Length * Math.Min(1, kept / (double)duration));

    static void CheckSpace(TrimJob job)
    {
        var needed = EstimateBytes(job.Source, job.Ranges.Sum(r => r.Length), MediaInspector.GetDuration(job.Source).Ticks) * 5 / 4 + 32 * 1024 * 1024;
        long free;
        try { free = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(job.Target))!).AvailableFreeSpace; }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException) { return; }
        if (free < needed) throw new IOException($"Not enough free disk space: about {needed / 1e6:0} MB are needed, {free / 1e6:0} MB are free.");
    }

    static void Verify(string path, long expected)
    {
        var info = MediaInspector.Describe(path);
        var length = MediaInspector.GetDuration(path).Ticks;
        if (info.Width <= 0 || Math.Abs(length - expected) > TimeSpan.TicksPerSecond)
            throw new InvalidOperationException($"The saved file did not pass the check ({TimeSpan.FromTicks(length):m\\:ss\\.f} instead of {TimeSpan.FromTicks(expected):m\\:ss\\.f}).");
    }

    // Where a copied clip really begins: a picture can only be entered at a keyframe.
    public static long CopyStart(string path, long start)
    {
        MfBootstrap.Ensure();
        using var video = OpenVideo(path, start);
        return ReadVideo(video, start)?.Timestamp ?? 0;
    }

    sealed record VideoSample(long Timestamp, long DecodeTime, long Duration, bool Key, byte[] Data);

    static IMFSourceReader OpenVideo(string path, long start)
    {
        using var attributes = MediaFactory.MFCreateAttributes(1);
        attributes.Set(SinkWriterAttributeKeys.ReadwriteDisableConverters, 1u);
        var reader = MediaFactory.MFCreateSourceReaderFromURL(path, attributes);
        reader.SetStreamSelection((int)SourceReaderIndex.AllStreams, false);
        reader.SetStreamSelection((int)SourceReaderIndex.FirstVideoStream, true);
        if (start > 0) reader.SetCurrentPosition(start);
        return reader;
    }

    static VideoSample? ReadVideo(IMFSourceReader reader, long fallbackTime)
    {
        while (true)
        {
            using var sample = reader.ReadSample((int)SourceReaderIndex.FirstVideoStream, SourceReaderControlFlag.None, out _, out var flags, out var timestamp);
            if (flags.HasFlag(SourceReaderFlag.Error)) throw new InvalidOperationException("The clip could not be fully read.");
            if (sample != null)
            {
                using var buffer = sample.ConvertToContiguousBuffer();
                var data = H264Encoder.ReadBuffer(buffer, 64 * 1024 * 1024);
                long duration = 0;
                try { duration = sample.SampleDuration; } catch (SharpGen.Runtime.SharpGenException) { /* optional */ }
                var decode = timestamp;
                try { if (sample.GetUInt64(SampleAttributeKeys.DecodeTimestamp, out var value).Success) decode = (long)value; }
                catch (SharpGen.Runtime.SharpGenException) { /* same as the presentation time */ }
                var key = false;
                try { key = sample.GetUInt32(SampleAttributeKeys.CleanPoint, out var clean).Success && clean != 0; }
                catch (SharpGen.Runtime.SharpGenException) { /* not a keyframe */ }
                return new(timestamp, decode, duration, key, data);
            }
            if (flags.HasFlag(SourceReaderFlag.EndOfStream)) return null;
        }
    }

    // Lossless: the compressed picture is copied from the keyframe before the start.
    static long Copy(TrimJob job, IProgress<double>? progress, CancellationToken cancel)
    {
        var range = job.Ranges[0];
        using var video = OpenVideo(job.Source, range.Start);
        var first = ReadVideo(video, range.Start) ?? throw new InvalidOperationException("The clip has no readable video.");
        // The decode time can lie before the first picture; moving everything by it keeps all times positive.
        var origin = Math.Min(first.Timestamp, first.DecodeTime);
        using var type = video.GetNativeMediaType((int)SourceReaderIndex.FirstVideoStream, 0);
        using var audio = AudioSource.Open(job, [new TrimRange(origin, range.End)], allowCopy: true);
        using var writer = new Writer(job.Target, type, audio, job);
        var last = -1L;
        for (var sample = first; sample != null && sample.DecodeTime < range.End; sample = ReadVideo(video, last))
        {
            cancel.ThrowIfCancellationRequested();
            // Pictures that belong before the first keyframe cannot be decoded without their predecessors.
            if (sample.Timestamp < first.Timestamp) continue;
            last = sample.Timestamp;
            writer.Video(sample.Data, sample.Timestamp - origin, sample.DecodeTime - origin, sample.Duration, sample.Key);
            progress?.Report(Math.Clamp((sample.Timestamp - origin) / (double)(range.End - origin), 0, 0.98));
        }
        writer.Finish();
        return range.End - origin;
    }

    static long Encode(TrimJob job, IProgress<double>? progress, CancellationToken cancel)
    {
        var info = MediaInspector.Describe(job.Source);
        if (info.Width <= 0) throw new InvalidOperationException("The clip has no readable video.");
        var fps = info.FrameRate is > 0 and <= 240 ? Math.Max(1, (int)Math.Round(info.FrameRate)) : 60;
        var duration = Math.Max(1, MediaInspector.GetDuration(job.Source).Ticks);
        // Slightly above the source, so the second encode does not cost visible quality.
        var kbps = (int)Math.Clamp(new FileInfo(job.Source).Length * 8.0 / (duration / (double)TimeSpan.TicksPerSecond) / 1000 * 1.1, 2000, 100_000);
        var total = job.Ranges.Sum(r => r.Length);

        using var pictures = new PictureEncoder(fps, kbps);
        using var audio = AudioSource.Open(job, job.Ranges, allowCopy: false);
        Writer? writer = null;
        try
        {
            void Drain()
            {
                while (pictures.Packets.TryDequeue(out var packet))
                {
                    writer ??= new Writer(job.Target, pictures.Type!, audio, job);
                    writer.Video(packet.Data, packet.Timestamp, packet.Timestamp, packet.Duration, packet.IsKeyframe);
                }
            }
            long offset = 0;
            var last = -1L;
            foreach (var range in job.Ranges)
            {
                var opening = true;
                ClipExport.ReadFrames(job.Source, TimeSpan.FromTicks(range.Start), 0, cancel, (pixels, width, height, time) =>
                {
                    if (time.Ticks >= range.End) return false;
                    // The first picture of every scene starts exactly at the cut.
                    var at = opening ? offset : offset + time.Ticks - range.Start;
                    opening = false;
                    if (at <= last) return true;
                    last = at;
                    pictures.Add(pixels, width, height, at);
                    Drain();
                    progress?.Report(Math.Clamp(at / (double)total, 0, 0.98));
                    return true;
                });
                offset += range.Length;
            }
            if (last < 0) throw new InvalidOperationException("The clip has no readable frames.");
            pictures.Finish();
            Drain();
            if (writer == null) throw new InvalidOperationException("The encoder produced no video.");
            writer.Finish();
        }
        finally { writer?.Dispose(); }
        return total;
    }

    // Frames in, H.264 packets out. Uses the graphics card like the recorder does, or the processor without one.
    sealed class PictureEncoder(int fps, int kbps) : IDisposable
    {
        readonly H264Encoder _encoder = new();
        GraphicsDevice? _graphics;
        ColorConverter? _converter;
        ID3D11Texture2D? _upload;
        bool _started;
        public readonly ConcurrentQueue<EncodedPacket> Packets = new();
        public IMFMediaType? Type;

        void Start(int width, int height)
        {
            _started = true;
            _encoder.Packet += packet =>
            {
                if (Type == null)
                {
                    var copy = MediaFactory.MFCreateMediaType();
                    _encoder.OutputType!.CopyAllItems(copy);
                    Type = copy;
                }
                Packets.Enqueue(packet);
            };
            var evenWidth = AppSettings.MakeEven(width);
            var evenHeight = AppSettings.MakeEven(height);
            try
            {
                _graphics = GraphicsDevice.CreateForMonitor(0);
                _converter = new ColorConverter(_graphics.Device, _graphics.Context);
                _converter.Ensure(width, height, evenWidth, evenHeight);
                _upload = _graphics.Device.CreateTexture2D(new Texture2DDescription
                {
                    Width = (uint)width, Height = (uint)height, MipLevels = 1, ArraySize = 1, Format = Format.B8G8R8A8_UNorm,
                    SampleDescription = new SampleDescription(1, 0), Usage = ResourceUsage.Default, BindFlags = BindFlags.ShaderResource,
                });
                _encoder.Start(_graphics.Device, evenWidth, evenHeight, fps, kbps, allowSoftware: true, _graphics.VendorId);
            }
            catch (Exception ex)
            {
                AppLog.Info("Trimming without the graphics card: " + ex.Message);
                _encoder.Stop();
                DisposeGraphics();
                _encoder.Start(null!, evenWidth, evenHeight, fps, kbps, allowSoftware: true, 0);
                if (_encoder.IsHardware) throw new InvalidOperationException("The video encoder could not be started.", ex);
            }
        }

        public void Add(byte[] pixels, int width, int height, long timestamp)
        {
            if (!_started) Start(width, height);
            for (var waited = 0; _encoder.Pending >= 2; waited++)
            {
                if (waited > 5000) throw new InvalidOperationException("The encoder stopped responding.");
                Thread.Sleep(2);
            }
            if (_upload == null) { _encoder.SubmitNv12(ToNv12(pixels, width, height), timestamp, false); return; }
            unsafe
            {
                fixed (byte* data = pixels)
                    _graphics!.Context.UpdateSubresource(_upload, 0, null, (nint)data, (uint)(width * 4), 0);
            }
            var nv12 = _converter!.Convert(_upload);
            if (_encoder.IsHardware) _encoder.SubmitTexture(nv12, timestamp, false);
            else
            {
                var bytes = _converter.ReadNv12(nv12);
                nv12.Dispose();
                _encoder.SubmitNv12(bytes, timestamp, false);
            }
        }

        public void Finish()
        {
            _encoder.DrainAndStop();
            if (_encoder.DroppedFrames > 0) throw new InvalidOperationException("The encoder dropped pictures.");
        }

        // BGRA to NV12, BT.709 limited range, the same as the graphics path.
        internal static byte[] ToNv12(byte[] bgra, int width, int height)
        {
            int w = AppSettings.MakeEven(width), h = AppSettings.MakeEven(height);
            var result = new byte[w * h * 3 / 2];
            Parallel.For(0, h / 2, pair =>
            {
                for (var x = 0; x < w; x += 2)
                {
                    int red = 0, green = 0, blue = 0;
                    for (var i = 0; i < 4; i++)
                    {
                        var px = x + (i & 1);
                        var py = pair * 2 + (i >> 1);
                        var at = (Math.Min(py, height - 1) * width + Math.Min(px, width - 1)) * 4;
                        int b = bgra[at], g = bgra[at + 1], r = bgra[at + 2];
                        result[py * w + px] = (byte)(16 + ((11966 * r + 40254 * g + 4064 * b + 32768) >> 16));
                        red += r; green += g; blue += b;
                    }
                    var chroma = w * h + pair * w + x;
                    result[chroma] = (byte)(128 + ((-6596 * red - 22189 * green + 28785 * blue + 131072) >> 18));
                    result[chroma + 1] = (byte)(128 + ((28785 * red - 26145 * green - 2640 * blue + 131072) >> 18));
                }
            });
            return result;
        }

        void DisposeGraphics()
        {
            _upload?.Dispose(); _upload = null;
            _converter?.Dispose(); _converter = null;
            _graphics?.Dispose(); _graphics = null;
        }

        public void Dispose() { _encoder.Dispose(); Type?.Dispose(); DisposeGraphics(); }
    }

    // Audio packets of the result in time order, produced only as fast as the video advances.
    sealed class AudioSource : IDisposable
    {
        public required IMFMediaType[] Types { get; init; }
        public required string?[] Names { get; init; }
        public required IEnumerator<EncodedPacket> Packets { get; init; }
        public required Action Close { get; init; }

        public static AudioSource Open(TrimJob job, TrimRange[] ranges, bool allowCopy)
        {
            var used = job.Tracks.Where(t => t.Gain > 0).ToArray();
            if (used.Length == 0) return new() { Types = [], Names = [], Packets = Enumerable.Empty<EncodedPacket>().GetEnumerator(), Close = () => { } };
            // Separate tracks: the full mix comes first again. Its second copy at the end is added when the file is complete.
            var withMix = job.Separate && used.Length > 1;
            var names = (withMix ? new string?[] { AudioTrackLayout.Name(AudioTrackKind.Mix) } : []).Concat(used.Select(t => (string?)t.Name)).ToArray();
            if (allowCopy && job.AudioUnchanged && OpenCopy(job, ranges[0], names) is { } copy) return copy;

            var tracks = used.Select(t => new PcmTrack(job.Source, t.Ordinal)).ToArray();
            // Nothing muted or turned: the original mix is better than adding the tracks up again.
            var original = withMix && job.AudioUnchanged ? new PcmTrack(job.Source, 0) : null;
            var encoders = names.Select((_, i) => new AacEncoder(i)).ToArray();
            void Close()
            {
                foreach (var encoder in encoders) encoder.Dispose();
                foreach (var track in tracks) track.Dispose();
                original?.Dispose();
            }
            try
            {
                foreach (var encoder in encoders) encoder.Start();
                return new()
                {
                    Types = [.. encoders.Select(e => e.OutputType!)], Names = names, Close = Close,
                    Packets = Render(ranges, tracks, [.. used.Select(t => (float)t.Gain)], original, encoders, withMix).GetEnumerator()
                };
            }
            catch { Close(); throw; }
        }

        static IEnumerable<EncodedPacket> Render(TrimRange[] ranges, PcmTrack[] tracks, float[] gains, PcmTrack? original, AacEncoder[] encoders, bool withMix)
        {
            var ready = new List<EncodedPacket>();
            foreach (var encoder in encoders) encoder.Packet += ready.Add;
            const int block = AacEncoder.FrameSamples;
            var input = new short[block * 2];
            var output = new short[block * 2];
            var mix = new float[block * 2];
            var buffers = encoders.Select(_ => new short[block * 2]).ToArray();
            long written = 0, elapsed = 0;
            var filled = 0;
            foreach (var range in ranges)
            {
                foreach (var track in tracks) track.Seek(range.Start);
                original?.Seek(range.Start);
                elapsed += range.Length;
                // Counted from the total, so rounding never adds up over many scenes.
                var left = PcmTrack.Frames(elapsed) - written - filled;
                while (left > 0)
                {
                    var count = (int)Math.Min(left, block - filled);
                    var part = count * 2;
                    Array.Clear(mix, 0, part);
                    for (var i = 0; i < tracks.Length; i++)
                    {
                        tracks[i].Read(input.AsSpan(0, part));
                        var target = buffers[withMix ? i + 1 : i];
                        for (var s = 0; s < part; s++)
                        {
                            var value = input[s] * gains[i];
                            mix[s] += value;
                            target[filled * 2 + s] = (short)Math.Clamp(value, short.MinValue, short.MaxValue);
                        }
                    }
                    if (withMix)
                    {
                        if (original != null) original.Read(buffers[0].AsSpan(filled * 2, part));
                        else for (var s = 0; s < part; s++) buffers[0][filled * 2 + s] = (short)Math.Clamp(mix[s], short.MinValue, short.MaxValue);
                    }
                    filled += count;
                    left -= count;
                    if (filled < block) continue;
                    foreach (var packet in Flush()) yield return packet;
                }
            }
            if (filled > 0)
            {
                foreach (var buffer in buffers) Array.Clear(buffer, filled * 2, buffer.Length - filled * 2);
                foreach (var packet in Flush()) yield return packet;
            }
            foreach (var encoder in encoders) encoder.DrainAndStop();
            foreach (var packet in ready.OrderBy(p => p.Timestamp).ThenBy(p => p.Track).ToArray()) yield return packet;

            EncodedPacket[] Flush()
            {
                for (var i = 0; i < encoders.Length; i++)
                    encoders[i].WritePcm16(MemoryMarshal.AsBytes(buffers[i].AsSpan()), written * TimeSpan.TicksPerSecond / PcmTrack.Rate);
                written += block;
                filled = 0;
                var packets = ready.OrderBy(p => p.Timestamp).ThenBy(p => p.Track).ToArray();
                ready.Clear();
                return packets;
            }
        }

        // Unchanged AAC audio of a single piece is copied as well; null when the format needs a new encode.
        static AudioSource? OpenCopy(TrimJob job, TrimRange range, string?[] names)
        {
            var readers = new List<(IMFSourceReader Reader, int Stream)>();
            var types = new List<IMFMediaType>();
            void Close() { foreach (var (reader, _) in readers) reader.Dispose(); foreach (var type in types) type.Dispose(); }
            try
            {
                for (var track = 0; track < names.Length; track++)
                {
                    var reader = MediaFactory.MFCreateSourceReaderFromURL(job.Source, null!);
                    var index = Mp4AudioTracks.ReaderIndexes(reader)[job.Separate ? track : job.Tracks[track].Ordinal];
                    readers.Add((reader, index));
                    reader.SetStreamSelection((int)SourceReaderIndex.AllStreams, false);
                    reader.SetStreamSelection(index, true);
                    var type = reader.GetNativeMediaType(index, 0);
                    types.Add(type);
                    type.GetGUID(MediaTypeAttributeKeys.Subtype, out var subtype);
                    if (subtype != AudioFormatGuids.Aac) { Close(); return null; }
                    if (range.Start > 0) reader.SetCurrentPosition(range.Start);
                }
            }
            catch { Close(); throw; }
            return new() { Types = [.. types], Names = names, Close = Close, Packets = Merge().GetEnumerator() };

            IEnumerable<EncodedPacket> Merge()
            {
                var next = readers.Select((_, i) => Next(i)).ToArray();
                while (true)
                {
                    var pick = -1;
                    for (var i = 0; i < next.Length; i++)
                        if (next[i] != null && (pick < 0 || next[i]!.Timestamp < next[pick]!.Timestamp)) pick = i;
                    if (pick < 0) yield break;
                    yield return next[pick]!;
                    next[pick] = Next(pick);
                }
            }

            EncodedPacket? Next(int track)
            {
                var (reader, stream) = readers[track];
                while (true)
                {
                    using var sample = reader.ReadSample(stream, SourceReaderControlFlag.None, out _, out var flags, out var timestamp);
                    if (flags.HasFlag(SourceReaderFlag.Error)) throw new InvalidOperationException("The audio could not be fully read.");
                    if (timestamp >= range.End) return null;
                    if (sample != null && timestamp >= range.Start)
                    {
                        using var buffer = sample.ConvertToContiguousBuffer();
                        long duration = 0;
                        try { duration = sample.SampleDuration; } catch (SharpGen.Runtime.SharpGenException) { /* optional */ }
                        return new EncodedPacket { IsAudio = true, Track = track, Timestamp = timestamp - range.Start, Duration = duration, Data = H264Encoder.ReadBuffer(buffer) };
                    }
                    if (flags.HasFlag(SourceReaderFlag.EndOfStream)) return null;
                }
            }
        }

        public void Dispose() { Packets.Dispose(); Close(); }
    }

    // Writes while the export runs, so long recordings do not have to fit into memory.
    sealed class Writer : IDisposable
    {
        readonly IMFSinkWriter _writer;
        readonly AudioSource _audio;
        readonly TrimJob _job;
        readonly int _video;
        readonly int[] _streams;
        bool _more;
        bool _finished;

        public Writer(string path, IMFMediaType video, AudioSource audio, TrimJob job)
        {
            _audio = audio;
            _job = job;
            using var attributes = SegmentedSession.CreateWriterAttributes();
            _writer = MediaFactory.MFCreateSinkWriterFromURL(path, null!, attributes);
            try
            {
                _video = _writer.AddStream(video);
                _writer.SetInputMediaType(_video, video, null!);
                _streams = new int[audio.Types.Length];
                for (var i = 0; i < _streams.Length; i++)
                {
                    _streams[i] = _writer.AddStream(audio.Types[i]);
                    _writer.SetInputMediaType(_streams[i], audio.Types[i], null!);
                }
                _writer.BeginWriting();
                _more = audio.Packets.MoveNext();
            }
            catch { _writer.Dispose(); throw; }
        }

        void Audio(long until)
        {
            for (; _more && _audio.Packets.Current.Timestamp <= until; _more = _audio.Packets.MoveNext())
            {
                var packet = _audio.Packets.Current;
                Write(_streams[packet.Track], packet.Data, packet.Timestamp, null, packet.Duration, false);
            }
        }

        public void Video(byte[] data, long timestamp, long decodeTime, long duration, bool key)
        {
            Audio(decodeTime);
            Write(_video, data, timestamp, decodeTime == timestamp ? null : decodeTime, duration, key);
        }

        void Write(int stream, byte[] data, long timestamp, long? decodeTime, long duration, bool key)
        {
            using var buffer = MediaFactory.MFCreateMemoryBuffer(data.Length);
            H264Encoder.WriteBuffer(buffer, data);
            using var sample = MediaFactory.MFCreateSample();
            sample.AddBuffer(buffer);
            sample.SampleTime = timestamp;
            if (duration > 0) sample.SampleDuration = duration;
            if (decodeTime is { } decode) sample.Set(SampleAttributeKeys.DecodeTimestamp, (ulong)Math.Max(0, decode));
            if (key) sample.Set(SampleAttributeKeys.CleanPoint, 1u);
            _writer.WriteSample(stream, sample);
        }

        public void Finish()
        {
            Audio(long.MaxValue);
            _writer.Finalize();
            _finished = true;
            _writer.Dispose();
            Mp4AudioTracks.PublishMix(_job.Target, _audio.Names, addMixCopy: _job.Separate);
        }

        public void Dispose() { if (!_finished) _writer.Dispose(); }
    }
}

// Work files of a save live in a hidden folder next to the clip and only leave it when they are complete.
public static class TrimFiles
{
    const string FolderName = ".spezi-trim";

    public static string WorkFile(string clipFolder)
    {
        var folder = Path.Combine(clipFolder, FolderName);
        Directory.CreateDirectory(folder);
        try { File.SetAttributes(folder, FileAttributes.Directory | FileAttributes.Hidden); } catch (IOException) { /* cosmetic */ }
        return Path.Combine(folder, Guid.NewGuid().ToString("N") + ".mp4");
    }

    // Moves the finished file to a free name next to the clip and returns it.
    public static string PublishNew(string work, string clip)
    {
        for (var attempt = 0; ; attempt++)
        {
            var target = ClipExport.UniquePath(clip, "_trim", ".mp4");
            try { File.Move(work, target); RemoveEmpty(work); return target; }
            catch (IOException) when (attempt < 5 && File.Exists(target)) { /* the name was taken meanwhile */ }
        }
    }

    // The original goes to the Recycle Bin only after the new file stands complete next to it.
    // At every point in between at least one complete video exists.
    public static string PublishReplacing(string work, string clip, Action<string> recycle)
    {
        var finished = PublishNew(work, clip);
        var final = Path.ChangeExtension(clip, ".mp4");
        recycle(clip);
        if (File.Exists(clip) || File.Exists(final)) return finished;
        try { File.Move(finished, final); return final; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { AppLog.Error("The trimmed clip keeps its temporary name.", ex); return finished; }
    }

    static void RemoveEmpty(string work)
    {
        try { Directory.Delete(Path.GetDirectoryName(work)!); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* another save is running */ }
    }

    // Left behind by a crash while saving. Only Spezi's own work folders are touched.
    public static int CleanUp(string library)
    {
        if (!Directory.Exists(library)) return 0;
        var removed = 0;
        try
        {
            var options = new EnumerationOptions { IgnoreInaccessible = true, RecurseSubdirectories = true, MaxRecursionDepth = 3, AttributesToSkip = FileAttributes.ReparsePoint };
            foreach (var folder in Directory.GetDirectories(library, FolderName, options))
            {
                foreach (var file in Directory.GetFiles(folder, "*.mp4"))
                {
                    if (!Guid.TryParseExact(Path.GetFileNameWithoutExtension(file), "N", out _)) continue;
                    try { File.Delete(file); removed++; } catch (IOException) { /* still in use */ }
                }
                RemoveEmpty(Path.Combine(folder, "x"));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { AppLog.Error("Old trim files could not be removed.", ex); }
        return removed;
    }
}

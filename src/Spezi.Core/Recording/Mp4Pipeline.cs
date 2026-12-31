using Vortice.MediaFoundation;

namespace Spezi.Core.Recording;

internal sealed class ReplayBuffer
{
    readonly object _gate = new();
    readonly LinkedList<EncodedPacket> _video = new();
    readonly LinkedList<EncodedPacket> _audio = new();
    long _bytes;
    TimeSpan _window = TimeSpan.FromMinutes(2);
    long _maxBytes = 768L * 1024 * 1024;

    public void Configure(TimeSpan window, int bitrateKbps)
    {
        lock (_gate)
        {
            _window = window < TimeSpan.FromSeconds(5) ? TimeSpan.FromSeconds(5) : window;
            _maxBytes = MemoryLimitBytes(_window, bitrateKbps);
            Trim();
        }
    }

    // Upper memory bound of the replay buffer; also shown next to the slider.
    public static long MemoryLimitBytes(TimeSpan window, int bitrateKbps)
    {
        if (window < TimeSpan.FromSeconds(5)) window = TimeSpan.FromSeconds(5);
        var estimate = (long)bitrateKbps * 1000L / 8L * (long)window.TotalSeconds;
        return Math.Clamp((long)(estimate * 1.35) + 32L * 1024 * 1024, 64L * 1024 * 1024, 1536L * 1024 * 1024);
    }

    public void Add(EncodedPacket packet)
    {
        lock (_gate)
        {
            (packet.IsAudio ? _audio : _video).AddLast(packet);
            _bytes += packet.Data.Length;
            Trim();
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _video.Clear();
            _audio.Clear();
            _bytes = 0;
        }
    }

    public (EncodedPacket[] Video, EncodedPacket[] Audio, TimeSpan Buffered) Snapshot()
    {
        lock (_gate)
        {
            // Sound never runs on past the picture: a player would show the last image for the rest of it.
            var end = _video.Count == 0 ? long.MinValue : _video.Last!.Value.Timestamp + TimeSpan.TicksPerSecond / 2;
            return (_video.ToArray(), _audio.Where(p => p.Timestamp <= end).ToArray(), BufferedUnlocked());
        }
    }

    public TimeSpan Buffered
    {
        get { lock (_gate) return BufferedUnlocked(); }
    }

    public long Bytes
    {
        get { lock (_gate) return _bytes; }
    }

    TimeSpan BufferedUnlocked()
    {
        if (_video.Count == 0)
            return TimeSpan.Zero;
        var span = _video.Last!.Value.Timestamp - _video.First!.Value.Timestamp;
        return TimeSpan.FromTicks(Math.Max(0, span));
    }

    void Trim()
    {
        // The newest packet of either kind sets the time. If the picture stops, old video has to age out
        // and sound must not pile up behind it.
        var newest = Math.Max(_video.Last?.Value.Timestamp ?? long.MinValue, _audio.Last?.Value.Timestamp ?? long.MinValue);
        if (newest == long.MinValue)
            return;
        var cutoff = newest - _window.Ticks;
        while (_video.Count > 0 && _video.First!.Value.Timestamp < cutoff)
            Drop(_video);
        while (_video.Count > 0 && !_video.First!.Value.IsKeyframe)
            Drop(_video);
        var start = _video.Count == 0 ? cutoff : _video.First!.Value.Timestamp;
        while (_audio.Count > 0 && _audio.First!.Value.Timestamp < start)
            Drop(_audio);

        while (_bytes > _maxBytes && _video.Count > 1)
        {
            Drop(_video);
            while (_video.Count > 0 && !_video.First!.Value.IsKeyframe)
                Drop(_video);
            start = _video.Count == 0 ? long.MaxValue : _video.First!.Value.Timestamp;
            while (_audio.Count > 0 && _audio.First!.Value.Timestamp < start)
                Drop(_audio);
        }
    }

    void Drop(LinkedList<EncodedPacket> list)
    {
        var packet = list.First!.Value;
        _bytes -= packet.Data.Length;
        list.RemoveFirst();
    }
}

internal sealed class SegmentedSession : IDisposable
{
    readonly object _gate = new();
    readonly string _directory;
    readonly List<string> _parts = [];
    readonly PriorityQueue<EncodedPacket, (long Timestamp, int Audio)> _pendingPackets = new();
    long _newestVideo = long.MinValue;
    readonly long[] _newestAudio;
    IMFSinkWriter? _writer;
    IMFMediaType? _videoType;
    IMFMediaType? _audioType;
    int _videoStream = -1;
    readonly int[] _audioStreams;
    long _segmentStart = long.MinValue;
    long _lastVideo = -1;
    readonly long[] _lastAudio;
    bool _open;
    bool _finished;
    string? _pendingPart;
    int _index;

    public string DirectoryPath => _directory;
    public string? GameTitle { get; private set; }

    const string TrackNamesFile = "audio-tracks.txt";

    // Kept next to the segments, so a recovered recording gets its track names as well.
    public static string[]? ReadTrackNames(string directory)
    {
        var path = Path.Combine(directory, TrackNamesFile);
        try { return File.Exists(path) ? File.ReadAllLines(path) : null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    public SegmentedSession(string directory, string? gameTitle = null, int audioTracks = 1, IReadOnlyList<string>? trackNames = null)
    {
        _directory = directory;
        _newestAudio = Enumerable.Repeat(long.MinValue, audioTracks).ToArray();
        _audioStreams = Enumerable.Repeat(-1, audioTracks).ToArray();
        _lastAudio = Enumerable.Repeat(-1L, audioTracks).ToArray();
        System.IO.Directory.CreateDirectory(directory);
        if (trackNames is { Count: > 1 }) File.WriteAllLines(Path.Combine(directory, TrackNamesFile), trackNames);
        SetGameTitle(gameTitle);
    }

    public void SetGameTitle(string? title)
    {
        lock (_gate)
        {
            if (_finished || GameTitle != null || string.IsNullOrWhiteSpace(title)) return;
            GameTitle = RecordingNames.Clean(title);
            File.WriteAllText(Path.Combine(_directory, "game-title.txt"), GameTitle);
        }
    }

    public void SetTypes(IMFMediaType videoType, IMFMediaType? audioType)
    {
        lock (_gate)
        {
            if (_finished)
                return;
            _videoType?.Dispose();
            _audioType?.Dispose();
            _videoType = CloneType(videoType);
            _audioType = audioType == null ? null : CloneType(audioType);
        }
    }

    static IMFMediaType CloneType(IMFMediaType source)
    {
        var copy = MediaFactory.MFCreateMediaType();
        source.CopyAllItems(copy);
        return copy;
    }

    public void Write(EncodedPacket packet)
    {
        lock (_gate)
        {
            if (_finished || (packet.IsAudio && packet.Track >= _newestAudio.Length))
                return;
            if (packet.IsAudio)
                _newestAudio[packet.Track] = Math.Max(_newestAudio[packet.Track], packet.Timestamp);
            else
                _newestVideo = Math.Max(_newestVideo, packet.Timestamp);
            _pendingPackets.Enqueue(packet, (packet.Timestamp, packet.IsAudio ? 1 + packet.Track : 0));
            // Audio and video arrive on different encoder threads. Rotate segments
            // only after older audio has arrived, rather than dropping it at the cut.
            var cutoff = _newestVideo;
            var newestAudio = _newestAudio.Min();
            if (_audioType != null)
                cutoff = newestAudio != long.MinValue && _newestVideo - newestAudio < TimeSpan.TicksPerSecond
                    ? Math.Min(_newestVideo, newestAudio)
                    : _newestVideo == long.MinValue ? long.MinValue : _newestVideo - TimeSpan.TicksPerMillisecond * 100;
            while (_pendingPackets.TryPeek(out _, out var priority) && priority.Timestamp <= cutoff)
                WriteUnlocked(_pendingPackets.Dequeue());
            // Keep failed or disconnected sources from growing the queue indefinitely.
            while (_pendingPackets.Count > 256 * _newestAudio.Length)
                WriteUnlocked(_pendingPackets.Dequeue());
        }
    }

    void WriteUnlocked(EncodedPacket packet)
    {
        if (_finished || _videoType == null)
            return;
        // Parts are joined end to end by their video. After an interruption the picture therefore continues in
        // the same part, where the gap keeps its length and sound stays in sync.
        var gap = _open && !packet.IsAudio && packet.Timestamp - _segmentStart - Math.Max(0, _lastVideo) > TimeSpan.TicksPerSecond;
        if (!packet.IsAudio && packet.IsKeyframe && _open && !gap && packet.Timestamp - _segmentStart >= 8_000_000_0)
            ClosePart();
        if (!_open)
        {
            if (packet.IsAudio || !packet.IsKeyframe)
                return;
            OpenPart(packet.Timestamp);
        }

        var relative = packet.Timestamp - _segmentStart;
        if (relative < 0)
            return;
        if (packet.IsAudio)
        {
            if (_audioStreams[packet.Track] < 0 || relative <= _lastAudio[packet.Track])
                return;
            _lastAudio[packet.Track] = relative;
            WriteSample(_audioStreams[packet.Track], packet, relative);
        }
        else
        {
            if (relative <= _lastVideo)
                return;
            _lastVideo = relative;
            WriteSample(_videoStream, packet, relative);
        }
    }

    public IReadOnlyList<string> Finish()
    {
        lock (_gate)
        {
            if (_finished)
                return _parts.ToList();
            try
            {
                while (_pendingPackets.TryDequeue(out var packet, out _))
                    WriteUnlocked(packet);
                ClosePart();
                return _parts.ToList();
            }
            finally { _finished = true; }
        }
    }

    void OpenPart(long timestamp)
    {
        var path = Path.Combine(_directory, $"part-{_index:0000}.mp4");
        _index++;
        using var attributes = CreateWriterAttributes();
        _writer = MediaFactory.MFCreateSinkWriterFromURL(path, null!, attributes);
        _videoStream = _writer.AddStream(_videoType!);
        _writer.SetInputMediaType(_videoStream, _videoType!, null!);
        if (_audioType != null)
        {
            for (var track = 0; track < _audioStreams.Length; track++)
            {
                _audioStreams[track] = _writer.AddStream(_audioType);
                _writer.SetInputMediaType(_audioStreams[track], _audioType, null!);
            }
        }
        _writer.BeginWriting();
        _segmentStart = timestamp;
        _lastVideo = -1;
        Array.Fill(_lastAudio, -1L);
        _open = true;
        _pendingPart = path;
    }

    void WriteSample(int stream, EncodedPacket packet, long timestamp)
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
        _writer!.WriteSample(stream, sample);
        sample.Dispose();
    }

    void ClosePart()
    {
        if (!_open)
            return;
        try
        {
            _writer?.Finalize();
            if (_pendingPart != null)
                _parts.Add(_pendingPart);
        }
        finally
        {
            _writer?.Dispose();
            _writer = null;
            _open = false;
            _pendingPart = null;
        }
    }

    // One video track plus every audio track of AudioTrackLayout, with room to spare.
    internal const int MaxStreams = 8;

    public static void Remux(IReadOnlyList<string> parts, string destination, IReadOnlyList<string>? names = null)
    {
        Join(parts, destination);
        Mp4AudioTracks.PublishMix(destination, names is { Count: > 1 } ? names : null);
    }

    static void Join(IReadOnlyList<string> parts, string destination)
    {
        if (parts.Count == 0)
            throw new InvalidOperationException("No recording segments found.");
        if (parts.Count == 1)
        {
            System.IO.Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            if (new FileInfo(parts[0]).Length < 128)
                throw new InvalidOperationException("The recording segment is empty or incomplete.");
            File.Copy(parts[0], destination, false);
            return;
        }

        var attributes = MediaFactory.MFCreateAttributes(2);
        attributes.Set(SinkWriterAttributeKeys.ReadwriteDisableConverters, 1u);
        var readers = new List<IMFSourceReader>();
        IMFSinkWriter? writer = null;
        try
        {
            using var writerAttributes = CreateWriterAttributes();
            writer = MediaFactory.MFCreateSinkWriterFromURL(destination, null!, writerAttributes);
            var map = new Dictionary<int, int>();
            var targetStreams = new Dictionary<(Guid Major, int Ordinal), int>();
            var first = OpenReader(parts[0], attributes);
            readers.Add(first);
            AddStreams(first, writer, map, targetStreams);
            writer.BeginWriting();
            long offset = 0;
            var partIndex = 0;
            foreach (var part in parts)
            {
                var reader = partIndex++ == 0 ? first : OpenReader(part, attributes);
                if (!ReferenceEquals(reader, readers[0]))
                    readers.Add(reader);
                map.Clear();
                var audioOrder = Mp4AudioTracks.ReaderIndexes(reader);
                for (var index = 0; index < MaxStreams; index++)
                {
                    IMFMediaType native;
                    try { native = reader.GetNativeMediaType(index, 0); }
                    catch { break; }
                    using (native)
                    {
                        native.GetGUID(MediaTypeAttributeKeys.MajorType, out var major).CheckError();
                        var ordinal = Math.Max(0, audioOrder.IndexOf(index));
                        if (targetStreams.TryGetValue((major, ordinal), out var target))
                            map[index] = target;
                    }
                }
                long partEnd = offset;
                long videoEnd = offset;
                var endedStreams = new HashSet<int>();
                var packetCounts = new Dictionary<int, int>();
                while (true)
                {
                    IMFSample? sample;
                    SourceReaderFlag flags;
                    int stream;
                    long timestamp;
                    try
                    {
                        sample = reader.ReadSample((int)SourceReaderIndex.AnyStream, SourceReaderControlFlag.None, out stream, out flags, out timestamp);
                    }
                    catch (Exception ex) when (IsEnd(ex))
                    {
                        break;
                    }

                    if (flags.HasFlag(SourceReaderFlag.EndOfStream))
                    {
                        if (!map.ContainsKey(stream))
                        {
                            sample?.Dispose();
                            break;
                        }
                        endedStreams.Add(stream);
                        reader.SetStreamSelection(stream, false);
                        if (endedStreams.Count >= map.Count && sample == null)
                            break;
                    }
                    if (flags.HasFlag(SourceReaderFlag.Error))
                        throw new InvalidOperationException("A recording segment could not be fully read.");
                    if (sample == null || !map.TryGetValue(stream, out var target))
                    {
                        sample?.Dispose();
                        continue;
                    }

                    var time = timestamp + offset;
                    packetCounts[target] = packetCounts.GetValueOrDefault(target) + 1;
                    using var inputBuffer = sample.ConvertToContiguousBuffer();
                    var bytes = H264Encoder.ReadBuffer(inputBuffer);
                    using var memory = MediaFactory.MFCreateMemoryBuffer(bytes.Length);
                    H264Encoder.WriteBuffer(memory, bytes);
                    using var outputSample = MediaFactory.MFCreateSample();
                    outputSample.AddBuffer(memory);
                    outputSample.SampleTime = time;
                    long duration = 0;
                    try { duration = sample.SampleDuration; } catch { /* use the next timestamp */ }
                    if (duration > 0)
                        outputSample.SampleDuration = duration;
                    try
                    {
                        if (sample.GetUInt32(SampleAttributeKeys.CleanPoint, out var clean).Success)
                            outputSample.Set(SampleAttributeKeys.CleanPoint, clean);
                    }
                    catch (SharpGen.Runtime.SharpGenException) { /* audio needs no clean point */ }
                    // A source reader may attach DTS as well as PTS. Both must move
                    // to the joined timeline, otherwise later AAC segments disappear.
                    try
                    {
                        if (sample.GetUInt64(SampleAttributeKeys.DecodeTimestamp, out var decodeTime).Success)
                            outputSample.Set(SampleAttributeKeys.DecodeTimestamp, checked(decodeTime + (ulong)offset));
                    }
                    catch (SharpGen.Runtime.SharpGenException)
                    {
                        // Some streams only supply presentation timestamps.
                    }
                    writer.WriteSample(target, outputSample);
                    sample.Dispose();
                    partEnd = Math.Max(partEnd, time + Math.Max(0, duration));
                    if (targetStreams.TryGetValue((MediaTypeGuids.Video, 0), out var videoTarget) && target == videoTarget)
                        videoEnd = Math.Max(videoEnd, time + Math.Max(0, duration));
                }
                // A final AAC block can overlap the next video keyframe. Do not
                // insert that audio overlap as a pause in the joined video.
                offset = videoEnd > offset ? videoEnd : partEnd;
                AppLog.Info($"Joined {Path.GetFileName(part)}: {string.Join(", ", packetCounts.Select(p => $"stream {p.Key}={p.Value}"))}, end={TimeSpan.FromTicks(offset)}");
            }
            writer.Finalize();
        }
        finally
        {
            writer?.Dispose();
            foreach (var reader in readers)
                reader.Dispose();
            attributes.Dispose();
        }
    }

    static IMFSourceReader OpenReader(string path, IMFAttributes attributes)
    {
        var reader = MediaFactory.MFCreateSourceReaderFromURL(path, attributes);
        reader.SetStreamSelection((int)SourceReaderIndex.AllStreams, false);
        for (var index = 0; index < MaxStreams; index++)
        {
            IMFMediaType native;
            try { native = reader.GetNativeMediaType(index, 0); }
            catch { break; }
            using (native)
            {
                native.GetGUID(MediaTypeAttributeKeys.MajorType, out var major);
                if (major != MediaTypeGuids.Video && major != MediaTypeGuids.Audio)
                    continue;
                reader.SetCurrentMediaType(index, native);
                reader.SetStreamSelection(index, true);
            }
        }
        return reader;
    }

    static void AddStreams(IMFSourceReader reader, IMFSinkWriter writer, Dictionary<int, int> map, Dictionary<(Guid Major, int Ordinal), int> targets)
    {
        var streams = new List<(int Index, Guid Major, IMFMediaType Type)>();
        try
        {
            for (var index = 0; index < MaxStreams; index++)
            {
                IMFMediaType native;
                try { native = reader.GetNativeMediaType(index, 0); }
                catch { break; }
                native.GetGUID(MediaTypeAttributeKeys.MajorType, out var major);
                if (major == MediaTypeGuids.Video || major == MediaTypeGuids.Audio)
                    streams.Add((index, major, native));
                else
                    native.Dispose();
            }
            // Keep video first, matching the segment writer. Source readers list the tracks in a different order.
            var audioOrder = Mp4AudioTracks.ReaderIndexes(reader);
            foreach (var entry in streams.OrderBy(s => s.Major == MediaTypeGuids.Video ? -1 : audioOrder.IndexOf(s.Index)))
            {
                var stream = writer.AddStream(entry.Type);
                writer.SetInputMediaType(stream, entry.Type, null!);
                map[entry.Index] = stream;
                targets[(entry.Major, Math.Max(0, audioOrder.IndexOf(entry.Index)))] = stream;
                AppLog.Info($"Remux stream mapping source={entry.Index}, target={stream}, major={entry.Major}");
            }
        }
        finally { foreach (var entry in streams) entry.Type.Dispose(); }
    }

    internal static IMFAttributes CreateWriterAttributes()
    {
        var attributes = MediaFactory.MFCreateAttributes(4);
        attributes.Set(SinkWriterAttributeKeys.ReadwriteDisableConverters, 1u);
        attributes.Set(SinkWriterAttributeKeys.LowLatency, 1u);
        attributes.Set(SinkWriterAttributeKeys.DisableThrottling, 1u);
        return attributes;
    }

    static bool IsEnd(Exception exception) =>
        (uint)exception.HResult == 0xC00D3E85 || exception.HResult == -2147467259;

    public void Dispose()
    {
        lock (_gate)
        {
            _finished = true;
            _pendingPackets.Clear();
            try { ClosePart(); }
            finally
            {
                _videoType?.Dispose();
                _audioType?.Dispose();
                _videoType = null;
                _audioType = null;
            }
        }
    }
}

public sealed record ClipInfo(int Width, int Height, double FrameRate, int AudioTracks, bool SeparateTracks = false)
{
    // With separate tracks Spezi stores the full mix first and again last (see Mp4AudioTracks).
    public string AudioText => AudioTracks switch
    {
        0 => "No audio",
        1 => "1 track",
        _ when SeparateTracks => $"{AudioTracks - 2} separate tracks",
        _ => $"{AudioTracks} tracks"
    };
}

public static class MediaInspector
{
    public static TimeSpan GetDuration(string path)
    {
        MfBootstrap.Ensure();
        IMFSourceReader? reader = null;
        try
        {
            reader = MediaFactory.MFCreateSourceReaderFromURL(path, null!);
            var value = reader.GetPresentationAttribute((int)SourceReaderIndex.MediaSource, PresentationDescriptionAttributeKeys.Duration);
            if (value.Value is long ticks)
                return TimeSpan.FromTicks(ticks);
            if (value.Value is ulong uticks)
                return TimeSpan.FromTicks((long)uticks);
            return TimeSpan.Zero;
        }
        catch
        {
            return TimeSpan.Zero;
        }
        finally
        {
            reader?.Dispose();
        }
    }

    public static bool TryReadThumbnail(string path, out byte[] pixels, out int width, out int height)
    {
        pixels = [];
        width = 0;
        height = 0;
        MfBootstrap.Ensure();
        IMFSourceReader? reader = null;
        try
        {
            using var attributes = MediaFactory.MFCreateAttributes(1);
            attributes.Set(SourceReaderAttributeKeys.EnableVideoProcessing, 1u);
            reader = MediaFactory.MFCreateSourceReaderFromURL(path, attributes);
            using var type = MediaFactory.MFCreateMediaType();
            type.Set(MediaTypeAttributeKeys.MajorType, MediaTypeGuids.Video);
            type.Set(MediaTypeAttributeKeys.Subtype, MfGuids.Rgb32);
            reader.SetCurrentMediaType((int)SourceReaderIndex.FirstVideoStream, type);
            using var current = reader.GetCurrentMediaType((int)SourceReaderIndex.FirstVideoStream);
            MediaFactory.MFGetAttributeSize(current, MediaTypeAttributeKeys.FrameSize, out var w, out var h);
            width = (int)w;
            height = (int)h;
            var stride = checked(width * 4);
            try
            {
                if (current.GetUInt32(MfGuids.DefaultStride, out var storedStride).Success)
                    stride = unchecked((int)storedStride);
            }
            catch (SharpGen.Runtime.SharpGenException) { /* RGB32 defaults to width * 4 */ }
            try { reader.SetCurrentPosition(1_000_000_0); } catch { /* short files stay at the start */ }
            IMFSample? frame = null;
            for (var attempt = 0; attempt < 12 && frame == null; attempt++)
            {
                frame = reader.ReadSample((int)SourceReaderIndex.FirstVideoStream, SourceReaderControlFlag.None, out _, out var flags, out _);
                if (flags.HasFlag(SourceReaderFlag.Error) || flags.HasFlag(SourceReaderFlag.EndOfStream))
                {
                    frame?.Dispose();
                    return false;
                }
            }
            using var sample = frame;
            if (sample == null)
                return false;
            using var buffer = sample.ConvertToContiguousBuffer();
            var rowBytes = checked(width * 4);
            var allocatedHeight = checked((height + 63) & ~63);
            var bytes = H264Encoder.ReadBuffer(buffer, checked(Math.Max(rowBytes, Math.Abs(stride)) * allocatedHeight));
            if (bytes.Length < checked(Math.Abs(stride) * height))
                return false;
            pixels = new byte[checked(rowBytes * height)];
            for (var row = 0; row < height; row++)
            {
                var sourceRow = stride < 0 ? height - 1 - row : row;
                Buffer.BlockCopy(bytes, sourceRow * Math.Abs(stride), pixels, row * rowBytes, rowBytes);
            }
            // MFVideoFormat_RGB32's fourth byte is padding, not an alpha channel.
            // WPF's BGRA thumbnails must be opaque.
            for (var i = 3; i < pixels.Length; i += 4)
                pixels[i] = 255;
            return pixels.Length >= width * height * 4 && width > 0 && height > 0;
        }
        catch (Exception ex)
        {
            AppLog.Error("Thumbnail extraction failed for " + path, ex);
            return false;
        }
        finally
        {
            reader?.Dispose();
        }
    }

    // Picture size, frame rate and number of audio tracks; zeros when the file cannot be read.
    public static ClipInfo Describe(string path)
    {
        MfBootstrap.Ensure();
        IMFSourceReader? reader = null;
        try
        {
            reader = MediaFactory.MFCreateSourceReaderFromURL(path, null!);
            var audio = Mp4AudioTracks.ReaderIndexes(reader).Count;
            using var video = reader.GetNativeMediaType((int)SourceReaderIndex.FirstVideoStream, 0);
            MediaFactory.MFGetAttributeSize(video, MediaTypeAttributeKeys.FrameSize, out var width, out var height);
            MediaFactory.MFGetAttributeRatio(video, MediaTypeAttributeKeys.FrameRate, out var numerator, out var denominator);
            return new ClipInfo((int)width, (int)height, denominator > 0 ? numerator / (double)denominator : 0, audio, audio >= 4 && Mp4AudioTracks.Inspect(path).MixTwice);
        }
        catch (SharpGen.Runtime.SharpGenException) { return new ClipInfo(0, 0, 0, 0); }
        finally { reader?.Dispose(); }
    }

    public static (bool HasVideo, bool HasAudio, TimeSpan Duration) Probe(string path)
    {
        MfBootstrap.Ensure();
        var attributes = MediaFactory.MFCreateAttributes(1);
        attributes.Set(SinkWriterAttributeKeys.ReadwriteDisableConverters, 1u);
        var reader = MediaFactory.MFCreateSourceReaderFromURL(path, attributes);
        attributes.Dispose();
        try
        {
            var hasVideo = false;
            var hasAudio = false;
            long end = 0;
            for (var i = 0; i < 2000; i++)
            {
                IMFSample? sample;
                SourceReaderFlag flags;
                int stream;
                long timestamp;
                try
                {
                    sample = reader.ReadSample((int)SourceReaderIndex.AnyStream, SourceReaderControlFlag.None, out stream, out flags, out timestamp);
                }
                catch
                {
                    break;
                }

                if (flags.HasFlag(SourceReaderFlag.EndOfStream) && sample == null)
                    break;
                if (sample == null)
                    continue;
                try
                {
                    var type = reader.GetCurrentMediaType(stream);
                    type.GetGUID(MediaTypeAttributeKeys.MajorType, out var major);
                    if (major == MediaTypeGuids.Video) hasVideo = true;
                    if (major == MediaTypeGuids.Audio) hasAudio = true;
                    type.Dispose();
                }
                catch { /* ignore stream type */ }
                long duration = 0;
                try { duration = sample.SampleDuration; } catch { duration = 0; }
                end = Math.Max(end, timestamp + duration);
                sample.Dispose();
            }
            return (hasVideo, hasAudio, TimeSpan.FromTicks(end));
        }
        finally
        {
            reader.Dispose();
        }
    }
}

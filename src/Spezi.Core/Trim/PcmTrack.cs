using System.Runtime.InteropServices;
using Spezi.Core.Recording;
using Vortice.MediaFoundation;

namespace Spezi.Core.Trim;

// Decodes one audio track to 48 kHz stereo with an exact position; gaps in the file become silence.
public sealed class PcmTrack : IDisposable
{
    public const int Rate = AacEncoder.SampleRate;
    readonly IMFSourceReader _reader;
    readonly int _stream;
    readonly int _channels;
    readonly int _rate;
    byte[] _block = [];
    int _offset;            // frames of the block already used
    long _blockAt;          // position of the block's first frame
    bool _exact = true;
    double _phase;
    short _lastLeft, _lastRight;

    public long Position { get; private set; }
    public bool Ended { get; private set; }

    public PcmTrack(string path, int ordinal)
    {
        MfBootstrap.Ensure();
        _reader = MediaFactory.MFCreateSourceReaderFromURL(path, null!);
        try
        {
            _reader.SetStreamSelection((int)SourceReaderIndex.AllStreams, false);
            _stream = Mp4AudioTracks.ReaderIndexes(_reader)[ordinal];
            _reader.SetStreamSelection(_stream, true);
            (_rate, _channels) = SelectFormat();
        }
        catch { _reader.Dispose(); throw; }
    }

    // Windows converts to the wanted format where it can; otherwise the native rate and channels are used.
    (int Rate, int Channels) SelectFormat()
    {
        foreach (var convert in new[] { true, false })
        {
            using var type = MediaFactory.MFCreateMediaType();
            type.Set(MediaTypeAttributeKeys.MajorType, MediaTypeGuids.Audio);
            type.Set(MediaTypeAttributeKeys.Subtype, AudioFormatGuids.Pcm);
            type.Set(MediaTypeAttributeKeys.AudioBitsPerSample, 16u);
            if (convert)
            {
                type.Set(MediaTypeAttributeKeys.AudioSamplesPerSecond, (uint)Rate);
                type.Set(MediaTypeAttributeKeys.AudioNumChannels, 2u);
                type.Set(MediaTypeAttributeKeys.AudioBlockAlignment, 4u);
                type.Set(MediaTypeAttributeKeys.AudioAvgBytesPerSecond, (uint)(Rate * 4));
            }
            try { _reader.SetCurrentMediaType(_stream, type); }
            catch (SharpGen.Runtime.SharpGenException) when (convert) { continue; }
            break;
        }
        using var current = _reader.GetCurrentMediaType(_stream);
        current.GetUInt32(MediaTypeAttributeKeys.AudioSamplesPerSecond, out var rate).CheckError();
        current.GetUInt32(MediaTypeAttributeKeys.AudioNumChannels, out var channels).CheckError();
        return ((int)rate, (int)channels);
    }

    public static long Frames(long ticks) => (long)Math.Round(ticks * (double)Rate / TimeSpan.TicksPerSecond);

    public void Seek(long ticks)
    {
        ticks = Math.Max(0, ticks);
        // A little earlier: the first AAC blocks after a jump decode without their predecessor.
        _reader.SetCurrentPosition(Math.Max(0, ticks - TimeSpan.TicksPerSecond / 10));
        _block = [];
        _offset = 0;
        _exact = true;
        Ended = false;
        Position = Frames(ticks);
    }

    // Fills the whole span (interleaved stereo); silence after the end of the track.
    public void Read(Span<short> target)
    {
        var done = 0;
        var frames = target.Length / 2;
        while (done < frames)
        {
            var available = _block.Length / 4 - _offset;
            if (available <= 0)
            {
                if (Ended || !NextBlock())
                {
                    target[(done * 2)..(frames * 2)].Clear();
                    Position += frames - done;
                    return;
                }
                continue;
            }
            var ahead = _blockAt + _offset - Position;
            if (ahead > (_exact ? 0 : Rate / 200))
            {
                var silence = (int)Math.Min(ahead, frames - done);
                target.Slice(done * 2, silence * 2).Clear();
                done += silence;
                Position += silence;
                continue;
            }
            if (ahead < (_exact ? 0 : -Rate / 200)) { _offset += (int)Math.Min(-ahead, available); continue; }
            _exact = false;
            var count = Math.Min(available, frames - done);
            MemoryMarshal.Cast<byte, short>(_block.AsSpan(_offset * 4, count * 4)).CopyTo(target[(done * 2)..]);
            _offset += count;
            done += count;
            Position += count;
        }
    }

    bool NextBlock()
    {
        while (true)
        {
            using var sample = _reader.ReadSample(_stream, SourceReaderControlFlag.None, out _, out var flags, out var timestamp);
            if (sample != null)
            {
                using var buffer = sample.ConvertToContiguousBuffer();
                _block = Convert(H264Encoder.ReadBuffer(buffer));
                _blockAt = Frames(timestamp);
                _offset = 0;
                if (_block.Length > 0) return true;
            }
            if (flags.HasFlag(SourceReaderFlag.EndOfStream) || flags.HasFlag(SourceReaderFlag.Error)) { Ended = true; return false; }
        }
    }

    byte[] Convert(byte[] data)
    {
        if (_rate == Rate && _channels == 2) return data;
        var input = MemoryMarshal.Cast<byte, short>(data);
        var count = input.Length / _channels;
        if (_rate == Rate)
        {
            var same = new byte[count * 4];
            var output = MemoryMarshal.Cast<byte, short>(same.AsSpan());
            for (var i = 0; i < count; i++) (output[i * 2], output[i * 2 + 1]) = (input[i * _channels], input[i * _channels + Math.Min(1, _channels - 1)]);
            return same;
        }
        // Linear interpolation, continued across blocks.
        var step = _rate / (double)Rate;
        var result = new List<short>((int)(count / step) * 2 + 4);
        for (; _phase < count; _phase += step)
        {
            var at = (int)_phase;
            var part = _phase - at;
            var (left0, right0) = at == 0 ? (_lastLeft, _lastRight) : (input[(at - 1) * _channels], input[(at - 1) * _channels + Math.Min(1, _channels - 1)]);
            var (left1, right1) = (input[at * _channels], input[at * _channels + Math.Min(1, _channels - 1)]);
            result.Add((short)(left0 + (left1 - left0) * part));
            result.Add((short)(right0 + (right1 - right0) * part));
        }
        _phase -= count;
        if (count > 0) (_lastLeft, _lastRight) = (input[(count - 1) * _channels], input[(count - 1) * _channels + Math.Min(1, _channels - 1)]);
        return MemoryMarshal.AsBytes(CollectionsMarshal.AsSpan(result)).ToArray();
    }

    // Loudest sample (0..1) in each of `buckets` equal parts of the clip.
    public static float[] Peaks(string path, int ordinal, long duration, int buckets, CancellationToken cancel)
    {
        using var track = new PcmTrack(path, ordinal);
        var peaks = new float[buckets];
        var total = Math.Max(1, Frames(duration));
        var block = new short[4096 * 2];
        while (track.Position < total && !track.Ended)
        {
            cancel.ThrowIfCancellationRequested();
            var at = track.Position;
            track.Read(block);
            for (var i = 0; i < block.Length; i += 2)
            {
                var bucket = (int)((at + i / 2) * buckets / total);
                if (bucket >= buckets) break;
                var peak = Math.Max(Math.Abs((int)block[i]), Math.Abs((int)block[i + 1])) / 32768f;
                if (peak > peaks[bucket]) peaks[bucket] = peak;
            }
        }
        return peaks;
    }

    public void Dispose() => _reader.Dispose();
}

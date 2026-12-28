using Spezi.Core.Recording;
using Vortice.MediaFoundation;

namespace Spezi.Core.Trim;

// Decodes the picture of a clip for the preview and draws it straight at the size it is shown in.
public sealed class FrameReader : IDisposable
{
    const int Stream = (int)SourceReaderIndex.FirstVideoStream;
    readonly IMFSourceReader _reader;
    readonly bool _planar;
    int _stride;
    byte[] _data = [];

    public int Width { get; }
    public int Height { get; }
    public long FrameLength { get; }
    public long Time { get; private set; } = -1;
    public bool Ended { get; private set; }

    public FrameReader(string path)
    {
        MfBootstrap.Ensure();
        using var attributes = MediaFactory.MFCreateAttributes(1);
        attributes.Set(SourceReaderAttributeKeys.EnableVideoProcessing, 1u);
        _reader = MediaFactory.MFCreateSourceReaderFromURL(path, attributes);
        try
        {
            _reader.SetStreamSelection((int)SourceReaderIndex.AllStreams, false);
            _reader.SetStreamSelection(Stream, true);
            using (var native = _reader.GetNativeMediaType(Stream, 0))
            {
                MediaFactory.MFGetAttributeSize(native, MediaTypeAttributeKeys.FrameSize, out var width, out var height);
                (Width, Height) = ((int)width, (int)height);
                double rate = 60;
                try { MediaFactory.MFGetAttributeRatio(native, MediaTypeAttributeKeys.FrameRate, out var n, out var d); if (n > 0 && d > 0) rate = n / (double)d; }
                catch (SharpGen.Runtime.SharpGenException) { /* variable frame rate */ }
                FrameLength = (long)(TimeSpan.TicksPerSecond / Math.Clamp(rate, 1, 240));
            }
            if (Width <= 0 || Height <= 0) throw new InvalidOperationException("The clip has no readable video.");
            // The decoder's own format saves a conversion of the full picture.
            _planar = Select(MfGuids.Nv12);
            if (!_planar && !Select(MfGuids.Rgb32)) throw new InvalidOperationException("Windows has no decoder for this video.");
            ReadStride();
        }
        catch { _reader.Dispose(); throw; }
    }

    bool Select(Guid format)
    {
        using var type = MediaFactory.MFCreateMediaType();
        type.Set(MediaTypeAttributeKeys.MajorType, MediaTypeGuids.Video);
        type.Set(MediaTypeAttributeKeys.Subtype, format);
        try { _reader.SetCurrentMediaType(Stream, type); return true; }
        catch (SharpGen.Runtime.SharpGenException) { return false; }
    }

    void ReadStride()
    {
        using var type = _reader.GetCurrentMediaType(Stream);
        MediaFactory.MFGetAttributeSize(type, MediaTypeAttributeKeys.FrameSize, out var width, out _);
        _stride = (int)width * (_planar ? 1 : 4);
        try { if (type.GetUInt32(MfGuids.DefaultStride, out var stored).Success && stored != 0) _stride = unchecked((int)stored); }
        catch (SharpGen.Runtime.SharpGenException) { /* rows follow each other */ }
    }

    // Afterwards the next picture is the keyframe at or before the time.
    public void Seek(long time)
    {
        _reader.SetCurrentPosition(Math.Max(0, time));
        Time = -1;
        Ended = false;
    }

    // Moves on by one picture. Only a picture that is shown is worth copying out of the decoder.
    public bool Next(Func<long, bool> wanted)
    {
        while (!Ended)
        {
            using var sample = _reader.ReadSample(Stream, SourceReaderControlFlag.None, out _, out var flags, out var time);
            if (flags.HasFlag(SourceReaderFlag.Error)) throw new InvalidOperationException("The clip could not be fully read.");
            if (flags.HasFlag(SourceReaderFlag.CurrentMediaTypeChanged)) ReadStride();
            if (flags.HasFlag(SourceReaderFlag.EndOfStream)) Ended = true;
            if (sample == null) continue;
            Time = time;
            if (!wanted(time)) return true;
            using var buffer = sample.ConvertToContiguousBuffer();
            _data = H264Encoder.ReadBuffer(buffer, 128 * 1024 * 1024);
            return true;
        }
        return false;
    }

    public (int Width, int Height) Fit(double maxWidth, double maxHeight)
    {
        var scale = Math.Min(1, Math.Min(maxWidth / Width, maxHeight / Height));
        return (Math.Max(2, (int)(Width * scale)), Math.Max(2, (int)(Height * scale)));
    }

    // The picture last read, as BGRA with bilinear scaling (two source rows and columns per point).
    public unsafe bool Draw(byte[] target, int width, int height)
    {
        var stride = Math.Abs(_stride);
        if (stride == 0 || _data.Length < (long)stride * Height || target.Length < width * height * 4) return false;
        // The decoder pads the picture, usually to a multiple of 16 rows; the color part starts after the padding.
        var rows = _planar ? _data.Length * 2 / 3 / stride : Height;
        if (_planar && (rows < Height || _data.Length < stride * rows + stride * (Height / 2))) return false;
        var columns = new int[width];
        var parts = new int[width];
        for (var x = 0; x < width; x++)
        {
            var at = Math.Clamp((x + 0.5) * Width / width - 0.5, 0, Width - 1);
            columns[x] = (int)at;
            parts[x] = (int)((at - (int)at) * 256);
        }
        Parallel.For(0, height, new ParallelOptions { MaxDegreeOfParallelism = 4 }, y =>
        {
            var at = Math.Clamp((y + 0.5) * Height / height - 0.5, 0, Height - 1);
            int row = (int)at, below = Math.Min(row + 1, Height - 1), v = (int)((at - row) * 256);
            fixed (byte* data = _data, output = &target[y * width * 4])
            {
                if (_planar)
                {
                    byte* a = data + row * stride, b = data + below * stride, chroma = data + stride * rows + row / 2 * stride;
                    for (var x = 0; x < width; x++)
                    {
                        int c = columns[x], n = Math.Min(c + 1, Width - 1), h = parts[x];
                        var luma = ((a[c] * (256 - h) + a[n] * h) * (256 - v) + (b[c] * (256 - h) + b[n] * h) * v) >> 16;
                        int light = (luma - 16) * 76309, blue = chroma[c & ~1] - 128, red = chroma[c | 1] - 128;
                        output[x * 4] = Byte(light + 138438 * blue);
                        output[x * 4 + 1] = Byte(light - 13975 * blue - 34925 * red);
                        output[x * 4 + 2] = Byte(light + 117489 * red);
                        output[x * 4 + 3] = 255;
                    }
                }
                else
                {
                    byte* a = data + (_stride < 0 ? Height - 1 - row : row) * stride;
                    for (var x = 0; x < width; x++) *(uint*)(output + x * 4) = *(uint*)(a + columns[x] * 4) | 0xFF000000;
                }
            }
        });
        return true;
    }

    static byte Byte(int value) => (byte)Math.Clamp((value + 32768) >> 16, 0, 255);

    public void Dispose() => _reader.Dispose();
}

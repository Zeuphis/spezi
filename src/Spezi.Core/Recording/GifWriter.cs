namespace Spezi.Core.Recording;

// Minimal animated GIF89a writer: one local 256-color palette per frame, LZW compressed,
// endless loop. Frames arrive already quantized (palette + indexed pixels), so this class
// does no color work and keeps only one frame in memory.
public sealed class GifWriter : IDisposable
{
    readonly Stream _stream;
    readonly int _width;
    readonly int _height;
    bool _finished;

    public GifWriter(Stream stream, int width, int height)
    {
        if (width is <= 0 or > 65535 || height is <= 0 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(width));
        _stream = stream;
        _width = width;
        _height = height;
        Span<byte> header = stackalloc byte[13];
        "GIF89a"u8.CopyTo(header);
        WriteUInt16(header[6..], width);
        WriteUInt16(header[8..], height);
        header[10] = 0x70; // no global color table, 8-bit color resolution
        header[11] = 0;
        header[12] = 0;
        _stream.Write(header);
        // NETSCAPE2.0 application extension: loop forever.
        _stream.Write([0x21, 0xFF, 0x0B, .."NETSCAPE2.0"u8, 0x03, 0x01, 0x00, 0x00, 0x00]);
    }

    // palette: up to 256 RGB triples (r, g, b); indices: width * height palette indices.
    public void AddFrame(ReadOnlySpan<byte> palette, ReadOnlySpan<byte> indices, int delayCentiseconds)
    {
        if (_finished) throw new InvalidOperationException("The GIF is already finished.");
        if (indices.Length != _width * _height) throw new ArgumentException("Frame size does not match.", nameof(indices));
        if (palette.Length is 0 or > 768 || palette.Length % 3 != 0) throw new ArgumentException("Invalid palette.", nameof(palette));
        var delay = Math.Clamp(delayCentiseconds, 2, 65535);
        // Graphic control extension: disposal "do not dispose", no transparency.
        _stream.Write([0x21, 0xF9, 0x04, 0x04, (byte)delay, (byte)(delay >> 8), 0x00, 0x00]);
        Span<byte> descriptor = stackalloc byte[10];
        descriptor[0] = 0x2C;
        WriteUInt16(descriptor[1..], 0);
        WriteUInt16(descriptor[3..], 0);
        WriteUInt16(descriptor[5..], _width);
        WriteUInt16(descriptor[7..], _height);
        descriptor[9] = 0x87; // local color table with 256 entries
        _stream.Write(descriptor);
        Span<byte> table = stackalloc byte[768];
        table.Clear();
        palette.CopyTo(table);
        _stream.Write(table);
        _stream.WriteByte(8); // LZW minimum code size
        Compress(indices);
    }

    public void Finish()
    {
        if (_finished) return;
        _finished = true;
        _stream.WriteByte(0x3B);
        _stream.Flush();
    }

    public void Dispose() => Finish();

    static void WriteUInt16(Span<byte> target, int value)
    {
        target[0] = (byte)value;
        target[1] = (byte)(value >> 8);
    }

    // Standard GIF LZW: 8-bit symbols, codes grow from 9 to 12 bits, clear when the table is full.
    void Compress(ReadOnlySpan<byte> pixels)
    {
        const int clear = 256, end = 257, maxCodes = 4096;
        var table = new Dictionary<int, int>(maxCodes);
        var block = new byte[255];
        var blockLength = 0;
        var bitBuffer = 0;
        var bitCount = 0;
        var codeSize = 9;
        var next = 258;

        void Emit(int code)
        {
            bitBuffer |= code << bitCount;
            bitCount += codeSize;
            while (bitCount >= 8)
            {
                block[blockLength++] = (byte)bitBuffer;
                bitBuffer >>= 8;
                bitCount -= 8;
                if (blockLength == 255) FlushBlock();
            }
        }

        void FlushBlock()
        {
            if (blockLength == 0) return;
            _stream.WriteByte((byte)blockLength);
            _stream.Write(block, 0, blockLength);
            blockLength = 0;
        }

        Emit(clear);
        var prefix = (int)pixels[0];
        for (var i = 1; i < pixels.Length; i++)
        {
            var symbol = pixels[i];
            var key = (prefix << 8) | symbol;
            if (table.TryGetValue(key, out var code))
            {
                prefix = code;
                continue;
            }
            Emit(prefix);
            if (next < maxCodes)
            {
                table[key] = next++;
                if (next > (1 << codeSize) && codeSize < 12) codeSize++;
            }
            else
            {
                Emit(clear);
                table.Clear();
                next = 258;
                codeSize = 9;
            }
            prefix = symbol;
        }
        Emit(prefix);
        Emit(end);
        if (bitCount > 0)
        {
            block[blockLength++] = (byte)bitBuffer;
            if (blockLength == 255) FlushBlock();
        }
        FlushBlock();
        _stream.WriteByte(0); // block terminator
    }
}

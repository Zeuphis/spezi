using System.Buffers.Binary;
using System.Text;
using Vortice.MediaFoundation;

namespace Spezi.Core.Recording;

// Makes the full mix the track that every player picks by default. Most players and editors take the
// first (or the enabled) audio track, but Windows' own players always take the last one in the file.
internal static class Mp4AudioTracks
{
    const byte EnabledInMovie = 3;
    const byte InMovieOnly = 2;

    // Reader indexes of all audio streams in file order: the full mix comes first.
    // Spezi always writes the video track first. Where the reader lists it tells the direction:
    // Windows normally lists MP4 tracks from last to first, and its stream IDs follow the listing.
    public static List<int> ReaderIndexes(IMFSourceReader reader)
    {
        var audio = new List<int>();
        var video = -1;
        for (var index = 0; index < SegmentedSession.MaxStreams; index++)
        {
            IMFMediaType native;
            try { native = reader.GetNativeMediaType(index, 0); }
            catch { break; }
            using (native)
            {
                native.GetGUID(MediaTypeAttributeKeys.MajorType, out var major);
                if (major == MediaTypeGuids.Audio) audio.Add(index);
                else if (major == MediaTypeGuids.Video && video < 0) video = index;
            }
        }
        if (audio.Count > 1 && video > audio[0]) audio.Reverse();
        return audio;
    }

    // Only the first audio track is enabled, all form one alternate group, and a second entry for the
    // full mix is added at the end for Windows players. That entry points to the same audio data, so
    // the file grows only by the size of its index. Files with a single audio track stay untouched.
    public static void PublishMix(string path)
    {
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
            var moov = Boxes(file, 0, file.Length).FirstOrDefault(b => b.Type == "moov");
            if (moov.Type == null) return;
            var tracks = AudioTracks(file, moov);
            if (tracks.Count < 2) return;
            for (var i = 0; i < tracks.Count; i++)
                Write(file, tracks[i].Trak.Start - 8, Describe(Read(file, tracks[i].Trak.Start - 8, tracks[i].HeaderAt + HeaderBytes), tracks[i].HeaderAt, i == 0, null));

            // The index is the last box in files from the Media Foundation writer; growing it moves no media data.
            var header = Boxes(file, moov.Start, moov.End).FirstOrDefault(b => b.Type == "mvhd");
            if (moov.End != file.Length || header.Type == null || Read(file, moov.Start - 4, 4) is not [(byte)'m', ..])
            {
                AppLog.Info("The full mix could not be added as the last track: unexpected file layout.");
                return;
            }
            var size = BinaryPrimitives.ReadUInt32BigEndian(Read(file, moov.Start - 8, 4));
            var (mix, mixHeader) = tracks[0];
            var copy = Read(file, mix.Start - 8, (int)(mix.End - mix.Start + 8));
            if (size <= 1 || BinaryPrimitives.ReadUInt32BigEndian(copy) != copy.Length) return;
            var nextId = BinaryPrimitives.ReadUInt32BigEndian(Read(file, header.End - 4, 4));
            Write(file, file.Length, Describe(copy, mixHeader, false, nextId));
            file.Flush(true);
            // Until this size is written the added bytes are not part of the index, so the file is valid at every step.
            Write(file, header.End - 4, BigEndian(nextId + 1));
            Write(file, moov.Start - 8, BigEndian(size + (uint)copy.Length));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The video itself is complete; only the default-track hints are missing.
            AppLog.Error("The default audio track could not be marked.", ex);
        }
    }

    const int HeaderBytes = 48;

    // Sets flags, alternate group and optionally the ID in a track header ("tkhd" content at headerAt).
    static byte[] Describe(byte[] trak, int headerAt, bool enabled, uint? id)
    {
        var header = trak.AsSpan(headerAt);
        var wide = header[0] == 1;
        header[3] = enabled ? EnabledInMovie : InMovieOnly;
        if (id is { } value) BinaryPrimitives.WriteUInt32BigEndian(header[(wide ? 20 : 12)..], value);
        BinaryPrimitives.WriteUInt16BigEndian(header[(wide ? 46 : 34)..], 1);
        return trak;
    }

    // HeaderAt is the offset of the "tkhd" content from the start of the trak box.
    static List<((string Type, long Start, long End) Trak, int HeaderAt)> AudioTracks(FileStream file, (string Type, long Start, long End) moov)
    {
        var result = new List<((string, long, long), int)>();
        foreach (var trak in Boxes(file, moov.Start, moov.End).Where(b => b.Type == "trak"))
        {
            var children = Boxes(file, trak.Start, trak.End);
            var header = children.FirstOrDefault(b => b.Type == "tkhd");
            var media = children.FirstOrDefault(b => b.Type == "mdia");
            var handler = media.Type == null ? default : Boxes(file, media.Start, media.End).FirstOrDefault(b => b.Type == "hdlr");
            if (header.Type == null || handler.Type == null) continue;
            if (Encoding.ASCII.GetString(Read(file, handler.Start + 8, 4)) == "soun")
                result.Add((trak, (int)(header.Start - trak.Start + 8)));
        }
        return result;
    }

    static void Write(FileStream file, long position, byte[] bytes)
    {
        file.Position = position;
        file.Write(bytes);
    }

    static byte[] BigEndian(uint value)
    {
        var bytes = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(bytes, value);
        return bytes;
    }

    static List<(string Type, long Start, long End)> Boxes(FileStream file, long start, long end)
    {
        var boxes = new List<(string, long, long)>();
        while (start + 8 <= end)
        {
            var head = Read(file, start, 8);
            long size = BinaryPrimitives.ReadUInt32BigEndian(head);
            var headerSize = 8;
            if (size == 1)
            {
                size = BinaryPrimitives.ReadInt64BigEndian(Read(file, start + 8, 8));
                headerSize = 16;
            }
            else if (size == 0) size = end - start;
            if (size < headerSize || start + size > end) break;
            boxes.Add((Encoding.ASCII.GetString(head, 4, 4), start + headerSize, start + size));
            start += size;
        }
        return boxes;
    }

    static byte[] Read(FileStream file, long position, int count)
    {
        var bytes = new byte[count];
        file.Position = position;
        file.ReadExactly(bytes);
        return bytes;
    }
}

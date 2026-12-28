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
    // the file grows only by the size of its index. Names appear in editors such as Premiere or VLC.
    // Called on finished work files before they get their final name.
    public static void PublishMix(string path, IReadOnlyList<string?>? names = null, bool addMixCopy = true)
    {
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
            var moov = Boxes(file, 0, file.Length).FirstOrDefault(b => b.Type == "moov");
            if (moov.Type == null) return;
            var tracks = AudioTracks(file, moov);
            if (tracks.Count == 0 || (tracks.Count == 1 && names is not { Count: 1 })) return;
            if (tracks.Count > 1)
                for (var i = 0; i < tracks.Count; i++)
                    Write(file, tracks[i].Trak.Start - 8, Describe(Read(file, tracks[i].Trak.Start - 8, tracks[i].HeaderAt + HeaderBytes), tracks[i].HeaderAt, i == 0, null));

            // The index is the last box in files from the Media Foundation writer; growing it moves no media data.
            var header = Boxes(file, moov.Start, moov.End).FirstOrDefault(b => b.Type == "mvhd");
            if (moov.End != file.Length || header.Type == null || Read(file, moov.Start - 4, 4) is not [(byte)'m', ..])
            {
                AppLog.Info("The full mix could not be added as the last track: unexpected file layout.");
                return;
            }
            var nextId = BinaryPrimitives.ReadUInt32BigEndian(Read(file, header.End - 4, 4));
            using var index = new MemoryStream();
            index.Write(new byte[4]);
            index.Write("moov"u8);
            foreach (var box in Boxes(file, moov.Start, moov.End))
            {
                var bytes = Read(file, box.Start - 8, (int)(box.End - box.Start + 8));
                if (box.Type == "mvhd" && addMixCopy && tracks.Count > 1) BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(bytes.Length - 4), nextId + 1);
                index.Write(Named(file, box, bytes, tracks.FindIndex(t => t.Trak.Start == box.Start), names));
            }
            if (addMixCopy && tracks.Count > 1)
            {
                var (mix, mixHeader) = tracks[0];
                var copy = Read(file, mix.Start - 8, (int)(mix.End - mix.Start + 8));
                index.Write(Named(file, mix, Describe(copy, mixHeader, false, nextId), 0, names));
            }
            var result = index.ToArray();
            BinaryPrimitives.WriteUInt32BigEndian(result, (uint)result.Length);
            Write(file, moov.Start - 8, result);
            file.Flush(true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The video itself is complete; only the default-track hints are missing.
            AppLog.Error("The default audio track could not be marked.", ex);
        }
    }

    // Adds a user data box with the track name at the end of a track box.
    static byte[] Named(FileStream file, (string Type, long Start, long End) box, byte[] bytes, int track, IReadOnlyList<string?>? names)
    {
        if (track < 0 || names == null || track >= names.Count || names[track] is not { Length: > 0 } name) return bytes;
        if (BinaryPrimitives.ReadUInt32BigEndian(bytes) != bytes.Length || Boxes(file, box.Start, box.End).Any(b => b.Type == "udta")) return bytes;
        var text = Encoding.UTF8.GetBytes(name);
        var result = new byte[bytes.Length + 16 + text.Length];
        bytes.CopyTo(result, 0);
        var at = bytes.Length;
        BinaryPrimitives.WriteUInt32BigEndian(result.AsSpan(at), (uint)(16 + text.Length));
        "udta"u8.CopyTo(result.AsSpan(at + 4));
        BinaryPrimitives.WriteUInt32BigEndian(result.AsSpan(at + 8), (uint)(8 + text.Length));
        "name"u8.CopyTo(result.AsSpan(at + 12));
        text.CopyTo(result.AsSpan(at + 16));
        BinaryPrimitives.WriteUInt32BigEndian(result, (uint)result.Length);
        return result;
    }

    // Names of all audio tracks in file order, and whether the last one is the second entry of the full
    // mix, which only files with separate tracks from Spezi have. Empty for files that are not MP4.
    public static (List<string?> Names, bool MixTwice) Inspect(string path)
    {
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var moov = Boxes(file, 0, file.Length).FirstOrDefault(b => b.Type == "moov");
            if (moov.Type == null) return ([], false);
            var tracks = AudioTracks(file, moov);
            var names = tracks.Select(track =>
            {
                var data = Child(file, track.Trak, "udta");
                var name = data.Type == null ? default : Child(file, data, "name");
                return name.Type == null || name.End - name.Start is <= 0 or > 200 ? null : Encoding.UTF8.GetString(Read(file, name.Start, (int)(name.End - name.Start)));
            }).ToList();
            return (names, tracks.Count >= 3 && FirstChunk(file, tracks[0].Trak) is { } first && first == FirstChunk(file, tracks[^1].Trak));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return ([], false); }
    }

    static (string Type, long Start, long End) Child(FileStream file, (string Type, long Start, long End) box, string type) =>
        Boxes(file, box.Start, box.End).FirstOrDefault(b => b.Type == type);

    static long? FirstChunk(FileStream file, (string Type, long Start, long End) trak)
    {
        var box = trak;
        foreach (var type in new[] { "mdia", "minf", "stbl" })
            if ((box = Child(file, box, type)).Type == null) return null;
        var offsets = Boxes(file, box.Start, box.End).FirstOrDefault(b => b.Type is "stco" or "co64");
        if (offsets.Type == null || offsets.End - offsets.Start < 16) return null;
        return offsets.Type == "stco" ? BinaryPrimitives.ReadUInt32BigEndian(Read(file, offsets.Start + 8, 4)) : BinaryPrimitives.ReadInt64BigEndian(Read(file, offsets.Start + 8, 8));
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

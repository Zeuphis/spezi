using System.Buffers.Binary;
using System.Text;
using Vortice.MediaFoundation;

namespace Spezi.Core.Recording;

// Keeps the full mix the track that players pick by default. The Media Foundation MP4 writer marks
// every audio track as enabled, and its reader lists tracks in reverse file order.
internal static class Mp4AudioTracks
{
    const uint EnabledInMovie = 3;
    const uint InMovieOnly = 2;

    // Reader indexes of all audio streams in file order (by MP4 track ID): the full mix comes first.
    public static List<int> ReaderIndexes(IMFSourceReader reader)
    {
        var audio = new List<int>();
        for (var index = 0; index < SegmentedSession.MaxStreams; index++)
        {
            IMFMediaType native;
            try { native = reader.GetNativeMediaType(index, 0); }
            catch { break; }
            using (native)
            {
                native.GetGUID(MediaTypeAttributeKeys.MajorType, out var major);
                if (major == MediaTypeGuids.Audio) audio.Add(index);
            }
        }
        if (audio.Count < 2) return audio;
        try
        {
            using var source = new IMFMediaSource(reader.GetServiceForStream(SourceReaderIndex.MediaSource, Guid.Empty, typeof(IMFMediaSource).GUID));
            using var presentation = source.CreatePresentationDescriptor();
            return audio.OrderBy(index =>
            {
                presentation.GetStreamDescriptorByIndex(index, out _, out var stream);
                using (stream) return stream.StreamIdentifier;
            }).ToList();
        }
        catch (Exception ex)
        {
            AppLog.Error("Audio track IDs could not be read; using reverse reader order.", ex);
            audio.Reverse();
            return audio;
        }
    }

    // Same convention as other multi-track writers: only the first audio track is enabled, and all
    // audio tracks form one alternate group. Only a few header bytes change; the media stays as it is.
    public static void MarkFirstAsDefault(string path)
    {
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
            var tracks = AudioTrackHeaders(file);
            if (tracks.Count < 2) return;
            for (var i = 0; i < tracks.Count; i++)
            {
                var (start, version) = tracks[i];
                // tkhd: version (1), flags (3), then times and IDs; the alternate group follows the layer.
                Span<byte> flags = stackalloc byte[4];
                BinaryPrimitives.WriteUInt32BigEndian(flags, (uint)version << 24 | (i == 0 ? EnabledInMovie : InMovieOnly));
                file.Position = start;
                file.Write(flags);
                file.Position = start + (version == 1 ? 46 : 34);
                file.Write([0, 1]);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or EndOfStreamException)
        {
            // The video itself is complete; only the default-track hint is missing.
            AppLog.Error("The default audio track could not be marked.", ex);
        }
    }

    static List<(long Start, byte Version)> AudioTrackHeaders(FileStream file)
    {
        var result = new List<(long, byte)>();
        foreach (var moov in Boxes(file, 0, file.Length).Where(b => b.Type == "moov"))
            foreach (var trak in Boxes(file, moov.Start, moov.End).Where(b => b.Type == "trak"))
            {
                var children = Boxes(file, trak.Start, trak.End);
                var header = children.FirstOrDefault(b => b.Type == "tkhd");
                var media = children.FirstOrDefault(b => b.Type == "mdia");
                var handler = media.Type == null ? default : Boxes(file, media.Start, media.End).FirstOrDefault(b => b.Type == "hdlr");
                if (header.Type == null || handler.Type == null) continue;
                if (Encoding.ASCII.GetString(Read(file, handler.Start + 8, 4)) != "soun") continue;
                result.Add((header.Start, Read(file, header.Start, 1)[0]));
            }
        return result;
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

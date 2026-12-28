using Spezi.Core.Recording;
using Vortice.MediaFoundation;

namespace Spezi.Core.Trim;

// One audio lane of the editor. Ordinal is the position among the audio tracks of the file.
public sealed record ClipTrack(int Ordinal, string Name);

public sealed record ClipTracks(ClipTrack[] Lanes, bool Separate, int FileTracks)
{
    // Clips with separate tracks show only the isolated ones; the full mix is rebuilt when saving.
    public static ClipTracks Read(string path)
    {
        MfBootstrap.Ensure();
        int count;
        using (var reader = MediaFactory.MFCreateSourceReaderFromURL(path, null!))
            count = Mp4AudioTracks.ReaderIndexes(reader).Count;
        var (names, mixTwice) = Mp4AudioTracks.Inspect(path);
        if (count >= 4 && names.Count == count && mixTwice)
        {
            // Clips from 1.6.0 have no names. Three isolated tracks can only be these; two are ambiguous.
            string[] known = count == 5 ? [AudioTrackLayout.Name(AudioTrackKind.Apps), AudioTrackLayout.Name(AudioTrackKind.VoiceChat), AudioTrackLayout.Name(AudioTrackKind.Microphone)] : [];
            return new([.. Enumerable.Range(1, count - 2).Select(i => new ClipTrack(i, names[i] ?? (known.Length >= i ? known[i - 1] : $"Track {i}")))], true, count);
        }
        return new([.. Enumerable.Range(0, count).Select(i => new ClipTrack(i, names.Count == count && names[i] is { } name ? name : count == 1 ? "Audio" : $"Audio {i + 1}"))], false, count);
    }
}

namespace Spezi.Core.Recording;

internal enum AudioTrackKind { Mix, Apps, VoiceChat, Microphone }

// Which audio tracks a video gets. Track 0 is always the complete mix, so every player and the
// Discord export sound the same as without separate tracks; the others are isolated copies for editing.
internal static class AudioTrackLayout
{
    public static readonly AudioTrackKind[] MixOnly = [AudioTrackKind.Mix];

    public static AudioTrackKind[] Resolve(AppSettings settings)
    {
        if (!settings.SeparateAudioTracks) return MixOnly;
        var tracks = new List<AudioTrackKind> { AudioTrackKind.Mix };
        if (settings.CaptureSystemAudio != false)
        {
            // Whole output devices cannot be split: voice chat is its own track only when apps are captured one by one.
            var apps = settings.AudioMode == AudioCaptureMode.Applications ? settings.AudioApplicationIds : null;
            if (apps == null || apps.Any(id => !IsVoiceChat(id))) tracks.Add(AudioTrackKind.Apps);
            if (apps != null && apps.Any(IsVoiceChat)) tracks.Add(AudioTrackKind.VoiceChat);
        }
        if (settings.RecordMicrophone) tracks.Add(AudioTrackKind.Microphone);
        // With a single source the extra track would be a copy of the mix.
        return tracks.Count > 2 ? [.. tracks] : MixOnly;
    }

    // Shown by editors and by the Trim tab.
    public static string Name(AudioTrackKind kind) => kind switch
    {
        AudioTrackKind.Mix => "Mix",
        AudioTrackKind.Apps => "Game",
        AudioTrackKind.VoiceChat => "Voice",
        _ => "Mic"
    };

    public static string[] Names(IEnumerable<AudioTrackKind> tracks) => [.. tracks.Select(Name)];

    // Index of the isolated track for a source; 0 means it is only part of the mix.
    public static int IndexFor(AudioTrackKind[] tracks, bool microphone, string sourceId) =>
        Math.Max(0, Array.IndexOf(tracks, microphone ? AudioTrackKind.Microphone
            : IsVoiceChat(sourceId) ? AudioTrackKind.VoiceChat : AudioTrackKind.Apps));

    static bool IsVoiceChat(string id) =>
        id.Equals(AudioApplicationEntry.DiscordId, StringComparison.OrdinalIgnoreCase)
        || id.Equals(AudioApplicationEntry.TeamSpeakId, StringComparison.OrdinalIgnoreCase);
}

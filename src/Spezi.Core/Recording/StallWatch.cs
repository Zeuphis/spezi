namespace Spezi.Core.Recording;

// Notices when the picture stops while recording. Counts its own ticks instead of clock time,
// so a PC that was asleep does not look like a stall.
internal sealed class StallWatch
{
    public const int QuietSeconds = 5;
    const int StartSeconds = 12;
    long _last = -1;
    int _quiet;

    // The restart failed, which is normal right after a driver crash: try again soon.
    public void Retry() => _quiet = QuietSeconds - 3;

    // Called once per second with the number of encoded pictures so far. True: restart the picture now.
    public bool Tick(bool recording, long pictures)
    {
        if (!recording) { _last = -1; _quiet = 0; return false; }
        if (pictures != _last)
        {
            // The first tick after a start only takes note; encoders may need a moment to begin.
            _quiet = _last < 0 ? QuietSeconds - StartSeconds : 0;
            _last = pictures;
            return false;
        }
        if (++_quiet < QuietSeconds) return false;
        _quiet = QuietSeconds - StartSeconds;
        return true;
    }
}

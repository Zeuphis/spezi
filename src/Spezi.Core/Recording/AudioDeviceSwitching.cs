namespace Spezi.Core.Recording;

// Pure, hardware-free logic for following Windows audio device changes (unit tested).

// Which devices the settings ask for. Copied once per pipeline start so the worker never reads live settings lists.
internal sealed record AudioDeviceSelection(bool CaptureOutputs, IReadOnlyList<string> OutputIds, bool RecordMicrophone, string? MicrophoneId)
{
    public static AudioDeviceSelection From(AppSettings settings) => new(
        settings.CaptureSystemAudio != false && settings.AudioMode == AudioCaptureMode.System,
        settings.OutputDeviceIds.ToArray(), settings.RecordMicrophone, settings.MicrophoneId);
}

internal sealed record DesiredDevice(AudioDeviceEntry Entry, bool Microphone);

internal static class AudioDeviceResolver
{
    // Empty selection follows the default output. A chosen output that is gone falls back to the default and
    // returns by ID as soon as it is active again. The microphone follows the same rule.
    public static IReadOnlyList<DesiredDevice> Resolve(IReadOnlyList<AudioDeviceEntry> devices, AudioDeviceSelection selection)
    {
        var result = new List<DesiredDevice>();
        if (selection.CaptureOutputs)
        {
            var outputs = selection.OutputIds.Count == 0
                ? devices.Where(d => !d.IsMicrophone && d.IsDefault).ToList()
                : devices.Where(d => !d.IsMicrophone && selection.OutputIds.Contains(d.Id)).ToList();
            if (outputs.Count == 0)
                outputs = devices.Where(d => !d.IsMicrophone && d.IsDefault).ToList();
            result.AddRange(outputs.GroupBy(d => d.Id).Select(g => new DesiredDevice(g.First(), false)));
        }

        if (selection.RecordMicrophone)
        {
            var mic = devices.FirstOrDefault(d => d.IsMicrophone && d.Id == selection.MicrophoneId)
                      ?? devices.FirstOrDefault(d => d.IsMicrophone && d.IsDefault);
            if (mic != null) result.Add(new DesiredDevice(mic, true));
        }
        return result;
    }

    // Only the difference is rebuilt: slots that are still wanted and healthy keep running untouched.
    public static (IReadOnlyList<DesiredDevice> Add, IReadOnlyList<string> Remove) Diff(
        IEnumerable<(string Id, bool Faulted)> current, IReadOnlyList<DesiredDevice> desired)
    {
        var slots = current.ToList();
        var wanted = desired.Select(d => d.Entry.Id).ToHashSet();
        var remove = slots.Where(s => s.Faulted || !wanted.Contains(s.Id)).Select(s => s.Id).ToList();
        var healthy = slots.Where(s => !s.Faulted).Select(s => s.Id).ToHashSet();
        var add = desired.Where(d => !healthy.Contains(d.Entry.Id)).ToList();
        return (add, remove);
    }
}

// Retry delays for a failed or invalidated capture: 1, 2, 4, 8, 15, 30 s, then give up until the next device event.
internal static class RebindBackoff
{
    static readonly int[] Seconds = [1, 2, 4, 8, 15, 30];
    public static TimeSpan? Delay(int attempt) =>
        attempt >= 1 && attempt <= Seconds.Length ? TimeSpan.FromSeconds(Seconds[attempt - 1]) : null;
}

// Coalesces bursts (one headset replug raises many notifications) into a single call after a quiet period.
// A System.Threading.Timer needs no thread while idle.
internal sealed class Debouncer : IDisposable
{
    readonly Timer _timer;
    readonly TimeSpan _delay;
    readonly Action _action;
    volatile bool _disposed;

    public Debouncer(TimeSpan delay, Action action)
    {
        _delay = delay;
        _action = action;
        _timer = new Timer(_ => Fire(), null, Timeout.Infinite, Timeout.Infinite);
    }

    public void Trigger()
    {
        if (_disposed) return;
        try { _timer.Change(_delay, Timeout.InfiniteTimeSpan); } catch (ObjectDisposedException) { }
    }

    void Fire()
    {
        if (_disposed) return;
        try { _action(); }
        catch (Exception ex) { AppLog.Error("Audio device change handling failed.", ex); }
    }

    public void Dispose()
    {
        _disposed = true;
        _timer.Dispose();
    }
}

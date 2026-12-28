using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Spezi.Core.Trim;

public sealed record TrimScene(long Start, long End, bool Removed);
public sealed record TrimTrack(bool Muted, double Volume)
{
    public static readonly TrimTrack Normal = new(false, 1);
    public double Gain => Muted ? 0 : Volume;
}

// One step of the history. Times are ticks in the original clip; scenes always cover it completely.
public sealed record TrimState(long Start, long End, TrimScene[] Scenes, TrimTrack[] Tracks);
public readonly record struct TrimRange(long Start, long End)
{
    public long Length => End - Start;
}

// The edit of one clip. It never touches the file: saving happens in TrimExport.
public sealed class TrimEdit
{
    public const long MinimumLength = TimeSpan.TicksPerSecond / 5;
    public const double MaximumVolume = 2;
    const int HistoryLimit = 200;

    readonly List<TrimState> _history;
    int _index;
    TrimState? _preview;

    public long Duration { get; }
    public TrimState State => _preview ?? _history[_index];
    public bool CanUndo => _index > 0;
    public bool CanRedo => _index < _history.Count - 1;
    public bool IsChanged => _index > 0 || _history.Count > 1;
    public event Action? Changed;

    public TrimEdit(long duration, int tracks) : this(duration, [new TrimState(0, duration, [new TrimScene(0, duration, false)], Enumerable.Repeat(TrimTrack.Normal, tracks).ToArray())], 0) { }

    internal TrimEdit(long duration, IEnumerable<TrimState> history, int index)
    {
        Duration = duration;
        _history = [.. history];
        _index = index;
    }

    internal (TrimState[] History, int Index) Snapshot() => ([.. _history], _index);

    void Push(TrimState state)
    {
        _preview = null;
        _history.RemoveRange(_index + 1, _history.Count - _index - 1);
        _history.Add(state);
        if (_history.Count > HistoryLimit) _history.RemoveAt(0);
        _index = _history.Count - 1;
        Changed?.Invoke();
    }

    // Live value while the user drags; Commit turns the whole drag into a single undo step.
    void Show(TrimState state, bool commit)
    {
        if (commit) Push(state);
        else { _preview = state; Changed?.Invoke(); }
    }

    public void Commit() { if (_preview is { } state) Push(state); }
    public void CancelPreview() { if (_preview == null) return; _preview = null; Changed?.Invoke(); }

    public void SetStart(long time, bool commit = true) => MoveEdges(Math.Clamp(time, 0, Math.Max(0, State.End - MinimumLength)), State.End, commit);
    public void SetEnd(long time, bool commit = true) => MoveEdges(State.Start, Math.Clamp(time, Math.Min(Duration, State.Start + MinimumLength), Duration), commit);

    void MoveEdges(long start, long end, bool commit)
    {
        var next = State with { Start = start, End = end };
        if (Ranges(next).Count == 0) return;
        if (commit && _preview == null && start == State.Start && end == State.End) return;
        Show(next, commit);
    }

    public bool CanSplit(long time) => State.Scenes.Any(s => time - s.Start >= MinimumLength && s.End - time >= MinimumLength);

    public bool Split(long time)
    {
        if (!CanSplit(time)) return false;
        Push(State with { Scenes = [.. State.Scenes.SelectMany(s => time > s.Start && time < s.End ? new[] { s with { End = time }, s with { Start = time } } : [s])] });
        return true;
    }

    public int SceneAt(long time)
    {
        var index = Array.FindLastIndex(State.Scenes, s => s.Start <= time);
        return Math.Max(0, index);
    }

    // The whole clip can not be removed: something has to be left to save.
    public bool CanToggle(int scene) => scene >= 0 && scene < State.Scenes.Length && Ranges(Toggled(scene)).Count > 0;
    TrimState Toggled(int scene) => State with { Scenes = [.. State.Scenes.Select((s, i) => i == scene ? s with { Removed = !s.Removed } : s)] };

    public bool ToggleScene(int scene)
    {
        if (!CanToggle(scene)) return false;
        Push(Toggled(scene));
        return true;
    }

    public void ToggleMute(int track) => Push(WithTrack(track, State.Tracks[track] with { Muted = !State.Tracks[track].Muted }));
    public void SetVolume(int track, double volume, bool commit = true) => Show(WithTrack(track, new TrimTrack(false, Math.Clamp(volume, 0, MaximumVolume))), commit);
    TrimState WithTrack(int track, TrimTrack value) => State with { Tracks = [.. State.Tracks.Select((t, i) => i == track ? value : t)] };

    public void Undo() { _preview = null; if (!CanUndo) return; _index--; Changed?.Invoke(); }
    public void Redo() { _preview = null; if (!CanRedo) return; _index++; Changed?.Invoke(); }

    // What will be saved, in order; neighbouring scenes are joined again.
    public IReadOnlyList<TrimRange> Kept => Ranges(State);
    public long KeptLength => Kept.Sum(r => r.Length);

    static List<TrimRange> Ranges(TrimState state)
    {
        var result = new List<TrimRange>();
        foreach (var scene in state.Scenes)
        {
            var start = Math.Max(scene.Start, state.Start);
            var end = Math.Min(scene.End, state.End);
            if (scene.Removed || end <= start) continue;
            if (result.Count > 0 && result[^1].End == start) result[^1] = result[^1] with { End = end };
            else result.Add(new TrimRange(start, end));
        }
        return result;
    }

    // Playback position that is part of the result: the time itself, or the start of the next kept scene.
    public long? NextKept(long time)
    {
        foreach (var range in Kept)
            if (time < range.End) return Math.Max(time, range.Start);
        return null;
    }
}

// Unfinished edits, written after every step, so a crash or power loss costs nothing.
public static class TrimDrafts
{
    sealed record Draft(int Version, string Path, long Length, long Modified, long Duration, int Index, TrimState[] History);
    const int Version = 1;

    public static string DefaultDirectory { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Spezi", "edits");

    static string FileFor(string directory, string clip) =>
        Path.Combine(directory, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(clip).ToUpperInvariant())))[..32] + ".json");

    public static void Save(string clip, TrimEdit edit, string? directory = null)
    {
        directory ??= DefaultDirectory;
        try
        {
            if (!edit.IsChanged) { Delete(clip, directory); return; }
            Directory.CreateDirectory(directory);
            var info = new FileInfo(clip);
            var (history, index) = edit.Snapshot();
            var file = FileFor(directory, clip);
            // Complete new file first, then swapped in: an interrupted write leaves the previous draft intact.
            var temporary = file + ".tmp";
            using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, new Draft(Version, info.FullName, info.Length, info.LastWriteTimeUtc.Ticks, edit.Duration, index, history));
                stream.Flush(true);
            }
            File.Move(temporary, file, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { AppLog.Error("The edit could not be backed up.", ex); }
    }

    // Null when there is nothing to restore or the clip is not the same file any more.
    public static TrimEdit? Load(string clip, long duration, int tracks, string? directory = null)
    {
        try
        {
            var file = FileFor(directory ?? DefaultDirectory, clip);
            if (!File.Exists(file)) return null;
            var draft = JsonSerializer.Deserialize<Draft>(File.ReadAllBytes(file));
            var info = new FileInfo(clip);
            if (draft is not { Version: Version, History: { Length: > 0 } history } || draft.Length != info.Length || draft.Modified != info.LastWriteTimeUtc.Ticks
                || draft.Duration != duration || draft.Index < 0 || draft.Index >= history.Length || !history.All(s => Valid(s, duration, tracks)))
                return null;
            return new TrimEdit(duration, history, draft.Index);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { AppLog.Error("The saved edit could not be read.", ex); return null; }
    }

    static bool Valid(TrimState state, long duration, int tracks)
    {
        if (state is not { Scenes: { Length: > 0 } scenes, Tracks: { } levels } || levels.Length != tracks) return false;
        if (state.Start < 0 || state.End > duration || state.Start >= state.End || scenes[0].Start != 0 || scenes[^1].End != duration) return false;
        for (var i = 0; i < scenes.Length; i++)
            if (scenes[i].End <= scenes[i].Start || (i > 0 && scenes[i].Start != scenes[i - 1].End)) return false;
        return levels.All(t => t.Volume is >= 0 and <= TrimEdit.MaximumVolume);
    }

    public static bool Exists(string clip, string? directory = null) => File.Exists(FileFor(directory ?? DefaultDirectory, clip));

    public static void Delete(string clip, string? directory = null)
    {
        try { File.Delete(FileFor(directory ?? DefaultDirectory, clip)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { AppLog.Error("An old edit could not be removed.", ex); }
    }

    // Edits nobody came back to within 60 days.
    public static void CleanUp(string? directory = null)
    {
        directory ??= DefaultDirectory;
        if (!Directory.Exists(directory)) return;
        foreach (var file in Directory.EnumerateFiles(directory))
        {
            try { if (File.GetLastWriteTimeUtc(file) < DateTime.UtcNow.AddDays(-60)) File.Delete(file); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* next start */ }
        }
    }
}

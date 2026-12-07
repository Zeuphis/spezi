using System.Text.Json;

namespace Spezi.Core;

// Short notes per clip, keyed by path relative to the clip folder like favorites. Stored in
// %LocalAppData%\Spezi\clip-notes.json; video files are never touched.
public static class ClipNotes
{
    public const int MaxLength = 300;
    static readonly object Gate = new();
    static Dictionary<string, string>? _notes;

    public static string FilePath { get; } = Path.Combine(AppLog.DataDirectory, "clip-notes.json");

    static Dictionary<string, string> Notes()
    {
        if (_notes != null) return _notes;
        _notes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (File.Exists(FilePath) && JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(FilePath)) is { } stored)
                foreach (var (key, note) in stored)
                    if (!string.IsNullOrWhiteSpace(note)) _notes[key] = note;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            AppLog.Error("Clip notes could not be read.", ex);
        }
        return _notes;
    }

    public static string Get(string root, string path)
    {
        lock (Gate) return Notes().TryGetValue(Favorites.Key(root, path), out var note) ? note : "";
    }

    public static string Clean(string? note)
    {
        var text = (note ?? "").Replace("\r", " ").Replace("\n", " ").Trim();
        return text.Length <= MaxLength ? text : text[..MaxLength];
    }

    public static void Set(string root, string path, string? note)
    {
        var text = Clean(note);
        lock (Gate)
        {
            var key = Favorites.Key(root, path);
            var notes = Notes();
            var changed = text.Length == 0
                ? notes.Remove(key)
                : !notes.TryGetValue(key, out var old) || old != text;
            if (text.Length > 0) notes[key] = text;
            if (changed) Save();
        }
    }

    public static void Move(string root, string from, string to)
    {
        lock (Gate)
        {
            var notes = Notes();
            if (notes.Remove(Favorites.Key(root, from), out var note)) { notes[Favorites.Key(root, to)] = note; Save(); }
        }
    }

    // Drops notes whose clip no longer exists (deleted or renamed outside Spezi).
    public static void Prune(string root)
    {
        if (!Directory.Exists(root)) return;
        lock (Gate)
        {
            var notes = Notes();
            var gone = notes.Keys.Where(key => !File.Exists(Path.Combine(root, key))).ToList();
            foreach (var key in gone) notes.Remove(key);
            if (gone.Count > 0) Save();
        }
    }

    static void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            var temp = FilePath + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(new SortedDictionary<string, string>(_notes!, StringComparer.OrdinalIgnoreCase)));
            File.Move(temp, FilePath, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppLog.Error("Clip notes could not be saved.", ex);
        }
    }
}

using System.Text;

namespace Spezi.Core;

public static class AppLog
{
    static readonly object Gate = new();
    // SPEZI_LOG_DIR redirects the data folder (tests use it so they never write to the user's files).
    public static string DataDirectory { get; } =
        Environment.GetEnvironmentVariable("SPEZI_LOG_DIR") is { Length: > 0 } dir
            ? dir
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Spezi");

    public static string DirectoryPath { get; } = Path.Combine(DataDirectory, "logs");

    static readonly string SessionStamp = UniqueSessionStamp();
    public static string FilePath { get; private set; } = SessionFile(SessionStamp);

    public static void Info(string message) => Write("INFO", message);

    public static void Warn(string message) => Write("WARN", message);

    public static void Error(string message, Exception? exception = null)
    {
        var text = exception == null ? message : message + " | " + exception;
        Write("ERROR", text);
    }

    // Writes the session header and queues cleanup. Safe to call more than once.
    public static void Start()
    {
        try { lock (Gate) EnsureReady(); }
        catch { }
    }

    const long MaxBytes = 4 * 1024 * 1024;
    const int KeepNewest = 20;
    const int MaxAgeDays = 30;
    static string? _lastMessage;
    static long _lastAt;
    static int _repeats;
    static bool _ready;
    static int _part;

    static void Write(string level, string message)
    {
        try
        {
            lock (Gate)
            {
                EnsureReady();
                // A failure repeating on a hot path (e.g. 50x per second on the audio thread) must not
                // grow the log without bound or slow the caller: collapse repeats within 10 s.
                var now = Environment.TickCount64;
                if (message == _lastMessage && now - _lastAt < 10_000) { _repeats++; return; }
                var prefix = _repeats > 0 ? $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} INFO (previous message repeated {_repeats} more times){Environment.NewLine}" : "";
                _lastMessage = message; _lastAt = now; _repeats = 0;
                var line = prefix + $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {level} {message}{Environment.NewLine}";
                var info = new FileInfo(FilePath);
                if (info.Exists && info.Length > MaxBytes)
                {
                    _part++;
                    FilePath = SessionFile($"{SessionStamp}-part{_part}");
                }
                File.AppendAllText(FilePath, line, Encoding.UTF8);
            }
        }
        catch
        {
            // Logging must not break recording.
        }
    }

    static void EnsureReady()
    {
        if (_ready) return;
        Directory.CreateDirectory(DirectoryPath);
        var version = typeof(AppLog).Assembly.GetName().Version?.ToString(3) ?? "?";
        var started = DateTime.Now;
        File.AppendAllText(FilePath,
            $"{started:yyyy-MM-dd HH:mm:ss.fff} INFO Spezi {version}{Environment.NewLine}" +
            $"{started:yyyy-MM-dd HH:mm:ss.fff} INFO Windows: {Environment.OSVersion}{Environment.NewLine}",
            Encoding.UTF8);
        _ready = true;
        ThreadPool.QueueUserWorkItem(_ =>
        {
            try
            {
                foreach (var name in new[] { "spezi.log", "spezi.old.log" })
                {
                    var legacy = Path.Combine(DataDirectory, name);
                    if (File.Exists(legacy)) File.Delete(legacy);
                }
                Cleanup(DirectoryPath, TimeSpan.FromDays(MaxAgeDays), KeepNewest, FilePath);
            }
            catch
            {
                // Cleanup must not break startup.
            }
        });
    }

    static string UniqueSessionStamp()
    {
        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
        return File.Exists(SessionFile(stamp)) ? DateTime.Now.ToString("yyyyMMdd-HHmmss-fff") : stamp;
    }

    static string SessionFile(string stamp) => Path.Combine(DirectoryPath, $"session-{stamp}.log");

    // Removes session-*.log files older than maxAge, then keeps only the newest keepNewest.
    // The current session file is never deleted. Crash logs are left alone.
    internal static void Cleanup(string folder, TimeSpan maxAge, int keepNewest, string? currentFile = null)
    {
        if (!Directory.Exists(folder)) return;
        var files = new DirectoryInfo(folder).GetFiles("session-*.log");
        var cutoff = DateTime.UtcNow - maxAge;
        var newest = new HashSet<string>(
            files.OrderByDescending(f => f.Name).Take(keepNewest).Select(f => f.FullName),
            StringComparer.OrdinalIgnoreCase);
        foreach (var file in files)
        {
            if (currentFile != null && file.FullName.Equals(Path.GetFullPath(currentFile), StringComparison.OrdinalIgnoreCase))
                continue;
            if (newest.Contains(file.FullName) && file.LastWriteTimeUtc >= cutoff) continue;
            try { file.Delete(); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }
}

using System.IO;
using Spezi.Core;
using Spezi.Core.Recording;

namespace Spezi.App;

// Optional automatic cleanup: moves clips older than N days to the Recycle Bin.
// Runs off the UI thread at startup and at most once per day afterwards (checked when a clip is saved);
// no timer of its own. Favorites, renamed clips and
// videos that Spezi did not create are never deleted.
static class ClipCleanup
{
    static readonly string StampPath = Path.Combine(AppLog.DataDirectory, "cleanup-last-run.txt");
    static int _running;
    static int _limitRunning;

    // Optional size limit: after each saved clip (and at startup), move the oldest non-favorite
    // clips to the Recycle Bin until the clip folder fits. One folder listing, off the UI thread.
    public static void EnforceSizeLimit(AppSettings settings)
    {
        if (!settings.LimitClipStorage) return;
        var limit = AppSettings.ValidStorageLimitGb(settings.ClipStorageLimitGb) * 1024L * 1024 * 1024;
        if (Interlocked.Exchange(ref _limitRunning, 1) == 1) return;
        var root = settings.OutputDirectory;
        _ = Task.Run(() =>
        {
            try { TrimToSize(root, limit); }
            catch (Exception ex) { AppLog.Error("Clip storage limit failed.", ex); }
            finally { Volatile.Write(ref _limitRunning, 0); }
        });
    }

    static void TrimToSize(string root, long limit)
    {
        if (!Directory.Exists(root)) return;
        var files = ClipLibrary.VideoFiles(root).Where(ClipLibrary.IsSpeziClip).Select(path => new FileInfo(path)).Where(file => file.Exists).ToList();
        var total = files.Sum(file => file.Length);
        if (total <= limit) return;
        int deleted = 0;
        long freed = 0;
        foreach (var file in files.OrderBy(file => file.LastWriteTimeUtc))
        {
            if (total <= limit) break;
            if (Favorites.Contains(root, file.FullName)) continue;
            if (!MoveToRecycleBin(file.FullName)) continue;
            total -= file.Length;
            freed += file.Length;
            deleted++;
            AppLog.Info($"Storage limit moved to Recycle Bin: {file.FullName} ({file.LastWriteTime:yyyy-MM-dd}, {file.Length / 1048576.0:0.0} MB)");
        }
        AppLog.Info($"Storage limit {limit / 1073741824} GB: {deleted} clip(s) moved to Recycle Bin, {freed / 1073741824.0:0.00} GB freed, {total / 1073741824.0:0.00} GB in use."
            + (total > limit ? " Still above the limit: only favorites are left." : ""));
    }

    static bool MoveToRecycleBin(string path)
    {
        var thumbnail = ClipCache.FileFor(path);
        try
        {
            Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(path,
                Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs,
                Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin,
                Microsoft.VisualBasic.FileIO.UICancelOption.DoNothing);
            if (File.Exists(path)) return false;
            try { File.Delete(thumbnail); File.Delete(thumbnail + ".duration"); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            AppLog.Error("Could not delete " + path, ex);
            return false;
        }
    }

    public static void RunIfDue(AppSettings settings, bool force = false)
    {
        if (!settings.AutoDeleteOldClips) return;
        var days = AppSettings.ValidCleanupDays(settings.DeleteClipsOlderThanDays);
        if (!force && DateTime.UtcNow - LastRun() < TimeSpan.FromDays(1)) return;
        if (Interlocked.Exchange(ref _running, 1) == 1) return;
        var root = settings.OutputDirectory;
        _ = Task.Run(() =>
        {
            try { Run(root, days); }
            catch (Exception ex) { AppLog.Error("Automatic clip cleanup failed.", ex); }
            finally { Volatile.Write(ref _running, 0); }
        });
    }

    static DateTime LastRun()
    {
        try
        {
            return File.Exists(StampPath) && long.TryParse(File.ReadAllText(StampPath), out var ticks)
                ? new DateTime(ticks, DateTimeKind.Utc) : DateTime.MinValue;
        }
        catch (IOException) { return DateTime.MinValue; }
    }

    static void Run(string root, int days)
    {
        File.WriteAllText(StampPath, DateTime.UtcNow.Ticks.ToString());
        if (!Directory.Exists(root)) return;
        var cutoff = DateTime.Now.AddDays(-days);
        int deleted = 0, kept = 0;
        foreach (var path in ClipLibrary.VideoFiles(root).Where(ClipLibrary.IsSpeziClip).ToList())
        {
            var file = new FileInfo(path);
            if (!file.Exists || file.LastWriteTime >= cutoff) continue;
            if (Favorites.Contains(root, path)) { kept++; continue; }
            var thumbnail = ClipCache.FileFor(path);
            try
            {
                Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(path,
                    Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs,
                    Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin,
                    Microsoft.VisualBasic.FileIO.UICancelOption.DoNothing);
                if (File.Exists(path)) continue;
                deleted++;
                AppLog.Info($"Cleanup moved to Recycle Bin: {path} ({file.LastWriteTime:yyyy-MM-dd})");
                try { File.Delete(thumbnail); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException)
            {
                AppLog.Error("Cleanup could not delete " + path, ex);
            }
        }
        AppLog.Info($"Cleanup finished: {deleted} clip(s) older than {days} days moved to Recycle Bin, {kept} favorite(s) kept.");
    }
}

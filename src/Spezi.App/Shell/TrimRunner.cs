using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Spezi.Core;
using Spezi.Core.Trim;

namespace Spezi.App;

// Saves in a process of its own: a driver or codec crash there cannot stop a running replay or recording.
// Lives as long as the window, so leaving the Trim tab does not interrupt a save.
sealed class TrimRunner : IDisposable
{
    internal const string Argument = "--trim-export";
    Process? _process;
    bool _cancelled;

    public bool Busy { get; private set; }
    public double Progress { get; private set; }
    public string Clip { get; private set; } = "";
    public string Message { get; private set; } = "";
    public string? Result { get; private set; }
    public bool Failed { get; private set; }
    public event Action? Changed;
    // Everyone who has the clip open lets go of it before the original is moved.
    public event Action<string>? Releasing;
    public event Action<string, string, bool>? Saved;

    public async Task Start(string clip, TrimEdit edit, ClipTracks tracks, bool exact, bool replace)
    {
        if (Busy) return;
        (Busy, Progress, Clip, Message, Result, Failed, _cancelled) = (true, 0, clip, "Saving\u2026", null, false, false);
        Changed?.Invoke();
        string? work = null;
        try
        {
            work = TrimFiles.WorkFile(Path.GetDirectoryName(clip)!);
            var job = TrimJob.Create(clip, work, edit, tracks, exact);
            var error = await Execute(job);
            if (_cancelled) { Message = "Saving cancelled. Nothing was changed."; return; }
            if (error != null) throw new InvalidOperationException(error);
            var recorded = File.GetLastWriteTime(clip);
            if (replace)
            {
                Releasing?.Invoke(clip);
                await Task.Delay(150);
                Result = await Task.Run(() => TrimFiles.PublishReplacing(work, clip, Recycle));
                if (string.Equals(Result, clip, StringComparison.OrdinalIgnoreCase)) { try { File.SetLastWriteTime(Result, recorded); } catch (IOException) { /* only the sort order */ } }
                else replace = false;
                Message = replace ? "Saved. The original is in the Recycle Bin." : "Saved as a new clip. The original could not be moved.";
            }
            else
            {
                Result = await Task.Run(() => TrimFiles.PublishNew(work, clip));
                Message = "Saved as a new clip.";
            }
            if (replace || !File.Exists(clip)) TrimDrafts.Delete(clip);
            AppLog.Info($"Trimmed {Path.GetFileName(clip)} to {Path.GetFileName(Result)}, exact={exact}, pieces={job.Ranges.Length}, replaced={replace}");
            Saved?.Invoke(clip, Result, replace);
        }
        catch (Exception ex)
        {
            AppLog.Error("Trimming failed.", ex);
            Failed = true;
            Message = "Not saved: " + ex.Message + " The original is unchanged.";
        }
        finally
        {
            if (work != null) { try { File.Delete(work); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* removed at the next start */ } }
            Busy = false;
            Changed?.Invoke();
        }
    }

    static void Recycle(string path) => Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(path,
        Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs, Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin, Microsoft.VisualBasic.FileIO.UICancelOption.DoNothing);

    async Task<string?> Execute(TrimJob job)
    {
        var file = Path.Combine(Path.GetTempPath(), "spezi-trim-" + Guid.NewGuid().ToString("N") + ".json");
        await File.WriteAllTextAsync(file, JsonSerializer.Serialize(job));
        try
        {
            var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, StandardOutputEncoding = System.Text.Encoding.UTF8 };
            start.ArgumentList.Add(Argument);
            start.ArgumentList.Add(file);
            using var process = Process.Start(start) ?? throw new InvalidOperationException("The export could not be started.");
            _process = process;
            string? error = null;
            var done = false;
            while (await process.StandardOutput.ReadLineAsync() is { } line)
            {
                if (line.StartsWith("P ") && double.TryParse(line.AsSpan(2), CultureInfo.InvariantCulture, out var value)) { Progress = value; Changed?.Invoke(); }
                else if (line.StartsWith("E ")) error = line[2..];
                else if (line == "OK") done = true;
            }
            await process.WaitForExitAsync();
            return done ? null : error ?? $"The export stopped unexpectedly (code {process.ExitCode}).";
        }
        finally
        {
            _process = null;
            try { File.Delete(file); } catch (IOException) { /* temp folder */ }
        }
    }

    public void Cancel()
    {
        _cancelled = true;
        try { _process?.Kill(); } catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { /* already finished */ }
    }

    public void Dispose() { if (Busy) Cancel(); }

    // The other side: no window, low priority, ends by itself when Spezi is gone.
    public static int RunExport(string file)
    {
        using var output = new StreamWriter(Console.OpenStandardOutput(), new System.Text.UTF8Encoding(false)) { AutoFlush = true };
        try
        {
            using (var self = Process.GetCurrentProcess()) self.PriorityClass = ProcessPriorityClass.BelowNormal;
            var job = JsonSerializer.Deserialize<TrimJob>(File.ReadAllText(file))!;
            using var cancel = new CancellationTokenSource();
            var last = -1;
            TrimExport.Run(job, new Report(value =>
            {
                var percent = (int)(value * 100);
                if (percent == last) return;
                last = percent;
                try { output.WriteLine("P " + value.ToString("0.00", CultureInfo.InvariantCulture)); }
                catch (IOException) { cancel.Cancel(); }
            }), cancel.Token);
            output.WriteLine("OK");
            return 0;
        }
        catch (Exception ex)
        {
            AppLog.Error("Trim export failed.", ex);
            try { output.WriteLine("E " + ex.Message.ReplaceLineEndings(" ")); } catch (IOException) { /* nobody listens */ }
            return 1;
        }
    }

    sealed class Report(Action<double> action) : IProgress<double> { void IProgress<double>.Report(double value) => action(value); }
}

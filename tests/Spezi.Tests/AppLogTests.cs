using Spezi.Core;
using Xunit;

namespace Spezi.Tests;

public sealed class AppLogTests
{
    [Fact]
    public void SessionFileLivesInTheLogsFolder()
    {
        Assert.Equal(Path.Combine(Path.GetTempPath(), "SpeziUnitTests"), AppLog.DataDirectory);
        Assert.Equal(Path.Combine(AppLog.DataDirectory, "logs"), AppLog.DirectoryPath);
        Assert.Equal(AppLog.DirectoryPath, Path.GetDirectoryName(AppLog.FilePath));
        var name = Path.GetFileName(AppLog.FilePath);
        Assert.StartsWith("session-", name);
        Assert.EndsWith(".log", name);
    }

    [Fact]
    public void StartWritesVersionAndWindowsHeader()
    {
        AppLog.Start();
        var text = File.ReadAllText(AppLog.FilePath);
        var first = text.Split('\n')[0];
        Assert.Contains("INFO Spezi ", first);
        Assert.Contains("INFO Windows: ", text);
    }

    [Fact]
    public void CleanupRemovesOldAndExcessSessionLogs()
    {
        var folder = Path.Combine(Path.GetTempPath(), "SpeziLogCleanup", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var current = Path.Combine(folder, "session-20261207-180000.log");
            File.WriteAllText(current, "current");
            File.SetLastWriteTimeUtc(current, DateTime.UtcNow);

            for (var i = 1; i <= 25; i++)
            {
                var path = Path.Combine(folder, $"session-20261201-{i:000000}.log");
                File.WriteAllText(path, "extra");
                File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddHours(-i));
            }

            var aged = Path.Combine(folder, "session-20261206-000000.log");
            File.WriteAllText(aged, "aged");
            File.SetLastWriteTimeUtc(aged, DateTime.UtcNow.AddDays(-40));

            File.WriteAllText(Path.Combine(folder, "crash-20261207-180000.log"), "crash");

            AppLog.Cleanup(folder, TimeSpan.FromDays(30), 20, current);

            var left = Directory.GetFiles(folder).Select(Path.GetFileName).OrderBy(n => n).ToArray();
            Assert.Contains("session-20261207-180000.log", left);
            Assert.Contains("crash-20261207-180000.log", left);
            Assert.DoesNotContain("session-20261206-000000.log", left);
            Assert.Equal(20, left.Length); // current + 18 newest extras + crash; aged and the rest removed
            Assert.Contains("session-20261201-000008.log", left);
            Assert.DoesNotContain("session-20261201-000007.log", left);
            Assert.DoesNotContain("session-20261201-000001.log", left);
        }
        finally
        {
            try { Directory.Delete(folder, true); } catch (IOException) { }
        }
    }
}

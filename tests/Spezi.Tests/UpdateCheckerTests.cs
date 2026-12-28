using System.Security.Cryptography;
using Spezi.Core;
using Xunit;

namespace Spezi.Tests;

public class UpdateCheckerTests
{
    [Theory]
    [InlineData("v1.1.3", "1.1.2", true)]
    [InlineData("1.2.0", "1.1.9", true)]
    [InlineData("v2.0", "1.9.9", true)]
    [InlineData("v1.1.2", "1.1.2", false)]
    [InlineData("v1.1.1", "1.1.2", false)]
    [InlineData("v1.10.0", "1.9.0", true)]
    [InlineData("v1.1.3-beta+7", "1.1.2", true)]
    [InlineData("nonsense", "1.1.2", false)]
    [InlineData("", "1.1.2", false)]
    public void ComparesSemanticVersions(string tag, string current, bool newer) =>
        Assert.Equal(newer, UpdateChecker.IsNewer(tag, Version.Parse(current)));

    [Fact]
    public void FourPartAssemblyVersionIsNormalized() =>
        Assert.False(UpdateChecker.IsNewer("v1.1.2", new Version(1, 1, 2, 0)));

    [Fact]
    public void VerifiesSha256()
    {
        var file = Path.GetTempFileName();
        try
        {
            File.WriteAllText(file, "spezi");
            var hash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file)));
            Assert.True(UpdateChecker.VerifySha256(file, hash));
            Assert.True(UpdateChecker.VerifySha256(file, hash.ToLowerInvariant() + " *Spezi-Updater.exe\r\n"));
            Assert.False(UpdateChecker.VerifySha256(file, new string('0', 64)));
            Assert.False(UpdateChecker.VerifySha256(file, "not a hash"));
            Assert.False(UpdateChecker.VerifySha256(file, null));
        }
        finally { File.Delete(file); }
    }

    const string Release = """
    {"tag_name":"v1.2.0","html_url":"https://github.com/Zeuphis/spezi/releases/tag/v1.2.0","draft":false,"prerelease":false,
     "assets":[{"name":"Spezi-Setup.exe","browser_download_url":"https://example.com/Spezi-Setup.exe"},
               {"name":"Spezi-Setup.exe.sha256","browser_download_url":"https://example.com/Spezi-Setup.exe.sha256"},
               {"name":"Spezi-Updater.exe","browser_download_url":"https://example.com/Spezi-Updater.exe"},
               {"name":"Spezi-Updater.exe.sha256","browser_download_url":"https://example.com/Spezi-Updater.exe.sha256"}]}
    """;

    [Fact]
    public void ParsesReleaseAndPrefersUpdater()
    {
        var update = UpdateChecker.ParseRelease(Release, new Version(1, 1, 2));
        Assert.NotNull(update);
        Assert.Equal(new Version(1, 2, 0), update!.Version);
        Assert.Equal("Spezi-Updater.exe", update.Package.Name);
        Assert.Equal("Spezi-Updater.exe.sha256", update.Checksum.Name);
    }

    [Fact]
    public void IgnoresOlderUnverifiableOrInsecureReleases()
    {
        Assert.Null(UpdateChecker.ParseRelease(Release, new Version(1, 2, 0)));
        Assert.Null(UpdateChecker.ParseRelease("""{"tag_name":"v9.0.0","assets":[{"name":"Spezi-Updater.exe","browser_download_url":"https://example.com/u.exe"}]}""", new Version(1, 0, 0)));
        Assert.Null(UpdateChecker.ParseRelease("""{"tag_name":"v9.0.0","assets":[{"name":"Spezi-Updater.exe","browser_download_url":"http://example.com/u.exe"},{"name":"Spezi-Updater.exe.sha256","browser_download_url":"http://example.com/u.sha256"}]}""", new Version(1, 0, 0)));
        Assert.Null(UpdateChecker.ParseRelease("""{"tag_name":"v9.0.0","prerelease":true,"assets":[]}""", new Version(1, 0, 0)));
    }

    [Fact]
    public void BetasSortBeforeTheFinishedVersion()
    {
        string[] order = ["1.6.0", "1.7.0-beta.1", "1.7.0-beta.2", "1.7.0-beta.10", "1.7.0-rc.1", "1.7.0", "1.7.1-beta.1"];
        var parsed = order.Select(t => { Assert.True(AppVersion.TryParse("v" + t, out var v)); return v; }).ToArray();
        Assert.Equal(order, parsed.Reverse().Order().Select(v => v.ToString()));
        Assert.Equal("1.7.0 beta 1", parsed[1].DisplayName);
        Assert.False(AppVersion.TryParse("v99999999999.0.0", out _));
    }

    static string Item(string tag, bool prerelease, bool draft = false) => $$"""
    {"tag_name":"{{tag}}","draft":{{(draft ? "true" : "false")}},"prerelease":{{(prerelease ? "true" : "false")}},
     "assets":[{"name":"Spezi-Updater.exe","browser_download_url":"https://example.com/u.exe"},{"name":"Spezi-Updater.exe.sha256","browser_download_url":"https://example.com/u.sha256"}]}
    """;

    [Fact]
    public void BetasAreOnlyOfferedOnRequest()
    {
        AppVersion old = new Version(1, 6, 0);
        var beta = Item("v1.7.0-beta.1", true);
        Assert.Null(UpdateChecker.ParseRelease(beta, old));
        // Forgetting the prerelease mark on GitHub must not hand the beta to everyone.
        Assert.Null(UpdateChecker.ParseRelease(Item("v1.7.0-beta.1", false), old));
        Assert.Equal("v1.7.0-beta.1", UpdateChecker.ParseRelease(beta, old, includeBetas: true)!.Tag);
    }

    [Fact]
    public void BetaTestersGetNewerBetasAndTheFinishedVersion()
    {
        Assert.True(AppVersion.TryParse("1.7.0-beta.1", out var running));
        Assert.Equal("v1.7.0", UpdateChecker.ParseRelease(Item("v1.7.0", false), running)!.Tag);
        var list = "[" + string.Join(",", Item("v1.8.0", false, draft: true), Item("v1.6.0", false), Item("v1.7.0-beta.2", true), Item("v1.7.0-beta.3", true), Item("v1.7.0-beta.1", true)) + "]";
        Assert.Equal("v1.7.0-beta.3", UpdateChecker.ParseRelease(list, running, includeBetas: true)!.Tag);
        Assert.Null(UpdateChecker.ParseRelease("[]", running, includeBetas: true));
    }

    [Fact]
    public void BetaChoiceFollowsTheBuildUntilChosen()
    {
        AppVersion finished = new Version(1, 7, 0);
        var beta = new AppVersion(new Version(1, 7, 0), "beta.1");
        Assert.False(new AppSettings().WantsBetaUpdates(finished));
        Assert.True(new AppSettings().WantsBetaUpdates(beta));
        Assert.False(new AppSettings { ReceiveBetaUpdates = false }.WantsBetaUpdates(beta));
        Assert.True(new AppSettings { ReceiveBetaUpdates = true }.WantsBetaUpdates(finished));
    }

    [Fact]
    public void ApiUrlUsesConfiguredRepository() =>
        Assert.Equal("https://api.github.com/repos/Zeuphis/spezi/releases/latest", UpdateChecker.LatestReleaseApi.ToString());
}

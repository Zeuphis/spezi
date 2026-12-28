using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Spezi.Core;

public sealed record ReleaseAsset(string Name, Uri Url);
public sealed record AvailableUpdate(Version Version, string Tag, Uri? Page, ReleaseAsset Package, ReleaseAsset Checksum)
{
    public AppVersion Release => AppVersion.TryParse(Tag, out var version) ? version : Version;
    // Only the updater can replace a running copy by itself; the full setup shows its wizard.
    public bool CanInstallSilently => Package.Name.Equals("Spezi-Updater.exe", StringComparison.OrdinalIgnoreCase);
}

// Update check against GitHub Releases. Anonymous only: no token is ever sent or stored.
public static partial class UpdateChecker
{
    public const string RepoOwner = "Zeuphis";
    public const string RepoName = "spezi";
    public static readonly string[] PackageNames = ["Spezi-Updater.exe", "Spezi-Setup.exe"];
    public static Uri LatestReleaseApi => new($"https://api.github.com/repos/{RepoOwner}/{RepoName}/releases/latest");
    // All recent releases, newest first; only asked when beta versions are wanted ("latest" never returns one).
    public static Uri ReleasesApi => new($"https://api.github.com/repos/{RepoOwner}/{RepoName}/releases?per_page=20");
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(8);

    public static bool IsNewer(string? tag, AppVersion current) => AppVersion.TryParse(tag, out var latest) && latest.CompareTo(current) > 0;

    public static string? ParseSha256(string? text)
    {
        var match = text == null ? null : Sha256Pattern().Match(text);
        return match is { Success: true } ? match.Value.ToLowerInvariant() : null;
    }

    public static bool VerifySha256(string file, string? expected)
    {
        var hash = ParseSha256(expected);
        if (hash == null || !File.Exists(file)) return false;
        using var stream = File.OpenRead(file);
        var actual = Convert.ToHexString(SHA256.HashData(stream));
        return CryptographicOperations.FixedTimeEquals(
            System.Text.Encoding.ASCII.GetBytes(actual.ToLowerInvariant()), System.Text.Encoding.ASCII.GetBytes(hash));
    }

    // Reads one release, or a list of releases (then the newest usable one wins).
    // Prereleases count only with includeBetas; drafts never do.
    public static AvailableUpdate? ParseRelease(string json, AppVersion current, bool includeBetas = false)
    {
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array) return ReadRelease(doc.RootElement, current, includeBetas);
        AvailableUpdate? best = null;
        foreach (var release in doc.RootElement.EnumerateArray())
            if (ReadRelease(release, best?.Release ?? current, includeBetas) is { } newer) best = newer;
        return best;
    }

    static AvailableUpdate? ReadRelease(JsonElement root, AppVersion current, bool includeBetas)
    {
        if (root.TryGetProperty("draft", out var draft) && draft.GetBoolean()) return null;
        var tag = root.TryGetProperty("tag_name", out var t) ? t.GetString() : null;
        if (!AppVersion.TryParse(tag, out var version) || version.CompareTo(current) <= 0) return null;
        // The tag counts too: a beta published without the prerelease mark must not reach everyone.
        var beta = version.IsPrerelease || (root.TryGetProperty("prerelease", out var pre) && pre.GetBoolean());
        if (beta && !includeBetas) return null;
        var assets = new List<ReleaseAsset>();
        if (root.TryGetProperty("assets", out var list) && list.ValueKind == JsonValueKind.Array)
            foreach (var a in list.EnumerateArray())
                if (a.TryGetProperty("name", out var n) && a.TryGetProperty("browser_download_url", out var u)
                    && Uri.TryCreate(u.GetString(), UriKind.Absolute, out var url) && url.Scheme == Uri.UriSchemeHttps)
                    assets.Add(new(n.GetString() ?? "", url));
        foreach (var name in PackageNames)
        {
            var package = assets.FirstOrDefault(a => a.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            var sum = assets.FirstOrDefault(a => a.Name.Equals(name + ".sha256", StringComparison.OrdinalIgnoreCase));
            if (package != null && sum != null)
            {
                Uri? page = root.TryGetProperty("html_url", out var h) && Uri.TryCreate(h.GetString(), UriKind.Absolute, out var p) ? p : null;
                return new(version.Core, tag!, page, package, sum);
            }
        }
        AppLog.Info($"Update {tag} has no package with a .sha256 checksum; ignored.");
        return null;
    }

    public static HttpClient CreateClient()
    {
        var http = new HttpClient { Timeout = Timeout };
        http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("Spezi", AppVersion.Current.ToString()));
        http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        return http;
    }

    // Never throws: network errors, 404 (private repo / no release) and timeouts are logged only.
    public static async Task<AvailableUpdate?> CheckAsync(HttpClient http, AppVersion current, bool includeBetas, CancellationToken cancellation = default) =>
        (await CheckDetailedAsync(http, current, includeBetas, cancellation).ConfigureAwait(false)).Update;

    // Ok = false when GitHub could not be reached or answered with an error.
    public static async Task<(bool Ok, AvailableUpdate? Update)> CheckDetailedAsync(HttpClient http, AppVersion current, bool includeBetas, CancellationToken cancellation = default)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            timeout.CancelAfter(Timeout);
            using var response = await http.GetAsync(includeBetas ? ReleasesApi : LatestReleaseApi, timeout.Token).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                AppLog.Info("Update check: no public release found (404). The repository may be private.");
                return (false, null);
            }
            if (!response.IsSuccessStatusCode)
            {
                AppLog.Info($"Update check: GitHub returned {(int)response.StatusCode}.");
                return (false, null);
            }
            var json = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
            var update = ParseRelease(json, current, includeBetas);
            AppLog.Info(update == null ? "Update check: Spezi is up to date." : $"Update check: {update.Tag} is available.");
            return (true, update);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or OperationCanceledException or JsonException or InvalidOperationException)
        {
            AppLog.Info("Update check failed: " + ex.Message);
            return (false, null);
        }
    }

    // Arguments that let the updater replace this copy without its wizard and start Spezi again.
    public static string[] SilentArguments(string appDirectory) =>
        ["/SILENT", "/SUPPRESSMSGBOXES", "/NORESTART", "/SP-", "/RELAUNCH=1", "/DIR=" + Path.TrimEndingDirectorySeparator(appDirectory)];

    // Downloads package and checksum over HTTPS; returns the verified file or throws.
    public static async Task<string> DownloadVerifiedAsync(HttpClient http, AvailableUpdate update, string directory,
        IProgress<double>? progress = null, CancellationToken cancellation = default)
    {
        if (update.Package.Url.Scheme != Uri.UriSchemeHttps || update.Checksum.Url.Scheme != Uri.UriSchemeHttps)
            throw new InvalidOperationException("Update downloads must use HTTPS.");
        Directory.CreateDirectory(directory);
        var expected = ParseSha256(await http.GetStringAsync(update.Checksum.Url, cancellation).ConfigureAwait(false))
            ?? throw new InvalidOperationException("The update checksum file is invalid.");
        var path = Path.Combine(directory, Path.GetFileName(update.Package.Name));
        // Already downloaded and unchanged, for example after "Later".
        if (VerifySha256(path, expected)) return path;
        var partial = path + ".download";
        using (var download = new HttpClient { Timeout = TimeSpan.FromMinutes(10) })
        {
            download.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("Spezi", AppVersion.Current.ToString()));
            using var response = await download.GetAsync(update.Package.Url, HttpCompletionOption.ResponseHeadersRead, cancellation).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            var total = response.Content.Headers.ContentLength ?? 0;
            await using var source = await response.Content.ReadAsStreamAsync(cancellation).ConfigureAwait(false);
            await using var target = File.Create(partial);
            var buffer = new byte[128 * 1024];
            long done = 0;
            var reported = -1;
            for (int read; (read = await source.ReadAsync(buffer, cancellation).ConfigureAwait(false)) > 0;)
            {
                await target.WriteAsync(buffer.AsMemory(0, read), cancellation).ConfigureAwait(false);
                done += read;
                var percent = total > 0 ? (int)(done * 100 / total) : 0;
                if (percent != reported) progress?.Report((reported = percent) / 100d);
            }
        }
        if (!VerifySha256(partial, expected))
        {
            File.Delete(partial);
            throw new InvalidOperationException("The downloaded update failed the SHA-256 check and was deleted.");
        }
        File.Move(partial, path, true);
        return path;
    }

    [GeneratedRegex(@"\b[0-9a-fA-F]{64}\b")]
    private static partial Regex Sha256Pattern();
}

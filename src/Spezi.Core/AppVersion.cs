using System.Reflection;
using System.Text.RegularExpressions;

namespace Spezi.Core;

// Semantic version with an optional prerelease part: 1.7.0-beta.1 < 1.7.0-beta.2 < 1.7.0.
public sealed partial record AppVersion(Version Core, string? Prerelease = null) : IComparable<AppVersion>
{
    public bool IsPrerelease => Prerelease != null;

    // The running build, including a beta suffix that the numeric assembly version cannot hold.
    public static AppVersion Current { get; } = ReadCurrent();

    // "1.7.0" or "1.7.0 beta 1".
    public string DisplayName => Prerelease == null ? Core.ToString(3) : $"{Core.ToString(3)} {Prerelease.Replace('.', ' ')}";
    public override string ToString() => Prerelease == null ? Core.ToString(3) : $"{Core.ToString(3)}-{Prerelease}";

    public static implicit operator AppVersion(Version version) =>
        new(new Version(version.Major, Math.Max(0, version.Minor), Math.Max(0, version.Build)));

    // Accepts "v1.2.3", "1.2" and "1.2.3-beta.1+5"; build metadata is ignored.
    public static bool TryParse(string? text, out AppVersion version)
    {
        version = new AppVersion(new Version(0, 0, 0));
        var match = Pattern().Match(text?.Trim() ?? "");
        if (!match.Success) return false;
        var parts = new int[3];
        for (var i = 0; i < 3; i++)
            if (match.Groups[i + 1].Success && !int.TryParse(match.Groups[i + 1].Value, out parts[i])) return false;
        version = new AppVersion(new Version(parts[0], parts[1], parts[2]), match.Groups[4].Success ? match.Groups[4].Value : null);
        return true;
    }

    public int CompareTo(AppVersion? other)
    {
        if (other is null) return 1;
        var core = Core.CompareTo(other.Core);
        if (core != 0) return core;
        if (Prerelease == null || other.Prerelease == null)
            return (Prerelease == null ? 1 : 0) - (other.Prerelease == null ? 1 : 0);
        var mine = Prerelease.Split('.');
        var theirs = other.Prerelease.Split('.');
        for (var i = 0; i < Math.Min(mine.Length, theirs.Length); i++)
        {
            var mineNumeric = int.TryParse(mine[i], out var a);
            var theirsNumeric = int.TryParse(theirs[i], out var b);
            var part = mineNumeric && theirsNumeric ? a.CompareTo(b)
                : mineNumeric != theirsNumeric ? (mineNumeric ? -1 : 1)
                : string.Compare(mine[i], theirs[i], StringComparison.OrdinalIgnoreCase);
            if (part != 0) return part;
        }
        return mine.Length.CompareTo(theirs.Length);
    }

    static AppVersion ReadCurrent()
    {
        var assembly = typeof(AppVersion).Assembly;
        var text = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        return TryParse(text, out var version) ? version : assembly.GetName().Version ?? new Version(0, 0, 0);
    }

    [GeneratedRegex(@"^[vV]?(\d+)(?:\.(\d+))?(?:\.(\d+))?(?:\.\d+)?(?:-([0-9A-Za-z.-]+))?(?:\+.*)?$")]
    private static partial Regex Pattern();
}

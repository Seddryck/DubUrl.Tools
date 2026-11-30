using System.Runtime.InteropServices;
using DubUrl.Core.ProviderPacks;

namespace DubUrl.Application;

internal static class ConnectorUpdatePolicy
{
    private static readonly Version ApiVersion = typeof(ProviderPackStore).Assembly.GetName().Version ?? new Version(0, 0);
#if NET10_0
    private const string TargetFramework = "net10.0";
#elif NET9_0
    private const string TargetFramework = "net9.0";
#else
    private const string TargetFramework = "net8.0";
#endif

    // These checks mirror the pack store's compatibility rules without staging a download.
    internal static string? Incompatibility(ConnectorDefinition entry)
    {
        if (!MatchesApiRange(entry.DubUrlApiRange))
            return "The approved connector version does not support this DubUrl API version.";
        if (!entry.TargetFrameworks.Contains(TargetFramework, StringComparer.OrdinalIgnoreCase))
            return $"The approved connector version does not support {TargetFramework}.";
        if (entry.RuntimeIdentifiers.Count > 0
            && !entry.RuntimeIdentifiers.Contains(RuntimeInformation.RuntimeIdentifier, StringComparer.OrdinalIgnoreCase))
            return "The approved connector version does not support this runtime.";
        return null;
    }

    private static bool MatchesApiRange(string range)
    {
        range = range.Trim();
        if (range.Length < 2 || range[0] is not ('[' or '(') || range[^1] is not (']' or ')'))
            return Version.TryParse(range, out var exact) && exact == ApiVersion;
        var bounds = range[1..^1].Split(',', 2);
        return bounds.Length == 2
            && (!Version.TryParse(bounds[0].Trim(), out var minimum) || ApiVersion > minimum || (ApiVersion == minimum && range[0] == '['))
            && (!Version.TryParse(bounds[1].Trim(), out var maximum) || ApiVersion < maximum || (ApiVersion == maximum && range[^1] == ']'));
    }
}

/// <summary>Orders connector release versions, including prerelease identifiers and build metadata.</summary>
internal sealed record ConnectorReleaseVersion(Version Number, string[] Prerelease) : IComparable<ConnectorReleaseVersion>
{
    internal static ConnectorReleaseVersion? Parse(string value)
    {
        var version = value.Split('+', 2)[0].Split('-', 2);
        if (!Version.TryParse(version[0], out var number))
            return null;
        var labels = version.Length == 1 ? [] : version[1].Split('.');
        if (labels.Any(label => label.Length == 0 || label.Any(ch => !char.IsAsciiLetterOrDigit(ch) && ch != '-')))
            return null;
        return new(new(number.Major, number.Minor, Math.Max(0, number.Build), Math.Max(0, number.Revision)), labels);
    }

    public int CompareTo(ConnectorReleaseVersion? other)
    {
        if (other is null) return 1;
        var number = Number.CompareTo(other.Number);
        if (number != 0) return number;
        if (Prerelease.Length == 0 || other.Prerelease.Length == 0)
            return other.Prerelease.Length.CompareTo(Prerelease.Length);
        foreach (var (left, right) in Prerelease.Zip(other.Prerelease))
        {
            var leftNumeric = left.All(char.IsAsciiDigit);
            var rightNumeric = right.All(char.IsAsciiDigit);
            if (leftNumeric != rightNumeric) return leftNumeric ? -1 : 1;
            if (leftNumeric && left.Length != right.Length) return left.Length.CompareTo(right.Length);
            var label = string.CompareOrdinal(left, right);
            if (label != 0) return label;
        }
        return Prerelease.Length.CompareTo(other.Prerelease.Length);
    }
}

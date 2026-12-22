using System;
using System.Globalization;
using System.Linq;

namespace Sinew.Tool;

/// <summary>The version of an SDK or a shared runtime, ordered as a semantic version: a prerelease comes before its release.</summary>
internal sealed record DotNetVersion(int Major, int Minor, int Patch, string Prerelease) : IComparable<DotNetVersion>
{
    public static DotNetVersion? TryParse(string? text)
    {
        var parts = (text ?? string.Empty).Split('+', 2)[0].Split('-', 2);
        var core = parts[0].Split('.');
        return core.Length == 3 && Number(core[0]) is { } major && Number(core[1]) is { } minor && Number(core[2]) is { } patch
            ? new DotNetVersion(major, minor, patch, parts.Length == 2 ? parts[1] : string.Empty)
            : null;
    }

    public int CompareTo(DotNetVersion? other)
    {
        if (other is null)
        {
            return 1;
        }

        var core = (Major, Minor, Patch).CompareTo((other.Major, other.Minor, other.Patch));
        return core != 0 ? core : ComparePrerelease(Prerelease, other.Prerelease);
    }

    public override string ToString() => $"{Major}.{Minor}.{Patch}{(Prerelease.Length == 0 ? string.Empty : $"-{Prerelease}")}";

    private static int ComparePrerelease(string left, string right)
    {
        if (left.Length == 0 || right.Length == 0)
        {
            return right.Length.CompareTo(left.Length);
        }

        var leftParts = left.Split('.');
        var rightParts = right.Split('.');
        return leftParts.Zip(rightParts, CompareIdentifier).FirstOrDefault(result => result != 0, leftParts.Length.CompareTo(rightParts.Length));
    }

    private static int CompareIdentifier(string left, string right) => (Number(left), Number(right)) switch
    {
        ({ } l, { } r) => l.CompareTo(r),
        (null, null) => string.CompareOrdinal(left, right),
        (null, _) => 1,
        _ => -1,
    };

    private static int? Number(string text) => int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var value) ? value : null;
}

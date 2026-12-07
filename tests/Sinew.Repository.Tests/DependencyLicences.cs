using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Sinew.Repository.Tests;

/// <summary>
/// Reads the licence of every NuGet package the repository restores, from the .nuspec files in the local NuGet cache.
/// Offline on purpose: the check must not fail because nuget.org is slow, and the cache holds the exact bytes the build used.
/// </summary>
internal static partial class DependencyLicences
{
    /// <summary>SPDX identifiers the project accepts without a written justification (engineering-standards.md, dependencies and licences).</summary>
    public static readonly IReadOnlySet<string> Allowed = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "MIT", "Apache-2.0", "BSD-2-Clause", "BSD-3-Clause", "MPL-2.0",
    };

    /// <summary>Terms that mark a commercial or source-available licence in a licence file or URL. Checked before anything is accepted.</summary>
    private static readonly string[] CommercialMarkers =
    [
        "Reciprocal Public License", "Business Source License", "Server Side Public License", "Elastic License",
        "Commons Clause", "PolyForm", "Sustainable Use License", "Fair Source", "non-commercial", "noncommercial",
    ];

    public sealed record PackageRef(string Id, string Version);

    public sealed record Finding(PackageRef Package, string Licence, string Source);

    public sealed record AllowlistEntry(string Package, string? Version, string License, string Justification);

    /// <summary>Every external package (not a project reference) in every packages.lock.json, one entry per id and resolved version.</summary>
    public static IReadOnlyList<PackageRef> PackagesInLockFiles()
    {
        var found = new SortedDictionary<string, PackageRef>(StringComparer.OrdinalIgnoreCase);
        foreach (var lockFile in RepositoryRoot.Files("packages.lock.json"))
        {
            using var document = JsonDocument.Parse(File.ReadAllText(lockFile));
            foreach (var framework in document.RootElement.GetProperty("dependencies").EnumerateObject())
            {
                foreach (var package in framework.Value.EnumerateObject())
                {
                    if (package.Value.GetProperty("type").GetString() == "Project" || !package.Value.TryGetProperty("resolved", out var resolved))
                    {
                        continue;
                    }

                    var reference = new PackageRef(package.Name, resolved.GetString()!);
                    found[reference.Id + "/" + reference.Version] = reference;
                }
            }
        }

        return [.. found.Values];
    }

    /// <summary>The package ids in Directory.Packages.props (versions there can be MSBuild properties, so only ids are read).</summary>
    public static IReadOnlyList<string> PackageIdsInCentralProps() =>
        [.. CentralPackage().Matches(File.ReadAllText(RepositoryRoot.Combine("Directory.Packages.props"))).Select(m => m.Groups[1].Value).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase)];

    public static string CacheDirectory()
    {
        var configured = Environment.GetEnvironmentVariable("NUGET_PACKAGES");
        return string.IsNullOrWhiteSpace(configured)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nuget", "packages")
            : configured;
    }

    public static IReadOnlyList<AllowlistEntry> LoadAllowlist()
    {
        using var document = JsonDocument.Parse(File.ReadAllText(RepositoryRoot.Combine("build/licence-allowlist.json")));
        return
        [
            .. document.RootElement.GetProperty("exceptions").EnumerateArray().Select(e => new AllowlistEntry(
                e.GetProperty("package").GetString()!,
                e.TryGetProperty("version", out var version) ? version.GetString() : null,
                e.GetProperty("license").GetString()!,
                e.GetProperty("justification").GetString()!)),
        ];
    }

    /// <summary>Null when the package is not in the cache (for example a net11.0-only version on a machine without the .NET 11 SDK).</summary>
    public static Finding? Read(PackageRef package)
    {
        var folder = Path.Combine(CacheDirectory(), package.Id.ToLowerInvariant(), package.Version.ToLowerInvariant());
        var nuspec = Path.Combine(folder, package.Id.ToLowerInvariant() + ".nuspec");
        if (!File.Exists(nuspec))
        {
            return null;
        }

        var metadata = XDocument.Load(nuspec).Root!.Elements().First(e => e.Name.LocalName == "metadata");
        var license = metadata.Elements().FirstOrDefault(e => e.Name.LocalName == "license");
        var licenseUrl = metadata.Elements().FirstOrDefault(e => e.Name.LocalName == "licenseUrl")?.Value.Trim();

        if (license?.Attribute("type")?.Value == "expression")
        {
            return new Finding(package, license.Value.Trim(), "nuspec license expression");
        }

        if (license?.Attribute("type")?.Value == "file")
        {
            var path = Path.Combine(folder, license.Value.Trim().Replace('/', Path.DirectorySeparatorChar));
            return new Finding(package, File.Exists(path) ? ClassifyText(File.ReadAllText(path)) : "UNKNOWN (licence file missing)", "licence file " + license.Value.Trim());
        }

        if (licenseUrl is { Length: > 0 })
        {
            return new Finding(package, ClassifyUrl(licenseUrl), "licenseUrl " + licenseUrl);
        }

        return new Finding(package, "UNKNOWN (no licence metadata)", "nuspec");
    }

    /// <summary>True when the SPDX expression is satisfied by <see cref="Allowed"/>: every AND operand, at least one OR operand.</summary>
    public static bool IsAllowed(string expression)
    {
        if (CommercialMarkers.Any(m => expression.Contains(m, StringComparison.OrdinalIgnoreCase)) || expression.StartsWith("UNKNOWN", StringComparison.Ordinal))
        {
            return false;
        }

        var tokens = ExpressionTokens().Matches(expression).Select(m => m.Value).ToList();
        var position = 0;
        return Or();

        bool Or()
        {
            var result = And();
            while (position < tokens.Count && tokens[position] == "OR")
            {
                position++;
                result |= And();
            }

            return result;
        }

        bool And()
        {
            var result = Term();
            while (position < tokens.Count && tokens[position] == "AND")
            {
                position++;
                result &= Term();
            }

            return result;
        }

        bool Term()
        {
            if (position >= tokens.Count)
            {
                return false;
            }

            var token = tokens[position++];
            if (token == "(")
            {
                var inner = Or();
                position++; // the closing parenthesis
                return inner;
            }

            var allowed = Allowed.Contains(token.TrimEnd('+'));
            if (position < tokens.Count && tokens[position] == "WITH")
            {
                position += 2; // "WITH <exception>" only adds permissions to the base licence, so the base licence decides
            }

            return allowed;
        }
    }

    private static string ClassifyText(string text)
    {
        if (CommercialMarkers.Any(m => text.Contains(m, StringComparison.OrdinalIgnoreCase)))
        {
            return "COMMERCIAL OR SOURCE-AVAILABLE (licence text)";
        }

        if (text.Contains("MICROSOFT SOFTWARE LICENSE TERMS", StringComparison.OrdinalIgnoreCase))
        {
            return "LicenseRef-Microsoft-Software-License-Terms"; // closed-source freeware terms, not MIT: always needs an allowlist entry
        }

        if (text.Contains("Permission is hereby granted, free of charge", StringComparison.OrdinalIgnoreCase))
        {
            return "MIT";
        }

        if (text.Contains("Apache License", StringComparison.OrdinalIgnoreCase) && text.Contains("Version 2.0", StringComparison.OrdinalIgnoreCase))
        {
            return "Apache-2.0";
        }

        if (text.Contains("Mozilla Public License", StringComparison.OrdinalIgnoreCase))
        {
            return "MPL-2.0";
        }

        if (text.Contains("Redistribution and use in source and binary forms", StringComparison.OrdinalIgnoreCase))
        {
            return text.Contains("Neither the name", StringComparison.OrdinalIgnoreCase) ? "BSD-3-Clause" : "BSD-2-Clause";
        }

        return "UNKNOWN (licence file text not recognised)";
    }

    private static string ClassifyUrl(string url)
    {
        if (url.StartsWith("https://licenses.nuget.org/", StringComparison.OrdinalIgnoreCase))
        {
            return url["https://licenses.nuget.org/".Length..];
        }

        return url.Contains("opensource.org/licenses/MIT", StringComparison.OrdinalIgnoreCase) ? "MIT"
            : url.Contains("apache.org/licenses/LICENSE-2.0", StringComparison.OrdinalIgnoreCase) ? "Apache-2.0"
            : "UNKNOWN (legacy licenseUrl " + url + ")";
    }

    [GeneratedRegex(@"<PackageVersion\s+Include=""([^""]+)""")]
    private static partial Regex CentralPackage();

    [GeneratedRegex(@"\(|\)|[A-Za-z0-9.+-]+")]
    private static partial Regex ExpressionTokens();
}

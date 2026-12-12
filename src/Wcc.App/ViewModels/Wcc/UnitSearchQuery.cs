using System;
using Wcc.Core.Library;
using Wcc.Core.Wml;

namespace Wcc.App.ViewModels.Wcc;

internal sealed class UnitSearchQuery(string? text)
{
    private readonly string[] _terms = (text ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);

    public bool Matches(string fields, string? race = null)
    {
        foreach (var term in _terms)
            if (!fields.Contains(term, StringComparison.OrdinalIgnoreCase) &&
                race?.Contains(term, StringComparison.OrdinalIgnoreCase) != true) return false;
        return true;
    }

    public static string PackageFields(WccPackageRecord? package, WccPackageRevisionRecord? revision)
        => string.Join(" ", package?.Name, package?.SourceIdentifier, revision?.AddonMetadata?.AddonId,
            WmlDisplayStringNormalizer.Normalize(revision?.AddonMetadata?.Title));
}

namespace Wcc.Core.Library;

public static class WccLibraryFormat
{
    public const int CurrentManifestVersion = 1;
    // Both public 0.2 (10) and development (11) predate current source ownership,
    // including the distinction between new WML children and amendments.
    public const int CurrentFileAnalysisVersion = 12;
}

/// <summary>
/// Lightweight durable library metadata. Detailed per-file analysis is stored separately
/// so changing one source file does not require rewriting the complete analysis cache.
/// </summary>
public sealed class WccLibraryManifest
{
    public int FormatVersion { get; init; } = WccLibraryFormat.CurrentManifestVersion;
    public DateTimeOffset UpdatedAtUtc { get; init; } = DateTimeOffset.UtcNow;
    public List<WccPackageRecord> Packages { get; init; } = new();
    public List<WccPackageRevisionRecord> PackageRevisions { get; init; } = new();
    public List<WccSourceFileRecord> SourceFiles { get; init; } = new();
}

public sealed class WccFileAnalysis
{
    public int FormatVersion { get; init; } = WccLibraryFormat.CurrentFileAnalysisVersion;
    public required WccSourceFileId SourceFileId { get; init; }
    public required string ContentHash { get; init; }
    public DateTimeOffset AnalyzedAtUtc { get; init; } = DateTimeOffset.UtcNow;
    // A parser upgrade can drop a spurious earlier declaration. Later edits must
    // keep the surviving declarations' established IDs instead of renumbering them.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool HasRetainedIdentities { get; init; }
    public List<WccEntityRecord> Entities { get; init; } = new();
    public List<WccReferenceRecord> References { get; init; } = new();
    public List<WccDiagnosticRecord> Diagnostics { get; init; } = new();
}

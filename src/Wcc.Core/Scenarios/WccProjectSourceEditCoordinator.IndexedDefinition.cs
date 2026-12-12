using Wcc.Core.Library;
using Wcc.Core.Projects;
using Wcc.Core.Wml;

namespace Wcc.Core.Scenarios;

public sealed partial class WccProjectSourceEditCoordinator
{
    private sealed record IndexedDefinitionSession(string ProjectRoot, WccSourceFileRecord File, WccEntityRecord Entity, bool IsWritable);

    /// <summary>Bind one indexed occurrence after the project editor has flushed and rechecked its selection.</summary>
    public void SetIndexedDefinitionSession(string projectRoot, WccSourceFileRecord sourceFile, WccEntityRecord entity, bool isWritable)
    {
        ArgumentNullException.ThrowIfNull(sourceFile);
        ArgumentNullException.ThrowIfNull(entity);
        lock (_stateGate)
        {
            InvalidateSession();
            _binding = new([], [], string.Empty) { IndexedDefinition = new(projectRoot, sourceFile, entity, isWritable) };
        }
    }

    public ValueTask<WccProjectSourceEditResult> PrepareIndexedDefinitionAsync(WccSourceFileRecord sourceFile,
        WccEntityRecord entity, string replacementRawText, CancellationToken cancellationToken = default)
    {
        Binding? opened;
        lock (_stateGate) opened = _binding;
        return _collectDiagnostics ? ObserveAsync("ProjectPrepare", Collect) : Collect(null);

        async ValueTask<WccProjectSourceEditResult> Collect(WccSourceSaveDiagnosticCollector? diagnostics)
        {
            using (diagnostics?.Measure(WccSourceSavePhase.QueueWait)) await _operations.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                lock (_stateGate)
                {
                    if (CheckBinding(opened) is { } refusal) return refusal;
                }
                if (opened?.IndexedDefinition is not { } session || !ReferenceEquals(session.Entity, entity) ||
                    !ReferenceEquals(session.File, sourceFile) || entity.SourceFileId != sourceFile.Id ||
                    sourceFile.FileType != WccSourceFileTypes.Wml || replacementRawText is null ||
                    !Path.IsPathFullyQualified(session.ProjectRoot) || sourceFile.StoragePath is not { } path ||
                    !Path.IsPathFullyQualified(path) || string.IsNullOrWhiteSpace(sourceFile.ContentHash) ||
                    Path.IsPathRooted(sourceFile.RelativePath) ||
                    !PathComparer.Equals(Path.GetFullPath(sourceFile.RelativePath, session.ProjectRoot), Path.GetFullPath(path)))
                    return new(WccProjectSourceEditStatus.InvalidRequest, "The indexed definition needs its original project and WML source file.");

                if (entity.EntityType != WccEntityTypes.MacroDefinition && entity.EntityType != WccEntityTypes.AbilityDefinition &&
                    entity.EntityType != WccEntityTypes.WeaponSpecialDefinition)
                    return new(WccProjectSourceEditStatus.InvalidRequest, "Select a project macro, ability or weapon-special definition.");
                if (entity.SourceSpan is not { StartOffset: { } start, EndOffsetExclusive: { } end } ||
                    start < 0 || end <= start || string.IsNullOrWhiteSpace(entity.ContentFingerprint))
                    return new(WccProjectSourceEditStatus.ReviewRefused, "The indexed definition has no exact source span or fingerprint.");

                diagnostics?.Add(WccSourceSaveCount.RequestedFiles);
                diagnostics?.Add(WccSourceSaveCount.RequestedRawPatches);
                WccTextDiskRevisionCaptureResult capture;
                using (diagnostics?.Measure(WccSourceSavePhase.DiskCapture))
                {
                    diagnostics?.Add(WccSourceSaveCount.DiskCaptures);
                    capture = WccTextDiskRevisionCapture.CaptureIndexedText(session.ProjectRoot, path, sourceFile.ContentHash, sourceFile.Length);
                }
                if (!capture.IsCaptured || capture.Revision is not { } disk) return DiskRefused(capture);
                diagnostics?.Add(WccSourceSaveCount.CapturedDiskBytes, disk.RawByteLength);
                if (end > disk.Text.Length || !MatchesEntityFingerprint(disk.Text[start..end], entity.ContentFingerprint))
                    return new(WccProjectSourceEditStatus.ReviewRefused, "The indexed definition does not match one contiguous source occurrence.");

                var replacement = replacementRawText;
                // A line-based index range includes the closing line ending. Restore it if the editor omitted it.
                if (end < disk.Text.Length && replacement.Length != 0 && replacement[^1] is not ('\r' or '\n'))
                {
                    if (disk.Text[end - 1] == '\n') replacement += end - start > 1 && disk.Text[end - 2] == '\r' ? "\r\n" : "\n";
                    else if (disk.Text[end - 1] == '\r') replacement += "\r";
                }
                var source = new WmlStaticSource(disk.SourcePath, disk.Text);
                return PrepareDefinitionRange(opened, disk, new(new(source, start, end - start), replacement), cancellationToken, diagnostics);
            }
            catch (Exception error) when (error is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException)
            {
                return new(WccProjectSourceEditStatus.ReviewRefused, error.Message);
            }
            finally { _operations.Release(); }
        }
    }

    private WccProjectSourceEditResult PrepareDefinitionRange(Binding opened, WccTextDiskRevision disk, WccAuthoredSourcePatch patch,
        CancellationToken cancellationToken, WccSourceSaveDiagnosticCollector? diagnostics)
    {
        var source = patch.Range.Source;
        var start = patch.Range.StartOffset;
        var length = patch.Range.Length;
        var replacement = patch.ReplacementText;
        // An include file may supply only part of the enclosing WML. Both definition editors own this span alone.
        var candidate = new WmlStaticSource(source.Path, string.Concat(disk.Text.AsSpan(0, start), replacement, disk.Text.AsSpan(start + length)));
        var file = new WccProjectComposedFile(new(source, rawPatches: [patch]),
            new(source, candidate, [], source.Text == candidate.Text ? [] : [new(start, length, replacement)]), []);
        var review = new WccProjectPreparedReview(new([file.FileResult(source.ContentHash)]), [file], source.ContentHash, []);
        lock (_stateGate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (CheckBinding(opened) is { } refusal) return refusal;
            diagnostics?.Add(WccSourceSaveCount.LocalSourceReviews);
            return new(WccProjectSourceEditStatus.Prepared, "The project definition is ready to save.",
                new(this, new Prepared(opened, review, [disk])), review.Candidate);
        }
    }

    private static bool MatchesEntityFingerprint(
        string sourceSlice,
        string expectedFingerprint)
    {
        var candidates = new HashSet<string>(StringComparer.Ordinal)
        {
            sourceSlice,
            sourceSlice.Trim(),
            sourceSlice.TrimEnd(),
            sourceSlice.Replace("\r\n", "\n", StringComparison.Ordinal),
            sourceSlice.Replace("\r\n", "\n", StringComparison.Ordinal).Trim(),
            sourceSlice.Replace("\r\n", "\n", StringComparison.Ordinal).TrimEnd(),
            Dedent(sourceSlice)
        };
        return candidates.Any(candidate => string.Equals(
            WccContentHash.ComputeText(candidate),
            expectedFingerprint,
            StringComparison.OrdinalIgnoreCase));
    }

    private static string Dedent(string text)
    {
        var lines = text.Replace("\r\n", "\n", StringComparison.Ordinal)
            .Split('\n')
            .ToList();
        while (lines.Count > 0 && string.IsNullOrWhiteSpace(lines[0]))
            lines.RemoveAt(0);
        while (lines.Count > 0 && string.IsNullOrWhiteSpace(lines[^1]))
            lines.RemoveAt(lines.Count - 1);
        var indentation = lines
            .Where(line => !string.IsNullOrWhiteSpace(line))
            .Select(line => line.Length - line.TrimStart().Length)
            .DefaultIfEmpty(0)
            .Min();
        return string.Join(
            "\n",
            lines.Select(line => line.Length >= indentation
                ? line[indentation..]
                : line));
    }
}

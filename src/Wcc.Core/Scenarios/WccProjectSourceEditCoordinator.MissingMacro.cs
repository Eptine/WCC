using System.Text.Json;
using Wcc.Core.Library;
using Wcc.Core.Projects;

namespace Wcc.Core.Scenarios;

public sealed partial class WccProjectSourceEditCoordinator
{
    public Task<WccProjectSourceEditResult> SaveMissingMacroAsync(WccMissingMacroDraft draft, string definition,
        Func<bool> isCurrent, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(draft);
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(isCurrent);
        object session;
        lock (_stateGate) session = _mediaSession;
        return Task.Run(async () =>
        {
            await _operations.WaitAsync(token).ConfigureAwait(false);
            try
            {
                if (CheckSession() is { } refusal) return refusal;
                if (_mixedBatchWriter is null) return Refuse("The project source writer is unavailable.");
                var candidate = draft.Review(definition, token);
                var replacements = new List<WccTextAtomicBatchCandidate>();
                var creations = new List<WccTextAtomicBatchCreationCandidate>();
                foreach (var file in candidate.Files)
                {
                    var capture = WccTextDiskRevisionCapture.Capture(draft.Root, file.Source.Path, file.Source.Text);
                    if (capture.Revision is not { } revision) return Refuse(capture.ErrorMessage ?? "The utility source changed.");
                    replacements.Add(new(revision, file.CandidateSource.Text, file.CandidateSource.ContentHash));
                }
                foreach (var source in candidate.SourceCreates)
                {
                    var missing = WccTextDiskRevisionCapture.CaptureCreationAbsence(draft.Root, source.Path);
                    if (missing.Absence is not { } absence) return Refuse(missing.ErrorMessage ?? "The utility destination already exists.");
                    creations.Add(new(absence, source.Text, source.ContentHash));
                }

                var basis = draft.Capture;
                var identity = WccStaticSourceCapture.GetWriterNamespaceIdentity(basis);
                var save = await _mixedBatchWriter(replacements, creations, VerifyStages, Guard, token).ConfigureAwait(false);
                var result = CreateBatchResult(draft.Root, candidate, save);
                lock (_stateGate)
                {
                    if (result.Status == WccProjectSourceEditStatus.RecoveryRequired) _recovery = result;
                    if (result.IsSuccess || result.Status == WccProjectSourceEditStatus.RecoveryRequired) InvalidateSession();
                }
                return result;

                async Task<string?> VerifyStages(IReadOnlyList<WccTextAtomicBatchStagedFile> stages, CancellationToken cancellation)
                {
                    if (CheckSession() is { } changed) return changed.Diagnostic;
                    var expected = candidate.Files.Select(file => file.CandidateSource).Concat(candidate.SourceCreates).ToArray();
                    if (stages.Count != expected.Length || expected.Any(source => !stages.Any(stage =>
                        PathComparer.Equals(stage.SourcePath, source.Path) && stage.Revision.Text == source.Text)))
                        return "The staged utility sources differ from the checked proposal.";
                    var revisions = stages.Select(stage => stage.Revision).ToArray();
                    var fresh = basis.CaptureIncludesUnitData
                        ? await WccStaticSourceCapture.CaptureForStagedUnitTypeCreationAsync(draft.Snapshot, basis.CaptureRootRevision,
                            basis.EntrySource!.Path, revisions, [], cancellation, basis.CaptureAddonsPath).ConfigureAwait(false)
                        : await WccStaticSourceCapture.CaptureForStagedCommitAsync(draft.Snapshot, basis.CaptureRootRevision,
                            basis.EntrySource!.Path, revisions, cancellation, basis.CaptureAddonsPath).ConfigureAwait(false);
                    if (!fresh.IsCaptureComplete || fresh.CoreVersion != basis.CoreVersion ||
                        identity != WccStaticSourceCapture.GetWriterNamespaceIdentity(fresh) ||
                        !fresh.PreludeSources.Concat(fresh.CoreUnitPreludeSources).Select(source => (source.Path, source.ContentHash))
                            .SequenceEqual(basis.PreludeSources.Concat(basis.CoreUnitPreludeSources).Select(source => (source.Path, source.ContentHash))))
                        return "The campaign's saved sources or include order changed while editing the macro. Reopen the finding.";
                    return null;
                }

                WccTextAtomicBatchReplaceResult Guard(Func<WccTextAtomicBatchReplaceResult> write)
                {
                    token.ThrowIfCancellationRequested();
                    lock (_stateGate)
                        return CheckSession() is { } changed ? new(WccTextAtomicBatchReplaceStatus.Refused, changed.Diagnostic) : write();
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException
                or ArgumentException or NotSupportedException)
            { return Refuse(error.Message); }
            finally { _operations.Release(); }
        }, token);

        WccProjectSourceEditResult? CheckSession()
        {
            lock (_stateGate)
            {
                if (_recovery is not null) return _recovery;
                if (ReferenceEquals(session, _mediaSession) && isCurrent() &&
                    draft.ManifestHash == WccContentHash.ComputeText(JsonSerializer.Serialize(draft.Snapshot.Manifest))) return null;
                return new(WccProjectSourceEditStatus.StaleSession, "The selected campaign or its source index changed. Reopen the macro finding.");
            }
        }
        static WccProjectSourceEditResult Refuse(string reason) => new(WccProjectSourceEditStatus.SaveRefused, reason);
    }
}

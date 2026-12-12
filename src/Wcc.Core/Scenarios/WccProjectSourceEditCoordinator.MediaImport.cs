using Wcc.Core.Projects;
using Wcc.Core.References;

namespace Wcc.Core.Scenarios;

public sealed partial class WccProjectSourceEditCoordinator
{
    private object _mediaSession = new();

    public Task<WccPackageImageImportResult> ImportProjectImageAsync(string projectRoot, string sourcePath,
        WccPackageImageTarget target, string? unitId, Func<bool> isCurrent, string? expectedSourceSha256 = null,
        CancellationToken cancellationToken = default)
    {
        object session;
        lock (_stateGate) session = _mediaSession;
        return Task.Run(async () =>
        {
            WccPackageImageImportResult Plan() => WccPackageImageImporter.Plan(projectRoot, sourcePath, target, unitId);
            var plan = Plan();
            if (!plan.IsSuccess) return plan;
            var create = plan.Status == WccPackageImageImportStatus.Imported;
            var result = await TransferProjectMediaAsync(projectRoot, sourcePath, plan.DestinationPath!, create,
                expectedSourceSha256, () => Plan() == plan, session, isCurrent, cancellationToken).ConfigureAwait(false);
            return result.IsSuccess
                ? plan with { ImportedSha256 = result.Candidate?.BinaryCreates.SingleOrDefault()?.SourceRevision.RawByteSha256.ToUpperInvariant(),
                    CommittedChanges = result.CommittedChanges }
                : new WccPackageImageImportResult(WccPackageImageImportStatus.IoFailure, ErrorMessage: result.Diagnostic);
        }, cancellationToken);
    }

    public Task<WccPackageMusicImportResult> ImportProjectMusicAsync(string projectRoot, string sourcePath,
        Func<bool> isCurrent, string? expectedSourceSha256 = null, CancellationToken cancellationToken = default)
        => ImportProjectAudioAsync(projectRoot, sourcePath, isCurrent, false, expectedSourceSha256, cancellationToken);

    public Task<WccPackageMusicImportResult> ImportProjectSoundAsync(string projectRoot, string sourcePath, Func<bool> isCurrent,
        CancellationToken cancellationToken = default)
        => ImportProjectAudioAsync(projectRoot, sourcePath, isCurrent, true, null, cancellationToken);

    private Task<WccPackageMusicImportResult> ImportProjectAudioAsync(string projectRoot, string sourcePath,
        Func<bool> isCurrent, bool soundEffect, string? expectedSourceSha256, CancellationToken cancellationToken)
    {
        object session;
        lock (_stateGate) session = _mediaSession;
        return Task.Run(async () =>
        {
            WccPackageMusicImportResult Plan() => WccPackageMusicImporter.Plan(projectRoot, sourcePath, soundEffect);
            var plan = Plan();
            if (!plan.IsSuccess) return plan;
            var result = await TransferProjectMediaAsync(projectRoot, sourcePath, plan.DestinationPath!, plan.Copied,
                expectedSourceSha256, () => Plan() == plan, session, isCurrent, cancellationToken).ConfigureAwait(false);
            return result.IsSuccess
                ? plan with { ImportedSha256 = result.Candidate?.BinaryCreates.SingleOrDefault()?.SourceRevision.RawByteSha256.ToUpperInvariant(),
                    CommittedChanges = result.CommittedChanges }
                : new WccPackageMusicImportResult(null, null, result.Diagnostic);
        }, cancellationToken);
    }

    private ValueTask<WccProjectSourceEditResult> TransferProjectMediaAsync(string root, string sourcePath,
        string destination, bool create, string? expectedHash, Func<bool> samePlan, object session,
        Func<bool> isCurrent, CancellationToken cancellationToken)
    {
        return _collectDiagnostics ? ObserveAsync("ProjectCommit", Transfer) : Transfer(null);

        async ValueTask<WccProjectSourceEditResult> Transfer(WccSourceSaveDiagnosticCollector? diagnostics)
        {
            await _operations.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                diagnostics?.Add(WccSourceSaveCount.RequestedFiles);
                if (CheckSession() is { } unavailable) return unavailable;
                var fullSource = Path.GetFullPath(sourcePath);
                var relative = Path.GetRelativePath(root, fullSource);
                var sourceRoot = relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
                    || Path.IsPathRooted(relative) ? Path.GetDirectoryName(fullSource)! : root;
                var capture = WccTextDiskRevisionCapture.CaptureMediaBinary(sourceRoot, fullSource, cancellationToken);
                if (capture.Revision is not { SourceHardLinkCount: 1 } source)
                    return Refused(capture.ErrorMessage ?? "The selected media has no unique physical file identity.");
                if (expectedHash is not null && !string.Equals(expectedHash, source.RawByteSha256, StringComparison.OrdinalIgnoreCase))
                    return Refused("The selected media bytes differ from the Library resource.");
                if (!samePlan()) return Refused("The media destination changed during selection.");

                WccProjectSourceEditCandidate candidate = new([]);
                WccTextAtomicBatchReplaceResult saved;
                if (create)
                {
                    var missing = WccTextDiskRevisionCapture.CaptureCreationAbsence(root, destination);
                    if (missing.Absence is not { } absence)
                        return Refused(missing.ErrorMessage ?? "The media destination is no longer absent.");
                    if (_resourceBatchWriter is null) return Refused("The project binary writer is unavailable.");
                    candidate = new([]) { BinaryCreates = [new(destination, source)], DirectoryCreates = absence.RequiredDirectories };
                    diagnostics?.Add(WccSourceSaveCount.BatchWriteAttempts);
                    saved = await _resourceBatchWriter([], [], [new(absence, source)], VerifyStage, GuardCommit, cancellationToken)
                        .ConfigureAwait(false);

                    Task<string?> VerifyStage(IReadOnlyList<WccAtomicBatchStagedFile> stages, CancellationToken token)
                    {
                        token.ThrowIfCancellationRequested();
                        if (stages is not [{ IsCreation: true, IsDeletion: false, TextRevision: null, BinaryRevision: { } staged } file]
                            || !string.Equals(file.SourcePath, destination, StringComparison.Ordinal)
                            || staged.RawByteSha256 != source.RawByteSha256 || staged.RawByteLength != source.RawByteLength)
                            return Task.FromResult<string?>("The staged media differs from the selected file or destination.");
                        return Task.FromResult(CheckSession()?.Diagnostic);
                    }
                }
                else
                {
                    RequireExactMediaSpelling(root, destination);
                    var existing = WccTextDiskRevisionCapture.CaptureMediaBinary(root, destination, cancellationToken);
                    if (existing.Revision is not { SourceHardLinkCount: 1 } owned || owned.RawByteLength != source.RawByteLength
                        || owned.RawByteSha256 != source.RawByteSha256)
                        return Refused(existing.ErrorMessage ?? "The existing package media differs from the selected file.");
                    saved = GuardCommit(() =>
                    {
                        var selected = WccTextDiskRevisionCapture.CaptureMediaBinary(sourceRoot, fullSource, cancellationToken);
                        if (selected.Revision is null || !source.IsSameRevisionAs(selected.Revision))
                            return new(WccTextAtomicBatchReplaceStatus.Refused, "The selected media source changed before reuse.");
                        var observed = PathComparer.Equals(fullSource, destination) ? selected
                            : WccTextDiskRevisionCapture.CaptureMediaBinary(root, destination, cancellationToken);
                        RequireExactMediaSpelling(root, destination);
                        if (observed.Revision is null || !owned.IsSameRevisionAs(observed.Revision))
                            return new(WccTextAtomicBatchReplaceStatus.Refused, "The existing package media changed before reuse.");
                        return new(WccTextAtomicBatchReplaceStatus.Succeeded, "The selected media already exists in the project.");
                    });
                }

                var result = CreateBatchResult(root, candidate, saved);
                lock (_stateGate)
                {
                    if (result.Status == WccProjectSourceEditStatus.RecoveryRequired) _recovery = result;
                    if (result.Status == WccProjectSourceEditStatus.RecoveryRequired || create && result.IsSuccess)
                        InvalidateSession();
                }
                return result;

                WccTextAtomicBatchReplaceResult GuardCommit(Func<WccTextAtomicBatchReplaceResult> commit)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!samePlan()) return new(WccTextAtomicBatchReplaceStatus.Refused, "The planned project media destination changed.");
                    lock (_stateGate)
                    {
                        if (CheckSession() is { } changed) return new(WccTextAtomicBatchReplaceStatus.Refused, changed.Diagnostic);
                        if (create) diagnostics?.Add(WccSourceSaveCount.NativeCommitAttempts);
                        return commit();
                    }
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException
                or InvalidOperationException or NotSupportedException)
            { return Refused("The project media import was refused: " + error.Message); }
            finally { _operations.Release(); }
        }

        WccProjectSourceEditResult? CheckSession()
        {
            lock (_stateGate)
            {
                if (_recovery is not null) return _recovery;
                if (isCurrent() && ReferenceEquals(session, _mediaSession)) return null;
                return new(WccProjectSourceEditStatus.StaleSession, "The project or media editor selection changed before import.");
            }
        }

        static WccProjectSourceEditResult Refused(string reason) => new(WccProjectSourceEditStatus.SaveRefused, reason);
    }

    private static void RequireExactMediaSpelling(string root, string destination)
    {
        var parent = root;
        foreach (var component in Path.GetRelativePath(root, destination).Split(Path.DirectorySeparatorChar))
        {
            var matches = Directory.EnumerateFileSystemEntries(parent).Where(path =>
                string.Equals(Path.GetFileName(path), component, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (matches.Length != 1 || Path.GetFileName(matches[0]) != component)
                throw new InvalidOperationException("The existing project media has an ambiguous or differently spelled path: " + destination);
            parent = matches[0];
        }
    }
}

using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Wcc.Core.Projects;
using Wcc.Core.Scenarios;
using Wcc.Core.Wml;

namespace Wcc.App.ViewModels;

internal abstract record WccAppliedRawSave(string ProjectRoot, WmlStaticSource Source, Func<bool> IsCurrent,
    Action RevokeCompetingAuthority, Action<string> Begin, Func<string, bool> Publish, Action End)
{
    public abstract bool IsUnchanged { get; }
    protected abstract void Bind(WccProjectSourceEditCoordinator coordinator);
    protected abstract ValueTask<WccProjectSourceEditResult> Prepare(WccProjectSourceEditCoordinator coordinator);

    public WccWorkingCopyTextSaveResult CheckUnchangedSource()
    {
        if (!IsUnchanged) return new(WccWorkingCopyTextSaveStatus.InvalidSource, Source.Path, "The applied RAW still changes the source.");
        return CheckUnchangedSource(ProjectRoot, Source);
    }

    internal static WccWorkingCopyTextSaveResult CheckUnchangedSource(string root, WmlStaticSource source)
    {
        var captured = WccTextDiskRevisionCapture.Capture(root, source.Path, source.Text);
        if (captured.IsCaptured) return new(WccWorkingCopyTextSaveStatus.Unchanged, source.Path);
        var status = captured.Status switch
        {
            WccTextDiskRevisionCaptureStatus.BaselineMismatch or WccTextDiskRevisionCaptureStatus.ChangedDuringCapture => WccWorkingCopyTextSaveStatus.ExternalChangeDetected,
            WccTextDiskRevisionCaptureStatus.OutsideProjectRoot or WccTextDiskRevisionCaptureStatus.ReparsePointRejected => WccWorkingCopyTextSaveStatus.OutsideProjectRoot,
            WccTextDiskRevisionCaptureStatus.SourceMissing => WccWorkingCopyTextSaveStatus.SourceMissing,
            _ => WccWorkingCopyTextSaveStatus.IoFailure
        };
        return new(status, source.Path, captured.ErrorMessage);
    }

    // Synchronous editor/definition callers publish on their original thread.
    // Only the ticket preparation and native write run on a worker.
    public WccWorkingCopyTextSaveResult SaveWorkingCopy(WccProjectSourceEditCoordinator coordinator, Action blockForRecovery)
    {
        WccWorkingCopyTextSaveResult? committed = null;
        try
        {
            RevokeCompetingAuthority();
            if (!IsUnchanged) Bind(coordinator);
            Begin("Checking the applied RAW source…");
            if (!IsCurrent()) return new(WccWorkingCopyTextSaveStatus.InvalidSource, Source.Path, "The applied RAW change or its editor changed before Save.");
            if (IsUnchanged)
            {
                var checkedSource = CheckUnchangedSource();
                if (!checkedSource.IsSuccess) return checkedSource;
                return IsCurrent() && Publish(Source.Text) ? checkedSource : new(WccWorkingCopyTextSaveStatus.InvalidSource,
                    Source.Path, "The editor changed while checking the restored RAW source. Its edits remain open.");
            }
            var result = Task.Run(async () => await Prepare(coordinator)).GetAwaiter().GetResult();
            if (result.IsPrepared && result.Ticket is { } ticket)
            {
                if (!IsCurrent()) return new(WccWorkingCopyTextSaveStatus.InvalidSource, Source.Path, "The editor changed while checking its source. Its current edits remain open.");
                result = Task.Run(async () => await coordinator.CommitAsync(ticket)).GetAwaiter().GetResult();
            }
            if (!result.IsSuccess)
            {
                if (result.Status == WccProjectSourceEditStatus.RecoveryRequired) blockForRecovery();
                return new(result.Status == WccProjectSourceEditStatus.DiskRevisionRefused
                    ? WccWorkingCopyTextSaveStatus.ExternalChangeDetected : WccWorkingCopyTextSaveStatus.IoFailure, Source.Path, result.Diagnostic);
            }
            var written = result.Candidate!.Files.Single().CandidateSource.Text;
            string? publicationProblem = null;
            try
            {
                if (!Publish(File.ReadAllText(Source.Path)))
                    publicationProblem = "The file was saved. Review the current working copy before continuing.";
            }
            catch (Exception failure)
            { publicationProblem = "The file was saved. Its source could not be refreshed: " + failure.Message; }
            if (result.Status == WccProjectSourceEditStatus.SucceededWithCleanupWarning)
                publicationProblem = publicationProblem is null ? result.Diagnostic : publicationProblem + " " + result.Diagnostic;
            committed = new(WccWorkingCopyTextSaveStatus.Saved, Source.Path, publicationProblem)
                { WrittenText = written, CommittedChanges = result.CommittedChanges };
        }
        finally
        {
            coordinator.InvalidateSession();
            try { End(); }
            catch (Exception failure) when (committed is not null)
            {
                var problem = "The editor could not finish publishing the saved source: " + failure.Message;
                committed = committed with { ErrorMessage = committed.ErrorMessage is null ? problem : committed.ErrorMessage + " " + problem };
            }
        }
        return committed;
    }
}

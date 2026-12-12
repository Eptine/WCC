using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using Wcc.Core.Scenarios;

namespace Wcc.App.ViewModels;

public partial class AppShellViewModel
{
    private SourceReviewProgress? _sourceReviewProgress;
    private sealed class SourceReviewProgress(Action<SourceReviewProgress, string> publish) : IProgress<string>
    {
        private Action<SourceReviewProgress, string>? _publish = publish;
        public string? Message { get; set; }
        public string? CurrentMessage => Volatile.Read(ref _publish) is null ? null : Message;
        public bool Retire() => Interlocked.Exchange(ref _publish, null) is not null;
        public void Report(string value) => Dispatcher.UIThread.Post(() => Volatile.Read(ref _publish)?.Invoke(this, value));
    }

    private async Task<WccProjectSourceEditResult> PrepareCheckedSourceAsync(
        IEnumerable<WccProjectSourceEditRequest> requests, CancellationToken cancellationToken)
    {
        var identity = CapturePendingEditorIdentity();
        var navigation = _campaignEntryNavigationRequestVersion;
        var globalSave = _globalSaveTask;
        var progress = new SourceReviewProgress(Publish);
        _sourceReviewProgress = progress;
        void NotifyProgress()
        {
            OnPropertyChanged(nameof(ShellStatusText));
            OnPropertyChanged(nameof(ShellStatusDetail));
        }
        void Retire()
        {
            if (progress.Retire())
                Dispatcher.UIThread.Post(() => { if (ReferenceEquals(progress, _sourceReviewProgress)) NotifyProgress(); });
        }
        void Publish(SourceReviewProgress sender, string status)
        {
            if (!ReferenceEquals(sender, _sourceReviewProgress) || cancellationToken.IsCancellationRequested ||
                !ReferenceEquals(globalSave, _globalSaveTask) || !IsGlobalSaveBusy || navigation != _campaignEntryNavigationRequestVersion ||
                !identity.IsCurrent(this) || status == sender.Message) return;
            sender.Message = status;
            NotifyProgress();
        }
        using var cancelled = cancellationToken.Register(Retire);
        CampaignEditor.CollectedSaveAuthorityChanging += Retire;
        ScenarioEditor.CollectedSaveAuthorityChanging += Retire;
        try
        {
            return await Task.Run(async () => await _collectedSaveCoordinator.PrepareAsync(requests, cancellationToken, progress), cancellationToken);
        }
        finally
        {
            progress.Retire();
            CampaignEditor.CollectedSaveAuthorityChanging -= Retire;
            ScenarioEditor.CollectedSaveAuthorityChanging -= Retire;
            if (ReferenceEquals(progress, _sourceReviewProgress))
            {
                _sourceReviewProgress = null;
                if (progress.Message is not null) NotifyProgress();
            }
        }
    }
}

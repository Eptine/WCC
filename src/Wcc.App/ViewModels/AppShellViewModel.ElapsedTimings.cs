using System;
using System.Diagnostics;
using System.Threading;
using Wcc.App.ViewModels.Wcc;

namespace Wcc.App.ViewModels;

public partial class AppShellViewModel
{
    private long _campaignElapsedTimingVersion;
    private sealed record CampaignElapsedReports(long Version, WccOperationElapsedReport? Context,
        WccOperationElapsedReport? ReadingCheck, WccSavePerformanceReport? Save = null);
    private CampaignElapsedReports _campaignElapsedReports = new(0, null, null);
    private WccOperationElapsedReport? _lastLibrarySidebarPreparation;

    public WccOperationElapsedReport? LastCampaignContextPreparation => Volatile.Read(ref _campaignElapsedReports).Context;
    public WccOperationElapsedReport? LastCampaignReadAssessment => Volatile.Read(ref _campaignElapsedReports).ReadingCheck;
    public WccOperationElapsedReport? LastLibrarySidebarPreparation => Volatile.Read(ref _lastLibrarySidebarPreparation);

    // Start without callbacks: metadata/source setup already owns the next
    // presentation notification, and must not be reentered by a timing reset.
    private long BeginCampaignElapsedTiming()
    {
        var version = Interlocked.Increment(ref _campaignElapsedTimingVersion);
        while (true)
        {
            var previous = Volatile.Read(ref _campaignElapsedReports);
            if (previous.Version >= version || ReferenceEquals(Interlocked.CompareExchange(ref _campaignElapsedReports,
                    new(version, null, null), previous), previous)) return version;
        }
    }

    private void PublishCampaignContextElapsed(long version, long started, string outcome, Func<bool> isCurrent)
    {
        var report = new WccOperationElapsedReport("Campaign context preparation (metadata and index setup)",
            Stopwatch.GetElapsedTime(started), outcome);
        PublishCampaignElapsed(version, report, readingCheck: false, isCurrent);
    }

    private void PublishCampaignReadElapsed(long version, long started, string outcome, Func<bool> isCurrent)
    {
        var report = new WccOperationElapsedReport("Campaign reading check (scan only)", Stopwatch.GetElapsedTime(started), outcome);
        PublishCampaignElapsed(version, report, readingCheck: true, isCurrent);
    }

    private void PublishCampaignElapsed(long version, WccOperationElapsedReport report, bool readingCheck, Func<bool> isCurrent)
    {
        // Currency checks may consult the campaign's existing publication gate.
        // Do not hold a second lock while asking that owner for its evidence.
        while (true)
        {
            var previous = Volatile.Read(ref _campaignElapsedReports);
            if (previous.Version != version || !isCurrent()) return;
            var next = readingCheck ? previous with { ReadingCheck = report } : previous with { Context = report };
            if (ReferenceEquals(Interlocked.CompareExchange(ref _campaignElapsedReports, next, previous), previous)) break;
        }
        OnPropertyChanged(readingCheck ? nameof(LastCampaignReadAssessment) : nameof(LastCampaignContextPreparation));
        OnPropertyChanged(nameof(ShellStatusDetail));
    }

    private void PublishLibrarySidebarElapsed(LibraryUnitSidebarPreparation work, long started, string outcome)
    {
        var report = new WccOperationElapsedReport("Library unit preview preparation", Stopwatch.GetElapsedTime(started), outcome);
        void Publish()
        {
            lock (_unitDisplaySync)
            {
                if (!IsCurrentLibraryUnitSidebarPreparation(work)) return;
                Volatile.Write(ref _lastLibrarySidebarPreparation, report);
                OnPropertyChanged(nameof(LastLibrarySidebarPreparation));
                OnPropertyChanged(nameof(ShellStatusDetail));
            }
        }
        if (work.Owner is null || ReferenceEquals(work.Owner, SynchronizationContext.Current)) Publish();
        else work.Owner.Post(_ => Publish(), null);
    }

    private string ElapsedTimingsDetail
    {
        get
        {
            var campaign = Volatile.Read(ref _campaignElapsedReports);
            var reports = new[] { campaign.Context, campaign.ReadingCheck, LastLibrarySidebarPreparation,
                CampaignEditor.LastCampaignTabPreparation, ScenarioEditor.LastScenarioTabPreparation };
            var summaries = string.Join("\n", Array.ConvertAll(Array.FindAll(reports, report => report is not null), report => report!.Summary));
            return summaries.Length == 0 ? string.Empty : "\n\n" + summaries +
                "\nThese separate operations may overlap. The reading check excludes time spent in the notice dialog.";
        }
    }
}

using System;

namespace Wcc.App.ViewModels;

public partial class CampaignWindowViewModel
{
    // The host returns a factory bound to the Save active at this generation's
    // start. Later callbacks cannot acquire a different Save's collector.
    internal Func<long, Func<string, IDisposable?>?>? CaptureSavePreparationGroupMeasurements { get; set; }

    private Func<string, IDisposable?>? CaptureCampaignPreparationMeasurements(long generation) =>
        CaptureSavePreparationGroupMeasurements is { } capture
            ? capture(generation)
            : CaptureSavePreparationMeasurements?.Invoke();
}

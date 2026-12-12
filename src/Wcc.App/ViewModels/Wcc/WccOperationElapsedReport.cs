using System;
using System.Globalization;

namespace Wcc.App.ViewModels.Wcc;

/// <summary>Detached elapsed-time display data. Retains no operation or source context.</summary>
public sealed record WccOperationElapsedReport(string Label, TimeSpan Elapsed, string Outcome)
{
    public string Summary => $"{Label}: {Outcome}, {Elapsed.TotalSeconds.ToString("0.00", CultureInfo.InvariantCulture)} s";
}

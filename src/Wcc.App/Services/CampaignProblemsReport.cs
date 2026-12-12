using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Wcc.App.ViewModels;
using Wcc.Core.Library;
using Wcc.Core.Wml.Checking;

namespace Wcc.App.Services;

/// <summary>Only completed diagnostics and their unique source excerpts cross the worker boundary.</summary>
internal sealed record CampaignProblemsReport(IReadOnlyList<WmlCheckDiagnostic> Diagnostics,
    IReadOnlyList<CampaignProblemLocation> Excerpts, WmlTesterReuseCounts? Reuse)
{
    public string Coverage { get; init; } = "";
    public string? PartialCoverage { get; init; }
    internal static CampaignProblemsReport Capture(string entry, WmlTesterCapturedCheck runner, WmlTesterCheckModules modules, CancellationToken token)
    {
        var result = runner([], modules.Selected(), token);
        var report = result.Report;
        // Duplicate paths in different contexts are usable only if the exact captured text agrees.
        var sources = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var source in report.Sources.Concat(report.ReferenceContext?.Sources ?? []))
        {
            token.ThrowIfCancellationRequested();
            if (!sources.TryGetValue(source.Path, out var previous)) sources.Add(source.Path, source.Text);
            else if (previous != source.Text) sources[source.Path] = null;
        }
        var root = Path.GetDirectoryName(Path.GetFullPath(entry))!;
        var locations = new Dictionary<WmlCheckLocation, CampaignProblemLocation>();
        var sourceHashes = new Dictionary<string, string>(StringComparer.Ordinal);
        void Locate(WmlCheckLocation location)
        {
            if (locations.ContainsKey(location)) return;
            var relative = Path.IsPathFullyQualified(location.Path) ? Path.GetRelativePath(root, location.Path) : null;
            var external = relative is null || Path.IsPathRooted(relative) || relative == ".." ||
                           relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
            var found = new CampaignProblemLocation(location, external, null, "", "");
            if (sources.GetValueOrDefault(location.Path) is { } source && location.StartOffset >= 0 &&
                location.Length >= 0 && location.StartOffset <= source.Length - location.Length)
            {
                int start = location.StartOffset, end = start + Math.Min(location.Length, 512);
                int before = start, after = end;
                while (before > 0 && start - before < 200 && source[before - 1] is not ('\r' or '\n')) --before;
                while (after < source.Length && after - end < 200 && source[after] is not ('\r' or '\n')) ++after;
                if (!sourceHashes.TryGetValue(location.Path, out var hash))
                    sourceHashes.Add(location.Path, hash = WccContentHash.ComputeText(source));
                found = new(location, external, source[before..start], source[start..end], source[end..after]) { SourceHash = hash };
            }
            locations.Add(location, found);
        }
        foreach (var finding in report.Diagnostics)
        {
            token.ThrowIfCancellationRequested();
            Locate(finding.Location);
            foreach (var related in finding.RelatedLocations) Locate(related);
        }
        var evaluations = report.CampaignContext?.Evaluations;
        var partial = evaluations?.Where(item => !item.Evaluation.IsComplete && !item.Evaluation.HasOnlyLocalInvocationFailures)
            .Select(item => item.Label).Distinct(StringComparer.Ordinal).ToArray();
        return new(report.Diagnostics, locations.Values.ToArray(), result.Reuse)
        {
            Coverage = report.CoverageText + (partial is { Length: > 0 }
                ? "\n\nIncomplete contexts\n" + string.Join("\n", partial) : ""),
            PartialCoverage = evaluations?.Any(item => item.Context.CampaignDefine is not null) != true ? "No gameplay context was checked." :
                partial is { Length: > 0 } || report.CampaignContext?.SkippedGameplay.Count > 0 ? "Gameplay coverage is partial." :
                evaluations?.Any(item => item.Evaluation.HasOnlyLocalInvocationFailures) == true ? "Independent checks continued after the rejected calls." : null
        };
    }
}

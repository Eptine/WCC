using Wcc.Core.Campaigns;
using Wcc.Core.Wml;

namespace Wcc.Core.Scenarios;

/// <summary>A replacement of the exact scope opened in one revision of the campaign main working copy.</summary>
public sealed class WccAppliedCampaignRawEdit
{
    internal WccAppliedCampaignRawEdit(WmlStaticSource before, int start, int length, string replacement)
    {
        if (!before.IsAuthored) throw new ArgumentException("Campaign RAW requires an authored main file.", nameof(before));
        ArgumentNullException.ThrowIfNull(replacement);
        SourcePath = before.Path;
        BeforeHash = before.ContentHash;
        Start = start;
        Length = length;
        Replacement = replacement;
    }

    internal string SourcePath { get; }
    internal string BeforeHash { get; }
    internal int Start { get; }
    internal int Length { get; }
    internal string Replacement { get; }

    public static WccAppliedCampaignRawEdit ForWholeFile(WmlStaticSource before, string replacement)
        => new(before, 0, before.Text.Length, replacement);

    public static WccAppliedCampaignRawEdit ForEntry(WmlStaticSource before, CampaignSourceEntry entry, string replacement)
    {
        ArgumentNullException.ThrowIfNull(entry);
        // The grouped and navigation inventories can describe the same occurrence. Both use physical coordinates.
        if (!CampaignSourceInventory.Build(before.Text).Contains(entry) &&
            !CampaignSourceInventory.BuildForNavigation(before.Text).Contains(entry))
            throw new ArgumentException("The opened inventory entry does not identify that exact occurrence in the main file.", nameof(entry));
        return new(before, entry.StartOffset, entry.EndOffsetExclusive - entry.StartOffset, replacement);
    }

    public static WccAppliedCampaignRawEdit ForPreset(WmlStaticSource before, WccCampaignLocalPresetEntry preset, string replacement)
    {
        ArgumentNullException.ThrowIfNull(preset);
        // The catalog establishes the physical definition for both marker-based and content-receipted presets.
        // Unsupported payloads remain available in RAW, including same-named definitions at other locations.
        var range = preset.DefinitionRange;
        if (!WccScenarioFieldRouteAnalyzer.SameSource(before, range.Source) || before.Text != range.Source.Text)
            throw new ArgumentException("The selected preset does not belong to the open main file revision.", nameof(preset));
        return new(before, range.StartOffset, range.Length, replacement);
    }

    internal static WccProjectComposedFile Compose(WmlStaticSource main, IReadOnlyList<WccAppliedCampaignRawEdit> edits,
        string expectedText, CancellationToken token)
    {
        var current = main;
        var count = CampaignCount(main.Text);
        var ranges = new WccAppliedRawRanges(main);
        foreach (var edit in edits)
        {
            token.ThrowIfCancellationRequested();
            if (edit is null || !string.Equals(edit.SourcePath, main.Path, OperatingSystem.IsWindows() ?
                    StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal) || edit.BeforeHash != current.ContentHash)
                throw new InvalidOperationException("An applied RAW range belongs to a different main file or intermediate revision.");
            var end = edit.Start + edit.Length;
            var text = string.Concat(current.Text.AsSpan(0, edit.Start), edit.Replacement, current.Text.AsSpan(end));
            if (WmlSingleBlockValidator.ValidateSourceStructure(text) is { IsValid: false } invalid)
                throw new InvalidOperationException(invalid.Problem);
            if (CampaignCount(text) != count)
                throw new InvalidOperationException("The RAW change must preserve the main file's campaign blocks.");
            CampaignImporter.ImportFromText(text, main.Path);
            ranges.Replace(edit.Start, edit.Length, edit.Replacement.Length);
            current = new(main.Path, text);
        }
        if (current.Text != expectedText)
            throw new InvalidOperationException("The submitted main file differs from the ordered applied RAW edits.");

        return ranges.Compose(expectedText, allowUnchanged: true);
    }

    private static int CampaignCount(string text) => WmlBlockScanner.FindTopLevelBlockSpans(text)
        .Count(span => span.TagName.Equals("campaign", StringComparison.OrdinalIgnoreCase));

}

using System.Globalization;
using Wcc.Core.Campaigns;
using Wcc.Core.Wml;

namespace Wcc.Core.Scenarios;

public sealed record WccCampaignMainFieldEdit(string OwnerTag, string Key, string Value);

/// <summary>Physical main-file edits for the scalar properties explicitly changed in the campaign model editor.</summary>
public sealed class WccCampaignMainModelEdit
{
    private sealed record ModelBaseline(CampaignDocument Document, Dictionary<(string, string), string?> Values,
        Dictionary<(string, string), WccCampaignMainFieldEdit> Requested)
    {
        internal string? Check(CampaignDocument working)
        {
            if (working.OriginalText != Document.OriginalText || working.CampaignBlockSpan != Document.CampaignBlockSpan ||
                working.TextDomainBlockSpan != Document.TextDomainBlockSpan || !SameBlock(working.CampaignEditableBlock, Document.CampaignEditableBlock) ||
                !SameBlock(working.TextDomainEditableBlock, Document.TextDomainEditableBlock))
                return "The campaign model contains a source fragment outside the edited scalar fields.";
            foreach (var (key, value) in ModelValues(working))
                if (value != Values[key] && (!Requested.TryGetValue(key, out var grant) || value != grant.Value))
                    return "The campaign model contains a change that differs from the submitted scalar fields.";
            return null;
        }
    }

    private readonly ModelBaseline _baseline;
    private WccCampaignMainModelEdit(WmlStaticSource source, string candidateText, List<WccAppliedCampaignRawEdit> edits, ModelBaseline baseline)
    {
        Source = source;
        CandidateText = candidateText;
        Edits = edits.AsReadOnly();
        _baseline = baseline;
    }

    public WmlStaticSource Source { get; }
    public string CandidateText { get; }
    public IReadOnlyList<WccAppliedCampaignRawEdit> Edits { get; }

    public bool MatchesWorkingModel(CampaignDocument working) => _baseline.Check(working) is null;

    public static WccCampaignMainModelEdit Capture(WmlStaticSource main, CampaignDocument working,
        IReadOnlyList<WccCampaignMainFieldEdit> fields)
    {
        ArgumentNullException.ThrowIfNull(main);
        ArgumentNullException.ThrowIfNull(working);
        ArgumentNullException.ThrowIfNull(fields);
        if (!main.IsAuthored || main.Text != working.OriginalText)
            throw new InvalidOperationException("The campaign model belongs to a different main file revision.");

        var baseline = CampaignImporter.ImportFromText(main.Text);
        var requested = fields.ToDictionary(field => (field.OwnerTag, field.Key));
        var originals = ModelValues(baseline);
        var snapshot = new ModelBaseline(baseline, originals, requested);
        if (snapshot.Check(working) is { } conflict) throw new InvalidOperationException(conflict);

        var changed = new List<WccCampaignMainFieldEdit>();
        foreach (var field in fields)
        {
            if (!originals.TryGetValue((field.OwnerTag, field.Key), out var original) || field.Value is null)
                throw new ArgumentException("Choose an editable campaign or textdomain model property.");
            if (field.Value != original) changed.Add(field);
        }
        if (changed.Count == 0) return new(main, main.Text, [], snapshot);

        var structure = WmlAuthoredStructureScanner.Scan(main.Text);
        if (structure.Problem is { } problem) throw new InvalidOperationException(problem);
        var roots = WmlProjectionTreeParser.ParseAuthored(main.Text, structure).Roots;
        var patches = new List<WccScenarioFieldSourcePatch>();
        foreach (var group in changed.GroupBy(field => field.OwnerTag))
        {
            var campaign = group.Key == "campaign";
            var span = campaign ? baseline.CampaignBlockSpan : baseline.TextDomainBlockSpan;
            var block = campaign ? baseline.CampaignEditableBlock : baseline.TextDomainEditableBlock;
            var owners = roots.Where(node => node.TagName.Equals(group.Key, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (span is null || block is null || owners is not [var owner] || owner.PreprocessorConditional ||
                structure.ConditionalLines[owner.EndLineExclusive - 1] ||
                !owner.HasLiteralOpening || !owner.HasStandaloneClosingLine ||
                span.StartIndex != structure.Lines[owner.StartLine].StartOffset + owner.SourceLines[owner.StartLine].IndexOf('[') ||
                span.EndIndexExclusive != structure.Lines[owner.EndLineExclusive - 1].StartOffset +
                    owner.ClosingTagStartColumn + group.Key.Length + 3)
                throw new InvalidOperationException($"The model does not identify one unconditional literal [{group.Key}] declaration.");
            foreach (var field in group)
            {
                if (field.Key == "rank" && !int.TryParse(field.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
                    throw new InvalidOperationException("Enter a single literal value for rank.");
                patches.Add(WccModelFieldSourcePatch.Plan(main, structure, owner, block, field.Key, field.Value));
            }
        }

        var current = main;
        var edits = new List<WccAppliedCampaignRawEdit>();
        // Work backwards so original offsets stay valid. Equal-position insertions retain editor order.
        foreach (var patch in patches.AsEnumerable().Reverse().OrderByDescending(patch => patch.Start))
        {
            edits.Add(new(current, patch.Start, patch.Length, patch.ReplacementText));
            current = new(main.Path, string.Concat(current.Text.AsSpan(0, patch.Start), patch.ReplacementText,
                current.Text.AsSpan(patch.Start + patch.Length)));
        }
        return new(main, current.Text, edits, snapshot);
    }

    private static bool SameBlock(WmlEditableBlock? live, WmlEditableBlock? opened) =>
        live is null || opened is null ? live is null && opened is null :
        live.Lines.SequenceEqual(opened.Lines) && live.Known.Count == opened.Known.Count &&
        live.Known.All(entry => opened.Known.TryGetValue(entry.Key, out var original) && entry.Value == original);

    private static Dictionary<(string, string), string?> ModelValues(CampaignDocument document)
    {
        var campaign = document.Campaign;
        return new()
        {
            [("campaign", "id")] = campaign.Id, [("campaign", "name")] = campaign.NameWml,
            [("campaign", "abbrev")] = campaign.AbbrevWml, [("campaign", "define")] = campaign.Define,
            [("campaign", "first_scenario")] = campaign.FirstScenario, [("campaign", "icon")] = campaign.Icon,
            [("campaign", "image")] = campaign.Image, [("campaign", "background")] = campaign.Background,
            [("campaign", "description")] = campaign.DescriptionWml, [("campaign", "year")] = campaign.Year,
            [("campaign", "rank")] = campaign.Rank?.ToString(CultureInfo.InvariantCulture),
            [("textdomain", "name")] = document.TextDomain?.Name, [("textdomain", "path")] = document.TextDomain?.Path
        };
    }
}

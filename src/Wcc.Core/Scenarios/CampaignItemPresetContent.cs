using Wcc.Core.Wml;

namespace Wcc.Core.Scenarios;

/// <summary>A portable item macro with one configurable placement and its sibling event handlers.</summary>
public sealed class CampaignItemPresetContent
{
    private const string EditorSymbol = "WCC_ITEM_DRAFT";
    public const string NewBody = "    [item]\n        x={X}\n        y={Y}\n    [/item]\n";
    public string Body { get; }
    public string? BaseItemName { get; }
    public string? BaseInvocation { get; }
    public CampaignExternalItemBase? ExternalBase { get; }
    public IReadOnlyList<string> EventPresetNames { get; }
    public WccCampaignLocalPresetEntry? BaseItem { get; }
    public IReadOnlyList<WccCampaignLocalPresetEntry> EventPresets { get; }
    private readonly MapItemAppearanceDraft? appearance;
    private readonly int inlineEvents;
    private readonly int baseDepth;
    public string? Name => appearance?.Fields["name"].Value ?? BaseItem?.Payload?.Item?.Name ?? ExternalBase?.Name;
    public string? Image => appearance?.Fields["image"].Value ?? BaseItem?.Payload?.Item?.Image ?? ExternalBase?.Image;
    public string? Halo => appearance?.Fields["halo"].Value ?? BaseItem?.Payload?.Item?.Halo ?? ExternalBase?.Halo;
    public int EventCount => inlineEvents + EventPresets.Count + (ExternalBase?.EventTexts.Count ?? 0) + (BaseItem?.Payload?.Item?.EventCount ?? 0);
    internal IEnumerable<string> ReferenceNames => ExternalBase is null && BaseItemName is { } name ? EventPresetNames.Prepend(name) : EventPresetNames;
    internal IEnumerable<WccCampaignLocalPresetEntry> References => BaseItem is { } item ? EventPresets.Prepend(item) : EventPresets;

    /// <summary>Each saved definition needed to expand this item, including events and their unit references.</summary>
    public IEnumerable<WccCampaignLocalPresetEntry> Closure()
    {
        var pending = new Stack<WccCampaignLocalPresetEntry>(References);
        var visited = new HashSet<Guid>();
        while (pending.TryPop(out var entry))
        {
            if (!visited.Add(entry.Id)) continue;
            yield return entry;
            foreach (var child in entry.Payload?.Item?.References ?? entry.Payload?.EventUnitPresets ?? [])
                pending.Push(child);
        }
    }

    private CampaignItemPresetContent(string body, MapItemAppearanceDraft? appearance, int inlineEvents, WmlMacroInvocationSyntax? baseCall,
        IReadOnlyList<string> eventNames, WccCampaignLocalPresetEntry? baseItem = null, IReadOnlyList<WccCampaignLocalPresetEntry>? events = null, CampaignExternalItemBase? externalBase = null)
    {
        Body = body;
        this.appearance = appearance;
        this.inlineEvents = inlineEvents;
        BaseItemName = baseCall?.Name;
        BaseInvocation = baseCall?.RawText;
        ExternalBase = externalBase;
        EventPresetNames = eventNames;
        baseDepth = 1 + (baseItem?.Payload?.Item?.baseDepth ?? 0);
        if (baseDepth > WmlStaticEvaluationLimits.Campaign.MaxExpansionDepth)
            throw new ArgumentException("The base item chain exceeds the campaign expansion depth.");
        BaseItem = baseItem;
        EventPresets = events ?? [];
    }

    public CampaignItemPresetContent BindReferences(IReadOnlyList<WccCampaignLocalPresetEntry> eligible, CampaignExternalItemSources? externalSources = null)
    {
        WccCampaignLocalPresetEntry Find(string name, WccCampaignLocalPresetRole role)
        {
            var matches = eligible.Where(entry => entry.Name == name).ToArray();
            if (matches is not [var match] || !match.IsSupported || match.Role != role)
                throw new ArgumentException($"The referenced {role} preset {name} needs one available definition in this scope.");
            if (match.Payload?.Item is { } item && item.ReferenceNames.Count() != item.References.Count())
                throw new ArgumentException($"The base Item preset {name} has unresolved references.");
            return match;
        }
        WmlMacroInvocationSyntax? baseCall = null;
        WccCampaignLocalPresetEntry? parent = null;
        CampaignExternalItemBase? external = null;
        if (BaseInvocation is { } invocation && WmlMacroInvocationSyntaxScanner.TryParseSingle(invocation, out baseCall))
        {
            if (externalSources is not null && !eligible.Any(entry => entry.Name == baseCall!.Name))
                external = externalSources.Resolve(invocation);
            else
            {
                if (baseCall!.Arguments is not [{ RawText: "{X}" }, { RawText: "{Y}" }])
                    throw new ArgumentException("Managed Item presets take X and Y in that order.");
                parent = Find(baseCall.Name, WccCampaignLocalPresetRole.Item);
            }
        }
        return new(Body, appearance, inlineEvents, baseCall, EventPresetNames, parent,
            Array.AsReadOnly(EventPresetNames.Select(name => Find(name, WccCampaignLocalPresetRole.Event)).ToArray()), external);
    }

    public static string EditorSource(string body, string symbol = EditorSymbol) => "#define " + symbol + " X Y\n" + body.TrimEnd('\r', '\n') + "\n#enddef";

    public static CampaignItemPresetContent FromEditor(string source, string symbol = EditorSymbol)
    {
        var lines = source.ReplaceLineEndings("\n").TrimEnd().Split('\n');
        if (lines.Length < 3 || lines[0].Trim() != "#define " + symbol + " X Y" || lines[^1].Trim() != "#enddef")
            throw new ArgumentException("Keep the preset header and closing #enddef. Set the macro name in the preset form.");
        return Parse(string.Join("\n", lines[1..^1]) + "\n");
    }

    public static bool ForwardsPlacement(WmlMacroInvocationSyntax call) =>
        call.Arguments.Count(arg => arg.RawText == "{X}") == 1 && call.Arguments.Count(arg => arg.RawText == "{Y}") == 1;

    public IEnumerable<CampaignExternalItemBase> ExternalBases() =>
        Closure().Select(entry => entry.Payload?.Item?.ExternalBase).Prepend(ExternalBase).OfType<CampaignExternalItemBase>();

    public static CampaignItemPresetContent Parse(string body)
    {
        if (body.Length > 2 * 1024 * 1024) throw new ArgumentException("This item preset is too large.");
        body = body.ReplaceLineEndings("\n");
        var structure = WmlAuthoredStructureScanner.Scan(body);
        var roots = WmlProjectionTreeParser.ParseAuthored(body, structure).Roots;
        if (structure.Problem is not null ||
            roots.Any(row => row.TagName is not ("event" or "item") || !row.HasLiteralOpening || !row.HasStandaloneClosingLine || row.PreprocessorConditional) ||
            structure.Directives.Any(d => d.Name is not ("ifdef" or "ifndef" or "else" or "endif")))
            throw new ArgumentException("Use one item or base Item preset and optional event blocks or Event presets.");
        var blocks = roots.Select(row => (Start: structure.Lines[row.StartLine].StartOffset, End: structure.Lines[row.EndLineExclusive - 1].EndOffsetExclusive)).ToList();
        WmlMacroInvocationSyntax? baseCall = null;
        var eventNames = new List<string>();
        foreach (var call in WmlMacroInvocationSyntaxScanner.Scan(body).Where(call => call.NestingDepth == 0))
        {
            if (blocks.Any(block => block.Start <= call.Span.StartOffset && call.Span.EndOffsetExclusive <= block.End))
            {
                if (call.Name is not ("X" or "Y") || call.Arguments.Count != 0)
                    throw new ArgumentException($"The macro {call.Name} inside a block requires source editing.");
                continue;
            }
            var line = structure.Lines[call.Span.StartLine];
            var last = structure.Lines[call.Span.EndLine];
            if (call.Name is "X" or "Y" || !WmlPreprocessorToken.IsLiteralMacroName(call.Name) ||
                !string.IsNullOrWhiteSpace(body[line.StartOffset..call.Span.StartOffset]) ||
                !MapItemLinkedEvent.IsPlacementGap(body.AsSpan(call.Span.EndOffsetExclusive, last.EndOffsetExclusive - call.Span.EndOffsetExclusive)))
                throw new ArgumentException("Put each referenced preset on its own line.");
            if (call.Arguments.Count == 0) eventNames.Add(call.Name);
            else if (ForwardsPlacement(call) && baseCall is null) baseCall = call;
            else throw new ArgumentException("A base Item takes the placement's {X} and {Y}. Event presets take no arguments.");
            blocks.Add((line.StartOffset, last.EndOffsetExclusive));
        }
        var end = 0;
        foreach (var block in blocks.OrderBy(block => block.Start))
        {
            if (block.Start < end || !MapItemLinkedEvent.IsPlacementGap(body.AsSpan(end, block.Start - end)))
                throw new ArgumentException("Unexpected code between item and event blocks.");
            end = block.End;
        }
        if (!MapItemLinkedEvent.IsPlacementGap(body.AsSpan(end))) throw new ArgumentException("Unexpected code after the item or event.");
        var items = roots.Where(row => row.TagName == "item").ToArray();
        if (items.Length + (baseCall is null ? 0 : 1) != 1)
            throw new ArgumentException("Choose one item or one base Item preset.");
        MapItemAppearanceDraft? appearance = null;
        if (items is [var item])
        {
            if (MapItemLinkedEvent.ReadCoordinates(item.RawText) != ("{X}", "{Y}"))
                throw new ArgumentException("Keep x={X} and y={Y} so each placement supplies its own hex.");
            appearance = new(item.RawText);
            if (string.IsNullOrWhiteSpace(appearance.Fields["image"].Value) && string.IsNullOrWhiteSpace(appearance.Fields["halo"].Value))
                throw new ArgumentException("Choose an image or a halo for the item preset.");
        }
        return new(body, appearance, roots.Count(row => row.TagName == "event"), baseCall, eventNames.AsReadOnly());
    }
}

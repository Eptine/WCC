using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using Wcc.Core.Wml;

namespace Wcc.Core.Scenarios;

/// <summary>A read-only base, projected from the selected campaign's captured macro sources.</summary>
public sealed class CampaignExternalItemBase
{
    internal CampaignExternalItemBase(string invocation, IReadOnlyList<string> items, IReadOnlyList<string> events,
        IReadOnlyList<(WmlMacroExpansionDefinition Macro, WmlStaticSourceRange Range)> definitions)
    {
        Invocation = invocation;
        ItemTexts = items;
        EventTexts = events;
        Definitions = definitions.Select(pair => pair.Macro).ToArray();
        Ranges = definitions.Select(pair => pair.Range).ToArray();
        var layers = items.Select(text => (Text: text, Fields: new MapItemAppearanceDraft(text).Fields)).ToArray();
        ItemText = layers.FirstOrDefault(layer => layer.Fields["image"].Value.Length > 0).Text ?? items[0];
        Name = FirstValue("name");
        Image = FirstValue("image");
        Halo = FirstValue("halo");

        string FirstValue(string field) => layers.Select(layer => layer.Fields[field].Value)
            .FirstOrDefault(value => !string.IsNullOrWhiteSpace(value)) ?? string.Empty;
    }
    public string Invocation { get; }
    public string ItemText { get; }
    public IReadOnlyList<string> ItemTexts { get; }
    public IReadOnlyList<string> EventTexts { get; }
    public IReadOnlyList<WmlMacroExpansionDefinition> Definitions { get; }
    public WmlStaticSourceRange Definition => Ranges[0];
    internal IReadOnlyList<WmlStaticSourceRange> Ranges { get; }
    public string? Name { get; }
    public string? Image { get; }
    public string? Halo { get; }
    internal static bool SameSite(WmlStaticSourceRange? evaluated, WmlStaticSourceRange captured) =>
        evaluated is not null && evaluated.Source.Path == captured.Source.Path && evaluated.Source.ContentHash == captured.Source.ContentHash &&
        evaluated.StartOffset == captured.StartOffset && evaluated.Length == captured.Length;
}

/// <summary>Looks up only the definitions needed by a selected external item in immutable source text.
/// The campaign evaluation independently verifies the selected definition at invocation time.</summary>
public sealed partial class CampaignExternalItemSources
{
    private readonly IReadOnlyList<WmlStaticSource> sources;
    private readonly WmlEvaluationContext context;
    private readonly IReadOnlySet<string> managedNames;
    private readonly ConcurrentDictionary<string, CampaignExternalItemBase> cache = new(StringComparer.Ordinal);
    private readonly Lazy<ILookup<string, WmlStaticSource>> providers;
    private readonly ConcurrentDictionary<WmlStaticSource, IReadOnlyDictionary<string, WmlStaticSourceRange[]>> ranges = new();

    internal CampaignExternalItemSources(IReadOnlyList<WmlStaticSource> sources, WmlEvaluationContext? context, IEnumerable<string> managedNames)
    {
        this.sources = sources;
        this.context = context ?? new();
        this.managedNames = managedNames.ToHashSet(StringComparer.Ordinal);
        providers = new(() => this.sources.Where(source => source.IsAuthored && source.Text.Contains("#define", StringComparison.Ordinal))
            .DistinctBy(source => (source.Path, source.ContentHash))
            .SelectMany(source => Header().Matches(source.Text).Select(match => match.Groups[1].Value)
                .Distinct(StringComparer.Ordinal).Select(name => (name, source))).ToLookup(row => row.name, row => row.source, StringComparer.Ordinal));
    }

    [GeneratedRegex(@"(?m)^[ \t]*#define[ \t]+(\S+)", RegexOptions.CultureInvariant)]
    private static partial Regex Header();

    public bool Contains(string name, string? path, int? zeroBasedSourceStartLine)
    {
        if (path is null || !zeroBasedSourceStartLine.HasValue || managedNames.Contains(name)) return false;
        var found = providers.Value[name].SelectMany(file => ranges.GetOrAdd(file, ReadRanges).GetValueOrDefault(name) ?? []).ToArray();
        return found is [var match] && string.Equals(match.Source.Path, path,
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal) &&
            match.Source.Text.AsSpan(0, match.StartOffset).Count('\n') == zeroBasedSourceStartLine.Value;
    }

    public CampaignExternalItemBase Resolve(string invocation) => cache.GetOrAdd(invocation.Trim(), Read);

    private CampaignExternalItemBase Read(string invocation)
    {
        if (!WmlMacroInvocationSyntaxScanner.TryParseSingle(invocation, out var call) || call is null ||
            !CampaignItemPresetContent.ForwardsPlacement(call) || managedNames.Contains(call.Name))
            throw new ArgumentException("Choose a visible external Item with both placement coordinates.");
        var definitions = new List<(WmlMacroExpansionDefinition Macro, WmlStaticSourceRange Range)>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var pending = new Queue<string>();
        pending.Enqueue(call.Name);
        foreach (var argumentCall in WmlMacroInvocationSyntaxScanner.Scan(invocation).Where(nested =>
            nested.NestingDepth > 0 && nested.Name is not ("X" or "Y")))
            pending.Enqueue(argumentCall.Name);
        while (pending.TryDequeue(out var name))
        {
            if (!seen.Add(name)) continue;
            var found = providers.Value[name].SelectMany(file => ranges.GetOrAdd(file, ReadRanges).GetValueOrDefault(name) ?? []).ToArray();
            if (found.Length == 0 && name != call.Name) continue;
            if (found is not [var range] || managedNames.Contains(name))
                throw new ArgumentException($"The external item needs one visible source definition for {name}.");
            var line = range.Source.Text.AsSpan(0, range.StartOffset).Count('\n');
            var macro = new WmlMacroExpansionDefinition(name, range.Text, range.Source.Path, SourceStartLine: line)
                { TextDomain = WmlTextDomainCapture.BeforeOffset(range.Source.Text, range.StartOffset) };
            if (!WmlMacroDefinitionTemplate.TryParse(macro, out var template, out _) || template is null)
                throw new ArgumentException($"The definition of {name} requires source editing.");
            definitions.Add((macro, range));
            var parameters = template.Parameters.Concat(template.OptionalParameters.Select(option => option.Name)).ToHashSet(StringComparer.Ordinal);
            foreach (var nested in WmlMacroInvocationSyntaxScanner.Scan(range.Text))
                if (!parameters.Contains(nested.Name)) pending.Enqueue(nested.Name);
        }
        var probeSymbol = "WCC_ITEM_PREVIEW";
        while (seen.Contains(probeSymbol)) probeSymbol += "_";
        var prelude = string.Join("\n", definitions.Select(pair => pair.Macro.RawText));
        var marker = "WCC_COORDINATE_PREVIEW_";
        while (prelude.Contains(marker, StringComparison.Ordinal) || invocation.Contains(marker, StringComparison.Ordinal)) marker += "_";
        var x = marker + "X";
        var y = marker + "Y";
        string Display(string raw) => raw.Replace(x, "{X}", StringComparison.Ordinal).Replace(y, "{Y}", StringComparison.Ordinal);
        var sample = prelude + "\n" + CampaignItemPresetContent.EditorSource(invocation, probeSymbol) +
            "\n{" + probeSymbol + " " + x + " " + y + "}\n";
        var output = new WmlStaticEvaluator().Evaluate(new(new("item-base-preview", sample, false), context, IsInitialEnvironmentComplete: true));
        var issue = output.Diagnostics.FirstOrDefault(diagnostic => diagnostic.IsBlocking);
        if (!output.IsComplete || issue is not null)
            throw new ArgumentException($"The artwork and events for {call.Name} could not be resolved. " +
                (issue?.Message ?? "The preset exceeds the preview evaluation limits."));
        var tree = WmlProjectionTreeParser.ParseAuthored(output.Text, WmlAuthoredStructureScanner.Scan(output.Text));
        if (tree.Roots.Any(row => row.TagName is not ("item" or "event" or "time_area") || !row.HasClosingTag))
            throw new ArgumentException("This preset also generates content outside the item and event blocks.");
        var events = tree.Roots.Where(node => node.TagName == "event").ToArray();
        var startup = events.Where(node => node.Children.Count > 0 && node.Children.All(child => child.TagName == "item") &&
            WmlEditableBlockParser.ReadPlaybackValues(new("event", node.RawText), new HashSet<string> { "name" })
                .Known.GetValueOrDefault("name")?.Value.Trim('"') is "start" or "prestart").ToArray();
        var items = tree.Roots.Where(node => node.TagName == "item").Concat(startup.SelectMany(node => node.Children))
            .OrderBy(node => node.StartLine).ToArray();
        if (items.Length == 0 || items.Any(item => MapItemLinkedEvent.ReadCoordinates(item.RawText) != (x, y)))
            throw new ArgumentException("The base must place all its artwork at the forwarded X and Y coordinates.");
        return new(invocation, items.Select(item => Display(item.RawText)).ToArray(),
            events.Except(startup).Select(node => Display(node.RawText)).ToArray(), definitions);
    }

    private static IReadOnlyDictionary<string, WmlStaticSourceRange[]> ReadRanges(WmlStaticSource source)
    {
        var scan = WmlAuthoredStructureScanner.Scan(source.Text);
        var found = new List<(string Name, WmlStaticSourceRange Range)>();
        var start = -1;
        string? name = null;
        foreach (var directive in scan.Directives)
        {
            var line = scan.Lines[directive.Line];
            if (directive.Name == "define" && directive.DefinitionDepth == 0)
            {
                var header = source.Text[line.StartOffset..line.ContentEndOffset].TrimStart();
                var words = header.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                start = line.ContentEndOffset - header.Length;
                name = words.Length >= 2 ? words[1] : null;
            }
            else if (directive.Name == "enddef" && directive.DefinitionDepth == 1 && name is not null)
            {
                found.Add((name, new(source, start, line.EndOffsetExclusive - start)));
                name = null;
            }
        }
        return found.GroupBy(row => row.Name, StringComparer.Ordinal).ToDictionary(group => group.Key, group => group.Select(row => row.Range).ToArray());
    }
}

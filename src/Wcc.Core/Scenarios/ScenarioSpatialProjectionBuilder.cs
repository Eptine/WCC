using System.Globalization;
using Wcc.Core.Wml;

namespace Wcc.Core.Scenarios;

/// <summary>
/// Builds a read-only, context-specific spatial view of a scenario. Whole-line
/// macros are expanded through the shared bounded service; the authoritative
/// scenario block is never replaced or rewritten.
/// </summary>
public sealed partial class ScenarioSpatialProjectionBuilder(
    IWmlMacroExpansionService? macroExpansionService = null)
{
    private static readonly HashSet<string> SpatialKeys = new(
        [
            "x", "y", "x,y", "side", "id", "type", "name", "canrecruit",
            "placement", "image", "halo", "z_order", "text", "terrain", "map_file", "map_data",
            "location_id", "area", "time_of_day", "time_of_day_id", "owner_side",
            "gives_income", "find_in", "radius", "formula", "lua_function"
        ],
        StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> RuntimeConditionalTags = new(
        ["if", "then", "else", "elseif", "switch", "case", "for", "foreach", "repeat", "while", "do",
            "random_placement", "option", "on_undo", "set_menu_item"],
        StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> MapChangeTags = new(
        ["terrain", "terrain_mask", "replace_map", "capture_village", "remove_label"],
        StringComparer.OrdinalIgnoreCase);

    private readonly IWmlMacroExpansionService _macroExpansionService =
        macroExpansionService ?? new WmlMacroExpansionService();

    public ScenarioSpatialProjection Build(
        ScenarioDocument document,
        IEnumerable<WmlMacroExpansionDefinition>? localDefinitions = null,
        IWmlMacroExpansionDefinitionResolver? fallbackResolver = null)
    {
        if (document is null) throw new ArgumentNullException(nameof(document));

        var expansion = _macroExpansionService.Expand(
            document.EditableBlock.ToRawText(),
            localDefinitions,
            fallbackResolver,
            new WmlMacroExpansionOptions(MaxExpansionDepth: 24, MaxExpandedLines: 65536, CaptureLiteralSourceLines: true));
        return Build(document, expansion);
    }

    public ScenarioSpatialProjection Build(
        ScenarioDocument document,
        WmlMacroExpansionResult expansion)
    {
        if (document is null) throw new ArgumentNullException(nameof(document));
        if (expansion is null) throw new ArgumentNullException(nameof(expansion));

        return Build(
            document,
            expansion,
            WmlProjectionTreeParser.Parse(expansion.ExpandedText),
            isWesnothPreprocessed: false);
    }

    public ScenarioSpatialProjection Build(
        ScenarioDocument document,
        WmlEffectiveDocumentProjection effectiveProjection)
    {
        if (effectiveProjection is null) throw new ArgumentNullException(nameof(effectiveProjection));
        return Build(
            document,
            effectiveProjection.MacroExpansion,
            effectiveProjection.ProjectionTree,
            effectiveProjection.Authority == WmlEvaluationAuthority.WesnothPreprocessor);
    }

    private static ScenarioSpatialProjection Build(
        ScenarioDocument document,
        WmlMacroExpansionResult expansion,
        WmlProjectionTree parsed,
        bool isWesnothPreprocessed)
    {
        if (document is null) throw new ArgumentNullException(nameof(document));
        if (!isWesnothPreprocessed && expansion.ExpandedText.Contains("#define", StringComparison.OrdinalIgnoreCase))
            parsed = WmlProjectionTreeParser.ParseAuthored(expansion.ExpandedText);
        var scenario = parsed.Roots.FirstOrDefault(x =>
            string.Equals(x.TagName, "scenario", StringComparison.OrdinalIgnoreCase));
        if (scenario is null)
        {
            return new ScenarioSpatialProjection
            {
                MacroExpansion = expansion,
                Diagnostics = ["The expanded projection contains no readable [scenario] block."]
            };
        }

        var entries = new List<ScenarioSpatialEntry>();
        var itemLocations = new ItemLocations(scenario);
        var nextId = 1;
        foreach (var node in scenario.DescendantsAndSelf())
        {
            if (ReferenceEquals(node, scenario))
                continue;

            if (string.Equals(node.TagName, "side", StringComparison.OrdinalIgnoreCase))
            {
                AddSideLeader(
                    node,
                    expansion,
                    entries,
                    ref nextId,
                    isWesnothPreprocessed,
                    isExplicitLeaderTag: false,
                    fallbackStartingSide: null);
                continue;
            }

            if (string.Equals(node.TagName, "leader", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(node.Parent?.TagName, "side", StringComparison.OrdinalIgnoreCase))
            {
                var parentValues = ReadValues(node.Parent!);
                AddSideLeader(
                    node,
                    expansion,
                    entries,
                    ref nextId,
                    isWesnothPreprocessed,
                    isExplicitLeaderTag: true,
                    fallbackStartingSide: ParseSingleInteger(ReadDisplay(parentValues, "side")));
                continue;
            }

            if (string.Equals(node.TagName, "unit", StringComparison.OrdinalIgnoreCase))
            {
                AddCoordinateEntry(
                    node,
                    ScenarioSpatialKind.Unit,
                    BuildUnitTitle,
                    expansion,
                    entries,
                    ref nextId,
                    isWesnothPreprocessed);
                continue;
            }

            if (node.TagName is "item" or "remove_item")
            {
                if (IsMapItemAction(node))
                {
                    var values = ReadItemValues(node);
                    var kind = node.TagName == "item" ? ScenarioSpatialKind.Item : ScenarioSpatialKind.MapChange;
                    var position = ReadPosition(values, false);
                    var evidence = position.State == ScenarioSpatialPositionState.Unresolved
                        ? itemLocations.Trace(node, position.RawX, position.RawY) : null;
                    if (evidence?.Coordinate is { } location)
                        position = position with { State = ScenarioSpatialPositionState.Exact, Coordinates = [location] };
                    AddEntry(node, kind, "Remove item", position,
                        expansion, entries, ref nextId, isWesnothPreprocessed, itemValues: values, locationEvidence: evidence);
                }
                continue;
            }

            if (string.Equals(node.TagName, "label", StringComparison.OrdinalIgnoreCase))
            {
                AddCoordinateEntry(
                    node,
                    ScenarioSpatialKind.Label,
                    BuildLabelTitle,
                    expansion,
                    entries,
                    ref nextId,
                    isWesnothPreprocessed);
                continue;
            }

            if (string.Equals(node.TagName, "event", StringComparison.OrdinalIgnoreCase))
            {
                AddEventTriggers(
                    node,
                    expansion,
                    entries,
                    ref nextId,
                    isWesnothPreprocessed);
                continue;
            }

            if (MapChangeTags.Contains(node.TagName))
            {
                AddCoordinateEntry(
                    node,
                    ScenarioSpatialKind.MapChange,
                    BuildMapChangeTitle,
                    expansion,
                    entries,
                    ref nextId,
                    isWesnothPreprocessed,
                    positionOptional: string.Equals(node.TagName, "replace_map", StringComparison.OrdinalIgnoreCase));
            }
        }

        MarkTransientItems(entries);
        if (!isWesnothPreprocessed) ScenarioItemSourceIndex.Bind(document, expansion, scenario, entries);
        var diagnostics = new List<string>();
        var issueCount = expansion.Issues
            .Select(x => x.Message)
            .Distinct(StringComparer.Ordinal)
            .Count();
        if (issueCount > 0)
        {
            diagnostics.Add(
                $"{issueCount} macro expansion issue(s) may hide additional spatial entries; known literal/generated entries remain visible.");
        }

        var conditionalCount = entries.Count(x => x.IsConditional);
        if (conditionalCount > 0)
        {
            diagnostics.Add(
                $"{conditionalCount} spatial entr{(conditionalCount == 1 ? "y is" : "ies are")} conditional and are shown as possible states, not applied map state.");
        }

        return new ScenarioSpatialProjection
        {
            Entries = entries,
            MacroExpansion = expansion,
            Diagnostics = diagnostics
        };
    }

    private static void AddSideLeader(
        WmlProjectionNode node,
        WmlMacroExpansionResult expansion,
        List<ScenarioSpatialEntry> entries,
        ref int nextId,
        bool isWesnothPreprocessed,
        bool isExplicitLeaderTag,
        int? fallbackStartingSide)
    {
        var values = ReadValues(node);
        var canRecruit = ReadDisplay(values, "canrecruit");
        var type = ReadDisplay(values, "type");
        var id = ReadDisplay(values, "id");
        if (!isExplicitLeaderTag &&
            !ReadsAsYes(canRecruit) &&
            string.IsNullOrWhiteSpace(type) &&
            string.IsNullOrWhiteSpace(id))
            return;

        var position = ReadPosition(values, positionOptional: false);
        var side = ParseSingleInteger(ReadDisplay(values, "side")) ?? fallbackStartingSide;
        if (position.State == ScenarioSpatialPositionState.Unresolved && side is not null &&
            string.IsNullOrWhiteSpace(position.RawX) && string.IsNullOrWhiteSpace(position.RawY))
        {
            position = position with
            {
                State = ScenarioSpatialPositionState.StartingPosition,
                StartingPosition = side
            };
        }

        var titleSubject = id ?? type ?? (side is null ? "Side leader" : $"Side {side} leader");
        AddEntry(
            node,
            ScenarioSpatialKind.SideLeader,
            $"Leader {titleSubject}",
            position,
            expansion,
            entries,
            ref nextId,
            isWesnothPreprocessed);
    }

    private static void AddEventTriggers(
        WmlProjectionNode eventNode,
        WmlMacroExpansionResult expansion,
        List<ScenarioSpatialEntry> entries,
        ref int nextId,
        bool isWesnothPreprocessed)
    {
        var eventValues = ReadValues(eventNode);
        var eventName = ReadDisplay(eventValues, "name") ?? "unnamed";
        var filters = eventNode.Children.Where(x =>
            string.Equals(x.TagName, "filter", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(x.TagName, "filter_second", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(x.TagName, "filter_location", StringComparison.OrdinalIgnoreCase)).ToArray();

        foreach (var filter in filters)
        {
            var values = ReadValues(filter);
            if (!HasPositionExpression(values))
                continue;

            var position = ReadPosition(values, positionOptional: false);
            AddEntry(
                filter,
                ScenarioSpatialKind.EventTrigger,
                $"Event {eventName}",
                position,
                expansion,
                entries,
                ref nextId,
                isWesnothPreprocessed,
                owningEvent: eventNode);
        }

        if (filters.Length == 0 && HasPositionExpression(eventValues))
        {
            AddEntry(
                eventNode,
                ScenarioSpatialKind.EventTrigger,
                $"Event {eventName}",
                ReadPosition(eventValues, positionOptional: false),
                expansion,
                entries,
                ref nextId,
                isWesnothPreprocessed,
                owningEvent: eventNode);
        }
    }

    private static void AddCoordinateEntry(
        WmlProjectionNode node,
        ScenarioSpatialKind kind,
        Func<IReadOnlyDictionary<string, string>, string> titleBuilder,
        WmlMacroExpansionResult expansion,
        List<ScenarioSpatialEntry> entries,
        ref int nextId,
        bool isWesnothPreprocessed,
        bool positionOptional = false)
    {
        var values = ReadValues(node);
        var position = kind == ScenarioSpatialKind.Unit && IsRecallUnit(values)
            ? new PositionReadResult(
                ScenarioSpatialPositionState.NotApplicable,
                [],
                values.GetValueOrDefault("x"),
                values.GetValueOrDefault("y"),
                null)
            : ReadPosition(values, positionOptional);
        AddEntry(
            node,
            kind,
            titleBuilder(values),
            position,
            expansion,
            entries,
            ref nextId,
            isWesnothPreprocessed);
    }

    private static bool IsRecallUnit(IReadOnlyDictionary<string, string> values)
    {
        var placement = ReadDisplay(values, "placement");
        if (string.Equals(placement, "recall", StringComparison.OrdinalIgnoreCase))
            return true;

        var x = ReadDisplay(values, "x");
        var y = ReadDisplay(values, "y");
        if (values.TryGetValue("x,y", out var combined))
        {
            var pair = WmlCoordinateValueText.SplitPair(combined);
            x = pair.ElementAtOrDefault(0);
            y = pair.ElementAtOrDefault(1);
        }

        return string.Equals(x, "recall", StringComparison.OrdinalIgnoreCase) &&
               string.Equals(y, "recall", StringComparison.OrdinalIgnoreCase);
    }

    private static void AddEntry(
        WmlProjectionNode node,
        ScenarioSpatialKind kind,
        string title,
        PositionReadResult position,
        WmlMacroExpansionResult expansion,
        List<ScenarioSpatialEntry> entries,
        ref int nextId,
        bool isWesnothPreprocessed,
        WmlProjectionNode? owningEvent = null,
        IReadOnlyDictionary<string, string>? itemValues = null,
        ItemLocationEvidence? locationEvidence = null)
    {
        owningEvent ??= node.Ancestors().FirstOrDefault(x => x.TagName is "event" or "+event");
        var eventName = owningEvent is null
            ? null
            : ReadDisplay(ReadValues(owningEvent), "name") ?? "unnamed";
        var phase = eventName?.Trim().ToLowerInvariant() switch
        {
            "prestart" => ScenarioSpatialPhase.Prestart,
            "start" => ScenarioSpatialPhase.Start,
            null => ScenarioSpatialPhase.ScenarioSetup,
            _ => ScenarioSpatialPhase.Event
        };
        if (phase == ScenarioSpatialPhase.Event && itemValues is not null && eventName!.Contains(','))
        {
            var names = eventName.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            if (names.Contains("prestart", StringComparer.OrdinalIgnoreCase)) phase = ScenarioSpatialPhase.Prestart;
            else if (names.Contains("start", StringComparer.OrdinalIgnoreCase)) phase = ScenarioSpatialPhase.Start;
        }
        var provenanceId = WmlMacroExpansionService.ReadLeadingProvenanceMarker(node.Lines);
        var provenance = expansion.FindProvenance(provenanceId);
        var conditional = node.PreprocessorConditional || node.Ancestors().Any(x =>
            x.PreprocessorConditional || RuntimeConditionalTags.Contains(x.TagName));
        var sourceKind = isWesnothPreprocessed
            ? ScenarioSpatialSourceKind.WesnothPreprocessed
            : provenance is null
                ? ScenarioSpatialSourceKind.Literal
                : ScenarioSpatialSourceKind.MacroGenerated;
        var item = itemValues is null ? null : ReadItem(node, itemValues, owningEvent, position, locationEvidence?.LocationId);
        WmlMacroExpansionProvenance? invocation = null;
        if (item is not null)
        {
            conditional |= item.IsFiltered;
            if (kind == ScenarioSpatialKind.Item)
            {
                title = item.Name ?? ItemTitleFromArtwork(item.Image ?? item.FirstHaloFrame);
                invocation = ScenarioEventProjection.OutermostInvocation(expansion, provenance);
            }
        }
        var positionText = position.State switch
        {
            ScenarioSpatialPositionState.Exact =>
                string.Join(", ", position.Coordinates.Select(x => $"({x.X},{x.Y})")),
            ScenarioSpatialPositionState.StartingPosition =>
                $"starting position {position.StartingPosition}",
            ScenarioSpatialPositionState.NotApplicable => "whole map / no single coordinate",
            _ when item?.LocationId is { } locationId => $"map location {locationId}",
            _ => $"unresolved position x={position.RawX ?? "?"}, y={position.RawY ?? "?"}"
        };
        var sourceText = isWesnothPreprocessed
            ? "Wesnoth-preprocessed selected-context output"
            : provenance is null
                ? "literal scenario WML"
                : $"{{{provenance.MacroName}}} from {FormatMacroSource(provenance)}";
        if (locationEvidence is not null) positionText += $" ({locationEvidence.Hint})";
        var conditionalText = conditional ? " · conditional" : string.Empty;
        var phaseText = phase switch
        {
            ScenarioSpatialPhase.ScenarioSetup => "scenario setup",
            ScenarioSpatialPhase.Prestart => "prestart",
            ScenarioSpatialPhase.Start => "start",
            _ => $"event '{eventName}'"
        };

        entries.Add(new ScenarioSpatialEntry
        {
            Id = $"spatial-{nextId++}",
            Kind = kind,
            Phase = phase,
            PositionState = position.State,
            SourceKind = sourceKind,
            Title = title,
            Description = $"{title} · {positionText} · {phaseText}{conditionalText} · {sourceText}",
            TagName = node.TagName,
            EventName = eventName,
            OwningEventId = owningEvent is null
                ? null
                : ScenarioEventProjection.CreateProjectedId(owningEvent.StartLine),
            RawX = position.RawX,
            RawY = position.RawY,
            StartingPosition = position.StartingPosition,
            ProjectedLine = node.StartLine + 1,
            IsConditional = conditional,
            CanEditDirectly = !isWesnothPreprocessed &&
                              sourceKind == ScenarioSpatialSourceKind.Literal &&
                              !conditional,
            Coordinates = position.Coordinates,
            MacroProvenance = provenance,
            ItemImage = item?.Image,
            ItemName = item?.Name,
            ItemHalo = item?.Halo,
            ItemHaloFirstFrame = item?.FirstHaloFrame,
            ItemZOrder = item?.ZOrder ?? 0,
            ItemLocationId = item?.LocationId,
            ItemLocationHint = locationEvidence?.Hint,
            ItemPossibleLocationIds = locationEvidence?.PossibleLocationIds ?? [],
            ItemRemovalSelector = item?.RemovalSelector,
            CanApplyItemRemoval = item?.CanApplyRemoval == true,
            ItemWml = item?.Wml,
            ItemActionScope = item is null ? null : ItemScope(node),
            ItemInvocationId = invocation?.Id,
            ItemInvocation = invocation?.RawInvocation
        });
    }

    private static IReadOnlyDictionary<string, string> ReadValues(WmlProjectionNode node)
        => WmlKeyValueExtractor.Extract(
                new WmlBlock(node.TagName, node.RawText),
                SpatialKeys)
            .Known;

    private static IReadOnlyDictionary<string, string> ReadItemValues(WmlProjectionNode node)
    {
        var source = node.RawText;
        var block = WmlEditableBlockParser.ReadPlaybackValues(new WmlBlock(node.TagName, source), SpatialKeys);
        var lines = WmlAuthoredStructureScanner.SplitLines(source, CancellationToken.None);
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        // The playback reader identifies the winning direct assignment. Read its
        // complete token span: scalar macros can introduce physical newlines
        // inside a quoted image or halo without ending the WML assignment.
        foreach (var group in block.Known.Values.GroupBy(field => field.LineIndex))
        {
            WmlMultipleAssignmentSyntax.TryReadAt(source, lines[group.Key].StartOffset, out var assignment, out _);
            foreach (var field in group)
            {
                var part = assignment?.Components.LastOrDefault(component =>
                    string.Equals(component.Key, field.Key, StringComparison.OrdinalIgnoreCase));
                values[field.Key] = part is null ? string.Empty : assignment!.Text.Substring(part.ValueOffset, part.ValueLength);
            }
        }
        return values;
    }

    private static bool HasPositionExpression(IReadOnlyDictionary<string, string> values)
        => values.ContainsKey("x,y") || values.ContainsKey("x") || values.ContainsKey("y");

    private static PositionReadResult ReadPosition(
        IReadOnlyDictionary<string, string> values,
        bool positionOptional)
    {
        if (values.TryGetValue("x,y", out var combined))
        {
            var pair = WmlCoordinateValueText.SplitPair(combined);
            if (pair.Count == 2 && TryParseInteger(pair[0], out var x) && TryParseInteger(pair[1], out var y))
            {
                return new PositionReadResult(
                    ScenarioSpatialPositionState.Exact,
                    [new ScenarioMapCoordinate(x, y)],
                    pair[0],
                    pair[1],
                    null);
            }

            return new PositionReadResult(
                ScenarioSpatialPositionState.Unresolved,
                [],
                pair.ElementAtOrDefault(0) ?? combined,
                pair.ElementAtOrDefault(1),
                null);
        }

        values.TryGetValue("x", out var rawX);
        values.TryGetValue("y", out var rawY);
        if (string.IsNullOrWhiteSpace(rawX) && string.IsNullOrWhiteSpace(rawY))
        {
            return new PositionReadResult(
                positionOptional
                    ? ScenarioSpatialPositionState.NotApplicable
                    : ScenarioSpatialPositionState.Unresolved,
                [],
                rawX,
                rawY,
                null);
        }

        var xs = SplitList(rawX);
        var ys = SplitList(rawY);
        if (xs.Count > 0 && xs.Count == ys.Count)
        {
            var coordinates = new List<ScenarioMapCoordinate>();
            for (var i = 0; i < xs.Count; i++)
            {
                if (!TryParseInteger(xs[i], out var x) || !TryParseInteger(ys[i], out var y))
                {
                    coordinates.Clear();
                    break;
                }

                coordinates.Add(new ScenarioMapCoordinate(x, y));
            }

            if (coordinates.Count > 0)
            {
                return new PositionReadResult(
                    ScenarioSpatialPositionState.Exact,
                    coordinates,
                    rawX,
                    rawY,
                    null);
            }
        }

        return new PositionReadResult(
            ScenarioSpatialPositionState.Unresolved,
            [],
            rawX,
            rawY,
            null);
    }

    private static List<string> SplitList(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return [];

        var value = Unquote(raw.Trim());
        return value.Split(',').Select(x => x.Trim()).Where(x => x.Length > 0).ToList();
    }

    private static bool TryParseInteger(string raw, out int value)
        => int.TryParse(Unquote(raw.Trim()), NumberStyles.Integer, CultureInfo.InvariantCulture, out value);

    private static int? ParseSingleInteger(string? raw)
        => raw is not null && TryParseInteger(raw, out var value) ? value : null;

    private static string? ReadDisplay(IReadOnlyDictionary<string, string> values, string key)
        => values.TryGetValue(key, out var raw) ? WmlDisplayStringNormalizer.Normalize(raw) : null;

    private static bool ReadsAsYes(string? value)
        => string.Equals(value, "yes", StringComparison.OrdinalIgnoreCase) ||
           string.Equals(value, "true", StringComparison.OrdinalIgnoreCase) ||
           string.Equals(value, "1", StringComparison.OrdinalIgnoreCase);

    private static string Unquote(string value)
    {
        if (value.Length >= 4 && value.StartsWith("<<", StringComparison.Ordinal) && value.EndsWith(">>", StringComparison.Ordinal))
            return value[2..^2];
        return value.Length >= 2 && value[0] is '"' or '\'' && value[^1] == value[0]
            ? value[1..^1] : value;
    }

    private static string BuildUnitTitle(IReadOnlyDictionary<string, string> values)
    {
        var id = ReadDisplay(values, "id");
        var type = ReadDisplay(values, "type");
        return id is not null ? $"Unit {id}" : type is not null ? $"Unit {type}" : "Unit";
    }

    private static bool IsMapItemAction(WmlProjectionNode node)
    {
        if (node.Parent?.TagName == "scenario") return node.TagName == "item";
        // An [item] in a WML variable, credit entry or filter is data. Event
        // actions may live inside native flow-control and choice containers.
        if (node.Parent?.TagName is not ("event" or "+event" or "then" or "else" or "case" or
            "command" or "do" or "unsynced" or "on_undo")) return false;
        var inEvent = false;
        foreach (var owner in node.Ancestors())
        {
            if (owner.TagName == "scenario") return inEvent;
            if (owner.TagName is "event" or "+event")
            {
                inEvent = true;
                continue;
            }
            if (inEvent && owner.TagName is "side" or "unit" or "leader") continue;
            if (!IsMapControlContainer(owner.TagName))
                return false;
        }
        return false;
    }

    internal static bool IsMapControlContainer(string tag) => tag is
        "command" or "if" or "then" or "elseif" or "else" or "switch" or "case" or "do" or "for" or "foreach" or
        "repeat" or "while" or "option" or "message" or "object" or "role" or "set_menu_item" or "unsynced" or
        "on_undo" or "random_placement";

    internal static string? ItemScope(WmlProjectionNode node)
    {
        var scopes = node.Ancestors().TakeWhile(parent => parent.TagName is not ("event" or "+event"))
            .Where(parent => IsMapControlContainer(parent.TagName)).Reverse().Select(parent => parent.StartLine);
        var path = string.Join("/", scopes);
        return path.Length == 0 ? null : path + "/";
    }

    private static ItemObservation ReadItem(WmlProjectionNode node, IReadOnlyDictionary<string, string> values,
        WmlProjectionNode? owningEvent, PositionReadResult position, string? storedLocationId)
    {
        var lines = node.Lines;
        // A residual whole-tag argument or preprocessor branch may supply a
        // selector or different coordinates. Literal adjacent fields alone
        // cannot prove that the action targets this particular stack.
        var unresolvedContents = lines.Any(line => WmlTopLevelCodeScanner.ClassifyTrimmedLine(line.TrimStart())
            is WmlTopLevelCodeKind.ConditionalIfStart or WmlTopLevelCodeKind.MacroInvocation);
        var locationFilter = values.Keys.Any(key => key is "terrain" or "area" or "time_of_day" or "time_of_day_id"
            or "owner_side" or "gives_income" or "find_in" or "radius" or "formula" or "lua_function")
            || node.Children.Any(child => child.TagName is "filter" or "filter_owner" or "filter_radius"
                or "filter_vision" or "filter_adjacent_location" or "and" or "or" or "not");
        var locationId = owningEvent is null || locationFilter ? null :
            !HasPositionExpression(values) ? ReadStaticValue(values.GetValueOrDefault("location_id")) :
            !values.ContainsKey("location_id") ? storedLocationId : null;
        var conditionalLocation = owningEvent is not null &&
            (locationFilter || values.ContainsKey("location_id") && locationId is null);
        var filtered = unresolvedContents || conditionalLocation || owningEvent is not null &&
            (owningEvent.Parent?.TagName != "scenario" ||
             owningEvent.Children.Any(child => child.TagName.StartsWith("filter", StringComparison.OrdinalIgnoreCase)));
        var image = ReadStaticValue(values.GetValueOrDefault("image"));
        if (node.TagName == "remove_item")
        {
            // Selecting a movement event supplies its trigger. A branch inside
            // its actions, a runtime selector or an additional location filter
            // still cannot establish that its removal actually ran.
            var conditionalAction = node.PreprocessorConditional ||
                node.Ancestors().TakeWhile(parent => parent != owningEvent).Any(parent =>
                    parent.PreprocessorConditional || RuntimeConditionalTags.Contains(parent.TagName));
            var exact = !unresolvedContents && !conditionalLocation && !conditionalAction && (position.State == ScenarioSpatialPositionState.Exact ||
                locationId is not null) && (!values.ContainsKey("image") || image is not null);
            return new(null, null, null, null, 0, locationId, filtered, image, exact, null);
        }

        var halo = ReadStaticValue(values.GetValueOrDefault("halo"));
        var firstFrame = halo is null ? null : MapItemAppearanceDraft.FirstHaloFrame(halo);
        var wml = string.Join("\n", lines.Where(line =>
            !line.TrimStart().StartsWith(WmlMacroExpansionService.ProvenanceMarkerPrefix, StringComparison.Ordinal)));
        return new(ReadStaticValue(values.GetValueOrDefault("name")), image, halo, firstFrame,
            double.TryParse(ReadStaticValue(values.GetValueOrDefault("z_order")), NumberStyles.Float,
                CultureInfo.InvariantCulture, out var order) && double.IsFinite(order) ? order : 0,
            locationId, filtered, null, false, wml);
    }

    private sealed record ItemObservation(string? Name, string? Image, string? Halo, string? FirstHaloFrame,
        double ZOrder, string? LocationId, bool IsFiltered, string? RemovalSelector, bool CanApplyRemoval, string? Wml);

    private static string? ReadStaticValue(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var value = raw.Length >= 4 && raw.StartsWith("<<", StringComparison.Ordinal) && raw.EndsWith(">>", StringComparison.Ordinal)
            ? raw[2..^2] : WmlResourceValueTextDecoder.Decode(raw).ValueText;
        return string.IsNullOrWhiteSpace(value) || value.IndexOfAny(['{', '}', '$']) >= 0 ? null : value;
    }

    private static string ItemTitleFromArtwork(string? art)
    {
        if (string.IsNullOrEmpty(art)) return "Item";
        var modifier = art.IndexOf('~');
        return $"Item {Path.GetFileName(modifier < 0 ? art : art[..modifier])}";
    }

    private static string BuildLabelTitle(IReadOnlyDictionary<string, string> values)
    {
        var text = ReadDisplay(values, "text");
        return text is null ? "Label" : $"Label “{text}”";
    }

    private static string BuildMapChangeTitle(IReadOnlyDictionary<string, string> values)
    {
        if (values.TryGetValue("terrain", out var terrain))
            return $"Terrain → {WmlDisplayStringNormalizer.Normalize(terrain)}";
        if (values.ContainsKey("map_file") || values.ContainsKey("map_data"))
            return "Replace map";
        return "Map change";
    }

    private static string FormatMacroSource(WmlMacroExpansionProvenance provenance)
    {
        var package = string.IsNullOrWhiteSpace(provenance.PackageName)
            ? null
            : provenance.PackageName;
        var file = string.IsNullOrWhiteSpace(provenance.SourcePath)
            ? null
            : Path.GetFileName(provenance.SourcePath);
        var source = (package, file) switch
        {
            ({ } packageName, { } fileName) => $"{packageName} / {fileName}",
            ({ } packageName, null) => packageName,
            (null, { } fileName) => fileName,
            _ => "unknown source"
        };
        return provenance.DefinitionStartLine is { } line ? $"{source}:{line + 1}" : source;
    }

    private sealed record PositionReadResult(
        ScenarioSpatialPositionState State,
        IReadOnlyList<ScenarioMapCoordinate> Coordinates,
        string? RawX,
        string? RawY,
        int? StartingPosition);

}

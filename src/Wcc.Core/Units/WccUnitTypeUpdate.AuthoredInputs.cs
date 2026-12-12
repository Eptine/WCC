using Wcc.Core.Wml;
using Wcc.Core.Wml.Checking;

namespace Wcc.Core.Units;

public static partial class WccUnitTypeUpdatePlanner
{
    internal sealed record UnitResourceUse(string Owner, string Key, WmlResourceFieldKind Kind, string Value);
    internal sealed record UnitResourceTarget(string Owner, string Key, WmlResourceFieldKind Kind, string Value, bool IsFilename);
    private sealed record UnitCallUse(string Owner, string Assignment, string? Application, WmlMacroInvocationSyntax Call);
    private sealed record UnitLinkUse(string Owner, string Tag, string Key, string Value);

    private sealed class AuthoredUnitInputs
    {
        internal List<UnitResourceUse> Resources { get; } = [];
        internal List<UnitCallUse> Calls { get; } = [];
        internal List<UnitLinkUse> Links { get; } = [];
        internal List<(string Guards, string Source)> BaseContributions { get; } = [];

        internal AuthoredUnitInputs(string text)
        {
            var structure = WmlAuthoredStructureScanner.Scan(text);
            var tree = WmlProjectionTreeParser.Parse(structure.MaskedText);
            var owners = new WmlProjectionNode?[structure.Lines.Count];
            var paths = new Dictionary<WmlProjectionNode, string>();
            var baseSites = new List<(int Line, string Source)>();
            foreach (var node in tree.Roots.SelectMany(root => root.DescendantsAndSelf()))
            {
                var ordinal = node.Parent?.Children.TakeWhile(child => !ReferenceEquals(child, node)).Count(child => child.TagName == node.TagName) ?? 0;
                var identity = "";
                if (node.TagName is "attack" or "event" or "variation" or "advancement")
                {
                    var key = node.TagName switch { "variation" => "variation_id", "advancement" => "id", _ => "name" };
                    var start = structure.Lines[node.StartLine].StartOffset;
                    var end = node.GetContentEndOffset(structure);
                    var block = WmlEditableBlockParser.Parse(new WmlBlock(node.TagName, text[start..end]), new HashSet<string> { key });
                    identity = block.Known.GetValueOrDefault(key)?.Value ?? "";
                }
                paths[node] = (node.Parent is { } parent ? paths[parent] : "") + "/" + node.TagName + "[" + ordinal + "," + identity.Length + ":" + identity + "]";
                if (node is { TagName: "base_unit", Parent.TagName: "unit_type" })
                    baseSites.Add((node.StartLine, text[structure.Lines[node.StartLine].StartOffset..node.GetContentEndOffset(structure)]));
                Array.Fill(owners, node, node.StartLine, node.EndLineExclusive - node.StartLine);
            }
            var assignmentKeys = new string?[structure.Lines.Count];
            for (var i = 0; i < structure.Lines.Count; i++)
            {
                var line = structure.Lines[i];
                if (owners[i] is not { } node) continue;
                var syntax = structure.MaskedText.AsSpan(line.StartOffset, line.ContentEndOffset - line.StartOffset);
                var equals = syntax.IndexOf('=');
                if (equals < 1) continue;
                var keys = syntax[..equals].Trim().ToString();
                assignmentKeys[i] = keys;
                var relevant = keys.Split(',').Select(key => key.Trim())
                    .Where(key => WmlResourceFieldCatalog.Find(node, key) is not null || IsUnitLink(node.TagName, key)).ToArray();
                if (relevant.Length == 0) continue;
                if (!WmlMultipleAssignmentSyntax.TryReadAt(text, line.StartOffset, out var assignment, out var problem))
                    throw new InvalidOperationException("Cannot identify the unit resource assignment '" + keys + "': " + problem);
                foreach (var part in assignment.Components)
                {
                    var raw = assignment.Text.Substring(part.ValueOffset, part.ValueLength);
                    if (WmlResourceFieldCatalog.Find(node, part.Key) is { } kind)
                    {
                        // Moving a source frame within its track keeps the same
                        // binary lookup for its image, halo and sound streams.
                        var frame = node.TagName == "frame" || node.TagName.EndsWith("_frame", StringComparison.Ordinal);
                        var resourceOwner = frame && node.Parent is { } track ? paths[track] + "/" + node.TagName : paths[node];
                        Resources.Add(new(resourceOwner, part.Key, kind, raw));
                    }
                    if (!IsUnitLink(node.TagName, part.Key)) continue;
                    if (part.Key is "abilities_list" or "specials_list" && WmlResourceValueTextDecoder.TryDecode(raw, out var ids, out _))
                    {
                        foreach (var id in WesnothRegistryIdList.Parse(ids)) Links.Add(new(paths[node], node.TagName, part.Key, id));
                    }
                    else Links.Add(new(paths[node], node.TagName, part.Key, raw));
                }
            }
            foreach (var call in WmlMacroInvocationSyntaxScanner.Scan(text))
            {
                var node = owners[call.Span.StartLine];
                var line = structure.Lines[call.Span.StartLine];
                var last = structure.Lines[call.Span.EndLine];
                var application = call.NestingDepth == 0 &&
                    (node is { TagName: "abilities", Parent.TagName: "unit_type" } ||
                     node is { TagName: "specials", Parent.TagName: "attack" }) &&
                    text.AsSpan(line.StartOffset, call.Span.StartOffset - line.StartOffset).Trim().IsEmpty &&
                    WmlInlineCommentSplitter.Split(text[call.Span.EndOffsetExclusive..last.ContentEndOffset]).Value.Trim().Length == 0;
                Calls.Add(new(node is null ? "" : paths[node], assignmentKeys[call.Span.StartLine] ?? "", application ? node!.TagName : null, call));
                if (node?.TagName == "unit_type" && call.NestingDepth == 0 && assignmentKeys[call.Span.StartLine] is null)
                    baseSites.Add((call.Span.StartLine, call.RawText));
            }
            // A root macro can supply a base before a literal tag. Relative order and
            // enclosing branches matter even when the list of referenced IDs is unchanged.
            var arms = new List<string>();
            var next = 0;
            foreach (var site in baseSites.OrderBy(site => site.Line))
            {
                while (next < structure.Directives.Count && structure.Directives[next].Line < site.Line)
                {
                    var directive = structure.Directives[next++];
                    if (directive.DefinitionDepth != 0) continue;
                    if (WmlAuthoredStructureScanner.IsConditionalStart(directive.Name))
                    {
                        var line = structure.Lines[directive.Line];
                        arms.Add(text[line.StartOffset..line.ContentEndOffset].Trim());
                    }
                    else if (directive.Name == "else" && arms.Count != 0) arms[^1] += "\n#else";
                    else if (directive.Name == "endif" && arms.Count != 0) arms.RemoveAt(arms.Count - 1);
                }
                BaseContributions.Add((string.Join('\n', arms), site.Source));
            }
        }

        private static bool IsUnitLink(string tag, string key) => key switch
        {
            "abilities_list" or "specials_list" or "base_unit" or "advances_to" or "race" or "movement_type"
                or "parent_type" or "recruit" or "extra_recruit" => true,
            "id" => tag == "base_unit",
            "type" => tag is "unit" or "side" or "leader" or "plague" or "filter" || tag.StartsWith("filter_", StringComparison.Ordinal),
            _ => false
        };
    }

    private static IEnumerable<T> AddedOccurrences<T, TKey>(IEnumerable<T> original, IEnumerable<T> candidate,
        Func<T, TKey> key) where TKey : notnull
    {
        var counts = original.CountBy(key).ToDictionary(pair => pair.Key, pair => pair.Value);
        foreach (var row in candidate)
        {
            var identity = key(row);
            if (counts.TryGetValue(identity, out var count) && count > 0) counts[identity] = count - 1;
            else yield return row;
        }
    }

    private static IEnumerable<(UnitCallUse Use, bool Reordered)> ChangedCalls(AuthoredUnitInputs before, AuthoredUnitInputs after)
    {
        static (string, string, string?, string) Identity(UnitCallUse use) =>
            (use.Owner, use.Assignment, use.Application, use.Call.RawText);
        var positions = before.Calls.Select((use, index) => (use, index)).GroupBy(row => Identity(row.use))
            .ToDictionary(group => group.Key, group => new Queue<int>(group.Select(row => row.index)));
        var previous = new int[after.Calls.Count];
        var reordered = new bool[previous.Length];
        var highest = -1;
        for (var i = 0; i < previous.Length; i++)
        {
            if (!positions.TryGetValue(Identity(after.Calls[i]), out var matches) || !matches.TryDequeue(out var index))
            { previous[i] = -1; continue; }
            previous[i] = index;
            reordered[i] = index < highest;
            highest = Math.Max(highest, index);
        }
        // Both sides of an inversion may now see different preprocessor state.
        // Skip new occurrences here; inserting or removing a call leaves the
        // relative order of all other matched occurrences intact.
        var lowest = int.MaxValue;
        for (var i = previous.Length - 1; i >= 0; i--)
        {
            if (previous[i] < 0) continue;
            reordered[i] |= previous[i] > lowest;
            lowest = Math.Min(lowest, previous[i]);
        }
        for (var i = 0; i < previous.Length; i++)
            if (previous[i] < 0 || reordered[i]) yield return (after.Calls[i], reordered[i]);
    }

    internal sealed record UnitAuthoredChanges(IReadOnlyList<UnitResourceTarget> Resources, IReadOnlyList<WmlStaticSourceRange> NewInvocations);

    internal static UnitAuthoredChanges FindAuthoredChanges(WmlStaticSourceRange original, WmlStaticSourceRange candidate)
    {
        var before = new AuthoredUnitInputs(original.Text);
        var after = new AuthoredUnitInputs(candidate.Text);
        return new(ChangedResourceTargets(before, after),
            ChangedCalls(before, after).Select(change => new WmlStaticSourceRange(candidate.Source,
                candidate.StartOffset + change.Use.Call.Span.StartOffset, change.Use.Call.Span.Length)).ToArray());
    }

    private static IReadOnlyList<UnitResourceTarget> ChangedResourceTargets(AuthoredUnitInputs before, AuthoredUnitInputs after)
    {
        var changed = AddedOccurrences(before.Resources, after.Resources, row => row).ToArray();
        if (changed.Length == 0) return [];
        var slots = changed.Select(row => (row.Owner, row.Key, row.Kind)).ToHashSet();
        var retained = before.Resources.Where(row => slots.Contains((row.Owner, row.Key, row.Kind)))
            .SelectMany(ResourceTargets).ToHashSet();
        return changed.SelectMany(ResourceTargets).Except(retained).ToArray();
    }

    private static IEnumerable<UnitResourceTarget> ResourceTargets(UnitResourceUse use)
    {
        if (WmlResourceValueTextDecoder.TryDecode(use.Value, out var value, out _))
        {
            if (value.Length == 0 || value is "none" or "unit_image" && use.Key is "profile" or "small_profile" or "portrait") yield break;
            var parsed = use.Kind switch
            {
                WmlResourceFieldKind.Sound => WmlResourceReferenceSyntax.ParseSound(value),
                WmlResourceFieldKind.Image or WmlResourceFieldKind.AnimationImage => WmlResourceReferenceSyntax.ParseImage(value,
                    use.Kind == WmlResourceFieldKind.AnimationImage),
                WmlResourceFieldKind.Music or WmlResourceFieldKind.Map => WmlResourceReferenceSyntax.ParseBinaryFilename(value),
                _ => null
            };
            if (parsed is not null)
            {
                foreach (var name in parsed.Filenames) yield return new(use.Owner, use.Key, use.Kind, name, true);
                if (parsed.IsComplete) yield break;
            }
        }
        yield return new(use.Owner, use.Key, use.Kind, use.Value, false);
    }

    internal static string? CheckChangedUnitResources(IEnumerable<UnitResourceTarget> changes, WmlStaticSource candidate,
        IWmlStaticResourceResolver resolver, IReadOnlyList<string> mounts, CancellationToken token)
    {
        foreach (var change in changes)
        {
            token.ThrowIfCancellationRequested();
            if (!change.IsFilename) return $"Changed {change.Key}='{change.Value}' needs a resolvable resource expression.";
            if (change.Kind is WmlResourceFieldKind.Sound or WmlResourceFieldKind.Image or
                WmlResourceFieldKind.AnimationImage or WmlResourceFieldKind.Music) continue;
            var folder = change.Kind switch { WmlResourceFieldKind.Sound => "sounds", WmlResourceFieldKind.Music => "music",
                WmlResourceFieldKind.Map => "maps", _ => "images" };
            if (!WmlResourceLookupPaths.Create(change.Value, folder, mounts, folder == "images", token, resolver.InstallationResourceFolders)
                .Candidates.Any(path => resolver.ResolveResource(path, candidate) is { Exists: WmlStaticTruth.True, MembershipIdentity.Length: > 0 }))
                return $"Changed {change.Key} resource '{change.Value}' is unavailable in the checked binary search paths.";
        }
        return null;
    }
}

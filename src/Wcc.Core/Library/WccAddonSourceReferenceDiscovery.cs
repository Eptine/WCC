using System.Runtime.CompilerServices;
using Wcc.Core.Wml;
using Wcc.Core.Wml.Checking;
using Wcc.Core.Instrumentation;

namespace Wcc.Core.Library;

public enum WccAddonSourceReferenceRole { Include, ExistenceCondition, BinaryPath, ResourcePath }

/// <summary>Literal add-on names from the current capture. Only the names depend solely on
/// CFG content; callers needing source locations must use the current source ranges.</summary>
public sealed class WccAddonSourceIdIndex
{
    private readonly Dictionary<string, IReadOnlyList<string>> _idsByContent = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _hashByPath = new(OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    private readonly bool _uniqueSources = true;
    public IReadOnlyList<string> AddonIds { get; }

    public WccAddonSourceIdIndex(IEnumerable<WmlStaticSource> sources, WccAddonSourceIdIndex? previous = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var ids = new SortedSet<string>(StringComparer.Ordinal);
        var analyzed = 0;
        foreach (var source in sources)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!source.IsAuthored || !source.Path.EndsWith(".cfg", StringComparison.OrdinalIgnoreCase)) continue;
            if (!_hashByPath.TryAdd(source.Path, source.ContentHash) && _hashByPath[source.Path] != source.ContentHash)
                _uniqueSources = false;
            if (_idsByContent.ContainsKey(source.ContentHash)) continue;
            if (previous is null || !previous._idsByContent.TryGetValue(source.ContentHash, out var names))
            {
                names = WccAddonSourceReferenceDiscovery.Discover([source], cancellationToken).AddonIds;
                analyzed++;
            }
            _idsByContent.Add(source.ContentHash, names);
            ids.UnionWith(names);
        }
        AddonIds = Array.AsReadOnly(ids.ToArray());
        WccResolverPerformance.Count("library.addon-discovery.analyzed", analyzed);
        WccResolverPerformance.Count("library.addon-discovery.reused", _idsByContent.Count - analyzed);
    }

    public bool HasSameReferencesAfterReplacement(string beforeHash, WmlStaticSource replacement,
        CancellationToken cancellationToken = default) =>
        _uniqueSources && _hashByPath.TryGetValue(replacement.Path, out var prior) && prior == beforeHash &&
        _idsByContent[prior].SequenceEqual(_idsByContent.TryGetValue(replacement.ContentHash, out var names) ? names :
            WccAddonSourceReferenceDiscovery.Discover([replacement], cancellationToken).AddonIds);

    /// <summary>Every authored CFG still names the same add-ons at the same path.
    /// Comparing only the union could conceal a removed edge behind an obsolete dependency.</summary>
    public bool MatchesSourceReferences(WccAddonSourceIdIndex current) =>
        _uniqueSources && current._uniqueSources && _hashByPath.Count == current._hashByPath.Count &&
        _hashByPath.All(pair => current._hashByPath.TryGetValue(pair.Key, out var hash) &&
            (pair.Value == hash || _idsByContent[pair.Value].SequenceEqual(current._idsByContent[hash])));
}

/// <summary>A literal authored source reference, never evidence that its add-on was activated.</summary>
public sealed record WccAddonSourceReference(string AddonId, WccAddonSourceReferenceRole Role,
    WmlStaticSourceRange Origin);

public sealed class WccAddonSourceReferenceDiscoveryResult
{
    internal WccAddonSourceReferenceDiscoveryResult(IEnumerable<WccAddonSourceReference> references)
    {
        References = Array.AsReadOnly(references.ToArray());
        AddonIds = Array.AsReadOnly(References.Select(reference => reference.AddonId)
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray());
    }

    public IReadOnlyList<string> AddonIds { get; }
    public IReadOnlyList<WccAddonSourceReference> References { get; }
}

/// <summary>
/// Finds candidate source roots in exact captured WML CFGs without reading files or evaluating code.
/// Conditions, inactive branches and macro definitions remain authored references, not activation
/// or dependency declarations. Dynamic paths and unsupported syntax are not guessed; this is not
/// an exhaustive dependency inventory and grants no persistence or structured-edit authority.
/// </summary>
public static class WccAddonSourceReferenceDiscovery
{
    // Display-resource discovery and the read footprint consume the same CFG ranges.
    // Keep only completed discoveries for the lifetime of that exact source revision.
    private static readonly ConditionalWeakTable<WmlStaticSource, SourceReferences> BySource = new();

    private sealed class SourceReferences
    {
        private WccAddonSourceReference[]? _references;

        public WccAddonSourceReference[] Get(WmlStaticSource source, CancellationToken token)
        {
            lock (this)
            {
                token.ThrowIfCancellationRequested();
                if (_references is not null) return _references;
                var found = new List<WccAddonSourceReference>();
                Discover(source, found, token);
                token.ThrowIfCancellationRequested();
                return _references = found.ToArray();
            }
        }
    }

    public static WccAddonSourceReferenceDiscoveryResult Discover(IEnumerable<WmlStaticSource> sources,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(sources);
        cancellationToken.ThrowIfCancellationRequested();
        var references = new List<WccAddonSourceReference>();
        var seen = new HashSet<WmlStaticSource>();
        foreach (var source in sources)
        {
            ArgumentNullException.ThrowIfNull(source);
            cancellationToken.ThrowIfCancellationRequested();
            // Capture also supplies Lua, maps and optional text payloads. They are not
            // authored WML merely because they share the immutable source container.
            if (source.IsAuthored && source.Path.EndsWith(".cfg", StringComparison.OrdinalIgnoreCase) && seen.Add(source))
                references.AddRange(BySource.GetOrCreateValue(source).Get(source, cancellationToken));
        }
        return new(references);
    }

    private static void Discover(WmlStaticSource source, List<WccAddonSourceReference> references,
        CancellationToken cancellationToken)
    {
        var text = source.Text;
        if (!MayContainAddonPath(text)) return;
        var analysis = WmlEditorAnalysis.ReadAddonReferenceTokens(text, cancellationToken);
        var tagIndex = 0;
        var owners = new List<string>();
        var scopes = new Stack<string[]>();
        for (var index = 0; index < analysis.Tokens.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var token = analysis.Tokens[index];
            // Incomplete headers have an occurrence even if they have no tag token.
            while (tagIndex < analysis.TagOccurrences.Count && analysis.TagOccurrences[tagIndex].StartOffset <= token.StartOffset)
            {
                var tag = analysis.TagOccurrences[tagIndex++];
                if (tag.IsComputedName || !tag.IsComplete) owners.Clear();
                else if (!tag.IsClosing) owners.Add(tag.Name);
                else if (owners.Count != 0 && owners[^1] == tag.Name) owners.RemoveAt(owners.Count - 1);
                else owners.Clear();
            }
            var raw = text.AsSpan(token.StartOffset, token.Length);
            if (token.Kind == WmlEditorTokenKind.Directive)
            {
                var end = 1;
                while (end < raw.Length && char.IsAsciiLetter(raw[end])) end++;
                var name = raw[1..end].ToString();
                if (end == raw.Length || char.IsWhiteSpace(raw[end]))
                {
                    if (name is "ifhave" or "ifnhave")
                    {
                        var operand = WmlInlineCommentSplitter.Split(raw[end..].ToString()).Value;
                        Add(operand, WccAddonSourceReferenceRole.ExistenceCondition, token.StartOffset, token.Length);
                    }
                    if (name == "define" || WmlAuthoredStructureScanner.IsConditionalStart(name)) scopes.Push(owners.ToArray());
                    else if (name == "else" && scopes.TryPeek(out var branch)) Restore(branch);
                    else if ((name is "endif" or "enddef") && scopes.TryPop(out var previous)) Restore(previous);
                }
            }
            else if (token.Kind == WmlEditorTokenKind.MacroInvocation && raw.Contains("add-ons/", StringComparison.Ordinal) &&
                     WmlMacroInvocationSyntaxScanner.TryParseSingle(raw.ToString(), out var invocation) && invocation!.Arguments.Count == 0)
                Add(invocation.Name, WccAddonSourceReferenceRole.Include, token.StartOffset, token.Length);
            else if (token.Kind == WmlEditorTokenKind.AttributeName && owners.Count != 0 && !raw.Contains(','))
            {
                var binary = owners[^1] == "binary_path" && raw.SequenceEqual("path");
                var kind = WmlResourceFieldCatalog.Find(owners, raw.ToString());
                if (!binary && (kind is null or WmlResourceFieldKind.Lua)) continue;
                var valueStart = token.StartOffset + token.Length;
                while (valueStart < text.Length && text[valueStart] is ' ' or '\t') valueStart++;
                if (valueStart >= text.Length || text[valueStart++] != '=') continue;
                var valueEnd = valueStart;
                while (valueEnd < text.Length && text[valueEnd] is not ('\r' or '\n')) valueEnd++;
                var malformed = false;
                for (var next = index + 1; next < analysis.Tokens.Count && analysis.Tokens[next].StartOffset < valueEnd; next++)
                {
                    var following = analysis.Tokens[next];
                    if (following.Kind == WmlEditorTokenKind.Comment) { valueEnd = following.StartOffset; break; }
                    if (following.Kind is WmlEditorTokenKind.Tag or WmlEditorTokenKind.AttributeName) malformed = true;
                }
                if (malformed) continue;
                while (valueStart < valueEnd && char.IsWhiteSpace(text[valueStart])) valueStart++;
                while (valueEnd > valueStart && char.IsWhiteSpace(text[valueEnd - 1])) valueEnd--;
                var value = text.AsSpan(valueStart, valueEnd - valueStart);
                if (!MayContainAddonPath(value)) continue;
                var decoded = WmlResourceValueTextDecoder.Decode(value.ToString(), cancellationToken);
                if (!decoded.IsDecoded) continue;
                if (binary) Add(decoded.ValueText, WccAddonSourceReferenceRole.BinaryPath, valueStart, valueEnd - valueStart);
                else
                {
                    var syntax = kind switch
                    {
                        WmlResourceFieldKind.Image or WmlResourceFieldKind.TerrainImage or WmlResourceFieldKind.TerrainSymbol =>
                            WmlResourceReferenceSyntax.ParseImage(decoded.ValueText, cancellationToken: cancellationToken),
                        WmlResourceFieldKind.AnimationImage => WmlResourceReferenceSyntax.ParseImage(decoded.ValueText,
                            allowAnimationList: true, cancellationToken: cancellationToken),
                        WmlResourceFieldKind.Sound => WmlResourceReferenceSyntax.ParseSound(decoded.ValueText, cancellationToken: cancellationToken),
                        WmlResourceFieldKind.Music => WmlResourceReferenceSyntax.ParseBinaryFilename(decoded.ValueText, cancellationToken),
                        _ => WmlResourceReferenceSyntax.ParseFilename(decoded.ValueText, cancellationToken)
                    };
                    foreach (var filename in syntax.Filenames)
                        Add(filename, WccAddonSourceReferenceRole.ResourcePath, valueStart, valueEnd - valueStart);
                }
            }
        }

        void Restore(string[] previous) { owners.Clear(); owners.AddRange(previous); }
        void Add(string path, WccAddonSourceReferenceRole role, int offset, int length)
        {
            if (!TryGetAddonId(path, cancellationToken, out var id)) return;
            if (!references.Any(reference => reference.Origin.StartOffset == offset && reference.Role == role && reference.AddonId == id))
                references.Add(new(id, role, new(source, offset, length)));
        }
    }

    // Concatenation and list expansion can assemble "add-ons/" from separate
    // operands. A literal path still needs a slash and the mount's hyphen in
    // its authored input, even if the surrounding fragments are quoted.
    private static bool MayContainAddonPath(ReadOnlySpan<char> text) => text.Contains('-') && text.Contains('/');

    private static bool TryGetAddonId(string path, CancellationToken cancellationToken, out string id)
    {
        id = "";
        // At this point the value is a single decoded and expanded filename (or
        // an include/condition operand). Only an actual add-on mount can yield an ID.
        if (!path.Contains("add-ons/", StringComparison.Ordinal)) return false;
        var trimmed = path.TrimEnd('/');
        if (!WmlResourceReferenceSyntax.ParseFilename(trimmed, cancellationToken).IsComplete) return false;
        var mount = trimmed;
        if (!mount.StartsWith("~add-ons/", StringComparison.Ordinal) &&
            !WmlResourceLookupPaths.TryMapDataPath(trimmed, out mount)) return false;
        if (!mount.StartsWith("~add-ons/", StringComparison.Ordinal)) return false;
        id = mount[9..].Split('/')[0];
        // Imported folder identities are not governed by new-campaign naming rules.
        // Retain case/Unicode/punctuation supported by the existing capture paths.
        return id.Length > 0 && !id.Any(char.IsWhiteSpace) && !id.Contains('~') &&
            !trimmed.Contains("..", StringComparison.Ordinal);
    }
}

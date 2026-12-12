using System.Text;
using Wcc.Core.Wml;

namespace Wcc.Core.Units;

/// <summary>Maps a unit-local conditional view back to physical WML. The caller supplies
/// the symbols it controls. Other conditional groups remain in the source.</summary>
public sealed partial class UnitConditionalSource
{
    private sealed record Guard(string? Symbol, bool Defined);
    private sealed record Arm(Arm? Parent, Guard Guard, bool Otherwise)
    {
        public bool Expected => Otherwise != Guard.Defined;
    }

    private readonly string _source;
    private readonly WmlAuthoredStructure _syntax;
    private readonly Arm?[] _arms;
    private readonly Guard?[] _markers;
    private readonly string?[] _rootKeys;
    private readonly bool[] _boundary;
    public IReadOnlyList<string> Symbols { get; }
    public string? Problem { get; }

    public static UnitConditionalSource Parse(string unitBlock) => new(unitBlock);

    private UnitConditionalSource(string source)
    {
        _source = source;
        _syntax = WmlAuthoredStructureScanner.Scan(source);
        var count = _syntax.Lines.Count;
        _arms = new Arm?[count];
        _markers = new Guard?[count];
        _rootKeys = new string?[count];
        _boundary = new bool[count + 1];
        var directives = _syntax.Directives.ToDictionary(d => d.Line);
        var symbols = new HashSet<string>(StringComparer.Ordinal);
        var locallyDefined = new HashSet<string>(StringComparer.Ordinal);
        var literalState = new WmlStringScanState();
        var macroIndex = 0;
        var inDefinition = false;
        var continuation = false;
        var tagDepth = 0;
        var branchDepths = new Stack<int>();
        Arm? arm = null;
        Problem = _syntax.Problem;

        for (var i = 0; i < count; i++)
        {
            var line = _syntax.Lines[i];
            var raw = _source.AsSpan(line.StartOffset, line.ContentEndOffset - line.StartOffset);
            var masked = _syntax.MaskedText.AsSpan(line.StartOffset, raw.Length).Trim();
            while (macroIndex < _syntax.Macros.Count && _syntax.Macros[macroIndex].EndOffsetExclusive <= line.StartOffset)
                macroIndex++;
            var inMacro = macroIndex < _syntax.Macros.Count && _syntax.Macros[macroIndex].StartOffset < line.StartOffset;
            _boundary[i] = !literalState.InsideMultilineString && !inMacro && !inDefinition && !continuation;
            var trimmed = raw.TrimStart();
            if (_boundary[i] && trimmed.StartsWith("#undef", StringComparison.Ordinal) &&
                trimmed.Length > 6 && char.IsWhiteSpace(trimmed[6]))
                locallyDefined.Add(Argument(raw));
            WmlRawStringScanner.UpdateState(raw, ref literalState);
            continuation = masked.EndsWith("+", StringComparison.Ordinal);
            _arms[i] = arm;
            if (directives.TryGetValue(i, out var directive))
            {
                if (directive.Name == "define")
                {
                    if (directive.DefinitionDepth == 0)
                    {
                        var args = Argument(raw).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                        if (args.Length != 0) locallyDefined.Add(args[0]);
                    }
                    inDefinition = true;
                }
                if (directive.Name == "enddef" && directive.DefinitionDepth == 1) inDefinition = false;
                if (directive.DefinitionDepth > 0) continue;
                if (WmlAuthoredStructureScanner.IsConditionalStart(directive.Name))
                {
                    var symbol = directive.Name is "ifdef" or "ifndef" ? Argument(raw) : null;
                    if (!LiteralSymbol(symbol)) symbol = null;
                    if (symbol is not null) symbols.Add(symbol);
                    var guard = new Guard(symbol, directive.Name == "ifdef");
                    _markers[i] = guard;
                    arm = new Arm(arm, guard, false);
                    branchDepths.Push(tagDepth);
                }
                else if (directive.Name is "else" or "endif")
                {
                    if (arm is null || directive.Name == "else" && arm.Otherwise)
                    {
                        Problem ??= "A conditional branch has no matching opening directive.";
                        continue;
                    }
                    _markers[i] = arm.Guard;
                    if (directive.Name == "else")
                    {
                        arm = arm with { Otherwise = true };
                        tagDepth = branchDepths.Peek();
                    }
                    else
                    {
                        arm = arm.Parent;
                        branchDepths.Pop();
                    }
                }
                continue;
            }
            if (masked.StartsWith("[/", StringComparison.Ordinal) && masked.EndsWith("]", StringComparison.Ordinal)) tagDepth--;
            else if (masked.StartsWith("[", StringComparison.Ordinal) && masked.EndsWith("]", StringComparison.Ordinal)) tagDepth++;
            else if (tagDepth == 1 && _boundary[i])
                _rootKeys[i] = AssignmentKey(masked);
        }
        _boundary[count] = !inDefinition && !literalState.InsideMultilineString && !continuation;
        if (arm is not null) Problem ??= "A conditional group is missing its #endif.";
        symbols.ExceptWith(locallyDefined);
        Symbols = symbols.Order(StringComparer.Ordinal).ToArray();
        _locallyDefined = locallyDefined;
    }

    private readonly HashSet<string> _locallyDefined;

    private static string Argument(ReadOnlySpan<char> line)
    {
        var command = line.TrimStart();
        var start = command.IndexOfAny(' ', '\t');
        return start < 0 ? "" : WmlInlineCommentSplitter.Split(command[start..].ToString()).Value.Trim();
    }

    private static bool Identifier(string? value) => value is { Length: > 0 } &&
        (char.IsAsciiLetter(value[0]) || value[0] == '_') &&
        value.All(c => char.IsAsciiLetterOrDigit(c) || c == '_');

    private static bool LiteralSymbol(string? value) => value is not null &&
        WmlPreprocessorToken.IsLiteralName(value) && !value.Any(char.IsControl);

    private static string? AssignmentKey(ReadOnlySpan<char> line)
    {
        var equal = line.IndexOf('=');
        if (equal < 1) return null;
        var key = line[..equal].Trim().ToString();
        return Identifier(key) ? key : null;
    }

    private bool Controlled(Guard guard, IReadOnlyDictionary<string, bool> choices) =>
        guard.Symbol is { } symbol && !_locallyDefined.Contains(symbol) && choices.ContainsKey(symbol);

    private bool Active(Arm? arm, IReadOnlyDictionary<string, bool> choices)
    {
        for (; arm is not null; arm = arm.Parent)
            if (Controlled(arm.Guard, choices) && choices[arm.Guard.Symbol!] != arm.Expected) return false;
        return true;
    }

    private bool InOpaqueArm(Arm? arm, IReadOnlyDictionary<string, bool> choices)
    {
        for (; arm is not null; arm = arm.Parent)
            if (!Controlled(arm.Guard, choices)) return true;
        return false;
    }

    private List<int> VisibleLines(IReadOnlyDictionary<string, bool> choices, bool editing)
    {
        var lines = new List<int>(_arms.Length);
        var latest = new Dictionary<string, int>(StringComparer.Ordinal);
        var shadowed = new HashSet<int>();
        for (var i = 0; i < _arms.Length; i++)
        {
            if (_markers[i] is { } guard && Controlled(guard, choices) || !Active(_arms[i], choices)) continue;
            lines.Add(i);
            if (!editing || _rootKeys[i] is not { } key || InOpaqueArm(_arms[i], choices)) continue;
            // The structured importer expects one physical assignment. Keep the last
            // config value if preprocessing exposed a base plus a guarded override.
            if (latest.TryGetValue(key, out var earlier) && (_arms[earlier] is not null || _arms[i] is not null))
            {
                shadowed.Add(earlier);
                for (var j = earlier+1; j < i && !_boundary[j]; j++) shadowed.Add(j);
            }
            latest[key] = i;
        }
        if (shadowed.Count > 0) lines.RemoveAll(shadowed.Contains);
        return lines;
    }

    private string Join(IEnumerable<int> lines)
    {
        var text = new StringBuilder(_source.Length);
        foreach (var i in lines)
        {
            var line = _syntax.Lines[i];
            text.Append(_source, line.StartOffset, line.EndOffsetExclusive - line.StartOffset);
        }
        return text.ToString();
    }

    public string Project(IReadOnlyDictionary<string, bool> choices) =>
        Problem is null ? Join(VisibleLines(choices, false)) : _source;

    public string ProjectForEditing(IReadOnlyDictionary<string, bool> choices) =>
        Problem is null ? Join(VisibleLines(choices, true)) : _source;

    public bool CanRemoveRootOverride(string key, IReadOnlyDictionary<string, bool> choices, IReadOnlyDictionary<string, bool> scope)
    {
        if (Problem is not null) return false;
        for (var i = _rootKeys.Length - 1; i >= 0; i--)
        {
            if (_rootKeys[i] != key || !Active(_arms[i], choices)) continue;
            return !InOpaqueArm(_arms[i], choices) && MissingGuards(_arms[i], scope).Count == 0;
        }
        return false;
    }

    public IReadOnlyList<string> VaryingRootFields(IReadOnlyDictionary<string, bool> choices)
    {
        if (Problem is not null) return [];
        var visible = VisibleLines(choices, false).Select(i => _rootKeys[i]).ToHashSet(StringComparer.Ordinal);
        return _rootKeys.OfType<string>().Where(key => !visible.Contains(key)).Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal).ToArray();
    }
}

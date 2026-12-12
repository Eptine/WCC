namespace Wcc.Core.Wml;

/// <summary>Captures an explicit lexical domain without guessing inherited include context or a runtime branch.</summary>
public static class WmlTextDomainCapture
{
    public static string? BeforeOffset(string source, int beforeOffset)
    {
        if (beforeOffset < 0 || beforeOffset > source.Length) return null;
        return WmlTextDomainIndex.Create(source, WmlAuthoredStructureScanner.Scan(source), beforeOffset).BeforeOffset(beforeOffset);
    }

    public static string? BeforeLine(string source, int beforeLineIndex)
    {
        var structure = WmlAuthoredStructureScanner.Scan(source);
        if (beforeLineIndex <= 0) return null;
        var offset = beforeLineIndex < structure.Lines.Count ? structure.Lines[beforeLineIndex].StartOffset : source.Length;
        return WmlTextDomainIndex.Create(source, structure, offset).BeforeOffset(offset);
    }
}

/// <summary>Lexical domain transitions in physical source order. Offsets on a directive's
/// exact line start still see the previous domain, as do all offsets before that line.</summary>
internal sealed class WmlTextDomainIndex
{
    private readonly record struct Branch(string? IncomingDomain, int WritesAtOpening, bool InElse);
    private readonly record struct Change(int LineStart, string? Domain);
    private readonly Change[] _changes;

    private WmlTextDomainIndex(List<Change> changes) => _changes = changes.ToArray();

    internal static WmlTextDomainIndex Create(string source, WmlAuthoredStructure structure, int beforeOffset,
        CancellationToken cancellationToken = default)
    {
        var changes = new List<Change>();
        var branches = new Stack<Branch>();
        var writes = 0;
        string? domain = null;
        foreach (var directive in structure.Directives)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var line = structure.Lines[directive.Line];
            if (line.StartOffset >= beforeOffset) break;
            if (directive.DefinitionDepth != 0) continue;
            if (WmlAuthoredStructureScanner.IsConditionalStart(directive.Name))
            {
                branches.Push(new(domain, writes, false));
                continue;
            }
            if (directive.Name is not ("else" or "endif" or "textdomain")) continue;
            var raw = source[line.StartOffset..line.ContentEndOffset].TrimStart();
            var text = "#" + WmlInlineCommentSplitter.Split(raw[1..]).Value.TrimEnd();
            var previous = domain;
            var malformed = false;
            switch (directive.Name)
            {
                case "else" when text == "#else" && branches.TryPop(out var branch) && !branch.InElse:
                    // A target in the alternative cannot see writes inside its sibling.
                    branches.Push(branch with { InElse = true });
                    domain = branch.IncomingDomain;
                    break;
                case "endif" when text == "#endif" && branches.TryPop(out var opening):
                    // After a conditional, any write in it (including a nested branch)
                    // makes the next domain uncertain until another explicit directive.
                    domain = writes == opening.WritesAtOpening ? opening.IncomingDomain : null;
                    break;
                case "textdomain" when text.StartsWith("#textdomain", StringComparison.Ordinal):
                    writes++;
                    var value = text["#textdomain".Length..].Trim();
                    domain = value.Length > 0 && value.All(c => char.IsLetterOrDigit(c) || c is '_' or '-' or '.') ? value : null;
                    break;
                default:
                    malformed = true;
                    domain = null;
                    break;
            }
            if (domain != previous) changes.Add(new(line.StartOffset, domain));
            if (malformed) break;
        }
        return new(changes);
    }

    internal string? BeforeOffset(int offset)
    {
        var low = 0;
        var high = _changes.Length;
        while (low < high)
        {
            var mid = low + (high - low) / 2;
            if (_changes[mid].LineStart < offset) low = mid + 1;
            else high = mid;
        }
        return low > 0 ? _changes[low - 1].Domain : null;
    }
}

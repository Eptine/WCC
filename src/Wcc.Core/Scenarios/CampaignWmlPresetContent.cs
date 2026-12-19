using Wcc.Core.Wml;

namespace Wcc.Core.Scenarios;

/// <summary>One authored macro. The campaign owns the name, availability and definition boundaries.</summary>
public sealed class CampaignWmlPresetContent
{
    public string Body { get; }
    public string HeaderSuffix { get; }

    internal CampaignWmlPresetContent(string headerSuffix, string body)
    {
        if (body.Length > 2 * 1024 * 1024) throw new ArgumentException("The WML preset body is too large.");
        var parameters = WmlInlineCommentSplitter.Split(headerSuffix).Value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (parameters.Any(name => !WmlPreprocessorToken.IsLiteralMacroName(name)) ||
            parameters.Distinct(StringComparer.Ordinal).Count() != parameters.Length)
            throw new ArgumentException("Use distinct parameter names after the macro name.");
        var structure = WmlAuthoredStructureScanner.Scan(body, CancellationToken.None, includeArgumentDirectives: true);
        if (WmlSingleBlockValidator.ValidateSourceStructure(structure).Problem is { } problem)
            throw new ArgumentException(problem);
        if (WmlEditorAnalysis.Build(structure.MaskedText).TagOccurrences.FirstOrDefault(tag => !tag.IsComplete) is { } incomplete)
            throw new ArgumentException("The [" + incomplete.Name + "] tag is missing its closing bracket.");
        var optional = new Stack<int>();
        foreach (var directive in structure.Directives)
        {
            if (directive.Name == "arg") optional.Push(directive.DefinitionDepth);
            else if (directive.Name == "endarg" && (!optional.TryPop(out var depth) || depth != directive.DefinitionDepth))
                throw new ArgumentException("An #endarg has no matching #arg in this macro.");
        }
        if (optional.Count != 0) throw new ArgumentException("An optional parameter is missing its #endarg.");
        HeaderSuffix = headerSuffix;
        Body = body;
    }

    public string ToEditorSource(string symbol) => "#define " + symbol + HeaderSuffix + "\n" + Body +
        (Body.EndsWith('\n') ? "" : "\n") + "#enddef";

    public static CampaignWmlPresetContent FromEditor(string text, string symbol)
    {
        if (!WccCampaignLocalPresetCatalog.ValidName(symbol))
            throw new ArgumentException("Enter a macro name using letters, digits and underscores.");
        var source = text.ReplaceLineEndings("\n").TrimEnd();
        var firstLineEnd = source.IndexOf('\n');
        var lastLineStart = source.LastIndexOf('\n') + 1;
        var prefix = "#define " + symbol;
        if (firstLineEnd < prefix.Length || !source.StartsWith(prefix, StringComparison.Ordinal) ||
            !char.IsWhiteSpace(source[prefix.Length]) || source[lastLineStart..].Trim() != "#enddef")
            throw new ArgumentException("Keep the macro name from the name field and a closing #enddef on its own line.");
        return new(source[prefix.Length..firstLineEnd], source[(firstLineEnd + 1)..lastLineStart]);
    }
}

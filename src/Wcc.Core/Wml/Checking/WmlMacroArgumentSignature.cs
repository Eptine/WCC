namespace Wcc.Core.Wml.Checking;

public static class WmlMacroArgumentSignature
{
    /// <summary>Read the positional parameters of one indexed definition. #arg defaults belong to its body.</summary>
    public static IReadOnlyList<string>? ReadRequiredParameters(ReadOnlySpan<char> definition, string name)
    {
        var end = definition.IndexOfAny('\r', '\n');
        var header = (end < 0 ? definition : definition[..end]).TrimStart();
        if (header.IsEmpty || header[0] != '#') return null;
        var words = WmlReferenceCheckModule.ReadDirectiveWords(header);
        return words.Count >= 2 && words[0] == "define" && words[1] == name &&
            words.Skip(2).All(WmlPreprocessorToken.IsLiteralName) ? words.Skip(2).ToArray() : null;
    }
}

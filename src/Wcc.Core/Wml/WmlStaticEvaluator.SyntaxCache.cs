namespace Wcc.Core.Wml;

public sealed partial class WmlStaticEvaluator
{
    // Syntax contains only exact input text, offsets and lexical records. It
    // never retains sources, mapped pieces, definitions, callers or contexts.
    private static readonly SyntaxTokenCache SharedSyntaxTokens = new();
    // These lists remain private and are read-only after admission. Consumers
    // must create replacement records rather than canonicalize shared entries.
    private sealed record CachedSyntaxTokens(List<Token> Tokens, int CheckCalls, long EstimatedBytes);

    private sealed class SyntaxTokenCache(int maximumEntries = 4096, long maximumBytes = 32L * 1024 * 1024)
    {
        private const int MinimumTextCharacters = 64;
        private const int MaximumTextCharacters = 128 * 1024;
        private const long MaximumEntryBytes = 512 * 1024;
        private sealed record Entry(string Text, int MaximumExpansionDepth, CachedSyntaxTokens Syntax);
        private readonly object _gate = new();
        private readonly Dictionary<(string Text, int MaximumExpansionDepth), LinkedListNode<Entry>> _entries = new();
        private readonly LinkedList<Entry> _recent = new();
        private long _estimatedBytes;

        public int Count { get { lock (_gate) return _entries.Count; } }
        public long EstimatedBytes { get { lock (_gate) return _estimatedBytes; } }
        public static bool IsEligibleText(string text) => text.Length is >= MinimumTextCharacters and <= MaximumTextCharacters;

        public bool TryGet(string text, int maximumExpansionDepth, out CachedSyntaxTokens? syntax)
        {
            lock (_gate)
            {
                if (!_entries.TryGetValue((text, maximumExpansionDepth), out var entry))
                { syntax = null; return false; }
                Touch(entry);
                syntax = entry.Value.Syntax;
                return true;
            }
        }

        public bool TryRemember(string text, int maximumExpansionDepth, List<Token> tokens, int checkCalls,
            out int evictions, out long byteDelta)
        {
            evictions = 0;
            byteDelta = 0;
            if (!IsEligibleText(text) || maximumExpansionDepth < 1 || maximumEntries < 1 || maximumBytes < 1 || checkCalls < 1 ||
                !TryEstimate(text, tokens, out var bytes) || bytes > maximumBytes) return false;
            var syntax = new CachedSyntaxTokens(tokens, checkCalls, bytes);
            lock (_gate)
            {
                if (_entries.TryGetValue((text, maximumExpansionDepth), out var existing))
                { Touch(existing); return false; }
                var previousBytes = _estimatedBytes;
                while (_entries.Count >= maximumEntries || _estimatedBytes > maximumBytes - bytes)
                {
                    var oldest = _recent.Last!;
                    _recent.RemoveLast();
                    _entries.Remove((oldest.Value.Text, oldest.Value.MaximumExpansionDepth));
                    _estimatedBytes -= oldest.Value.Syntax.EstimatedBytes;
                    evictions++;
                }
                var node = _recent.AddFirst(new Entry(text, maximumExpansionDepth, syntax));
                _entries.Add((text, maximumExpansionDepth), node);
                _estimatedBytes += bytes;
                byteDelta = _estimatedBytes - previousBytes;
                return true;
            }
        }

        private void Touch(LinkedListNode<Entry> entry)
        { _recent.Remove(entry); _recent.AddFirst(entry); }

        private static bool TryEstimate(string text, List<Token> tokens, out long bytes)
        {
            // Deliberately overcount shared strings and allow generously for
            // object headers/alignment, dictionary/LRU nodes and array capacity.
            bytes = 1024 + StringBytes(text) + 64L + IntPtr.Size * (long)tokens.Capacity;
            foreach (var token in tokens)
            {
                if (bytes > MaximumEntryBytes || token.Name == "malformed-invocation") return false;
                bytes += 128 + StringBytes(token.Name) + StringBytes(token.Argument);
                if (token.Invocation is not { } invocation) continue;
                bytes += 320 + StringBytes(invocation.Name) + StringBytes(invocation.RawText) +
                    128L + IntPtr.Size * (long)invocation.Arguments.Count;
                foreach (var argument in invocation.Arguments)
                {
                    bytes += 192 + StringBytes(argument.RawText);
                    if (bytes > MaximumEntryBytes) return false;
                }
            }
            return bytes <= MaximumEntryBytes;
        }

        private static long StringBytes(string value) => 48L + 2L * value.Length;
    }
}

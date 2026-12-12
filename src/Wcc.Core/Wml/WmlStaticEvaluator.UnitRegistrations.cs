using System.Collections.Frozen;
using System.Text;

namespace Wcc.Core.Wml;

public sealed partial class WmlStaticEvaluator
{
    // The registry reader needs the expanded text, reached sources and exact physical segment
    // boundaries. It does not consume invocation traces, include histories or expansion stacks.
    internal IReadOnlyList<(string Id, WmlStaticSourceRange? Opening)>? ReadRegisteredUnitOrigins(
        WmlStaticEvaluationRequest request, CancellationToken token)
    {
        var output = new StringBuilder();
        var origins = new RegistrationOrigins();
        var observed = new Evaluation(request, token)
        {
            SelectedBindings = FrozenSet<WmlStaticSourceRange>.Empty,
            BindingOutput = output,
            RegistrationOrigins = origins
        }.Run();
        if (!observed.IsComplete) return null;
        var mapped = new WmlStaticEvaluationResult(output.ToString(), origins.Segments(token), observed.Diagnostics,
            observed.Sources, [], true);
        var scope = WmlStaticScalarProjection.ReadUnitReferenceScope(mapped, unitTypes: true, races: false, token);
        return scope.CompleteRegistry ? scope.Types.Select(type => (type.Id, type.Owner.OpeningOrigin)).ToArray() : null;
    }

    private sealed class RegistrationOrigins
    {
        private readonly List<WmlStaticSourceRange> _ranges = [];
        private IReadOnlyList<WmlStaticExpansionFrame> _lastStack = [];

        public void Observe(MappedText value, int start, int length)
        {
            if (length == 0) return;
            var end = start + length;
            var cursor = 0;
            for (var index = 0; index < value.Pieces.Count && cursor < end; index++)
            {
                var piece = value.Pieces[index];
                var origin = piece.Origin;
                var from = Math.Max(cursor, start);
                var to = Math.Min(cursor + origin.Length, end);
                if (from < to)
                {
                    var sourceStart = origin.StartOffset + from - cursor;
                    var count = to - from;
                    // Match MappedBuilder's boundaries even if two different expansions
                    // happen to emit adjacent bytes of the same physical source.
                    if (_ranges.Count != 0 && _ranges[^1] is var previous && ReferenceEquals(previous.Source, origin.Source) &&
                        previous.StartOffset + previous.Length == sourceStart &&
                        (ReferenceEquals(_lastStack, piece.Stack) || _lastStack.SequenceEqual(piece.Stack)))
                        _ranges[^1] = previous with { Length = previous.Length + count };
                    else
                        _ranges.Add(sourceStart == origin.StartOffset && count == origin.Length ? origin : new(origin.Source, sourceStart, count));
                    _lastStack = piece.Stack;
                }
                cursor += origin.Length;
            }
        }

        public IEnumerable<WmlStaticOutputSegment> Segments(CancellationToken token)
        {
            var outputOffset = 0;
            foreach (var range in _ranges)
            {
                token.ThrowIfCancellationRequested();
                yield return new(outputOffset, range.Text, range, []);
                outputOffset += range.Length;
            }
        }
    }
}

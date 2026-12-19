namespace Wcc.Core.Scenarios;

/// <summary>Map edits refer to the displayed scenario. Retain the pristine positions
/// of untouched text and independent event drafts for the shared source writer.</summary>
public sealed class ScenarioMapItemEdits
{
    private sealed record Piece(int OriginalStart, int OriginalLength, string Text, bool IsEvent, bool IsOriginal);
    public IReadOnlyList<WccScenarioFieldSourcePatch> Patches { get; }
    public string Original { get; }

    public ScenarioMapItemEdits(string original) : this(original, []) { }
    private ScenarioMapItemEdits(string original, IReadOnlyList<WccScenarioFieldSourcePatch> patches)
    { Original = original; Patches = patches; }

    private List<Piece> Pieces(IReadOnlyList<WccScenarioFieldSourcePatch> events)
    {
        var result = new List<Piece>();
        int cursor = 0;
        // The shared composer's event insertions precede RAW insertions at the same offset.
        foreach (var (patch, isEvent) in events.Select(e => (e, true)).Concat(Patches.Select(p => (p, false)))
            .OrderBy(p => p.Item1.Start).ThenBy(p => p.Item1.Length))
        {
            if (patch.Start < cursor || patch.Start > Original.Length - patch.Length)
                throw new InvalidOperationException("The selected item overlaps another pending source edit.");
            if (patch.Start > cursor)
                result.Add(new(cursor, patch.Start - cursor, Original[cursor..patch.Start], false, true));
            result.Add(new(patch.Start, patch.Length, patch.ReplacementText, isEvent, false));
            cursor = patch.Start + patch.Length;
        }
        if (cursor < Original.Length) result.Add(new(cursor, Original.Length - cursor, Original[cursor..], false, true));
        return result;
    }

    public string WithEvents(IReadOnlyList<WccScenarioFieldSourcePatch> events) =>
        string.Concat(Pieces(events).Select(piece => piece.Text));

    public ScenarioMapItemSourceChange BetweenEvents(IReadOnlyList<WccScenarioFieldSourcePatch> previous,
        IReadOnlyList<WccScenarioFieldSourcePatch> current)
    {
        var old = previous.ToLookup(p => (p.Start, p.Length));
        var next = current.ToLookup(p => (p.Start, p.Length));
        var changes = new List<WccScenarioFieldSourcePatch>();
        foreach (var key in old.Select(g => g.Key).Union(next.Select(g => g.Key)))
        {
            string Render(ILookup<(int Start, int Length), WccScenarioFieldSourcePatch> source) =>
                source.Contains(key) ? string.Concat(source[key].Select(p => p.ReplacementText)) :
                Original.Substring(key.Start, key.Length);
            var before = Render(old);
            var after = Render(next);
            if (before == after) continue;
            var shift = previous.Concat(Patches).Where(p => p.Start < key.Start || p.Start == key.Start &&
                p.Length == 0 && key.Length != 0).Sum(p => p.ReplacementText.Length - p.Length);
            changes.Add(new(key.Start + shift, before.Length, after));
        }
        var result = new ScenarioMapItemSourceChange(WithEvents(previous), changes);
        if (result.After != WithEvents(current))
            throw new InvalidOperationException("The selected changes have overlapping event ownership.");
        return result;
    }

    public ScenarioMapItemEdits Apply(ScenarioMapItemSourceChange change, IReadOnlyList<WccScenarioFieldSourcePatch> events)
    {
        var pieces = Pieces(events);
        if (string.Concat(pieces.Select(piece => piece.Text)) != change.Before)
            throw new InvalidOperationException("The map source changed. Reopen this placement.");
        foreach (var edit in change.Patches.Reverse())
        {
            var start = Split(edit.Start);
            var end = Split(edit.Start + edit.Length);
            if (pieces.Skip(start).Take(end - start).Any(piece => piece.IsEvent))
                throw new InvalidOperationException("This item change overlaps a pending event edit. Revert that event change to replace its source.");
            pieces.RemoveRange(start, end - start);
            if (edit.ReplacementText.Length != 0)
                pieces.Insert(start, new(0, 0, edit.ReplacementText, false, false));
        }

        var patches = new List<WccScenarioFieldSourcePatch>();
        var replacement = new System.Text.StringBuilder();
        int cursor = 0;
        foreach (var piece in pieces)
        {
            if (!piece.IsOriginal && !piece.IsEvent) { replacement.Append(piece.Text); continue; }
            Flush(piece.OriginalStart);
            cursor = piece.OriginalStart + piece.OriginalLength;
        }
        Flush(Original.Length);
        var result = new ScenarioMapItemEdits(Original, patches.AsReadOnly());
        if (result.WithEvents(events) != change.After)
            throw new InvalidOperationException("The placement cannot be separated from another pending edit at this position.");
        return result;

        int Split(int position)
        {
            int current = 0;
            for (var index = 0; index < pieces.Count; index++)
            {
                var piece = pieces[index];
                if (position == current && piece.Text.Length != 0) return index;
                var cut = position - current;
                if (cut > 0 && cut < piece.Text.Length)
                {
                    if (piece.IsEvent) throw new InvalidOperationException("This placement is inside an event with pending edits.");
                    pieces[index] = piece with { Text = piece.Text[..cut], OriginalLength = piece.IsOriginal ? cut : 0 };
                    pieces.Insert(index + 1, piece with { Text = piece.Text[cut..],
                        OriginalStart = piece.IsOriginal ? piece.OriginalStart + cut : 0,
                        OriginalLength = piece.IsOriginal ? piece.OriginalLength - cut : 0 });
                    return index + 1;
                }
                current += piece.Text.Length;
            }
            if (current == position) return pieces.Count;
            throw new ArgumentOutOfRangeException(nameof(position));
        }

        void Flush(int next)
        {
            var text = replacement.ToString();
            if (!Original.AsSpan(cursor, next - cursor).SequenceEqual(text))
                patches.Add(new(cursor, next - cursor, text));
            replacement.Clear();
        }
    }
}

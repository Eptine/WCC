using Wcc.Core.Wml;

namespace Wcc.Core.Scenarios;

/// <summary>Checks the authored document tree without patching the editor's mutable blocks.</summary>
public sealed class WccScenarioWorkingModel
{
    private sealed record Node(string Kind, WmlEditableBlock Block, object?[] Values, IReadOnlySet<string>? Removed = null);

    private readonly Node[] _before;
    private readonly Node[] _after;
    private readonly IReadOnlyList<ScenarioDocument> _opened;
    private readonly IReadOnlyList<ScenarioDocument> _candidate;

    public WccScenarioWorkingModel(string baseline, string candidate)
    {
        _opened = ScenarioImporter.ImportAllFromText(baseline);
        _candidate = candidate == baseline ? _opened : ScenarioImporter.ImportAllFromText(candidate);
        _before = Nodes(_opened).ToArray();
        _after = ReferenceEquals(_opened, _candidate) ? _before : Nodes(_candidate).ToArray();
    }

    public bool Matches(IReadOnlyList<ScenarioDocument> documents)
    {
        var live = Nodes(documents).GetEnumerator();
        using (live)
        {
            for (var i = 0; i < _after.Length; i++)
            {
                if (!live.MoveNext()) return false;
                var row = live.Current;
                var after = _after[i];
                var before = _before.Length == _after.Length && _before[i].Kind == after.Kind ? _before[i] : after;
                if (row.Kind != after.Kind || row.Values.Length != after.Values.Length ||
                    !SameBlock(row.Block, before.Block) && !SameBlock(row.Block, after.Block)) return false;
                for (var j = 0; j < row.Values.Length; j++)
                    if (!Equals(row.Values[j], before.Values[j]) && !Equals(row.Values[j], after.Values[j])) return false;
                if (row.Removed?.Any(key => !before.Block.Known.ContainsKey(key) || after.Block.Known.ContainsKey(key)) == true)
                    return false;
            }
            return !live.MoveNext();
        }
    }

    private static bool SameBlock(WmlEditableBlock live, WmlEditableBlock expected) =>
        live.TagName == expected.TagName && live.Lines.SequenceEqual(expected.Lines) &&
        live.Known.Count == expected.Known.Count && live.Known.All(pair => expected.Known.TryGetValue(pair.Key, out var entry) && pair.Value == entry);

    private static IEnumerable<Node> Nodes(IReadOnlyList<ScenarioDocument> documents)
    {
        foreach (var doc in documents)
        {
            var s = doc.Scenario;
            yield return new("scenario", doc.EditableBlock, [s.Id, s.NextScenario, s.Turns, s.TurnAt, s.MapFile, s.MapData, s.RandomStartTime,
                s.Music, s.VictoryWhenEnemiesDefeated, s.Sides.SequenceEqual(doc.SideDocuments.Select(row => row.Side)),
                s.Stories.SequenceEqual(doc.StoryDocuments.Select(row => row.Story))]);
            foreach (var side in doc.SideDocuments)
            {
                var v = side.Side;
                yield return new("side", side.EditableBlock, [v.SideNumber, v.Gold, v.Income, v.VillageGold, v.VillageSupport, v.RecallCost,
                    v.Controller, v.TeamName, v.UserTeamName, v.SideNameWml, v.Color, v.Recruit, v.Persistent, v.SaveId, v.PreviousSaveId,
                    v.Fog, v.Shroud, v.ShareVision, v.Hidden, v.ScrollToLeader, v.SuppressEndTurnConfirmation, v.DefeatCondition,
                    v.NoLeader, v.RecruitmentPattern, side.IsConditional, ReferenceEquals(v.LegacyLeader, side.LegacyLeaderDocument?.Leader),
                    v.NestedLeaders.SequenceEqual(side.NestedLeaderDocuments.Select(row => row.Leader))], v.FieldsToRemove);
                foreach (var child in side.LeaderDocuments)
                {
                    var l = child.Leader;
                    yield return new("leader", child.EditableBlock, [child.SourceKind, child.IsConditional, l.Type, l.Id, l.NameWml, l.Gender, l.Variation,
                        l.CanRecruit, l.X, l.Y, l.Facing, l.Unrenamable, l.RandomTraits, l.RandomGender, l.Placement, l.LocationId,
                        l.ExtraRecruit, l.UsesCombinedCoordinates, l.CoordinatesAreAmbiguous], l.FieldsToRemove);
                }
            }
            foreach (var story in doc.StoryDocuments)
            {
                yield return new("story", story.EditableBlock, [story.Story.Parts.SequenceEqual(story.PartDocuments.Select(row => row.Part))]);
                foreach (var part in story.PartDocuments)
                {
                    var p = part.Part;
                    yield return new("part", part.EditableBlock, [p.StoryText, p.TextAlignment, p.TextLayout, p.ShowTitle, p.Title,
                        p.TitleAlignment, p.TitlePosition, p.Background, p.ScaleBackground, p.Music, p.Sound, p.Voice]);
                }
            }
        }
    }
}

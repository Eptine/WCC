using System;
using System.Collections.Generic;
using System.Linq;
using Wcc.Core.Units;

namespace Wcc.App.ViewModels;

public sealed record AnimationEditorPropertyCase(string Track, string Property, AnimationPropertyCase Source, string Label);
public sealed record AnimationTimelinePropertyCase(string Property, AnimationPropertyCase Source, bool? Active, string Label)
{
    public string Describe(bool rowActive) => Active is null ? Label + " (unresolved)" :
        rowActive && Active == false ? Label + " (overridden)" : Label;
}

public sealed partial class AnimationEditorWindowViewModel
{
    internal static readonly (string Key, string Label)[] VariationProperties =
        [("submerge", "Submerge"), ("alpha", "Opacity"), ("offset", "Target offset"), ("layer", "Drawing layer"),
        ("blend_color", "Blend color"), ("blend_ratio", "Blend amount")];

    private UnitAnimationEditorDocument? _propertyCaseDocument;
    private readonly Dictionary<string, IReadOnlyList<AnimationEditorPropertyCase>> _propertyCasesByTrack = new();
    private readonly Dictionary<UnitAnimationPreviewContext, AnimationVariationPreviewActivity> _variationActivity = new();

    public IReadOnlyList<AnimationEditorPropertyCase> PropertyCases => SelectedSourceFrame is { } frame
        ? ReadPropertyCases(frame.TrackTagName).Where(row => row.Source.CanEdit).ToArray() : [];

    private void EnsurePropertyCaseDocument()
    {
        if (ReferenceEquals(_propertyCaseDocument, Document)) return;
        _propertyCaseDocument = Document;
        _propertyCasesByTrack.Clear();
        _variationActivity.Clear();
    }

    private IReadOnlyList<AnimationEditorPropertyCase> ReadPropertyCases(string tag)
    {
        EnsurePropertyCaseDocument();
        if (!_propertyCasesByTrack.TryGetValue(tag, out var cases))
            _propertyCasesByTrack[tag] = cases = Document.GetTimelinePropertySources(tag)
                .Select(source => new AnimationEditorPropertyCase(tag, source.Property, source,
                    $"{PropertyName(source.Property)} · {DescribeCase(source.Label)} · {source.Value}")).ToArray();
        return cases;
    }

    private AnimationVariationPreviewActivity VariationActivity(UnitAnimationPreviewContext preview)
    {
        EnsurePropertyCaseDocument();
        if (_variationActivity.TryGetValue(preview, out var activity)) return activity;
        // Expanded tracks reuse the current context and a few representative
        // facings/outcomes. Do not retain arbitrary terrain or filter choices.
        if (_variationActivity.Count >= 24) _variationActivity.Clear();
        return _variationActivity[preview] = _presetProjection?.GetAuthoredActivity(preview) ?? Document.GetVariationPreviewActivity(preview);
    }

    public IReadOnlyList<AnimationTimelinePropertyCase> GetTimelinePropertyCases(string trackTag, UnitAnimationPreviewContext preview)
    {
        var cases = ReadPropertyCases(trackTag);
        if (cases.Count == 0) return [];
        var activity = VariationActivity(preview);
        return cases.Select(row => new AnimationTimelinePropertyCase(row.Property, row.Source,
            activity.Property(trackTag, row.Property, row.Source.BranchId),
            $"{PropertyName(row.Property)} · {row.Source.Value}")).ToArray();
    }

    public bool IsCurrentPropertyCase(string track, string property, AnimationPropertyCase source) =>
        source.CanEdit && ReadPropertyCases(track).Any(row => row.Property == property && ReferenceEquals(row.Source, source));

    private static string PropertyName(string key) => VariationProperties.FirstOrDefault(p => p.Key == key).Label ??
        (char.ToUpperInvariant(key[0]) + key[1..].Replace('_', ' '));

    public bool HasPropertyCases => PropertyCases.Count != 0;

    private static string DescribeCase(string source) => source switch
    {
        "terrain_type=W*,S*" => "Water or swamp",
        "hits=hit" => "Hit (survives)",
        "hits=yes" => "Hit or kill",
        "hits=kill" => "Kill",
        "hits=no" or "hits=miss" => "Miss",
        _ when source.StartsWith("direction=", StringComparison.Ordinal) => "Facing " + source[10..].ToUpperInvariant(),
        _ => source
    };
}

using System;
using System.Collections.Generic;
using System.Linq;
using Wcc.App.ViewModels.Wcc;
using Wcc.Core.Units;

namespace Wcc.App.ViewModels;

public sealed partial class AnimationEditorWindowViewModel
{
    public string? ActiveVariationBranchId => _selectedFrame is { BranchId: not "root" } frame ? frame.BranchId : null;
    public AnimationFrameVariationCase? SelectedFrameCase => ActiveVariationBranchId is { } id
        ? Document.FrameVariationCases.FirstOrDefault(source => source.BranchId == id) : null;
    public bool CanOpenVariation => CanEdit && SelectedSourceFrame is { CanEdit: true };
    public bool CanKeepEditingCase => CanEdit && SelectedFrameCase is { CanPreview: true } source && Document.CanKeepFrameVariationCase(source);

    public bool KeepEditingCase(AnimationFrameVariationCase confirmed, long generation)
    {
        if (!CanEdit || HasBufferedChanges || generation != DraftGeneration || !ReferenceEquals(confirmed, SelectedFrameCase) ||
            !CanKeepEditingCase)
        { SetStatus("The draft or selected variation changed. Select the poses to keep again."); return false; }
        if (!Document.TryKeepFrameVariationCase(confirmed, out var updated, out var reason))
        { SetStatus(reason ?? "The frame cases could not be combined."); return false; }
        return Accept(updated!, 0, "The selected poses are shared across cases. Undo restores the alternatives.");
    }

    public bool CreateFrameVariation(string trackTag, IReadOnlyList<int> frameOrdinals, string conditionKey, string conditionValue,
        int? strikeNumber = null, int? matchingStartTimeMs = null, bool addConditionalAudio = false)
    {
        if (!CanEdit || !CommitSelectedFrame() || HasGeneratedTrackSource(trackTag)) return false;
        if (frameOrdinals.Any(i => i < 0 || i >= Document.Frames.Count || Document.Frames[i].TrackTagName != trackTag))
        { SetStatus("Choose frames from one WML track."); return false; }
        if (!Document.TryCreateFrameVariation(frameOrdinals, conditionKey, conditionValue,
                out var candidate, out var ordinal, out var reason, strikeNumber, matchingStartTimeMs, Preview.ExpandAnimationEditorSource))
        { SetStatus(reason ?? "The frame variation could not be created."); return false; }
        return AcceptFrameVariation(candidate!, ordinal, addConditionalAudio);
    }

    public bool CreateImageRangeVariation(int frameOrdinal, int firstImageIndex, int imageCount,
        string conditionKey, string conditionValue, int? strikeNumber = null, int? matchingStartTimeMs = null, bool addConditionalAudio = false)
    {
        if (!CanEdit || !CommitSelectedFrame() || frameOrdinal < 0 || frameOrdinal >= Frames.Count ||
            HasGeneratedTrackSource(Frames[frameOrdinal].TrackTagName)) return false;
        if (!Document.TryCreateImageRangeVariation(frameOrdinal, firstImageIndex, imageCount, conditionKey, conditionValue,
                out var candidate, out var ordinal, out var reason, strikeNumber, matchingStartTimeMs, Preview.ExpandAnimationEditorSource))
        { SetStatus(reason ?? "Choose a complete source frame to vary these poses."); return false; }
        return AcceptFrameVariation(candidate!, ordinal, addConditionalAudio);
    }

    private bool AcceptFrameVariation(UnitAnimationEditorDocument candidate, int ordinal, bool addConditionalAudio, string status = "Frame variation created.")
    {
        if (addConditionalAudio)
        {
            if (!candidate.TryAddConditionalSound(ordinal, out var withAudio, out var reason))
            { SetStatus(reason!); return false; }
            candidate = withAudio!;
        }
        ExpandVariationTrack(candidate.Frames[ordinal].TrackTagName);
        return Accept(candidate, ordinal, status);
    }

    public bool CreateFrameLeadIn(string trackTag, string conditionKey, string conditionValue,
        int? strikeNumber = null, int? matchingStartTimeMs = null, int? leadInDurationMs = null, bool addConditionalAudio = false)
    {
        if (!CanEdit || !CommitSelectedFrame() || HasGeneratedTrackSource(trackTag)) return false;
        if (!Document.TryCreateFrameLeadIn(trackTag, conditionKey, conditionValue,
                out var candidate, out var ordinal, out var reason, strikeNumber, matchingStartTimeMs, Preview.ExpandAnimationEditorSource, leadInDurationMs))
        { SetStatus(reason ?? "The lead-in could not be created."); return false; }
        return AcceptFrameVariation(candidate!, ordinal, addConditionalAudio, "Lead-in created. Edit the new pose on its variation row.");
    }

    public bool SetPropertyVariation(string trackTag, string property, string conditionKey, string conditionValue,
        string matching, string other, int? strikeNumber = null, bool addConditionalAudio = false)
    {
        if (!CanEdit || !CommitSelectedFrame() || HasGeneratedTrackSource(trackTag)) return false;
        if (!Document.TrySetPropertyVariation(trackTag, property, conditionKey, conditionValue, matching, other,
                out var candidate, out var reason, strikeNumber, Preview.ExpandAnimationEditorSource))
        { SetStatus(reason ?? "The property variation could not be updated."); return false; }
        if (addConditionalAudio && !candidate!.TryAddPropertyCaseSound(trackTag, property, out candidate, out reason))
        { SetStatus(reason!); return false; }
        ExpandVariationTrack(trackTag);
        return Accept(candidate!, SelectedFrame?.Ordinal ?? 0, "Property variation updated.");
    }

    public bool SetFramePropertyVariation(string trackTag, IReadOnlyList<int> frameOrdinals, string property,
        string conditionKey, string conditionValue, string matching, string? other, int? strikeNumber = null, bool addConditionalAudio = false)
    {
        if (!CanEdit || !CommitSelectedFrame() || HasGeneratedTrackSource(trackTag)) return false;
        if (!Document.TrySetFramePropertyVariation(frameOrdinals, property, conditionKey, conditionValue,
                matching, other, out var candidate, out var ordinal, out var reason, strikeNumber, Preview.ExpandAnimationEditorSource))
        { SetStatus(reason ?? "The property variation could not be applied to the selected frames."); return false; }
        return AcceptFrameVariation(candidate!, ordinal, addConditionalAudio);
    }

    public bool EditPropertyVariationCase(AnimationPropertyCase selectedCase, string value)
    {
        if (!CanEdit || !CommitSelectedFrame()) return false;
        if (!Document.TryEditPropertyVariationCase(selectedCase, value, out var candidate, out var reason))
        { SetStatus(reason ?? "This property case could not be updated."); return false; }
        return Accept(candidate!, SelectedFrame?.Ordinal ?? 0, "Property case updated.");
    }

    public bool EditCaseSettings(IReadOnlyList<(AnimationPropertyCase Source, string Value)> settings)
    {
        if (!CanEdit || !CommitSelectedFrame()) return false;
        if (!Document.TryEditCaseSettings(settings, out var candidate, out var reason))
        { SetStatus(reason ?? "The variation settings could not be updated."); return false; }
        return Accept(candidate!, SelectedFrame?.Ordinal ?? 0, "Variation settings updated.");
    }
}

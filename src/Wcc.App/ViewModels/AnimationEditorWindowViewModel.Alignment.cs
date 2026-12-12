using System;
using System.Collections.Generic;
using Wcc.Core.Units;

namespace Wcc.App.ViewModels;

public sealed partial class AnimationEditorWindowViewModel
{
    private UnitAnimationPreviewContext? _alignmentPreview;
    private readonly Dictionary<string, UnitAnimationPreviewContext> _alignmentCases = new(StringComparer.Ordinal);
    private (UnitAnimationEditorDocument? Document, int Ordinal, UnitAnimationPreviewContext? Context) _alignmentSource;
    private UnitAnimationEditorDocument? _alignedDocument;
    private string? _alignmentReason;

    public bool CanAlignWithPreviousFrame => PrepareAlignment();
    public string AlignWithPreviousFrameHint => PrepareAlignment() ? "Set this image’s starting X and Y to the preceding frame’s ending coordinates." :
        _alignmentReason ?? "Select an image with a preceding frame in this performance.";

    public bool AlignWithPreviousFrame()
    {
        if (!CanEdit || !CommitSelectedFrame()) return false;
        if (!PrepareAlignment())
        { SetStatus(_alignmentReason ?? "Select an image with a preceding frame in this performance."); return false; }
        return Accept(_alignedDocument!, _selectedFrame!.Ordinal, "Image aligned with the previous frame.");
    }

    private bool PrepareAlignment()
    {
        if (!CanEditSelectedFrame || HasTimelineMultiSelection || _selectedFrame is not { } frame ||
            _selectedClip is { IsSound: true } or { IsPlaceholder: true } or { Component: "halo" })
        { _alignmentReason = "Select one editable image to align."; _alignmentSource = default; return false; }
        if (_selectedClip is { SequenceOrdinal: > 0 })
        { _alignmentReason = "The images in this series share their starting coordinates. Select its first image."; _alignmentSource = default; return false; }
        var context = frame.BranchId == "root" ? _alignmentPreview : _alignmentCases.GetValueOrDefault(frame.BranchId) ?? _alignmentPreview;
        if (context is null) { _alignmentReason = "The pose has no resolved preview context."; _alignmentSource = default; return false; }
        if (ReferenceEquals(_alignmentSource.Document, Document) && _alignmentSource.Ordinal == frame.Ordinal &&
            ReferenceEquals(_alignmentSource.Context, context)) return _alignedDocument is not null;
        _alignmentSource = (Document, frame.Ordinal, context);
        return Document.TryAlignWithPreviousFrame(frame.Ordinal, 0, context, out _alignedDocument, out _alignmentReason,
            Preview.ExpandAnimationEditorSource);
    }
}

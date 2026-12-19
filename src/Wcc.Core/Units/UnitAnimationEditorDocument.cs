using System.Collections.ObjectModel;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.RegularExpressions;
using Wcc.Core.Scenarios;
using Wcc.Core.Wml;

namespace Wcc.Core.Units;

/// <summary>A literal authored frame. The source remains authoritative; expanded preview frames
/// do not become writable source frames.</summary>
public sealed record UnitAnimationEditorFrame(
    int Ordinal, string TrackTagName, string BranchLabel,
    IReadOnlyDictionary<string, string> Values, bool CanEdit, string? Reason)
{
    /// <summary>Physical branch identity within this immutable draft, distinct even
    /// when two branches have the same readable label.</summary>
    public string BranchId { get; init; } = "root";
    public string Image => GetValue("image");
    public string Duration => GetValue("duration");
    public string Sound => GetValue("sound");
    public string Halo => GetValue("halo");
    public string X => GetValue("x");
    public string Y => GetValue("y");
    public string HaloX => GetValue("halo_x");
    public string HaloY => GetValue("halo_y");

    public string GetValue(string key) => Values.TryGetValue(key, out var raw)
        ? WccWmlPlainTextCodec.TryReadLiteral(raw, out var value, out var translated) && !translated ? value : raw
        : string.Empty;
}

/// <summary>
/// Immutable, loss-preserving authoring draft for a single literal animation block.
/// It supplies candidate text only. The owning editor still proves source freshness,
/// ownership and campaign-wide validity before its ordinary checked Save.
/// </summary>
public sealed partial class UnitAnimationEditorDocument
{
    internal const int MaximumCharacters = 1024 * 1024;
    private const int MaximumValueCharacters = 4096;
    public const int MaximumSequenceFrames = 4096;
    private static readonly HashSet<string> EditableKeys = new(StringComparer.Ordinal)
    {
        "image", "image_diagonal", "duration", "begin", "end", "sound", "halo", "halo_x", "halo_y",
        "x", "y", "directional_x", "directional_y", "offset", "layer", "alpha", "blend_ratio", "submerge",
        "auto_hflip", "auto_vflip", "primary", "blend_color", "image_mod"
    };
    private static readonly HashSet<string> ImageKeys = new(StringComparer.Ordinal) { "image", "image_diagonal", "halo" };
    private static readonly HashSet<string> TextKeys = new(StringComparer.Ordinal) { "image", "image_diagonal", "halo", "sound", "image_mod" };
    private readonly WmlEditorAnalysis _analysis;
    private readonly IReadOnlyList<FrameSite> _sites;
    private readonly int _rootIndex;

    private sealed record FrameSite(UnitAnimationEditorFrame Frame, int OpeningIndex, int ParentIndex,
        int StartOffset, int EndOffset, WmlEditableBlock Block);

    private UnitAnimationEditorDocument(string text, WmlEditorAnalysis analysis, string tagName,
        int rootIndex, IReadOnlyList<FrameSite> sites, bool canEdit, string? reason)
    {
        Text = text;
        _analysis = analysis;
        TagName = tagName;
        _rootIndex = rootIndex;
        _sites = sites;
        Frames = Array.AsReadOnly(sites.Select(site => site.Frame).ToArray());
        TrackTagNames = Array.AsReadOnly(sites.Select(site => site.Frame.TrackTagName)
            .Distinct(StringComparer.Ordinal).ToArray());
        CanEdit = canEdit;
        Reason = reason;
    }

    public string Text { get; }
    public (int Start, int Length)? GetFrameSourceRange(int ordinal) =>
        (uint)ordinal < _sites.Count ? (_sites[ordinal].StartOffset, _sites[ordinal].EndOffset - _sites[ordinal].StartOffset) : null;
    public string TagName { get; }
    public IReadOnlyList<UnitAnimationEditorFrame> Frames { get; }
    public IReadOnlyList<string> TrackTagNames { get; }
    public bool CanEdit { get; }
    public string? Reason { get; }

    // The document is immutable. All occurrences on a track share its root defaults.
    private readonly Dictionary<string, IReadOnlyDictionary<string, string?>> _trackDefaults = new(StringComparer.Ordinal);
    private static readonly string[] InspectorTrackKeys = ["image", "image_diagonal", "halo", "sound", "x", "y", "halo_x", "halo_y", "primary", "offset", "layer", "alpha", "blend_ratio", "blend_color", "submerge", "image_mod"];

    // A secondary particle can inherit sprite artwork as well as play its own halo or sound.
    public bool MayInheritFrameImage(UnitAnimationEditorFrame frame)
    {
        var prefix = frame.TrackTagName[..^"frame".Length];
        return frame.GetValue("primary") is "yes" or "true" or "1" ||
            TrackFields.Any(field => field.Key == prefix + "image" || field.Key == prefix + "image_diagonal" ||
                field.Key == prefix + "primary");
    }

    public string? GetInspectorTrackDefault(UnitAnimationEditorFrame frame, string key)
    {
        if (!CanEdit || frame.BranchId != "root" || !InspectorTrackKeys.Contains(key, StringComparer.Ordinal)) return null;
        if (!_trackDefaults.TryGetValue(frame.TrackTagName, out var defaults))
        {
            var prefix = frame.TrackTagName[..^"frame".Length];
            var keys = InspectorTrackKeys.Select(name => prefix + name).ToHashSet(StringComparer.Ordinal);
            var root = WmlEditableBlockParser.Parse(new(TagName, Text), keys);
            var states = WmlFieldSafetyAnalyzer.AnalyzeLiteralTopLevelFields(root, keys);
            defaults = InspectorTrackKeys.ToDictionary(name => name, name =>
            {
                var fullKey = prefix + name;
                var state = states[fullKey];
                if (TrackFields.Any(field => field.Key == fullKey && (field.Combined || field.Parent != _rootIndex))) return null;
                if (state.Kind == WmlFieldSafetyKind.MissingEditable) return "";
                return state.Kind == WmlFieldSafetyKind.PlainEditable && TryDecode(state.PlainValue, out var literal) ? literal : null;
            }, StringComparer.Ordinal);
            _trackDefaults.Add(frame.TrackTagName, defaults);
        }
        return defaults[key];
    }

    public static UnitAnimationEditorDocument Create(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (text.Length > MaximumCharacters)
            return new(text, WmlEditorAnalysis.Build(string.Empty), string.Empty, -1, [], false,
                "This animation exceeds the bounded editor source size. Use RAW source inspection.");
        var analysis = WmlEditorAnalysis.Build(text);
        var tags = analysis.TagOccurrences;
        var root = tags.Select((tag, index) => (tag, index)).FirstOrDefault(item => !item.tag.IsClosing);
        string? reason = null;
        if (root.tag is null || !UnitAnimationTagCatalog.IsAnimationTag(root.tag.Name) ||
            !root.tag.IsComplete || root.tag.IsComputedName || root.tag.MatchingTagIndex is not { } rootClose ||
            tags.Any(tag => !tag.IsComplete || tag.IsComputedName || tag.MatchingTagIndex is null))
            reason = "Select one complete literal animation block. Generated or unfinished source retains RAW editing.";
        else
        {
            var close = tags[rootClose];
            if (!OnlyCommentsOrWhitespace(text, analysis, 0, root.tag.StartOffset) ||
                !OnlyCommentsOrWhitespace(text, analysis, close.StartOffset + close.Length, text.Length) ||
                tags.Any(tag => tag.StartOffset < root.tag.StartOffset || tag.StartOffset > close.StartOffset))
                reason = "The animation editor accepts exactly one animation block, without other authored statements.";
            else if (!IsOnlyTagOnLine(text, root.tag) || !IsOnlyTagOnLine(text, close))
                reason = "Inline animation boundaries retain RAW editing.";
            else if (analysis.Tokens.Any(token => token.Kind == WmlEditorTokenKind.Directive))
                reason = "Preprocessor-controlled source stays available for preview and RAW editing; this prototype edits literal animation branches.";
            else
            {
                try { UnitTypeImporter.ImportSingleAnimationFromRawText(text); }
                catch (InvalidOperationException exception) { reason = exception.Message; }
            }
        }

        var sites = new List<FrameSite>();
        var ancestors = new List<int>();
        for (var index = 0; index < tags.Count; index++)
        {
            var tag = tags[index];
            if (tag.IsClosing)
            {
                if (ancestors.Count > 0 && tags[ancestors[^1]].MatchingTagIndex == index) ancestors.RemoveAt(ancestors.Count - 1);
                continue;
            }
            if (IsFrameTag(tag.Name) && tag.MatchingTagIndex is { } closingIndex && ancestors.Count > 0)
            {
                var closing = tags[closingIndex];
                var start = LineStart(text, tag.StartOffset);
                var end = LineEnd(text, closing.StartOffset + closing.Length, includeNewline: true);
                var ownLines = IsOnlyTagOnLine(text, tag) && IsOnlyTagOnLine(text, closing);
                var raw = text[start..end];
                var block = WmlEditableBlockParser.Parse(new(tag.Name, raw), EditableKeys);
                var values = new ReadOnlyDictionary<string, string>(block.Known.ToDictionary(
                    pair => pair.Key, pair => pair.Value.Value, StringComparer.Ordinal));
                var path = ancestors.Skip(1).Select(parent => tags[parent].Name).ToArray();
                var literalParents = ancestors.All(parent => parent == root.index || tags[parent].Name is "if" or "else");
                var frameReason = reason ?? (!ownLines ? "Inline frame boundaries retain RAW editing." :
                    !literalParents ? "This frame is nested in a custom owner; use its RAW source." : null);
                var frame = new UnitAnimationEditorFrame(sites.Count, tag.Name,
                    path.Length == 0 ? "Default" : string.Join(" / ", path), values, frameReason is null, frameReason)
                {
                    BranchId = ancestors.Count == 1 ? "root" : string.Join("/", ancestors.Skip(1)
                        .Select(parent => tags[parent].StartOffset.ToString(CultureInfo.InvariantCulture)))
                };
                sites.Add(new(frame, index, ancestors[^1], start, end, block));
            }
            if (tag.MatchingTagIndex is not null) ancestors.Add(index);
        }
        return new(text, analysis, root.tag?.Name ?? string.Empty, root.tag is null ? -1 : root.index,
            sites.AsReadOnly(), reason is null, reason);
    }

    public int? GetTrackStartTime(string trackTagName)
    {
        if (!CanEdit || !TryTrackKey(trackTagName, out var key)) return null;
        var (block, _) = RootBlock(key);
        var state = WmlFieldSafetyAnalyzer.AnalyzeLiteralTopLevelField(block, key);
        if (state.Kind == WmlFieldSafetyKind.MissingEditable) return 0;
        if (state.Kind != WmlFieldSafetyKind.PlainEditable || !block.Known.TryGetValue(key, out var entry)) return null;
        return TryDecode(entry.Value, out var value) && int.TryParse(value, NumberStyles.Integer,
            CultureInfo.InvariantCulture, out var milliseconds) ? milliseconds : null;
    }

    public bool TrySetTrackStartTime(string trackTagName, int milliseconds,
        out UnitAnimationEditorDocument? updated, out string? reason)
    {
        updated = null;
        if (!CanEdit) { reason = Reason; return false; }
        if (!TryTrackKey(trackTagName, out var key)) { reason = "Choose a literal frame track."; return false; }
        if (milliseconds is < -600000 or > 600000) { reason = "Track start time must be between -600000 and 600000 ms."; return false; }
        var (block, sourceStart) = RootBlock(key);
        return TrySetValue(block, sourceStart, key, milliseconds.ToString(CultureInfo.InvariantCulture), out updated, out reason);
    }

    public bool TrySetFrameValue(int ordinal, string key, string value,
        out UnitAnimationEditorDocument? updated, out string? reason)
    {
        updated = null;
        if (!TryFrame(ordinal, out var site, out reason)) return false;
        if (!EditableKeys.Contains(key)) { reason = "This field is available through RAW editing."; return false; }
        if (!TrySetValue(site!.Block, site.StartOffset, key, value, out updated, out reason)) return false;
        if (key is "duration" or "image" or "image_diagonal" or "halo" or "begin" or "end")
            return FinishCaseLengthEdit(site.ParentIndex, site.Frame.TrackTagName, updated!, out updated, out reason);
        return true;
    }

    public bool TryAddFrame(string trackTagName, string imageExpression, int durationMs,
        out UnitAnimationEditorDocument? updated, out string? reason)
    {
        updated = null;
        if (!CanEdit) { reason = Reason; return false; }
        if (!TryTrackKey(trackTagName, out _)) { reason = "Use frame, missile_frame, or another literal *_frame track name."; return false; }
        if (!TryEncode("image", imageExpression, null, out var image, out reason) ||
            !TryEncode("duration", durationMs.ToString(CultureInfo.InvariantCulture), null, out var duration, out reason)) return false;
        if (!CanChangeChildren(_rootIndex, out reason)) return false;
        var root = _analysis.TagOccurrences[_rootIndex];
        var close = _analysis.TagOccurrences[root.MatchingTagIndex!.Value];
        if (!IsOnlyTagOnLine(Text, close)) { reason = "Inline animation boundaries retain RAW editing."; return false; }
        var newline = NewLine(Text);
        var indent = IndentAt(Text, root.StartOffset) + "    ";
        var raw = indent + "[" + trackTagName + "]" + newline + indent + "    duration=" + duration + newline +
            (imageExpression.Length == 0 ? string.Empty : indent + "    image=" + image + newline) +
            indent + "[/" + trackTagName + "]" + newline;
        var at = LineStart(Text, close.StartOffset);
        return TryCandidate(Text.Insert(at, raw), out updated, out reason);
    }

    public bool TryRemoveFrame(int ordinal, out UnitAnimationEditorDocument? updated, out string? reason)
    {
        updated = null;
        if (!TryFrame(ordinal, out var site, out reason) || !CanChangeChildren(site!.ParentIndex, out reason)) return false;
        return TryCandidate(Text.Remove(site.StartOffset, site.EndOffset - site.StartOffset), out updated, out reason) &&
            FinishCaseLengthEdit(site.ParentIndex, site.Frame.TrackTagName, updated!, out updated, out reason);
    }

    public bool TryDuplicateFrame(int ordinal, out UnitAnimationEditorDocument? updated, out string? reason)
    {
        updated = null;
        if (!TryFrame(ordinal, out var site, out reason) || !CanChangeChildren(site!.ParentIndex, out reason)) return false;
        var source = Text[site.StartOffset..site.EndOffset];
        if (!source.EndsWith('\n') && !source.EndsWith('\r')) source += NewLine(Text);
        return TryCandidate(Text.Insert(site.EndOffset, source), out updated, out reason) &&
            FinishCaseLengthEdit(site.ParentIndex, site.Frame.TrackTagName, updated!, out updated, out reason);
    }

    public bool TryMoveFrame(int ordinal, int delta, out UnitAnimationEditorDocument? updated, out string? reason)
    {
        updated = null;
        if (!TryFrame(ordinal, out var site, out reason)) return false;
        if (delta is not (-1 or 1)) { reason = "Move one frame earlier or later."; return false; }
        var siblings = _sites.Where(candidate => candidate.ParentIndex == site!.ParentIndex &&
            candidate.Frame.TrackTagName == site.Frame.TrackTagName).ToArray();
        var index = Array.IndexOf(siblings, site);
        if (index + delta < 0 || index + delta >= siblings.Length) { reason = "There is no other frame in that direction on this branch and track."; return false; }
        var other = siblings[index + delta];
        if (!other.Frame.CanEdit) { reason = other.Frame.Reason; return false; }
        if (!CanChangeChildren(site!.ParentIndex, out reason)) return false;
        var first = site.StartOffset < other.StartOffset ? site : other;
        var second = ReferenceEquals(first, site) ? other : site;
        var candidate = Text[..first.StartOffset] + Text[second.StartOffset..second.EndOffset] +
            Text[first.EndOffset..second.StartOffset] + Text[first.StartOffset..first.EndOffset] + Text[second.EndOffset..];
        return TryCandidate(candidate, out updated, out reason);
    }

    private bool TrySetValue(WmlEditableBlock block, int sourceStart, string key, string value,
        out UnitAnimationEditorDocument? updated, out string? reason, bool generalSetting = false,
        string? validationKey = null)
    {
        updated = null;
        if (!TryPlanValueEdit(block, sourceStart, key, value, out var edit, out reason, generalSetting, validationKey)) return false;
        if (edit is null) { updated = this; return true; }
        return TryCandidate(Text[..edit.Start] + edit.Value + Text[edit.End..], out updated, out reason);
    }

    private sealed record ValueEdit(int Start, int End, string Value);

    private bool TryPlanValueEdit(WmlEditableBlock block, int sourceStart, string key, string value,
        out ValueEdit? edit, out string? reason, bool generalSetting = false, string? validationKey = null)
    {
        edit = null;
        reason = null;
        var raw = block.ToRawText();
        if (HasCombinedField(raw, key, directOnly: validationKey is not null))
        { reason = "A combined assignment owns this field; use RAW editing to preserve its companion values."; return false; }
        var state = WmlFieldSafetyAnalyzer.AnalyzeLiteralTopLevelField(block, key);
        // A new explicit event criterion goes at the end of this literal block,
        // after any macro which may also have supplied the same attribute.
        var appendedCriterion = generalSetting && state.Kind == WmlFieldSafetyKind.UnsafeTopLevelCodeReadOnly &&
            WmlTopLevelFieldAnalyzer.Analyze(block, key).Kind == WmlTopLevelFieldKind.None;
        if (!appendedCriterion && state.Kind is not (WmlFieldSafetyKind.PlainEditable or WmlFieldSafetyKind.MissingEditable))
        { reason = state.Reason ?? "This value is supplied by code or repeated assignments; preserve it through RAW editing."; return false; }
        block.Known.TryGetValue(key, out var entry);
        if (entry is not null && (!TryDecode(entry.Value, out _) || entry.Value.IndexOfAny(['\r', '\n']) >= 0))
        { reason = "This value is computed or multiline; use RAW editing."; return false; }
        string encoded;
        if (!(generalSetting ? UnitAnimationGeneralSettings.TryEncode(key, value, entry?.Value, out encoded, out reason)
            : TryEncode(validationKey ?? key, value, entry?.Value, out encoded, out reason))) return false;
        if (entry is not null && encoded == entry.Value || entry is null && value.Length == 0)
            return true;

        var targetLine = entry?.LineIndex ?? block.ClosingTagLineIndex;
        var start = LineStart(Text, sourceStart);
        for (var i = 0; i < targetLine; i++) start = LineEnd(Text, start, includeNewline: true);
        if (targetLine < 0 || start >= Text.Length) { reason = "The captured frame line is unavailable."; return false; }
        if (entry is not null)
        {
            var end = LineEnd(Text, start, includeNewline: false);
            if (value.Length == 0)
            {
                var lineEnd = LineEnd(Text, start, includeNewline: true);
                var comment = entry.InlineCommentSuffix.TrimStart();
                edit = new(start, lineEnd, comment.Length == 0 ? string.Empty : entry.LeadingWhitespace + comment + Text[end..lineEnd]);
                return true;
            }
            var replacement = entry.LeadingWhitespace + entry.Key + entry.PreEqualsWhitespace + "=" + entry.PostEqualsWhitespace + encoded + entry.InlineCommentSuffix;
            edit = new(start, end, replacement);
            return true;
        }
        var insertion = block.DefaultNewKeyIndent + key + "=" + encoded + NewLine(Text);
        edit = new(start, start, insertion);
        return true;
    }

    private static bool HasCombinedField(string block, string key, bool directOnly = false)
    {
        if (!block.Contains(',')) return false;
        var analysis = WmlEditorAnalysis.Build(block);
        return analysis.Tokens.Any(token =>
        {
            if (token.Kind != WmlEditorTokenKind.AttributeName) return false;
            var name = block.Substring(token.StartOffset, token.Length);
            if (!name.Contains(',') || !name.Split(',').Select(part => part.Trim()).Contains(key, StringComparer.Ordinal)) return false;
            return !directOnly || !analysis.TagOccurrences.Skip(1).Any(tag => !tag.IsClosing && tag.MatchingTagIndex is { } end &&
                tag.StartOffset < token.StartOffset && analysis.TagOccurrences[end].StartOffset > token.StartOffset);
        });
    }

    private static bool TryEncode(string key, string input, string? previous, out string encoded, out string? reason)
    {
        encoded = input;
        reason = null;
        if (input.Length > MaximumValueCharacters || input.Any(char.IsControl) || input.IndexOfAny(['{', '}', '$']) >= 0)
        { reason = "Use one bounded literal value without newlines, macros or variables."; return false; }
        if (input.Length == 0) return true;
        if (TryDecode(previous, out var prior) && (input == prior || input == previous)) { encoded = previous!; return true; }
        var value = input;
        if (input.StartsWith('"'))
        {
            if (!TryDecode(input, out value)) { reason = "Use a complete quoted literal or plain field text."; return false; }
        }
        if (key == "blend_color")
        {
            if (!UnitAnimationPreviewAppearance.TryParseBlendColor(value, out _))
            { reason = "Enter a blend color as red,green,blue with each channel from 0 to 255."; return false; }
            encoded = value;
            return true;
        }
        if (TextKeys.Contains(key))
        {
            if (key == "image_mod" && !value.StartsWith('~'))
            { reason = "Begin image modifiers with ~, for example ~SCALE(68,38)."; return false; }
            if (ImageKeys.Contains(key) && !ValidateImageSequence(value, out reason)) return false;
            try { encoded = WccWmlPlainTextCodec.EncodePlainText(value, false); }
            catch (ArgumentException exception) { reason = exception.Message; return false; }
            return true;
        }
        if (key == "duration" || key.EndsWith("start_time", StringComparison.Ordinal) || key is "begin" or "end")
        {
            if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) ||
                number is < -600000 or > 600000 || key == "duration" && number <= 0)
            { reason = key == "duration" ? "Frame duration must be a positive whole number up to 600000 ms." : "Use a whole-number time between -600000 and 600000 ms."; return false; }
            encoded = number.ToString(CultureInfo.InvariantCulture);
            return true;
        }
        if (key is "auto_hflip" or "auto_vflip" or "primary")
        {
            if (value is not ("yes" or "no" or "true" or "false")) { reason = "Use yes or no."; return false; }
            encoded = value;
            return true;
        }
        if (key == "layer" && !UnitAnimationPreviewTimelineBuilder.IsDrawingLayerExpression(value))
        { reason = "Use whole drawing layers from 0 to 100, for example 39 or 39~61:200."; return false; }
        if (!UnitAnimationPreviewProgressiveNumber.TryParse(value, out _))
        { reason = "Use a number or an AnimationWML progressive value such as 0~20:200."; return false; }
        encoded = value;
        return true;
    }

    private static bool ValidateImageSequence(string value, out string? reason)
    {
        reason = null;
        var depth = 0;
        foreach (var character in value)
        {
            if (character == '[') depth++;
            if (character == ']' && --depth < 0) { reason = "The image sequence has an unmatched square bracket."; return false; }
        }
        if (depth != 0) { reason = "The image sequence has an unmatched square bracket."; return false; }
        long expanded = 0;
        foreach (Match match in Regex.Matches(value, @"(?<from>[+-]?\d+)~(?<to>[+-]?\d+)|\*(?<count>\d+)", RegexOptions.CultureInvariant))
        {
            if (match.Groups["count"].Success)
            {
                if (!long.TryParse(match.Groups["count"].Value, out var count) || count <= 0 || count > MaximumSequenceFrames)
                { reason = "The image sequence exceeds the bounded preview frame count."; return false; }
                expanded += count;
            }
            else
            {
                if (!int.TryParse(match.Groups["from"].Value, out var from) || !int.TryParse(match.Groups["to"].Value, out var to))
                { reason = "The image sequence range is not a supported integer range."; return false; }
                expanded += Math.Abs((long)to - from) + 1;
            }
            if (expanded > MaximumSequenceFrames) { reason = "The image sequence exceeds the bounded preview frame count."; return false; }
        }
        var issues = new List<UnitAnimationPreviewFidelityIssue>();
        IReadOnlyList<UnitAnimationImageSequenceEntry> sequence;
        try { sequence = UnitAnimationImageSequenceParser.Parse(value, issues); }
        catch (Exception exception) when (exception is ArgumentException or OverflowException)
        { reason = "The image sequence contains an unsupported numeric expansion."; return false; }
        if (sequence.Count > MaximumSequenceFrames || issues.Any(issue => issue.Kind == UnitAnimationPreviewFidelityKind.Unresolved))
        { reason = issues.FirstOrDefault()?.Message ?? "The image sequence exceeds the bounded preview frame count."; return false; }
        return true;
    }

    private bool CanChangeChildren(int parentIndex, out string? reason)
    {
        reason = null;
        var parent = _analysis.TagOccurrences[parentIndex];
        var closing = _analysis.TagOccurrences[parent.MatchingTagIndex!.Value];
        if (_analysis.Tokens.Any(token => token.StartOffset > parent.StartOffset && token.StartOffset < closing.StartOffset &&
            token.Kind is WmlEditorTokenKind.Directive or WmlEditorTokenKind.MacroInvocation or WmlEditorTokenKind.RawCode))
        { reason = "This branch contains source code or macros. Keep its frame order through RAW editing until a source mapping is available."; return false; }
        return true;
    }

    private bool TryFrame(int ordinal, [NotNullWhen(true)] out FrameSite? site, out string? reason)
    {
        site = null;
        reason = Reason;
        if (!CanEdit) return false;
        if (ordinal < 0 || ordinal >= _sites.Count) { reason = "The selected frame no longer belongs to this draft."; return false; }
        site = _sites[ordinal];
        reason = site.Frame.Reason;
        return site.Frame.CanEdit;
    }

    private bool TryCandidate(string candidate, out UnitAnimationEditorDocument? updated, out string? reason)
    {
        updated = Create(candidate);
        if (!updated.CanEdit) { reason = updated.Reason; updated = null; return false; }
        reason = null;
        return true;
    }

    private (WmlEditableBlock Block, int SourceStart) RootBlock(string key)
    {
        var opening = _analysis.TagOccurrences[_rootIndex];
        var closing = _analysis.TagOccurrences[opening.MatchingTagIndex!.Value];
        var start = LineStart(Text, opening.StartOffset);
        var end = LineEnd(Text, closing.StartOffset + closing.Length, includeNewline: false);
        return (WmlEditableBlockParser.Parse(new(TagName, Text[start..end]),
            new HashSet<string>([key], StringComparer.Ordinal)), start);
    }
    private static bool TryDecode(string? raw, out string value) => WccWmlPlainTextCodec.TryReadLiteral(raw, out value, out var translated) && !translated;
    private static bool IsFrameTag(string name) => name == "frame" || name.EndsWith("_frame", StringComparison.Ordinal);
    private static bool TryTrackKey(string name, out string key)
    {
        key = string.Empty;
        if (!IsFrameTag(name) || name.Length > 64 || name.Any(character => !char.IsAsciiLetterOrDigit(character) && character != '_') ||
            !char.IsAsciiLetter(name[0])) return false;
        key = name == "frame" ? "start_time" : name[..^5] + "start_time";
        return true;
    }
    private static string NewLine(string text) => text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
    private static int LineStart(string text, int offset)
    {
        while (offset > 0 && text[offset - 1] is not ('\r' or '\n')) offset--;
        return offset;
    }
    private static int LineEnd(string text, int offset, bool includeNewline)
    {
        while (offset < text.Length && text[offset] is not ('\r' or '\n')) offset++;
        if (includeNewline)
        {
            if (offset < text.Length && text[offset] == '\r') offset++;
            if (offset < text.Length && text[offset] == '\n') offset++;
        }
        return offset;
    }
    private static bool IsOnlyTagOnLine(string text, WmlEditorTagOccurrence tag)
    {
        var prefix = text.AsSpan(LineStart(text, tag.StartOffset), tag.StartOffset - LineStart(text, tag.StartOffset));
        var suffix = text.AsSpan(tag.StartOffset + tag.Length, LineEnd(text, tag.StartOffset + tag.Length, false) - tag.StartOffset - tag.Length).TrimStart();
        return prefix.Trim().IsEmpty && (suffix.IsEmpty || suffix[0] == '#');
    }
    private static string IndentAt(string text, int offset) => text[LineStart(text, offset)..offset];
    private static bool OnlyCommentsOrWhitespace(string text, WmlEditorAnalysis analysis, int start, int end)
    {
        var cursor = start;
        foreach (var token in analysis.Tokens.Where(token => token.Kind == WmlEditorTokenKind.Comment &&
                     token.StartOffset >= start && token.StartOffset < end))
        {
            if (!text.AsSpan(cursor, token.StartOffset - cursor).Trim().IsEmpty) return false;
            cursor = Math.Min(end, token.StartOffset + token.Length);
        }
        return text.AsSpan(cursor, end - cursor).Trim().IsEmpty;
    }
    private static List<int> LineOffsets(string text)
    {
        var result = new List<int> { 0 };
        for (var index = 0; index < text.Length; index++)
        {
            if (text[index] == '\r') { if (index + 1 < text.Length && text[index + 1] == '\n') index++; result.Add(index + 1); }
            else if (text[index] == '\n') result.Add(index + 1);
        }
        return result;
    }
    private static int LineNumberAt(string text, int offset) => LineOffsets(text).TakeWhile(start => start <= offset).Count() - 1;
}

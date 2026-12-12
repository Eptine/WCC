using System.Globalization;
using System.Text;
using Wcc.Core.Wml;

namespace Wcc.Core.Units;

public sealed partial class UnitAnimationEditorDocument
{
    public bool TryReorderTimelineFrames(IReadOnlyList<int> order, out UnitAnimationEditorDocument? updated, out string? reason)
    {
        updated = null;
        reason = "Frames must belong to one writable WML particle and conditional branch.";
        if (order.Count == 0 || !TryFrame(order[0], out var first, out reason)) return false;
        var slots = _sites.Where(site => site.ParentIndex == first.ParentIndex && site.Frame.TrackTagName == first.Frame.TrackTagName).ToArray();
        if (order.Count != slots.Length || !slots.Select(site => site.Frame.Ordinal).ToHashSet().SetEquals(order) ||
            slots.Any(site => !site.Frame.CanEdit))
        { reason = "Choose a single complete sequence of writable frames from the same WML track and branch."; return false; }
        if (TrackGroups.FirstOrDefault(group => group.Track.Tag == first.Frame.TrackTagName) is { Track.CanEditClock: false })
        { reason = "Multiple sources or additional WML share the track marker."; return false; }
        var changed = slots.Where((site, i) => site.Frame.Ordinal != order[i]).ToArray();
        if (changed.Length == 0) { updated = this; reason = null; return true; }
        // Stationary text between slots stays byte-for-byte in place. A standalone call or conditional
        // inside the crossed interval may insert another frame of the same particle.
        var left = changed[0].StartOffset;
        var right = changed[^1].EndOffset;
        var owned = _sites.Where(site => site.StartOffset >= left && site.EndOffset <= right).ToArray();
        // A nested frame would carry its own physical ordinal along when its enclosing slot moves.
        // Its owner is opaque to the timeline and cannot participate in the selection remap.
        if (owned.Any(child => !child.Frame.CanEdit &&
            changed.Any(slot => child.StartOffset > slot.StartOffset && child.EndOffset <= slot.EndOffset)))
        { reason = "A moving frame contains another frame owner. Edit that nested WML in RAW."; return false; }
        if (_analysis.Tokens.Any(token => token.StartOffset >= left && token.StartOffset < right &&
            token.Kind is WmlEditorTokenKind.Directive or WmlEditorTokenKind.MacroInvocation or WmlEditorTokenKind.RawCode &&
            !owned.Any(site => token.StartOffset >= site.StartOffset && token.StartOffset < site.EndOffset)) ||
            owned.Any(site => site.Frame.TrackTagName == first.Frame.TrackTagName && site.ParentIndex != first.ParentIndex))
        { reason = "This insertion crosses a conditional frame or generated WML boundary."; return false; }
        var text = new StringBuilder(Text.Length);
        var cursor = 0;
        for (var i = 0; i < slots.Length; i++)
        {
            var slot = slots[i];
            var source = _sites[order[i]];
            text.Append(Text, cursor, slot.StartOffset - cursor).Append(Text, source.StartOffset, source.EndOffset - source.StartOffset);
            cursor = slot.EndOffset;
        }
        text.Append(Text, cursor, Text.Length - cursor);
        return TryCandidate(text.ToString(), out updated, out reason);
    }

    public bool TryReorderTimelineOccurrences(int frame, string component, IReadOnlyList<int> order,
        out UnitAnimationEditorDocument? updated, out string? reason)
    {
        updated = null;
        if (!TryOccurrences(frame, component, 0, out var occurrences, out reason)) return false;
        if (order.Count != occurrences.Length || !Enumerable.Range(0, occurrences.Length).ToHashSet().SetEquals(order) ||
            occurrences.Any(item => !item.CanEdit))
        { reason = "Only literal, editable occurrences of this frame component can be reordered."; return false; }
        if (order.Select((item, i) => item == i).All(same => same)) { updated = this; return true; }
        return TrySetFrameValue(frame, component, EncodeOccurrences(order.Select(index => occurrences[index])), out updated, out reason);
    }

    public bool CanShiftCaseClock(int frame)
    {
        if (!TryFrame(frame, out var site, out _) || site.ParentIndex == _rootIndex ||
            !TryTrackKey(site.Frame.TrackTagName, out var key)) return false;
        var children = DirectChildren(_rootIndex).ToArray();
        var arm = Array.IndexOf(children, site.ParentIndex);
        if (arm < 0) return false;
        var first = arm;
        while (first > 0 && _analysis.TagOccurrences[children[first]].Name == "else") first--;
        if (_analysis.TagOccurrences[children[first]].Name != "if") return false;
        var last = first;
        while (last + 1 < children.Length && _analysis.TagOccurrences[children[last + 1]].Name == "else") last++;
        var siblings = children[first..(last + 1)].ToHashSet();
        return TrackFields.Where(f => f.Key == key).All(f => !f.Combined && (f.Parent == _rootIndex || siblings.Contains(f.Parent))) &&
            ReadPresentationLiteral(site.ParentIndex, key, "start_time") is not null;
    }

    public bool TrySetTimelineClock(int frame, int start, bool expandedOwnerChecked,
        out UnitAnimationEditorDocument? updated, out string? reason)
    {
        updated = null;
        if (!TryFrame(frame, out var site, out reason)) return false;
        if (start is < -600000 or > 600000)
        { reason = "Track start time must be between -600000 and 600000 ms."; return false; }
        var tag = site.Frame.TrackTagName;
        if (site.ParentIndex != _rootIndex)
        {
            if (CanShiftCaseClock(frame)) return TrySetFrameTrackStartTime(frame, start, out updated, out reason);
            reason = "This case's clock also depends on another condition.";
            return false;
        }
        var marker = TrackGroups.FirstOrDefault(group => group.Track.Tag == tag);
        if (marker is not null)
        {
            if (!marker.Track.CanEditClock) { reason = marker.Track.Reason; return false; }
            return TryCandidate(Text[..marker.ClockValue] + start.ToString(CultureInfo.InvariantCulture) +
                Text[(marker.ClockValue + marker.ClockLength)..], out updated, out reason);
        }
        if (TrySetFrameTrackStartTime(frame, start, out updated, out reason)) return true;
        if (!expandedOwnerChecked || site.ParentIndex != _rootIndex || !TryTrackKey(tag, out var key) ||
            TrackFields.Any(field => field.Key == key)) return false;
        // The active macro expansion supplied no frame or parameter of this particle. An explicit
        // clock at the end of its literal owner is unambiguous even when other particles use calls.
        var (block, offset) = RootBlock(key);
        return TrySetValue(block, offset, key, start.ToString(CultureInfo.InvariantCulture), out updated, out reason, generalSetting: true);
    }
}

using System.Text;
using Wcc.Core.Wml;

namespace Wcc.Core.Units;

/// <summary>One terminal base's display shape and literal values. Owns no source, projected owner or editor.</summary>
public sealed class WccUnitBaseDisplayCache
{
    private Shape? _previous;
    internal WccUnitTypeEffectiveNode? Bind(WmlStaticScalarOwner current, CancellationToken token)
    {
        var shape = Volatile.Read(ref _previous);
        return shape is not null && Matches(shape, current, token) ? new(current, shape) : null;
    }

    internal void Remember(WmlStaticScalarOwner owner, CancellationToken token)
    {
        var budget = 512 * 1024;
        var shape = Capture(owner, 0, ref budget, token);
        if (shape is not null) Volatile.Write(ref _previous, shape);
    }

    internal sealed record Shape(string Tag, KeyValuePair<string, string?>[] Fields, Shape[] Children)
    {
        internal int NodeCount { get; } = 1 + Children.Sum(child => child.NodeCount);
        internal void Append(StringBuilder text, int depth)
        {
            text.Append(' ', depth * 4).Append('[').Append(Tag).AppendLine("]");
            foreach (var (key, value) in Fields)
                if (value is not null) text.Append(' ', (depth + 1) * 4).Append(key).Append('=').AppendLine(value);
            foreach (var child in Children) child.Append(text, depth + 1);
            text.Append(' ', depth * 4).Append("[/").Append(Tag).AppendLine("]");
        }
    }

    private static Shape? Capture(WmlStaticScalarOwner owner, int depth, ref int budget, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        budget -= 120 + owner.TagName.Length * 2 + owner.DirectChildren.Count * 8;
        if (budget < 0 || depth > 128 || !owner.StructureKnown || owner.HasUnresolvedDirectContents) return null;
        if (owner.Fields.Count > budget / 32) return null;
        var fields = new KeyValuePair<string, string?>[owner.Fields.Count];
        var index = 0;
        foreach (var field in owner.Fields.Values)
        {
            budget -= 32 + 2 * (field.Key.Length + (field.ValueText?.Length ?? 0));
            if (budget < 0 || !field.IsKnown) return null;
            fields[index++] = new(field.Key, field.ValueText);
        }
        Array.Sort(fields, (left, right) => StringComparer.Ordinal.Compare(left.Key, right.Key));
        var children = new Shape[owner.DirectChildren.Count];
        for (var i = 0; i < children.Length; i++)
        {
            var child = Capture(owner.DirectChildren[i], depth + 1, ref budget, token);
            if (child is null) return null;
            children[i] = child;
        }
        return new(owner.TagName, fields, children);
    }

    private static bool Matches(Shape shape, WmlStaticScalarOwner current, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (shape.Tag != current.TagName || !current.StructureKnown || current.HasUnresolvedDirectContents ||
            shape.Fields.Length != current.Fields.Count || shape.Children.Length != current.DirectChildren.Count) return false;
        foreach (var (key, value) in shape.Fields)
            if (!current.Fields.TryGetValue(key, out var field) || !field.IsKnown || field.ValueText != value) return false;
        for (var i = 0; i < shape.Children.Length; i++)
            if (!Matches(shape.Children[i], current.DirectChildren[i], token)) return false;
        return true;
    }
}

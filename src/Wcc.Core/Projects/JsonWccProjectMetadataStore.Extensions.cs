using System.Text.Json;
using System.Text.Json.Nodes;

namespace Wcc.Core.Projects;

public sealed partial class JsonWccProjectMetadataStore
{
    // Project opens can reconcile Library identities. Preserve the author's
    // other JSON, including extensions on bindings that have moved in the list.
    private static byte[] PreserveProjectExtensions(byte[] original, WccProjectMetadata before, WccProjectMetadata after)
    {
        var root = ParseMetadataObject(original);
        var oldFields = JsonSerializer.SerializeToNode(before, JsonOptions)!.AsObject();
        var newFields = JsonSerializer.SerializeToNode(after, JsonOptions)!.AsObject();
        const string bindings = "entityBindings";
        if (root[bindings] is JsonArray rawBindings && !JsonNode.DeepEquals(oldFields[bindings], newFields[bindings]))
        {
            var originalSlots = before.EntityBindings.Select((binding, index) => (Key: BindingSlot(binding), index))
                .GroupBy(item => item.Key).ToDictionary(group => group.Key, group => group.Select(item => item.index).ToList());
            var updated = new JsonArray();
            for (var index = 0; index < after.EntityBindings.Count; index++)
            {
                var next = newFields[bindings]![index]!;
                if (originalSlots.TryGetValue(BindingSlot(after.EntityBindings[index]), out var previous) && previous.Count > 0)
                {
                    var match = previous.FindIndex(i => JsonNode.DeepEquals(oldFields[bindings]![i], next));
                    if (match < 0 && previous.Count > 1)
                        throw new InvalidDataException("A saved Library binding has more than one matching owner and selection.");
                    var i = previous[Math.Max(0, match)];
                    previous.RemoveAt(Math.Max(0, match));
                    var entry = rawBindings[i]!.DeepClone().AsObject();
                    ApplyChangedMembers(entry, oldFields[bindings]![i]!.AsObject(), next.AsObject());
                    updated.Add(entry);
                }
                else updated.Add(next.DeepClone());
            }
            root[bindings] = updated;
            oldFields.Remove(bindings);
            newFields.Remove(bindings);
        }
        ApplyChangedMembers(root, oldFields, newFields);
        return JsonSerializer.SerializeToUtf8Bytes(root, JsonOptions);

        static (string, string, string?, int, string, int, string) BindingSlot(WccProjectEntityBinding row) =>
            (row.OwnerRelativeSourcePath, row.OwnerEntityType.Value, row.OwnerExportSymbol, row.OwnerEntityOrdinal,
                row.FieldPath, row.SelectionOrder, row.EmittedValue);
    }

    private static void ApplyChangedMembers(JsonObject source, JsonObject before, JsonObject after)
    {
        foreach (var member in before)
            if (!after.ContainsKey(member.Key)) source.Remove(member.Key);
        foreach (var member in after)
        {
            var previous = before[member.Key];
            if (JsonNode.DeepEquals(previous, member.Value)) continue;
            if (previous is JsonObject oldFields && member.Value is JsonObject newFields &&
                source[member.Key] is JsonObject original)
                ApplyChangedMembers(original, oldFields, newFields);
            else source[member.Key] = member.Value?.DeepClone();
        }
    }
}

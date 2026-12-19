namespace Wcc.Core.Scenarios;

public static partial class WccCampaignLocalPresetCatalog
{
    // Bind from the whole captured package so declaration order and storage-file order
    // have no influence on which Item or Event a chapter can use.
    private static IReadOnlyList<WccCampaignLocalPresetEntry> BindItemDefinitions(List<WccCampaignLocalPresetEntry> entries, CampaignExternalItemSources? external = null)
    {
        var byName = entries.ToLookup(entry => entry.Name, StringComparer.Ordinal);
        var duplicateIds = entries.GroupBy(entry => entry.Id).Where(group => group.Count() > 1).Select(group => group.Key).ToHashSet();
        var bound = new Dictionary<WccCampaignLocalPresetEntry, WccCampaignLocalPresetEntry>();
        foreach (var entry in entries) Resolve(entry);
        return Array.AsReadOnly(entries.Select(entry => bound.GetValueOrDefault(entry, entry)).ToArray());

        WccCampaignLocalPresetEntry[] Candidates(string name, WccCampaignLocalPresetEntry owner) =>
            byName[name].Where(candidate => candidate.Scope.IsPackage || candidate.Scope == owner.Scope).ToArray();

        void Resolve(WccCampaignLocalPresetEntry entry)
        {
            // Each Item has at most one base. Resolve that chain from the oldest base
            // outwards; Event and Unit bindings were already captured in the first passes.
            var pending = new Stack<WccCampaignLocalPresetEntry>();
            var visiting = new HashSet<WccCampaignLocalPresetEntry>();
            while (entry.IsSupported && entry.Payload?.Item is { } item && item.ReferenceNames.Any() && !bound.ContainsKey(entry))
            {
                if (!visiting.Add(entry))
                {
                    bound[entry] = entry.Refused("This Item preset has a circular base reference.");
                    break;
                }
                pending.Push(entry);
                if (item.BaseItemName is not { } name || Candidates(name, entry) is not [var parent] ||
                    parent.Role != WccCampaignLocalPresetRole.Item) break;
                entry = parent;
            }
            while (pending.TryPop(out var owner))
            {
                if (bound.ContainsKey(owner)) continue;
                var item = owner.Payload!.Item!;
                var references = item.ReferenceNames.Distinct(StringComparer.Ordinal).SelectMany(name => Candidates(name, owner))
                    .Select(candidate => duplicateIds.Contains(candidate.Id) ? candidate.Refused("Duplicate preset identity.") :
                        bound.GetValueOrDefault(candidate, candidate)).ToArray();
                try { bound[owner] = owner.WithItem(item.BindReferences(references, external)); }
                catch (ArgumentException issue) { bound[owner] = owner.Refused(issue.Message); }
            }
        }
    }
}

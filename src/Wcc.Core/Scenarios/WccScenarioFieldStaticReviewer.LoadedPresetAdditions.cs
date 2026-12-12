using System.Globalization;
using Wcc.Core.Wml;

namespace Wcc.Core.Scenarios;

internal static partial class WccScenarioFieldStaticReviewer
{
    private static IReadOnlyList<WmlStaticScalarOwner>? ReadLoadedPresetAddition(WccProjectComposedFile file,
        WccProjectAuthorizedRegion region, WmlStaticSourceRange tag, WmlStaticEvaluationResult evaluation,
        WccScenarioFieldBatchCandidate? menuCandidate, CancellationToken token, WccSourceSaveDiagnosticCollector? diagnostics)
    {
        if (evaluation.SourceContext is not { } context || WccScenarioEventSourcePlanner.HasUnsafeControls(region.After.Text))
            return null;
        var sides = region.SideTopology;
        var leaders = region.LeaderAddition;
        if ((sides is null) == (leaders is null)) return null;
        var entries = sides is null ? leaders!.Leaders.Select(row => row.Preset).ToArray()
            : sides.Additions.Select(row => row.Preset).ToArray();
        var change = menuCandidate is null ? new WccScenarioFieldSourceChange(file.Candidate)
            : new WccScenarioFieldSourceChange([file.Candidate, menuCandidate]);
        var definitions = new Dictionary<string, WmlStaticSourceRange>(StringComparer.Ordinal);
        var conditional = leaders?.Leaders.Any(row => row.DifficultyValues.Count != 0) == true;
        foreach (var entry in entries.OfType<WccCampaignLocalPresetEntry>().Distinct())
        {
            token.ThrowIfCancellationRequested();
            if (entry is not { IsSupported: true, Payload: { } payload } ||
                payload.Role != (sides is null ? WccCampaignLocalPresetRole.Leader : WccCampaignLocalPresetRole.Side) ||
                LoadedPresetBindingAt(entry, change, tag, evaluation) is not { } binding) return null;
            if (definitions.TryGetValue(entry.Name, out var previous) && !SameRange(previous, binding.Definition))
                return null;
            definitions[entry.Name] = binding.Definition;
            conditional |= payload.DifficultyValues.Count != 0 || payload.Leaders.Any(row => row.DifficultyValues.Count != 0);
        }
        if (conditional && !evaluation.InitialSymbolsUntouched) return null;
        diagnostics?.Add(WccSourceSaveCount.PresetInsertionEvaluations);
        var expanded = WmlStaticEvaluator.EvaluateFragment(region.After, definitions.Values.ToArray(), context, token);
        if (!expanded.IsComplete || expanded.Includes.Count != 0 ||
            expanded.Invocations.Count != entries.Count(entry => entry is not null)) return null;
        var projection = WmlStaticScalarProjection.Create(expanded, token);
        var owners = projection.Owners.Where(owner => owner.Parent is null).ToArray();
        if (projection.Diagnostics.Count != 0 || owners.Length != entries.Length) return null;
        var kind = sides is null ? "leader" : "side";
        for (var index = 0; index < owners.Length; index++)
        {
            var owner = owners[index];
            if (owner.TagName != kind || owner.IsAmended || owner.HasUnresolvedContributions ||
                owner.OpeningOrigin is not { } open || owner.ClosingOrigin is not { } close ||
                open.Text != "[" + kind + "]" || close.Text != "[/" + kind + "]" ||
                owner.OpeningExpansionStack.Count != 0 || owner.ClosingExpansionStack.Count != 0 ||
                !InsideProposedScalar(open, region.After) || !InsideProposedScalar(close, region.After)) return null;
            Dictionary<string, string> local;
            if (sides is null)
                local = leaders!.Leaders[index].ValuesIn(context).ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
            else
            {
                local = new(StringComparer.Ordinal)
                {
                    ["side"] = (sides.Snapshot.Entries.Count + index + 1).ToString(CultureInfo.InvariantCulture)
                };
                if (sides.Additions[index].SaveIdOverride is { } saveId) local.Add("save_id", saveId);
            }
            if (entries[index] is { } preset)
            {
                try { ValidateAppliedPresetOwner(owner, preset, local, context, region.After, expanded, change); }
                catch (InvalidOperationException) { return null; }
            }
            else
            {
                if (owner.DirectChildren.Count != 0 || owner.Fields.Count != local.Count) return null;
                foreach (var (key, requested) in local)
                    if (!WccScenarioFieldValueCodec.TryGetDefinition(kind, key, out var field) ||
                        owner.Fields.GetValueOrDefault(key) is not { IsKnown: true, Contributions: [var written] } value ||
                        !WccScenarioFieldValueCodec.Equivalent(field, value.ValueText, requested) ||
                        written is not { ValueMappingIsExact: true, ValueOrigins: [var origin], ExpansionStack.Count: 0 } ||
                        !InsideProposedScalar(origin, region.After) || origin.Text != WccScenarioFieldValueCodec.EncodeLiteral(field, requested))
                        return null;
            }
        }
        return owners;
    }

    private static WccScenarioFieldSourceChange.PresetBinding? LoadedPresetBindingAt(WccCampaignLocalPresetEntry entry,
        WccScenarioFieldSourceChange change, WmlStaticSourceRange tag, WmlStaticEvaluationResult evaluation)
    {
        var binding = PreservedLoadedPresetBinding(entry, change);
        if (binding is null) return null;
        var original = new WmlStaticSourceRange(entry.DefinitionRange.Source,
            entry.DefinitionRange.StartOffset + entry.DefinitionRange.Length - binding.Definition.Length, binding.Definition.Length);
        return evaluation.HasActiveDefinitionAt(tag, entry.Name, original) ? binding : null;
    }

    private static WccScenarioFieldSourceChange.PresetBinding? PreservedLoadedPresetBinding(WccCampaignLocalPresetEntry entry,
        WccScenarioFieldSourceChange change)
    {
        if (change.MapRange(entry.DefinitionRange) is not { } mapped || mapped.Text != entry.DefinitionRange.Text ||
            mapped.Source != entry.DefinitionRange.Source &&
                entry.Definition.TextDomain != WmlTextDomainCapture.BeforeOffset(mapped.Source.Text, mapped.StartOffset) ||
            WccScenarioEventSourcePlanner.HasUnsafeControls(entry.BodyRange.Text)) return null;
        return BindProposedPreset(entry, change);
    }
}

using Wcc.Core.Library;
using Wcc.Core.Wml;
using Wcc.Core.Projects;

namespace Wcc.Core.Units;

public static partial class WccUnitTypeUpdatePlanner
{
    /// <summary>Plans a physical edit to an already opened project unit. New reusable
    /// dependencies require the dependency planner and its separate transfer receipts.</summary>
    public static WccUnitTypeUpdateEdit? TryPlanLoadedSource(WmlStaticSource original, WmlStaticSource candidate,
        WccStaticSourceCaptureResult loaded, WmlEvaluationContext context, string domain,
        WccEffectiveAbilitySpecialRegistry? registry = null, IReadOnlyList<WccProjectEntityBinding>? selections = null,
        WccLibrarySnapshot? snapshot = null, Action<string>? explainDependencyReview = null,
        IReadOnlyList<WmlEvaluationContext>? declaredContexts = null, CancellationToken cancellationToken = default,
        IReadOnlyList<UnitConditionalEditReceipt>? conditionalEdits = null)
    {
        // An explicit Save of the already saved text is also the editor's
        // existing "repair missing Library dependencies" operation.
        if (original.Text == candidate.Text) return Defer("The unit text is unchanged. Save is checking for missing reusable definitions.");
        if (loaded.EntrySource is not { } entry || !original.IsAuthored || !candidate.IsAuthored || !SamePath(original.Path, candidate.Path))
            return Defer("The loaded selection does not identify one authored unit source.");
        var root = Path.GetDirectoryName(entry.Path)!;
        if (!Inside(root, original.Path) || loaded.Sources.Count(source => SameSource(source, original)) != 1)
            return Defer("The original unit file did not match a unique source in the loaded campaign.");
        var (before,after) = ReadUpdateDeclarations(original,candidate,conditionalEdits);
        if (before.Id != after.Id || original.Text[..before.Range.StartOffset] != candidate.Text[..after.Range.StartOffset] ||
            original.Text[(before.Range.StartOffset + before.Range.Length)..] != candidate.Text[(after.Range.StartOffset + after.Range.Length)..])
            return Defer("The edit changes the unit identity or text outside its declaration.");

        var originalInputs = new AuthoredUnitInputs(before.Range.Text);
        var candidateInputs = new AuthoredUnitInputs(after.Range.Text);
        var calls = candidateInputs.Calls.Select(use => use.Call).ToArray();
        if (snapshot is null && (loaded.CaptureSnapshot?.TryGetTarget(out snapshot) != true || snapshot is null))
            return Defer("The loaded provider catalog is unavailable.");
        var providers = new LoadedUnitProviders(loaded, snapshot, before.Range, after.Id, registry, selections);
        var scoped = new List<UnitMacroScopeCheck>();
        var registrations = new List<UnitRegistrationCheck>();
        if (providers.FindManagedProvider(calls, candidateInputs.Links) is { } managed)
            return Defer($"WCC Library definition '{managed}' may need to be copied or repaired.");
        foreach (var (use, reordered) in ChangedCalls(originalInputs, candidateInputs))
        {
            if (reordered) return Defer($"Reordered macro '{use.Call.Name}' needs its binding checked at its new position.");
            if (use.Application is not null && providers.HasSelectedCoreMacro(use.Call, use.Application)) continue;
            if (use.Application is null || declaredContexts is not { Count: > 0 } ||
                providers.SelectScopedMacro(use, after.Range, cancellationToken) is not { } check)
                return Defer($"New use of macro '{use.Call.Name}' needs its provider, arguments or location checked in context.");
            scoped.Add(check);
        }
        foreach (var link in AddedOccurrences(originalInputs.Links, candidateInputs.Links, link => link))
        {
            if (link is { Tag: "unit_type", Key: "advances_to" } &&
                WmlUnitReferenceProjection.TryLiteral(link.Value, out var value))
            {
                if (value == "null") continue;
                var ids = value.Split(',').Select(id => id.Trim()).ToArray();
                if (declaredContexts is { Count: > 0 } && ids.All(WmlUnitReferenceProjection.IsStaticName))
                {
                    foreach (var id in ids)
                    {
                        if (providers.SelectRegistration(id, after.Range) is not { } registration)
                            return Defer($"Advancement target '{id}' needs its registered provider checked.");
                        registrations.Add(registration);
                    }
                    continue;
                }
            }
            if (!(link is { Tag: "unit_type", Key: "abilities_list" } or { Tag: "attack", Key: "specials_list" }) ||
                !providers.HasSelectedCoreRegistryEntry(link.Key, link.Value))
                return Defer($"New [{link.Tag}] reference {link.Key}='{link.Value}' needs its provider checked in context.");
        }
        if (!originalInputs.BaseContributions.SequenceEqual(candidateInputs.BaseContributions))
            return Defer("The order, contents or conditions of a potential base unit changed. Checking registered inheritance across difficulties.");
        var resources = ChangedResourceTargets(originalInputs, candidateInputs);
        if (resources.Count != 0)
        {
            if (loaded.IncludeResolver is not IWmlStaticResourceResolver resolver) return Defer("The loaded resource search paths are unavailable.");
            if (CheckChangedUnitResources(resources, candidate, resolver, ["core"], CancellationToken.None) is { } reason)
                return Defer(reason + " Checking the campaign's active binary paths.");
        }
        var fields = ChangedUnitFields(before, after);
        var needsContexts = scoped.Count != 0 || registrations.Count != 0 || after.HasPreprocessor;
        if (needsContexts && declaredContexts is not { Count: > 0 })
            return Defer("This unit needs its active source checked across the declared difficulties.");
        if (needsContexts && CheckUnitReferenceScopes(loaded, after.Range, declaredContexts!, scoped, registrations, fields,
                after.HasPreprocessor, cancellationToken) is { } problem)
            return Defer(problem);
        return new(original, candidate, before.Range, after.Range, after.Id, root, domain, context,
            loaded, loaded, [], [], [], [], []) { LoadedSnapshot = snapshot, ConditionalEdits = conditionalEdits?.ToArray() ?? [],
            ReferenceScopeContexts = needsContexts ? declaredContexts!.Select(item => item.SemanticKey).ToArray() : [] };

        WccUnitTypeUpdateEdit? Defer(string reason)
        {
            explainDependencyReview?.Invoke(reason);
            return null;
        }
    }

}

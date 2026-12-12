using Wcc.Core.Campaigns;
using Wcc.Core.References;
using Wcc.Core.Wml;

namespace Wcc.Core.Library;

/// <summary>
/// The first coherent existing package context. It uses the actual captured entry
/// and ordinary campaign catalog; indexed era packages can explicitly request
/// their MULTIPLAYER definition pass. This grants no gameplay or write authority.
/// </summary>
public sealed class WccCapturedPackageContextPlan
{
    private WccCapturedPackageContextPlan(WmlStaticEvaluationRequest request, string notice)
    {
        Request = request;
        Notice = notice;
    }

    public WmlStaticEvaluationRequest Request { get; }
    public string Notice { get; }
    public bool AuthorizesPersistence => false;

    public static WccCapturedPackageContextPlan? TryCreate(WccStaticSourceCaptureResult capture,
        string? targetCompatibility = null, bool indexedEraPackage = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(capture);
        cancellationToken.ThrowIfCancellationRequested();
        if (!capture.IsCaptureComplete || capture.EntrySource is not { IsAuthored: true } ||
            !WmlStaticSingleplayerEnvironment.TryCreate(capture.CoreVersion, out var environment)) return null;
        var catalog = WccCampaignEntryCatalog.Project(capture, cancellationToken: cancellationToken);
        if (!catalog.Menu.IsComplete) return null;
        var entry = catalog.Entries.FirstOrDefault(candidate => candidate.IsContextComplete && candidate.Plan?.Contexts.Count > 0);
        WmlEvaluationContext context;
        string notice;
        if (entry?.Plan is { } plan)
        {
            var first = plan.Contexts[0];
            context = new(first.CampaignDefine, first.DifficultyDefine, first.DefinedSymbols,
                targetCompatibility ?? first.TargetCompatibility);
            notice = "Package references were inspected in " + (entry.CampaignId ?? entry.Name) + " (" + context.DisplayName +
                "). Unit selectors show the chosen source branches.";
        }
        else
        {
            // Package kind is explicit host evidence. Merely seeing a MULTIPLAYER
            // token, a unit file or a failed campaign menu never activates an era.
            if (!indexedEraPackage || catalog.Entries.Count != 0) return null;
            context = new(additionalDefines: ["MULTIPLAYER"], targetCompatibility: targetCompatibility);
            notice = "Package references were inspected in this era's MULTIPLAYER context. Unit selectors show the chosen source branches.";
        }
        var request = CreateRequest(capture, environment!, catalog, context);
        return new(request, notice);
    }

    private static WmlStaticEvaluationRequest CreateRequest(WccStaticSourceCaptureResult capture,
        WmlStaticSingleplayerEnvironment environment, WccCampaignEntryCatalogProjection catalog, WmlEvaluationContext context)
    {
        var undefined = catalog.Entries.SelectMany(candidate => candidate.Plan?.Difficulties.Select(difficulty => difficulty.Define) ?? [])
            .Concat(catalog.Entries.Select(candidate => candidate.Plan?.CampaignDefine).OfType<string>())
            .Concat(["EDITOR", "MULTIPLAYER"]).Where(symbol => !context.DefinedSymbols.Contains(symbol))
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        return new(capture.EntrySource!, context,
            new[] { environment.DefinitionsSource }.Concat(capture.PreludeSources).Concat(capture.CoreUnitPreludeSources).ToArray(),
            undefined, true, capture.IncludeResolver, WmlStaticEvaluationLimits.Campaign);
    }

    public sealed class UnitResources
    {
        private readonly WccCapturedImageResourceContext.VerifiedMounts _mounts;
        internal UnitResources(WccCapturedImageResourceContext.VerifiedMounts mounts, WmlStaticEvaluationRequest request, string campaign)
        {
            _mounts = mounts;
            Context = request.Context;
            UndefinedSymbols = Array.AsReadOnly(request.KnownUndefinedSymbols!.ToArray());
            Notice = $"Images and sounds use {campaign} ({Context.DisplayName}), where the package registers this unit.";
        }
        public WmlEvaluationContext Context { get; }
        public IReadOnlyList<string> UndefinedSymbols { get; }
        public string Notice { get; }
        public WccCapturedImageResourceContext? Rebind(WccStaticSourceCaptureResult capture) => _mounts.Rebind(capture);
    }

    /// <summary>For an explicitly opened inspection unit, prefer a campaign's first declared
    /// difficulty, then try the remaining declared contexts for this exact unit. Omitted interiors contribute
    /// no effective field or editing authority. Only the detached resource routes survive.</summary>
    public static UnitResources? FindInspectionUnitResources(WccStaticSourceCaptureResult capture,
        WmlStaticSourceRange physical, string? targetCompatibility, CancellationToken cancellationToken)
    {
        if (!capture.IsCaptureComplete || !capture.HasCompleteCoreUnitPrelude || !capture.Sources.Contains(physical.Source) ||
            physical.StartOffset < 0 || physical.Length <= 0 || physical.StartOffset > physical.Source.Text.Length - physical.Length ||
            !WccUnitPreviewContextObservation.IsExactPhysicalUnit(physical) ||
            !WmlStaticSingleplayerEnvironment.TryCreate(capture.CoreVersion, out var environment)) return null;
        var catalog = WccCampaignEntryCatalog.Project(capture, cancellationToken: cancellationToken);
        if (!catalog.Menu.IsComplete) return null;
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var end = physical.StartOffset + physical.Length;
        var entries = catalog.Entries.Where(entry => entry.IsContextComplete && entry.Plan?.Contexts.Count > 0).ToArray();
        var candidates = entries.Select(entry => (Entry: entry, Context: entry.Plan!.Contexts[0]))
            .Concat(entries.SelectMany(entry => entry.Plan!.Contexts.Skip(1).Select(context => (Entry: entry, Context: context))));
        foreach (var (entry, declared) in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var context = new WmlEvaluationContext(declared.CampaignDefine, declared.DifficultyDefine, declared.DefinedSymbols,
                targetCompatibility ?? declared.TargetCompatibility);
            if (!visited.Add(context.SemanticKey)) continue;
            var request = CreateRequest(capture, environment!, catalog, context);
            var inspection = new WmlStaticEvaluator().InspectScenarios(request, cancellationToken);
            if (!inspection.IsComplete) continue;
            var matches = inspection.Projection.Owners.Where(owner => owner.TagName == "unit_type" &&
                owner.Parent is { TagName: "units", Parent: null } &&
                owner.OpeningOrigin is { } open && owner.ClosingOrigin is { } close &&
                ReferenceEquals(open.Source, physical.Source) && ReferenceEquals(close.Source, physical.Source) &&
                open.StartOffset >= physical.StartOffset && close.StartOffset + close.Length <= end).Take(2).ToArray();
            if (matches is not [{ IsAmended: false }]) continue;
            var resources = WccCapturedImageResourceContext.Create(capture, inspection);
            return WccCapturedImageResourceContext.VerifiedMounts.FromContext(resources) is { } mounts
                ? new(mounts, request, entry.CampaignId ?? entry.Name) : null;
        }
        return null;
    }
}

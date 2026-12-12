using System;
using System.Collections.Generic;
using System.Linq;
using Wcc.App.ViewModels.Wcc;
using Wcc.Core.Scenarios;

namespace Wcc.App.ViewModels;

public partial class ScenarioWindowViewModel
{
    private readonly object _initialUnitRowsRequestGate = new();
    private long _initialUnitRowsRequestVersion;
    private InitialUnitRowsCurrency? _initialUnitRowsCurrency;
    private bool _initialUnitRowsPublicationComplete;

    // Persistent display currency contains scalars only, never an evaluation,
    // projection, source document, preset host, or previous input-ticket graph.
    private readonly record struct InitialUnitRowsCurrency(long Host, long Projection, int ExactPreview,
        long Units, long Sides, long Leaders, long Inline, string Context,
        int SyncDepth, int Deferral, bool Flushing, bool ChangingDifficulty, bool Recovery,
        bool CanCaptureSource, bool HasCurrentProjection, bool HasScenario, bool HasTopology,
        bool HasPlan, bool HasSource, int DraftCount, string? Problem,
        bool HasMap, bool SelectingCoordinates, bool MapErrors, int MapWidth, int MapHeight)
    {
        public bool Writable => SyncDepth == 0 && Deferral == 0 && !Flushing && !ChangingDifficulty && !Recovery &&
            CanCaptureSource && HasCurrentProjection && HasScenario && HasTopology && HasPlan && Problem is null && DraftCount < 256;
    }

    // This ticket exists only within the synchronous owning refresh pass. Its
    // references are already-owned immutable row inputs; it is never persisted.
    private sealed record InitialUnitRowsInputs(InitialUnitRowsCurrency Currency,
        IReadOnlyList<WccScenarioUnitInstanceSnapshot> Snapshots, IReadOnlyList<PendingInitialUnit> Drafts,
        IReadOnlyList<CatalogPickerOptionVm> Catalog, IReadOnlyDictionary<string, CatalogPickerOptionVm> UnitTypes,
        CampaignWindowViewModel? PresetHost, IReadOnlyList<WccCampaignLocalPresetEntry> Presets,
        InitialUnitRowsBindingInputs Binding);

    private sealed record InitialUnitRowsBindingInputs(object Host, object? Plan, object? Snapshot, object? Root,
        object? Scenario, object? Owner, object? Topology, object? Asset, object? InitialBinding,
        object? MacroVisibility, object? Preview, string? SourceText);

    private InitialUnitRowsBindingInputs CaptureInitialUnitRowsBindingInputs() => new(_sourceHostSession,
        _sourceEvaluationPlan, _macroLibrarySnapshot, _staticRootRevisionSelection, SelectedScenario?.Document,
        _staticScenarioOwner, _staticScenarioTopologyProjection, _currentScenarioAsset, _initialUnitBinding,
        _macroVisibleRevisionIds, MapPreview, _pristineLoadedSourceText);

    private bool IsCurrentInitialUnitRowsBindingInputs(InitialUnitRowsBindingInputs input) =>
        ReferenceEquals(input.Host, _sourceHostSession) && ReferenceEquals(input.Plan, _sourceEvaluationPlan) &&
        ReferenceEquals(input.Snapshot, _macroLibrarySnapshot) && Equals(input.Root, _staticRootRevisionSelection) &&
        ReferenceEquals(input.Scenario, SelectedScenario?.Document) && ReferenceEquals(input.Owner, _staticScenarioOwner) &&
        ReferenceEquals(input.Topology, _staticScenarioTopologyProjection) && ReferenceEquals(input.Asset, _currentScenarioAsset) &&
        ReferenceEquals(input.InitialBinding, _initialUnitBinding) && ReferenceEquals(input.MacroVisibility, _macroVisibleRevisionIds) &&
        ReferenceEquals(input.Preview, MapPreview) && ReferenceEquals(input.SourceText, _pristineLoadedSourceText);

    private InitialUnitRowsCurrency CaptureInitialUnitRowsCurrency()
    {
        var current = HasCurrentStaticScalarProjection;
        var map = MapPreview;
        return new(_sourceHostGeneration, _staticInitialValuesGeneration, _exactPreviewGeneration,
            _initialUnitDraftVersion, _sideTopologyDraftVersion, _leaderAdditionVersion, _dialogueGraphInlineDraftVersion,
            _evaluationContext.SemanticKey, _uiSyncDepth, _fieldDisplayDeferralDepth, _flushingFieldDisplay,
            _changingWccDifficultyDrafts, _collectedSaveRecoveryPending, CanCaptureWccMusicScheduleSource(),
            current, _staticScenarioOwner is not null, _staticScenarioTopologyProjection is not null,
            _sourceEvaluationPlan is not null, current && _staticScenarioOwner is not null &&
                _staticScenarioTopologyProjection is not null && _pristineLoadedSourceText is not null && SelectedScenario is not null,
            _initialUnitDrafts.Count, InitialUnitBindingProblem(), map is not null, map?.IsCoordinateSelectionActive == true,
            map?.Map.HasErrors == true, map?.Map.PlayableWidth ?? 0, map?.Map.PlayableHeight ?? 0);
    }

    private InitialUnitRowsInputs? CaptureInitialUnitRowInputs()
    {
        var currency = CaptureInitialUnitRowsCurrency();
        var binding = CaptureInitialUnitRowsBindingInputs();
        var drafts = _initialUnitDrafts; var catalog = _unitCatalogOptions; var host = _campaignPresetHost;
        var presets = host?.AvailableCampaignPresets(WccCampaignLocalPresetRole.Unit) ?? [];
        var snapshots = CaptureInitialUnitSnapshots();
        var unitTypes = InitialUnitTypeOptions().ToDictionary(option => option.ValueId, StringComparer.Ordinal);
        var input = new InitialUnitRowsInputs(currency, snapshots, drafts, catalog, unitTypes, host, presets, binding);
        return IsCurrentInitialUnitRowInputs(input) ? input : null;
    }

    private bool IsCurrentInitialUnitRowInputs(InitialUnitRowsInputs input) =>
        input.Currency == CaptureInitialUnitRowsCurrency() && IsCurrentInitialUnitRowsBindingInputs(input.Binding) &&
        ReferenceEquals(input.Drafts, _initialUnitDrafts) &&
        ReferenceEquals(input.Catalog, _unitCatalogOptions) && ReferenceEquals(input.PresetHost, _campaignPresetHost) &&
        (!input.Currency.HasSource || ReferenceEquals(input.Snapshots, _initialUnitSnapshotCache?.Snapshots)) &&
        SameInitialUnitPresets(input.Presets, _campaignPresetHost?.AvailableCampaignPresets(WccCampaignLocalPresetRole.Unit) ?? []);

    private static bool SameInitialUnitRows(IReadOnlyList<WccInitialUnitRowVm> left, IReadOnlyList<WccInitialUnitRowVm> right) =>
        left.Count == right.Count && left.Zip(right).All(pair =>
            pair.First.Identity == pair.Second.Identity && ReferenceEquals(pair.First.Snapshot, pair.Second.Snapshot) &&
            ReferenceEquals(pair.First.Entry, pair.Second.Entry) && ReferenceEquals(pair.First.Spec, pair.Second.Spec) &&
            ReferenceEquals(pair.First.UnitTypeOption, pair.Second.UnitTypeOption) && pair.First.Removed == pair.Second.Removed &&
            pair.First.CanEdit == pair.Second.CanEdit && pair.First.CanRemove == pair.Second.CanRemove &&
            pair.First.CanFocus == pair.Second.CanFocus && pair.First.Problem == pair.Second.Problem);
}

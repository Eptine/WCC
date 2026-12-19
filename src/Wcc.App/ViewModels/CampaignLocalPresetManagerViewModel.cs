using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Wcc.App.ViewModels.Wcc;
using Wcc.Core.Presets;
using Wcc.Core.Scenarios;

namespace Wcc.App.ViewModels;

public sealed class CampaignLocalPresetManagerViewModel : ViewModelBase, IDisposable
{
    private readonly CampaignWindowViewModel? _host;
    private CampaignWindowViewModel Campaign => _host ?? throw new InvalidOperationException("This window selects an item for placement.");
    private readonly WccCampaignLocalPresetRole? _restrictedRole;
    private static readonly CampaignPresetCategory[] AllCategories =
    [
        new("All", "All types", "all"), new("Side / Leader", "Side / Leader", "sideLeader"),
        new("Unit", "Unit", "unit"), new("Event", "Event", "event"), new("Item", "Item", "item"),
        new("Terrain", "Terrain", "terrain", false), new("WML", "WML", "rawCode")
    ];
    private IReadOnlyList<CampaignLocalPresetRow> _allRows = [];
    private IReadOnlyList<CampaignLocalPresetRow> _importedItems = [];
    private CampaignWindowViewModel.CampaignItemBrowseSource? _browseSource;
    private CancellationTokenSource? _discovery;
    private bool _discoverOnRefresh;
    private bool _disposed;
    private string? _search;
    private string _roleFilter = "All types";
    private string _scopeFilter = "All scopes";
    private CampaignLocalPresetRow? _selected;
    public CampaignLocalPresetManagerViewModel(CampaignWindowViewModel campaign, WccCampaignLocalPresetRole? restrictedRole = null)
    {
        _host = campaign;
        _restrictedRole = restrictedRole;
        Categories = restrictedRole is { } role
            ? [AllCategories.SingleOrDefault(category => category.Filter == role.ToString())
                ?? new(role.ToString(), role.ToString(), role.ToString().ToLowerInvariant())] : AllCategories;
        _roleFilter = Categories[0].Filter;
        campaign.CampaignFieldDraftsChanged += CampaignChanged;
        campaign.PropertyChanged += CampaignPropertyChanged;
        Refresh();
    }
    private CampaignLocalPresetManagerViewModel(IReadOnlyList<MapItemPlacementOption> options, ScenarioMapItemArtwork? artwork,
        MapItemPlacementOption? selected)
    {
        _restrictedRole = WccCampaignLocalPresetRole.Item;
        Categories = [AllCategories.Single(category => category.Filter == "Item")];
        _roleFilter = "Item";
        ScopeFilters = new[] { "All scopes" }.Concat(options.Select(option => option.Package).Distinct().Order(StringComparer.OrdinalIgnoreCase)
            .Select(package => "Package · " + package)).ToArray();
        _allRows = options.Select(option =>
        {
            var preset = option.Preset;
            var image = string.IsNullOrEmpty(preset.Image) ? preset.Halo : preset.Image;
            var kind = preset.Kind == ItemMacroPresetKind.WithEvent ? "Item + event" : "Decoration";
            var parameters = preset.Parameters.Where((_, index) => index != preset.XArgument && index != preset.YArgument).ToArray();
            var description = parameters.Length == 0 ? "" : "Placement arguments · " + string.Join(", ", parameters);
            return new CampaignLocalPresetRow(option.Id.Value, preset.Name, "Item", "", description, "", null, false)
            {
                Placement = option, DisplayName = string.IsNullOrWhiteSpace(option.DisplayName) ? preset.Name : option.DisplayName,
                ScopeLabel = option.Package, Detail = CampaignLocalPresetRow.Join(CampaignLocalPresetRow.FileName(image), kind),
                SearchTerms = CampaignLocalPresetRow.Join(preset.Image, preset.Halo, string.Join(" ", preset.Parameters)),
                PickerArtwork = artwork is null ? null : new() { ValueId = preset.Name, DisplayName = preset.Name,
                    ItemArtworkPreview = token => Task.Run(() => artwork.LoadThumbnail(preset.Image, preset.Halo, token), token) }
            };
        }).OrderBy(row => row.DisplayName, StringComparer.OrdinalIgnoreCase).ToArray();
        ApplyFilters();
        if (selected is not null && Rows.FirstOrDefault(row => row.Id == selected.Id.Value) is { } current) SelectedRow = current;
    }
    internal static CampaignLocalPresetManagerViewModel ForPlacement(IReadOnlyList<MapItemPlacementOption> options,
        ScenarioMapItemArtwork? artwork, MapItemPlacementOption? selected = null) => new(options, artwork, selected);
    public bool IsPlacement => _host is null;
    public string Title => IsPlacement ? "Choose item preset" : "Preset Manager";
    public string CloseLabel => IsPlacement ? "Cancel" : "Close";
    public ObservableCollection<CampaignLocalPresetRow> Rows { get; } = [];
    public IReadOnlyList<CampaignPresetCategory> Categories { get; }
    public CampaignPresetCategory? Category
    {
        get => Categories.FirstOrDefault(category => category.Filter == RoleFilter);
        set { if (value is { Enabled: true } && Categories.Contains(value)) RoleFilter = value.Filter; }
    }
    public string[] ScopeFilters { get; } = ["All scopes", "Whole package", "This campaign", "Campaign source"];
    public string RoleFilter
    {
        get => _roleFilter;
        set
        {
            if (_restrictedRole is { } restricted && value != restricted.ToString() ||
                !(value is "Side" or "Leader" || Categories.Any(category => category.Enabled && category.Filter == value)) ||
                !SetField(ref _roleFilter, value)) return;
            OnPropertyChanged(nameof(Category));
            OnPropertyChanged(nameof(ShowCategoryIcons));
            OnPropertyChanged(nameof(CanCreate));
            ApplyFilters();
        }
    }
    public bool ShowCategoryIcons => RoleFilter == "All types";
    public bool IsEmpty => Rows.Count == 0;
    public string ScopeFilter { get => _scopeFilter; set { if (ScopeFilters.Contains(value) && SetField(ref _scopeFilter, value)) ApplyFilters(); } }
    public string? SearchText { get => _search; set { if (SetField(ref _search, value)) ApplyFilters(); } }
    public CampaignLocalPresetRow? SelectedRow
    {
        get => _selected;
        set { if (value is not null && !Rows.Contains(value)) return;
            if (SetField(ref _selected, value)) { OnPropertyChanged(nameof(HasSelection)); OnPropertyChanged(nameof(CanRevert)); OnPropertyChanged(nameof(CanViewSource)); OnPropertyChanged(nameof(SourceButtonLabel)); OnPropertyChanged(nameof(CanEditSelectedSource));
                OnPropertyChanged(nameof(CanEdit)); OnPropertyChanged(nameof(CanDelete)); OnPropertyChanged(nameof(DeleteProblem)); } }
    }
    public bool CanCreate => _host?.CanCreateCampaignPreset == true;
    public bool CanMoveMainPresets => _host?.CanMigrateCampaignPresets == true;
    public bool CanRevertMove => _host?.CanRevertCampaignPresetMigration == true;
    public bool ShowStorageActions => CanMoveMainPresets || CanRevertMove;
    public string? MoveProblem => _host?.CampaignPresetMigrationProblem;
    public string Guidance => _host?.CampaignPresetGuidance ?? "";
    public string? CreationProblem => _host?.CampaignPresetCreationProblem;
    public bool CanRevert => SelectedRow?.IsPending == true && !Campaign.IsCampaignFieldSaveBusy;
    public bool HasSelection => SelectedRow is not null;
    public MapItemPlacementOption? ChosenPreset => SelectedRow?.Placement;
    public bool CanViewSource => !IsPlacement && HasSelection;
    public bool CanEdit => SelectedRow?.Entry is { } entry && Campaign.CampaignPresetEditProblem(entry) is null;
    public bool CanDelete => SelectedRow?.Entry is { } entry && Campaign.CampaignPresetDeleteProblem(entry) is null;
    public string? DeleteProblem => SelectedRow?.Entry is { } entry ? Campaign.CampaignPresetDeleteProblem(entry)
        : SelectedRow?.Imported == true ? "This macro is defined in campaign WML."
        : "Save new presets before editing or deleting their shared definitions.";
    public bool CanEditSelectedSource => SelectedRow?.Entry is { } entry &&
        (entry.Role is WccCampaignLocalPresetRole.Item or WccCampaignLocalPresetRole.WML ? CanEdit : Campaign.CanEditCampaignPresetRaw(entry) || Campaign.CanEditCampaignPresetSharedRaw(entry));
    public string SourceButtonLabel => CanEditSelectedSource ? "Edit shared RAW" : "View source";
    public CampaignPresetCreationForm? BeginCreate(WccCampaignLocalPresetRole role) =>
        _restrictedRole is { } required && required != role ? null : _host?.BeginCampaignPresetCreation(role);
    public CampaignPresetCreationWizardViewModel? BeginCreateWizard(WccCampaignLocalPresetRole? preselectedRole = null)
    {
        if (!CanCreate) return null;
        if (_restrictedRole is { } required && preselectedRole is { } requested && required != requested) return null;
        if (preselectedRole is null && Enum.TryParse<WccCampaignLocalPresetRole>(RoleFilter, out var selectedRole))
            preselectedRole = selectedRole;
        var project = Campaign.CurrentProject;
        var entry = Campaign.SelectedCampaignEntry;
        var stamp = Campaign.GetPendingSourceChangeStamp();
        string? CurrentProblem() => ReferenceEquals(project, Campaign.CurrentProject) && ReferenceEquals(entry, Campaign.SelectedCampaignEntry)
            && stamp == Campaign.GetPendingSourceChangeStamp()
                ? CreationProblem : "The campaign changed while choosing a preset type. Reopen Add preset; existing drafts remain.";
        return new(BeginCreate, CurrentProblem, preselectedRole, RoleFilter == "Side / Leader"
            ? [WccCampaignLocalPresetRole.Side, WccCampaignLocalPresetRole.Leader] : null);
    }
    public CampaignPresetCreationForm? BeginEdit() => CanEdit && SelectedRow?.Entry is { } entry ? Campaign.BeginCampaignPresetEdit(entry) : null;
    public void Delete() { if (SelectedRow?.Entry is { } entry) Campaign.StageCampaignPresetDeletion(entry); }
    public CampaignMainRawEditDraft? BeginSelectedRaw() => SelectedRow?.Entry is { Role: not WccCampaignLocalPresetRole.Item } entry
        ? Campaign.BeginCampaignPresetRawEdit(entry) : null;
    public WmlEditorDocumentViewModel? BeginSelectedSharedRaw() => SelectedRow?.Entry is not { } entry ? null
        : entry.Role == WccCampaignLocalPresetRole.Item ? Campaign.BeginManagedItemSourceEdit(entry) : Campaign.BeginCampaignPresetSharedRaw(entry);
    public void MoveMainPresets() => Campaign.StageCampaignPresetMigration();
    public void RevertMove() => Campaign.RevertCampaignPresetMigration();
    public string? ValidateRaw(CampaignMainRawEditDraft draft, string text) => Campaign.ValidateCampaignMainRawEdit(draft, text);
    public bool ApplyRaw(CampaignMainRawEditDraft draft, string text) => Campaign.ApplyCampaignMainRawEdit(draft, text);
    public void Revert() { if (CanRevert && SelectedRow is { } row) Campaign.RevertCampaignPreset(row.Id); }
    private void CampaignChanged(object? sender, EventArgs args) => Refresh();
    private void CampaignPropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(CampaignWindowViewModel.CanCreateCampaignPreset) or
            nameof(CampaignWindowViewModel.CanMigrateCampaignPresets) or nameof(CampaignWindowViewModel.CanRevertCampaignPresetMigration) or
            nameof(CampaignWindowViewModel.IsCampaignUiLoading) or nameof(CampaignWindowViewModel.IsCampaignFieldSaveBusy) or
            nameof(CampaignWindowViewModel.CampaignLocalPresets)) Refresh();
    }
    public void Refresh()
    {
        if (IsPlacement) { ApplyFilters(); return; }
        var entries = Campaign.CampaignLocalPresets.Select(entry =>
        {
            var mutation = Campaign.CampaignPresetMutations.SingleOrDefault(row => row.Target.Id == entry.Id);
            return new CampaignLocalPresetRow(entry.Id, entry.Name, entry.Role.ToString(), entry.SourcePath,
                mutation is null ? entry.Diagnostic ?? "Shared campaign definition. Editing affects every invocation."
                    : mutation.IsDeletion ? "Pending deletion. Global Save checks that no captured caller remains."
                    : "Pending shared edit. Global Save checks all difficulties and callers.",
                mutation is null ? entry.DefinitionRange.Text : mutation.IsDeletion ? "Preset deletion is pending."
                    : WccCampaignLocalPresetStoragePlanner.RenderMutationPreview(mutation, Campaign.CampaignPresetEditingPlan), entry, mutation is not null)
                { ScopeLabel = entry.Scope.DisplayName, IsPackageScope = entry.Scope.IsPackage,
                    IsCurrentCampaignScope = entry.Scope.Targets(Campaign.CampaignPresetEditingPlan) }
                .Describe(mutation?.Replacement ?? entry.Payload, Campaign);
        });
        var pending = Campaign.CampaignPresetDrafts.Select(preset => new CampaignLocalPresetRow(preset.Id, preset.Name, preset.Payload.Role.ToString(),
            Campaign.CampaignPresetDraftStoragePath(preset), "Pending creation. Global Save writes this definition.",
            WccCampaignLocalPresetCatalog.RenderDefinition(preset.Id, preset.Name, preset.Payload, Campaign.CampaignPresetEditingPlan), null, true)
                { ScopeLabel = preset.Scope.DisplayName, IsPackageScope = preset.Scope.IsPackage,
                    IsCurrentCampaignScope = preset.Scope.Targets(Campaign.CampaignPresetEditingPlan) }.Describe(preset.Payload, Campaign));
        var managed = entries.Concat(pending).ToArray();
        var imported = _importedItems.Where(row => !managed.Any(m => m.Entry is { } entry && entry.Name == row.Name &&
            string.Equals(entry.SourcePath, row.Source, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal) &&
            row.DefinitionOffset >= entry.DefinitionRange.StartOffset && row.DefinitionOffset < entry.DefinitionRange.StartOffset + entry.DefinitionRange.Length));
        _allRows = managed.Concat(imported).OrderBy(row => row.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(row => row.Name, StringComparer.Ordinal).ToArray();
        ApplyFilters();
        foreach (var property in new[] { nameof(CanCreate), nameof(CreationProblem), nameof(CanRevert), nameof(SourceButtonLabel), nameof(CanEditSelectedSource),
            nameof(CanMoveMainPresets), nameof(CanRevertMove), nameof(ShowStorageActions), nameof(MoveProblem), nameof(CanEdit), nameof(CanDelete), nameof(DeleteProblem) }) OnPropertyChanged(property);
        if (_discoverOnRefresh) _ = DiscoverItemsAsync();
    }
    private void ApplyFilters()
    {
        var selected = SelectedRow?.Id;
        var query = SearchText?.Trim();
        Rows.Clear();
        foreach (var row in _allRows)
        {
            if (!(RoleFilter == "All types" || RoleFilter == row.Role || RoleFilter == "Side / Leader" && row.Role is ("Side" or "Leader") ||
                  RoleFilter == "WML" && row.IsRawOnly)) continue;
            if (!(ScopeFilter == "All scopes" || ScopeFilter == "Whole package" && row.IsPackageScope ||
                  ScopeFilter == "This campaign" && row.IsCurrentCampaignScope || ScopeFilter == "Campaign source" && row.Imported ||
                  IsPlacement && ScopeFilter == "Package · " + row.ScopeLabel)) continue;
            if (!string.IsNullOrEmpty(query) && !new[] {row.DisplayName, row.Name, row.Role, row.Detail, row.ScopeLabel, row.Source, row.SearchTerms}
                    .Any(text => text.Contains(query, StringComparison.OrdinalIgnoreCase))) continue;
            Rows.Add(row);
        }
        SelectedRow = Rows.FirstOrDefault(row => row.Id == selected) ?? Rows.FirstOrDefault();
        OnPropertyChanged(nameof(IsEmpty));
    }
    public async Task DiscoverItemsAsync()
    {
        if (_disposed || IsPlacement || _restrictedRole is not (null or WccCampaignLocalPresetRole.Item)) return;
        _discoverOnRefresh = true;
        var source = Campaign.CaptureItemBrowseSource();
        if (Equals(_browseSource, source)) return;
        _browseSource = source;
        _discovery?.Cancel();
        _discovery?.Dispose();
        _discovery = new();
        var token = _discovery.Token;
        _importedItems = [];
        Refresh();
        if (source is null) return;
        try
        {
            var items = await Task.Run(() => source.Read(token), token);
            if (token.IsCancellationRequested || !Equals(source, Campaign.CaptureItemBrowseSource())) return;
            _importedItems = items.Select(row => row with { GetPreview = row.ArtworkExpression is null && row.FirstHaloFrame is null
                ? null : Campaign.GetManagerPresetArtwork }).ToArray();
            Refresh();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (IsPlacement)
        {
            foreach (var row in _allRows) row.PickerArtwork?.RetirePreview();
            return;
        }
        _discovery?.Cancel();
        _discovery?.Dispose();
        Campaign.CampaignFieldDraftsChanged -= CampaignChanged;
        Campaign.PropertyChanged -= CampaignPropertyChanged;
    }
}

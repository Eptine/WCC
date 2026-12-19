using System;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Input;
using Avalonia.VisualTree;
using Wcc.Core.Scenarios;
using Wcc.App.ViewModels;
using Wcc.App.ViewModels.Wcc;

namespace Wcc.App.Views.Controls;

/// <summary>Map-only workspace reusable in the scenario page or a coordinate picker host.</summary>
public partial class WccScenarioMapWorkspaceView : UserControl
{
    private ContextMenu? _unitContextMenu;
    private ContextMenu? _itemMenu;
    internal ScenarioHexMapControl ItemPreviewMap => MainMap;
    public static readonly StyledProperty<double> MapViewportHeightProperty =
        AvaloniaProperty.Register<WccScenarioMapWorkspaceView, double>(nameof(MapViewportHeight), 440);
    public double MapViewportHeight { get => GetValue(MapViewportHeightProperty); private set => SetValue(MapViewportHeightProperty, value); }

    public WccScenarioMapWorkspaceView()
    {
        InitializeComponent();
        SizeChanged += (_, args) => MapViewportHeight = Math.Clamp(args.NewSize.Width * 0.4, 340, 660);
        MainMap.CellContextRequested += MapCellContextRequested;
        DataContextChanged += (_, _) => { _unitContextMenu?.Close(); _unitContextMenu = null; _itemMenu?.Close(); _itemMenu = null; };
        DetachedFromVisualTree += (_, _) => { _unitContextMenu?.Close(); _unitContextMenu = null; _itemMenu?.Close(); _itemMenu = null; };
    }

    private void InitialItemSceneClicked(object? sender, RoutedEventArgs args)
    {
        if (DataContext is ScenarioWindowViewModel vm) vm.MapPreview?.ReturnToInitialItems();
    }

    private void ItemCardPressed(object? sender, PointerPressedEventArgs args)
    {
        if (sender is Border { DataContext: ScenarioMapItemRowVm row } card && args.GetCurrentPoint(card).Properties.IsLeftButtonPressed &&
            DataContext is ScenarioWindowViewModel { MapPreview: { } preview } && ReferenceEquals(preview.SelectedItem, row))
            preview.FocusSelectedItem();
    }

    private void ItemCardSelected(object? sender, SelectionChangedEventArgs args)
    {
        if (DataContext is ScenarioWindowViewModel { MapPreview: { } preview } &&
            args.AddedItems.OfType<ScenarioMapItemRowVm>().FirstOrDefault() is { } row &&
            !ReferenceEquals(preview.SelectedItem, row))
            preview.SelectedItem = row;
    }

    private async void EditItemClicked(object? sender, RoutedEventArgs args)
    {
        if (sender is not Control { DataContext: ScenarioMapItemRowVm item } ||
            DataContext is not ScenarioWindowViewModel { MapPreview: { } map } editor ||
            !map.MapItems.Contains(item) || TopLevel.GetTopLevel(this) is not Window owner) return;
        map.SelectedItem = item;
        await editor.OpenMapItemSourceAsync(item, owner);
    }

    private void ToggleItemVisibilityClicked(object? sender, RoutedEventArgs args)
    {
        if (sender is Button { DataContext: ScenarioMapItemRowVm row } &&
            DataContext is ScenarioWindowViewModel { MapPreview: { } preview })
            preview.ToggleItemVisibility(row);
    }

    private async void InspectItemClicked(object? sender, RoutedEventArgs args)
    {
        if (sender is not Control { DataContext: ScenarioMapItemRowVm { CanInspect: true } item } ||
            DataContext is not ScenarioWindowViewModel { MapPreview: { } map } || !map.MapItems.Contains(item) ||
            TopLevel.GetTopLevel(this) is not Window owner) return;
        map.SelectedItem = item;
        var editor = new RawCodeEditorWindow(item.SourceLabel + " · " + item.Title, item.Source,
            isReadOnly: true, descriptionText: item.Entries[0].SourceLabel);
        await editor.ShowDialog(owner);
    }

    private async void RemoveItemClicked(object? sender, RoutedEventArgs args)
    {
        if (sender is not Button { DataContext: ScenarioMapItemRowVm row } ||
            DataContext is not ScenarioWindowViewModel editor || TopLevel.GetTopLevel(this) is not Window owner ||
            editor.BeginMapItemRemoval(row) is not { } draft) return;
        if (draft.Events.Count != 0 || draft.Items.Count > 1)
            await new MapItemRemovalWindow(draft).ShowDialog(owner);
        else
        {
            try { draft.Apply([]); }
            catch (InvalidOperationException failure) { editor.Status = failure.Message; }
        }
    }

    private void ItemEventsClicked(object? sender, RoutedEventArgs args)
    {
        if (sender is not Button { DataContext: ScenarioMapItemRowVm { HasEvents: true } item } button ||
            DataContext is not ScenarioWindowViewModel { MapPreview: { } map } || !map.MapItems.Contains(item) ||
            this.FindAncestorOfType<ScenarioEditorView>() is not { } host) return;
        map.SelectedItem = item;
        _itemMenu?.Close();
        if (item.Events.Count == 1) { host.RevealMapItemEvent(item, item.Events[0]); return; }
        _itemMenu = new ContextMenu { ItemsSource = item.Events.Select(entry => EventChoice(entry)).ToArray() };
        _itemMenu.Open(button);

        MenuItem EventChoice(ScenarioEventProjectionEntry entry)
        {
            var placement = item.Entries[0];
            var role = placement.OwningEventId == entry.Id ? "Places item" :
                placement.ItemInvocationId is not null && placement.ItemInvocationId == entry.ItemInvocationId ? "Preset event" : "Removes item";
            var choice = new MenuItem { Header = role + " · " + entry.DisplayTitle };
            ToolTip.SetTip(choice, entry.EffectDisplay);
            choice.Click += (_, _) => host.RevealMapItemEvent(item, entry);
            return choice;
        }
    }

    private void PossibleLocationsClicked(object? sender, RoutedEventArgs args)
    {
        if (sender is not Button { DataContext: ScenarioMapItemRowVm item } button ||
            DataContext is not ScenarioWindowViewModel { MapPreview: { } map } editor || !map.MapItems.Contains(item)) return;
        map.SelectedItem = item;
        _itemMenu?.Close();
        _itemMenu = new ContextMenu { ItemsSource = item.PossibleLocations.Select(cell =>
        {
            var choice = new MenuItem { Header = $"{cell.LocationId} ({cell.X}, {cell.Y})" };
            choice.Click += (_, _) =>
            {
                if (ReferenceEquals(editor.MapPreview, map) && ReferenceEquals(map.SelectedItem, item))
                    map.RequestFocusCell(cell);
            };
            return choice;
        }).ToArray() };
        _itemMenu.Open(button);
    }

    private void ReloadMapClicked(object? sender, RoutedEventArgs args)
    { if (DataContext is ScenarioWindowViewModel vm) vm.RefreshMapPreview(); }
    private void ConfirmCoordinateClicked(object? sender, RoutedEventArgs args)
    { if (DataContext is ScenarioWindowViewModel vm) vm.MapPreview?.ConfirmCoordinateSelection(); }
    private void CancelCoordinateClicked(object? sender, RoutedEventArgs args)
    { if (DataContext is ScenarioWindowViewModel vm) vm.MapPreview?.CancelCoordinateSelection(); }

    private void MapCellContextRequested(object? sender, ScenarioMapCellContextEventArgs args)
    {
        if (DataContext is not ScenarioWindowViewModel vm || !ReferenceEquals(vm.MapPreview, args.Preview) || args.Preview.IsCoordinateSelectionActive) return;
        args.Preview.SelectContextCell(args.Cell);
        _unitContextMenu?.Close();
        var add = new MenuItem { Name = "AddInitialUnitContextAction", Header = $"Add initial unit here ({args.Cell.X}, {args.Cell.Y})",
            IsEnabled = !args.Cell.IsBorder && vm.CanAddInitialUnits };
        add.Click += async (_, _) =>
        {
            if (!ReferenceEquals(DataContext, vm) || !ReferenceEquals(MainMap.Preview, args.Preview)) return;
            if (vm.BeginInitialUnitAdd(args.Preview, args.Cell) is { } draft) await OpenUnitAsync(vm, draft);
        };
        var draft = vm.BeginMapItemPlacement(args.Preview, args.Cell);
        var place = new MenuItem { Name = "PlaceMapItemContextAction", Header = $"Place item here ({args.Cell.X}, {args.Cell.Y})",
            IsEnabled = draft is not null };
        place.Click += async (_, _) =>
        {
            if (draft is null || !ReferenceEquals(DataContext, vm) || !ReferenceEquals(MainMap.Preview, args.Preview) ||
                TopLevel.GetTopLevel(this) is not Window owner) return;
            await new MapItemPlacementWindow(vm, draft, args.Preview, owner).ShowDialog(owner);
        };
        _unitContextMenu = new ContextMenu { ItemsSource = new[] { add, place } };
        _unitContextMenu.Open(MainMap);
    }
    private async void EditInitialUnitClicked(object? sender, RoutedEventArgs args)
    {
        if (DataContext is ScenarioWindowViewModel vm && sender is Control { DataContext: WccInitialUnitRowVm row } &&
            vm.BeginInitialUnitEdit(row) is { } draft) await OpenUnitAsync(vm, draft);
    }
    private void RemoveInitialUnitClicked(object? sender, RoutedEventArgs args)
    {
        if (DataContext is ScenarioWindowViewModel vm && sender is Control { DataContext: WccInitialUnitRowVm row } &&
            !vm.TryRemoveInitialUnit(row, out var problem)) vm.Status = problem ?? "The initial unit could not be removed in the current context.";
    }
    private void FocusInitialUnitClicked(object? sender, RoutedEventArgs args)
    { if (DataContext is ScenarioWindowViewModel vm && sender is Control { DataContext: WccInitialUnitRowVm row }) vm.FocusInitialUnit(row); }
    private async Task OpenUnitAsync(ScenarioWindowViewModel vm, WccInitialUnitEditDraft draft)
    {
        try
        {
            if (TopLevel.GetTopLevel(this) is not Window owner) return;
            using var model = new UnitPlacementWindowViewModel(draft);

            var window = new UnitPlacementWindow(model);
            await window.ShowDialog(owner);
            if (window.ResultPlacement is { } result && !draft.TryStage(result, out var problem))
                vm.Status = problem ?? "The initial unit changed before it could be queued. Reopen its editor.";
        }
        finally { draft.Cancel(); }
    }
}

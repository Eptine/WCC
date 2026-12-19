using System;
using System.ComponentModel;
using System.Threading.Tasks;
using Wcc.Core.Maps;
using Wcc.Core.Scenarios;

namespace Wcc.App.ViewModels.Wcc;

public delegate Task<ScenarioMapCoordinateSelectionResult> ScenarioMapCoordinatePicker(
    ScenarioMapPreviewVm preview, ScenarioMapCoordinateSelectionRequest request);

/// <summary>A detached, read-only coordinate interaction over an already resolved map.</summary>
public sealed class ScenarioMapCoordinatePickerViewModel : ViewModelBase, IDisposable
{
    private double _zoom = 0.75;
    public ScenarioMapPreviewVm Preview { get; }
    public Task<ScenarioMapCoordinateSelectionResult> Completion { get; }
    public string Purpose { get; }
    public bool CanConfirm => Preview.CanConfirmCoordinateSelection;
    public bool HasFixedSelection => Preview.SelectedCell is not null;
    public string SelectionLabel => Preview.InspectionLabel;
    public double Zoom { get => _zoom; set => SetField(ref _zoom, Math.Clamp(value, 0.25, 2)); }
    public string TileSummary => Preview.InspectedCell is { } cell
        ? $"X: {cell.X}    Y: {cell.Y}\nTerrain: {cell.TerrainCode}" +
          (cell.StartingPosition is { } start ? $"\nStarting position: {start}" : "") +
          (cell.IsBorder ? "\nMap border" : "")
        : "Hover over a map hex to see its coordinates and terrain.";
    public string? Status => Preview.CoordinateSelectionStatus;

    public ScenarioMapCoordinatePickerViewModel(ScenarioMapPreviewVm source,
        ScenarioMapCoordinateSelectionRequest request)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(request);
        Preview = source.CreateCoordinatePickerPreview();
        Purpose = request.Purpose;
        Completion = Preview.BeginCoordinateSelectionAsync(request);
        Preview.PropertyChanged += PreviewChanged;
    }

    public void HoverCell(WesnothMapCell? cell) => Preview.HoverCell(cell);

    public bool Confirm() => Preview.ConfirmCoordinateSelection();
    public void Cancel() => Preview.CancelCoordinateSelection();

    private void PreviewChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(ScenarioMapPreviewVm.InspectedCell))
        {
            OnPropertyChanged(nameof(SelectionLabel));
            OnPropertyChanged(nameof(TileSummary));
        }
        if (args.PropertyName is nameof(ScenarioMapPreviewVm.SelectedCell) or
            nameof(ScenarioMapPreviewVm.CoordinateSelectionCandidateCell) or
            nameof(ScenarioMapPreviewVm.CanConfirmCoordinateSelection) or
            nameof(ScenarioMapPreviewVm.CoordinateSelectionStatus))
            foreach (var property in new[] { nameof(CanConfirm), nameof(HasFixedSelection), nameof(SelectionLabel), nameof(TileSummary), nameof(Status) })
                OnPropertyChanged(property);
    }

    public void Dispose()
    {
        Cancel();
        Preview.PropertyChanged -= PreviewChanged;
    }
}

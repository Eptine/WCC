using Wcc.Core.Scenarios;
using System;
using System.Globalization;
using Wcc.App.ViewModels;
using Wcc.App.ViewModels.Wcc;
using Wcc.Core.Maps;

namespace Wcc.App.Views;

internal static class EventGraphUnitPicker
{
    internal static void Attach(EventNodeGraphWindowViewModel model, EventNodeGraphWindow window,
        Func<Wcc.Core.Scenarios.WccScenarioEventAction, UnitPlacementWindowViewModel?> create, Func<bool> current) =>
        Attach(model, window, create, current, () => null);

    internal static void Attach(EventNodeGraphWindowViewModel model, EventNodeGraphWindow window,
        Func<Wcc.Core.Scenarios.WccScenarioEventAction, UnitPlacementWindowViewModel?> create, Func<bool> current,
        Func<ScenarioMapPreviewVm?> currentMap)
    {
        window.SetSpawnUnitFactory(action =>
        {
            if (!current() || !ReferenceEquals(window.DataContext, model)) return null;
            var unit = create(action);
            if (unit is null) return null;
            if (!unit.CanEdit) { unit.Dispose(); return null; }
            var spawnNode = model.SelectedNode;
            var sourceMap = currentMap();
            var graphCoordinatePicker = model.CoordinatePicker;
            if (sourceMap is { Map: { HasErrors: false, PlayableWidth: > 0, PlayableHeight: > 0 } })
            {
                bool MapCurrent() => current() && ReferenceEquals(currentMap(), sourceMap) &&
                    ReferenceEquals(model.CoordinatePicker, graphCoordinatePicker) &&
                    ReferenceEquals(window.DataContext, model) && ReferenceEquals(model.SelectedNode, spawnNode) && model.SelectedRegion is null;
                unit.CoordinatePicker = async (x, y) =>
                {
                    if (!MapCurrent()) return null;
                    ScenarioMapCoordinate? initial = int.TryParse(x, NumberStyles.None, CultureInfo.InvariantCulture, out var initialX) &&
                        int.TryParse(y, NumberStyles.None, CultureInfo.InvariantCulture, out var initialY) ? new(initialX, initialY) : null;
                    using var coordinate = new ScenarioMapCoordinatePickerViewModel(sourceMap,
                        new("Choose a playable hex for the spawned unit.", initial));
                    var coordinateWindow = new ScenarioMapCoordinatePickerWindow(coordinate);
                    await coordinateWindow.ShowDialog(window);
                    var selected = await coordinate.Completion;
                    if (!selected.IsConfirmed || !MapCurrent()) return null;
                    var point = selected.Selection!.Coordinate;
                    return (point.X, point.Y);
                };
            }
            return unit;
        });
    }
}

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Layout;
using Wcc.App.ViewModels;
using Wcc.App.ViewModels.Wcc;
using Wcc.Core.Units;

namespace Wcc.App.Views.Controls;

public partial class UnitAmlaView
{
    private IReadOnlyList<WccGeneratedAdvancementUnit>? _displayedGeneratedUnits;

    private void UpdateGeneratedUnitButtons()
    {
        var units = _editor?.GeneratedAdvancementUnits;
        if (ReferenceEquals(units, _displayedGeneratedUnits)) return;
        _displayedGeneratedUnits = units;
        GeneratedUnitButtons.Children.Clear();
        GeneratedUnitButtons.IsVisible = units is { Count: > 0 };
        if (units is null) return;
        foreach (var unit in units)
        {
            var open = new Button { Content = $"Inspect advancements on {unit.Id}", HorizontalAlignment = HorizontalAlignment.Left };
            ToolTip.SetTip(open, "The same macro creates this separate unit type and gives it its own advancement choices.");
            open.Click += async (_, _) => await InspectGeneratedUnit(unit, open);
            GeneratedUnitButtons.Children.Add(open);
        }
    }

    private async Task InspectGeneratedUnit(WccGeneratedAdvancementUnit unit, Button button)
    {
        if (_editor is not { } host || TopLevel.GetTopLevel(this) is not Window owner) return;
        button.IsEnabled = false;
        try
        {
            var rows = await Task.Run(unit.ReadAdvancements);
            if (!ReferenceEquals(host, _editor) || !host.GeneratedAdvancementUnits.Contains(unit)) return;
            if (rows.Count == 0) { ShowProblem("No advancement choices could be resolved for " + unit.Id + "."); return; }
            // Separate occurrences may use the same advancement ID.
            var options = rows.Select((row, i) => host.CreateAmlaChoice(i.ToString(CultureInfo.InvariantCulture),
                row.Name == row.Id ? row.Name : $"{row.Name} ({row.Id})", row.Image)).ToArray();
            var picker = new CatalogPickerWindow(new CatalogPickerWindowViewModel(options, null, false,
                $"{unit.Id} · {rows.Count} advancements", "Choose an advancement to inspect."));
            await picker.ShowDialog(owner);
            if (!picker.WasAccepted || !int.TryParse(picker.SelectedCsv, out var index) || index < 0 || index >= rows.Count ||
                !ReferenceEquals(host, _editor) || !host.GeneratedAdvancementUnits.Contains(unit)) return;
            var editor = new AmlaEditorWindow(rows[index].ExpandedCode, true, pickerContext: host) { Title = $"{unit.Id} · {rows[index].Name}" };
            await editor.ShowDialog(owner);
        }
        catch (Exception problem) when (problem is InvalidOperationException or ArgumentException)
        { ShowProblem(problem.Message); }
        finally { button.IsEnabled = true; }
    }
}

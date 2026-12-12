using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using Wcc.Core.Scenarios;
using Wcc.Core.Units;
using Wcc.Core.Wml;

namespace Wcc.App.ViewModels;

public partial class MainWindowViewModel
{
    private UnitTypeDocument? _movementTableDocument;
    private readonly Dictionary<string,IReadOnlyDictionary<string,string>> _movementLocalTables = new(StringComparer.Ordinal);
    private string? _movementExpandedSource;
    private AnimationMacroScope? _movementExpansionScope;
    public string? UnitMovementNotice { get; private set; }

    public IReadOnlyList<UnitMovementRow> GetUnitMovementRows(string tag)
    {
        if (SelectedUnit?.Document is not { } doc || !(UnitMovementTables.Tables.Contains(tag) || tag == "unit_type")) return [];
        if (!ReferenceEquals(doc, _movementTableDocument))
        {
            _movementTableDocument = doc;
            _movementLocalTables.Clear();
            _movementExpandedSource = null;
            _movementExpansionScope = null;
        }
        var type = UnitMovementType ?? "";
        var display = _unitEffectiveDisplay;
        var registry = UnitPresetRegistry;
        var registered = registry?.GetUnitRegistryChildren("movetype").FirstOrDefault(owner => Plain(owner.GetKnownValue("name")) == type);
        // A selected capture is authoritative even when a definition was excluded
        // by preprocessing. An indexed entity or installed file cannot fill that gap.
        var rawPreset = registry is null && type.Length > 0 ? ResolveMovementDefinition(type)?.Block : null;
        UnitMovementNotice = registered is null && rawPreset is null && type.Length > 0
            ? $"The definition of movement type '{type}' is unavailable in this unit’s context." : null;
        var tables = new Dictionary<string,Dictionary<string,UnitMovementRow>>(StringComparer.Ordinal);
        var required = tag switch
        {
            "jamming_costs" => new[] { "movement_costs","vision_costs","jamming_costs" },
            "vision_costs" => ["movement_costs","vision_costs"],
            _ => [tag]
        };
        // Defaults may refer to another table, including an explicit movement/vision cost.
        var hasPatches = registry is not null && (registry.GetUnitRegistryChildren("terrain_defaults").Count != 0 ||
            registry.GetUnitRegistryChildren("resistance_defaults").Count != 0);
        foreach (var table in hasPatches && tag != "unit_type" ? UnitMovementTables.Tables : required)
        {
            var inherited = tables[table] = new(StringComparer.Ordinal);
            if (registered is not null)
            {
                var owner = table == "unit_type" ? registered : registered.DirectChildren.FirstOrDefault(c => c.TagName == table);
                if (owner is not null)
                    foreach (var field in owner.Fields.Values.Where(f => table != "unit_type" || f.Key is "flying" or "flies"))
                        inherited[field.Key] = new(field.Key, Plain(owner.GetKnownValue(field.Key)) ?? "Unresolved", type,false);
            }
            else if (rawPreset is not null)
                foreach (var (key,v) in UnitMovementTables.Read(rawPreset.RawText,"movetype",table))
                    if (table != "unit_type" || key is "flying" or "flies") inherited[key] = new(key,v,type,false);
            if (table == "unit_type") ApplyLegacyFlight(inherited);
        }
        if (hasPatches && tag != "unit_type" && registered is not null) ApplyMovementDefaults(registry!,type,tables);
        Dictionary<string,UnitMovementRow>? previous = null;
        foreach (var table in required)
        {
            var rows = tables[table];
            var unitRows = new Dictionary<string,UnitMovementRow>(StringComparer.Ordinal);
            if (!_movementLocalTables.TryGetValue(table, out var local))
                _movementLocalTables[table] = local = UnitMovementTables.Read(doc.EditableBlock.ToRawText(),"unit_type",table);
            if (display is null)
            {
                var expanded = DetachedMovementSource(doc);
                var unit = expanded is null ? local : UnitMovementTables.Read(expanded,"unit_type",table);
                foreach (var (key,v) in unit)
                {
                    var direct = local.TryGetValue(key,out var physical) && physical == v;
                    unitRows[key] = new(key,v,direct ? "Unit override" : "Unit preset",direct);
                }
            }
            else
            {
                var nodes = table == "unit_type" ? [display.Root] : display.Root.Children.Where(c => c.TagName == table);
                foreach (var node in nodes)
                foreach (var field in node.Fields.Values.Where(f => table != "unit_type" || UnitMovementTables.Settings.Contains(f.Key) || f.Key == "flies"))
                {
                    var value = Plain(node.GetKnownValue(field.Key)) ?? "Unresolved";
                    var direct = !field.IsInherited && local.TryGetValue(field.Key,out var authored) && authored == value;
                    unitRows[field.Key] = new(field.Key,value,
                        field.IsInherited ? "Base unit" : direct ? "Unit override" : "Unit preset",direct);
                }
            }
            foreach (var ((changedTable, key), value) in doc.Unit.MovementOverrides)
            {
                if (changedTable != table) continue;
                if (value is not null) unitRows[key] = new(key, value, "Unit override", true);
                else
                {
                    unitRows.Remove(key);
                    var basis = display?.BaseRoot;
                    if (basis is null) continue;
                    var baseValue = table == "unit_type" ? basis.GetKnownValue(key) :
                        basis.Children.Where(child => child.TagName == table).Select(child => child.GetKnownValue(key))
                            .LastOrDefault(raw => raw is not null);
                    if (baseValue is not null) unitRows[key] = new(key, Plain(baseValue) ?? "Unresolved", "Base unit", false);
                }
            }
            if (table == "unit_type") ApplyLegacyFlight(unitRows);
            foreach (var (key,row) in unitRows) rows[key] = row;
            if (previous is not null)
                foreach (var (key, row) in previous)
                    rows.TryAdd(key,row with { Origin = table == "jamming_costs" ? "Vision cost" : "Movement cost", IsLocal = false });
            previous = rows;
        }
        var values = tables[tag];
        if (tag == "unit_type")
        {
            values.TryAdd("flying",new("flying",registered is null && rawPreset is null && type.Length > 0 ? "Unresolved" : "no","Default",false));
            values.TryAdd("vision",new("vision","-1","Movement points",false));
            values.TryAdd("jamming",new("jamming","0","Default",false));
        }
        return values.Values.OrderBy(r=>r.Key,StringComparer.Ordinal).Select(r=>r with {Meaning=MovementMeaning(tag,r)}).ToArray();
    }

    private static void ApplyLegacyFlight(Dictionary<string,UnitMovementRow> rows)
    {
        if (rows.Remove("flies",out var legacy))
            rows.TryAdd("flying",legacy with { Key = "flying", Origin = legacy.Origin + " (flies)", IsLocal = false });
    }

    private string? DetachedMovementSource(UnitTypeDocument doc)
    {
        var source = doc.EditableBlock.ToRawText();
        if (!source.Contains('{')) return null;
        var scope = GetAnimationMacroScope();
        if (!ReferenceEquals(scope,_movementExpansionScope) || _movementExpandedSource is null)
        {
            // A detached unit can use a movement preset beside an AMLA or animation
            // containing unrelated macros. Expand only the root settings and movement tables.
            var reduced = new StringBuilder(source);
            foreach (var entry in ScenarioContentSourceInventory.Build(source,"unit_type").Reverse())
                if (entry.Kind == ScenarioContentSourceKind.ChildTag && !UnitMovementTables.Tables.Contains(entry.Name))
                    reduced.Remove(entry.StartOffset,entry.EndOffsetExclusive-entry.StartOffset);
            var input = reduced.ToString();
            _movementExpandedSource = input.Contains('{') ? ExpandAnimationEditorSource(input).ExpandedText : input;
            _movementExpansionScope = scope;
        }
        return _movementExpandedSource;
    }

    private string? MovementMeaning(string tag, UnitMovementRow row)
    {
        if (row.Key == "flying" && tag == "unit_type") return row.Value == "yes" || row.Value == "true" ? "Flying" : row.Value == "Unresolved" ? null : "Grounded";
        if (!int.TryParse(row.Value,NumberStyles.Integer,CultureInfo.InvariantCulture,out var number)) return null;
        return tag switch
        {
            "defense" when number < 0 => $"{Math.Max(0,100L + number)}% defense cap",
            "defense" => $"{Math.Max(0,100L - number)}% defense",
            "resistance" => $"{100L - number}% resistance",
            "unit_type" when row.Key == "vision" && number < 0 => (UnitMovement ?? "Movement") + " points",
            "movement_costs" or "vision_costs" or "jamming_costs" when number >= 99 => "Unreachable",
            "movement_costs" or "vision_costs" or "jamming_costs" when number < 1 => "1 point",
            _ => number == 1 ? "1 point" : number + " points"
        };
    }

    private static string? Plain(string? value) => value is null ? null :
        WmlResourceValueTextDecoder.TryDecode(value,out var decoded,out _) ? decoded : value.Trim();

    private static void ApplyMovementDefaults(WccUnitTypeEffectiveDisplay display,string type,
        Dictionary<string,Dictionary<string,UnitMovementRow>> tables)
    {
        foreach (var patch in display.GetUnitRegistryChildren("resistance_defaults"))
            Apply("resistance",Plain(patch.GetKnownValue("id")),patch);
        foreach (var patch in display.GetUnitRegistryChildren("terrain_defaults"))
            foreach (var tag in new[]{"movement_costs","vision_costs","jamming_costs","defense"})
                if ((patch.DirectChildren.FirstOrDefault(c=>c.TagName==tag) ??
                    patch.DirectChildren.FirstOrDefault(c=>c.TagName==tag.Replace("_costs",""))) is { } child)
                    Apply(tag,Plain(patch.GetKnownValue("id")),child);

        void Apply(string table,string? key,WmlStaticScalarOwner patch)
        {
            if (string.IsNullOrEmpty(key)) return;
            var specific = patch.Fields.ContainsKey(type);
            if (!specific && (tables[table].ContainsKey(key) || type == "none" || !patch.Fields.ContainsKey("default"))) return;
            var expr = Plain(patch.GetKnownValue(specific ? type : "default"));
            string value = "Unresolved";
            if (int.TryParse(expr,NumberStyles.Integer,CultureInfo.InvariantCulture,out _)) value=expr!;
            else if (!string.IsNullOrEmpty(expr))
            {
                var reference = expr.Trim().Trim('(',')').Split('.');
                var lookup = reference.Length == 1 ? table : reference[0];
                var field = reference[^1];
                if (reference.Length <= 2 && tables.TryGetValue(lookup,out var source))
                {
                    source.TryGetValue(field,out var row);
                    if (row is null && lookup == "jamming_costs") tables["vision_costs"].TryGetValue(field,out row);
                    if (row is null && lookup is "jamming_costs" or "vision_costs") tables["movement_costs"].TryGetValue(field,out row);
                    if (row is not null) value=row.Value;
                }
            }
            tables[table][key]=new(key,value,"Movement type default",false);
        }
    }

    public bool TrySetUnitMovementValue(string tag,string key,string? value,out string? problem)
    {
        problem = "Select a writable unit.";
        if (!CanEditDocument || SelectedUnit is null || GetCurrentSelectedUnitBlockText() is not { } text) return false;
        if (!UnitMovementTables.TrySet(text,tag,key,value,out var replacement,out problem)) return false;
        if (replacement == text) return true;
        var doc = SelectedUnit.Document;
        var entry = (tag, key);
        // A reset may expose a prior macro assignment or an amendment from a
        // different file. Its fresh evaluated value cannot be inferred from the
        // parent unit. Only the affected source shape takes the structural path.
        if (NeedsFreshUnitSetting(doc, tag, key, resetting: value is null))
        {
            ApplyUnitPresetEdit(text, replacement);
            return true;
        }
        doc.Unit.MovementOverrides[entry] = value?.Trim();
        // The setting can change the selected flight preview, but leaf values do
        // not affect the captured registry, image search paths or editable child spans.
        SignalDocumentChanged(affectsUnitDisplay: false);
        if (tag == "unit_type" && key == "flying") RefreshSelectedAnimationPreview(preservePlayback: true);
        return true;
    }

    private bool NeedsFreshUnitSetting(UnitTypeDocument doc, string tag, string key, bool resetting)
    {
        if (_unitEffectiveDisplay is not { } display) return resetting && doc.EditableBlock.ToRawText().Contains('{');
        var nodes = tag == "unit_type" ? [display.Root] : display.Root.Children.Where(c => c.TagName == tag);
        return nodes.Any(node => node.LocalOwner is { } owner &&
            (owner.Fields.ContainsKey("add_to_" + key) || owner.Fields.ContainsKey("concat_to_" + key) ||
             resetting && (!node.IsStructureKnown || owner.Fields.GetValueOrDefault(key)?.Contributions.Any(contribution =>
                 contribution.ExpansionStack.Count != 0 || contribution.AssignmentOrigin?.Source != display.SelectedOwner.OpeningOrigin?.Source) == true)));
    }
}

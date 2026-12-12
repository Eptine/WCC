using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Wcc.Core.Library;
using Wcc.Core.Macros;
using Wcc.Core.Projects;
using Wcc.Core.Scenarios;
using Wcc.Core.Units;
using Wcc.Core.Wml;

namespace Wcc.App.ViewModels;

public partial class MainWindowViewModel
{
    private UnitTraitSource? _traitSource;
    private UnitTypeDocument? _traitDocument;
    private sealed record TraitInputs(UnitTypeDocument? Document, WccUnitTypeEffectiveDisplay? Display, WccUnitTypeEffectiveDisplay? Registry, string? Race,
        string? Alignment, WccLibrarySnapshot? Snapshot, IReadOnlySet<WccPackageRevisionId>? Visible, string? Installation,
        string? SourcePath, bool Captured);
    private TraitInputs? _traitInputs;
    private IReadOnlyList<UnitTraitRow> _visibleTraitRows = [];
    private (string Path, DateTime Stamp, string? Race, string RawGlobals, string? RawRace)? _looseTraitRegistry;
    public string? UnitAuthoredTraitCount { get; private set; }
    public string? UnitAuthoredIgnoreRaceTraits { get; private set; }
    public string UnitTraitSettingsSummary { get; private set; } = "";

    private static string? TraitValue(string? raw) =>
        WccWmlPlainTextCodec.TryReadLiteral(raw,out var value,out _) ? value : null;

    private (AnimationMacroScope Scope, AnimationDefinitionLookup Lookup) TraitDefinitions()
    {
        var scope = GetAnimationMacroScope();
        return (scope,new(BuildCurrentSourceMacroExpansionDefinitions(),scope.Resolver));
    }

    private static IReadOnlyList<UnitTraitRow> ExpandTrait(string call,AnimationDefinitionLookup lookup,bool includeShared = false)
    {
        if (!WmlMacroInvocationSyntaxScanner.TryParseSingle(call,out var invocation) || invocation is null ||
            lookup.FindDefinitions(invocation.Name).Count != 1) return [];
        var expansion = new WmlMacroExpansionService().Expand(call,fallbackResolver:lookup);
        if (expansion.Issues.Count != 0) return [];
        var pure = UnitTraitSource.ReadPureTraitMacro(expansion.ExpandedText);
        if (pure.Count != 0 || !includeShared) return pure;
        var wrapped = "[unit_type]\n" + expansion.ExpandedText + "\n[/unit_type]";
        return WmlContainerChildBlockScanner.FindDirectChildBlocks(wrapped,"unit_type","trait")
            .Select(b=>UnitTraitSource.Describe(b.RawText,"Shared unit preset") with { SharesMacroOutput=true }).ToArray();
    }

    public IReadOnlyList<UnitTraitRow> UnitTraits
    {
        get
        {
            var inputs=new TraitInputs(SelectedUnit?.Document,_unitEffectiveDisplay,UnitPresetRegistry,UnitRace,UnitAlignment,
                _macroLibrarySnapshot,_macroVisibleRevisionIds,_wesnothInstallPath,_currentSourcePath,_requiresCapturedImageResources);
            if (inputs==_traitInputs) return _visibleTraitRows;
            _traitInputs=inputs;
            _visibleTraitRows=[];
            _traitDocument = inputs.Document;
            UnitTraitSettingsSummary = "";
            UnitAuthoredTraitCount = UnitAuthoredIgnoreRaceTraits = null;
            if (_traitDocument is null) { _traitSource=null; return []; }
            var (_,lookup) = TraitDefinitions();
            var text = _traitDocument.EditableBlock.ToRawText();
            _traitSource = new(text,s => ExpandTrait(s,lookup,true));
            var block = WmlEditableBlockParser.ReadPlaybackValues(new("unit_type",text),new HashSet<string>{"num_traits","ignore_race_traits"});
            UnitAuthoredIgnoreRaceTraits = AuthoredTraitSetting(block,"ignore_race_traits");
            UnitAuthoredTraitCount = AuthoredTraitSetting(block,"num_traits");
            string? Setting(string key,string? local) => local ?? TraitValue(_unitEffectiveDisplay?.Root.GetKnownValue(key));
            bool Yes(string? s) => s is "yes" or "true";
            var ignore = Yes(Setting("ignore_race_traits",UnitAuthoredIgnoreRaceTraits));
            var rows = new List<UnitTraitRow>();
            string? count = null;
            var raceId = UnitRace;
            var neutral = UnitAlignment is null or "" or "neutral";
            var known = false;
            if (inputs.Registry is { } display)
            {
                var races = display.GetUnitRegistryChildren("race");
                var globals = display.GetUnitRegistryChildren("trait");
                var race = races.FirstOrDefault(o=>TraitValue(o.GetKnownValue("id")) == raceId);
                known = race is not null || races.Count > 0 || globals.Count > 0;
                if (race is null || !ignore && !Yes(TraitValue(race.GetKnownValue("ignore_global_traits"))))
                    rows.AddRange(globals.Select(o=>Projected(o,"Global")));
                if (race is not null)
                {
                    count=TraitValue(race.GetKnownValue("num_traits")) ?? "0";
                    if (!ignore) rows.AddRange(race.DirectChildren.Where(c=>c.TagName=="trait")
                        .Select(c=>Projected(c,"Race · "+raceId)).Where(row=>!neutral || row.Id!="fearless"));
                }
            }
            if (!known && !_requiresCapturedImageResources && _macroLibrarySnapshot is null && !string.IsNullOrEmpty(_wesnothInstallPath))
            {
                try
                {
                    var path = Path.Combine(WccCoreInstallPaths.GetCoreDataRoot(_wesnothInstallPath),"units.cfg");
                    if (File.Exists(path))
                    {
                        var stamp = File.GetLastWriteTimeUtc(path);
                        if (_looseTraitRegistry is not { } previous || previous.Path!=path || previous.Stamp!=stamp || previous.Race!=raceId)
                        {
                            var units = WmlTopLevelFileBlockScanner.FindBlocks(File.ReadAllText(path),"units").FirstOrDefault();
                            var raw = units?.RawText ?? "";
                            var race = WmlContainerChildBlockScanner.FindDirectChildBlocks(raw,"units","race").FirstOrDefault(b=>
                                TraitValue(WmlEditableBlockParser.ReadPlaybackValues(b,new HashSet<string>{"id"}).Known.GetValueOrDefault("id")?.Value)==raceId);
                            _looseTraitRegistry=(path,stamp,raceId,raw,race?.RawText);
                        }
                        var registry = _looseTraitRegistry.Value;
                        var r = registry.RawRace is { } rawRace ? WmlEditableBlockParser.ReadPlaybackValues(new("race",rawRace),
                            new HashSet<string>{"ignore_global_traits","num_traits"}) : null;
                        known = registry.RawGlobals.Length>0;
                        if (r is null || !ignore && !Yes(TraitValue(r.Known.GetValueOrDefault("ignore_global_traits")?.Value)))
                            rows.AddRange(new UnitTraitSource(registry.RawGlobals,s=>ExpandTrait(s,lookup),"units").Rows.Select(t=>Inherited(t,"Global")));
                        if (r is not null)
                        {
                            count=TraitValue(r.Known.GetValueOrDefault("num_traits")?.Value) ?? "0";
                            if (!ignore) rows.AddRange(new UnitTraitSource(registry.RawRace!,s=>ExpandTrait(s,lookup),"race").Rows
                                .Where(t=>!neutral || t.Id!="fearless").Select(t=>Inherited(t,"Race · "+raceId)));
                        }
                    }
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { known=false; }
            }
            rows.AddRange(UnitSpecificTraits(_traitSource.Rows,_unitEffectiveDisplay));
            var total = Setting("num_traits",UnitAuthoredTraitCount) ?? count;
            UnitTraitSettingsSummary = $"Trait count: {total ?? (known ? "0" : "unknown")}" +
                (UnitAuthoredTraitCount is null ? " (inherited)" : " (unit)")+
                (ignore ? " · Race traits ignored" : " · Race traits included")+
                (known ? "" : " · Race and global trait definitions are unavailable in this context.");
            return _visibleTraitRows=rows;
        }
    }

    private static IEnumerable<UnitTraitRow> UnitSpecificTraits(IReadOnlyList<UnitTraitRow> authored,WccUnitTypeEffectiveDisplay? display)
    {
        if (display is null) return authored;
        var local=display.SelectedOwner.DirectChildren.Where(c=>c.TagName=="trait").ToArray();
        var effective=display.Root.Children.Where(c=>c.TagName=="trait");
        // The native base-unit merge pairs children by ordinal. An overlay can
        // omit its own id or remove the inherited child. Pair the source rows
        // only when the complete active local inventory agrees in source order.
        if (local.Select(c=>TraitValue(c.GetKnownValue("id")) ?? "[trait]").SequenceEqual(authored.Select(r=>r.Id)) &&
            !authored.Any(r=>r.Origin.StartsWith("Conditional",StringComparison.Ordinal)))
        {
            var sites=local.Select((owner,index)=>(owner,Row:authored[index])).ToDictionary(s=>s.owner,s=>s.Row);
            return effective.Select(e=>
            {
                var row=e.LocalOwner is not null && sites.TryGetValue(e.LocalOwner,out var site) ? site :
                    new UnitTraitRow("[trait]","",e.LocalOwner is null ? "Base unit" : "Expanded unit WML",null,"");
                string? Value(string key)=>TraitValue(e.GetKnownValue(key));
                return row with { Id=Value("id") ?? row.Id, Name=Value("name") ?? Value("male_name") ?? Value("female_name") ?? row.Name,
                    Availability=Value("availability") ?? row.Availability };
            }).ToArray();
        }
        var unmatched=authored.GroupBy(r=>r.Id).ToDictionary(g=>g.Key,g=>g.Count(),StringComparer.Ordinal);
        var rows=new List<UnitTraitRow>();
        foreach (var node in effective)
        {
            var id=TraitValue(node.LocalOwner?.GetKnownValue("id") ?? node.GetKnownValue("id")) ?? "[trait]";
            if (node.LocalOwner is not null && unmatched.GetValueOrDefault(id)>0) { unmatched[id]--; continue; }
            rows.Add(UnitTraitSource.Describe(WccUnitTypeEffectiveDisplay.Render(node),node.LocalOwner is null ? "Base unit" : "Expanded unit WML"));
        }
        rows.AddRange(authored);
        return rows;
    }

    private static UnitTraitRow Inherited(UnitTraitRow row,string origin) =>
        new(row.Id,row.Name,origin,row.Availability,row.Code);

    private static string? AuthoredTraitSetting(WmlEditableBlock block,string key)
    {
        var raw=block.Known.GetValueOrDefault(key)?.Value;
        return TraitValue(raw) ?? raw;
    }

    private static UnitTraitRow Projected(WmlStaticScalarOwner o,string origin)
    {
        string? Value(string key)=>TraitValue(o.GetKnownValue(key));
        return new(Value("id") ?? "[trait]",Value("name") ?? Value("male_name") ?? Value("female_name") ?? "",origin,Value("availability"),"");
    }

    public IReadOnlyList<string> UnitTraitPresetNames()
    {
        var (scope,lookup)=TraitDefinitions();
        var local = lookup.Names;
        var candidates=_macroLibrarySnapshot is { } snapshot ?
            WccLibraryMacroCatalogProjection.BuildPurposeMap(snapshot,scope.Revisions).Where(p=>p.Value==WccMacroPurposeKind.Trait).Select(p=>p.Key) :
            scope.CandidateNames();
        var structural = new Dictionary<string,bool>(StringComparer.Ordinal);
        bool CanProduceTrait(string name,HashSet<string> visiting)
        {
            if (structural.TryGetValue(name,out var found)) return found;
            var defs=lookup.FindDefinitions(name);
            if (defs.Count!=1 || !visiting.Add(name)) return false;
            var fingerprint = WmlMacroDefinitionBodyAnalyzer.Analyze(defs[0].RawText);
            found = fingerprint.DirectTagNames.Contains("trait") ||
                fingerprint.DirectInvokedMacroNames.Any(other => CanProduceTrait(other,visiting));
            visiting.Remove(name);
            return structural[name] = found;
        }
        return local.Concat(candidates).Distinct(StringComparer.Ordinal).Where(name=>
        {
            var defs=lookup.FindDefinitions(name);
            if (defs.Count!=1 || !CanProduceTrait(name,new(StringComparer.Ordinal))) return false;
            var args = UnitTraitSource.MacroParameters(defs[0]);
            return ExpandTrait("{"+string.Join(" ",new[]{name}.Concat(args.Select(_=>"1")))+"}",lookup).Count>0;
        }).Order(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    public IReadOnlyList<string> UnitTraitPresetArguments(string name)
    {
        var definitions = TraitDefinitions().Lookup.FindDefinitions(name);
        return definitions.Count == 1 ? UnitTraitSource.MacroParameters(definitions[0]) : [];
    }

    public bool TryAddUnitTrait(string code,out string? problem)=>TryWriteUnitTrait(null,code,null,null,out problem);
    public bool TryChangeUnitTrait(UnitTraitRow row,string? replacement,out string? problem)=>
        TryWriteUnitTrait(row,replacement,null,null,out problem);
    public bool TrySetUnitTraitSetting(string key,string? value,out string? problem)=>
        TryWriteUnitTrait(null,null,key,value,out problem);

    public bool TrySetUnitTraitSettings(string? count,string? ignore,out string? problem)
    {
        problem="Select a writable unit.";
        if (!CanEditDocument || SelectedUnit is null || GetCurrentSelectedUnitBlockText() is not { } current) return false;
        var original=WmlEditableBlockParser.ReadPlaybackValues(new("unit_type",current),new HashSet<string>{"num_traits","ignore_race_traits"});
        var next=current;
        if (count!=AuthoredTraitSetting(original,"num_traits") &&
            !new UnitTraitSource(next,_=>[]).TrySetSetting("num_traits",count,out next,out problem)) return false;
        if (ignore!=AuthoredTraitSetting(original,"ignore_race_traits") &&
            !new UnitTraitSource(next,_=>[]).TrySetSetting("ignore_race_traits",ignore,out next,out problem)) return false;
        problem=null;
        return StageTraits(current,next);
    }

    private bool TryWriteUnitTrait(UnitTraitRow? row,string? code,string? setting,string? value,out string? problem)
    {
        problem="Select a writable unit.";
        if (!CanEditDocument || SelectedUnit is null || GetCurrentSelectedUnitBlockText() is not { } current) return false;
        var (_,lookup)=TraitDefinitions();
        if (code?.TrimStart().StartsWith('{')==true && ExpandTrait(code.Trim(),lookup).Count==0)
        { problem="Choose a visible preset that expands only to traits."; return false; }
        if (row is not null)
        {
            if (_traitDocument!=SelectedUnit.Document || _traitSource is null || !row.CanChange || !_visibleTraitRows.Contains(row))
            { problem="Select this trait again in the current unit."; return false; }
            row=_traitSource.Rows.FirstOrDefault(r=>r.Start==row.Start && r.Length==row.Length && r.Code==row.Code && r.CanChange);
            if (row is null) { problem="The selected trait source changed."; return false; }
        }
        var source = row is null ? new UnitTraitSource(current,_=>[]) : _traitSource!;
        // Other pending edits may have moved this physical child. Rebind only
        // when all top-level trait sites retain their exact order and contents.
        if (row is not null && source.Text != current)
        {
            var updated=new UnitTraitSource(current,s=>ExpandTrait(s,lookup,true));
            if (!source.Rows.Select(r=>r.Code).SequenceEqual(updated.Rows.Select(r=>r.Code)))
            { problem="The unit's trait sources changed. Select the trait again."; return false; }
            row=updated.Rows[source.Rows.ToList().IndexOf(row)];
            source=updated;
        }
        string next;
        var ok = setting is null ? source.TryWrite(row,code,out next,out problem) : source.TrySetSetting(setting,value,out next,out problem);
        if (!ok) return false;
        return StageTraits(current,next);
    }

    private bool StageTraits(string current,string next)
    {
        if (next!=current)
        {
            ApplyUnitPresetEdit(current,next);
        }
        return true;
    }
}

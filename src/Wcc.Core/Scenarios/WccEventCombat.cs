using System.Globalization;
using Wcc.Core.Wml;

namespace Wcc.Core.Scenarios;

public sealed record WccEventCombat(WccEventUnitTarget Target, WccEventUnitTarget? Attacker = null,
    int Amount = 1, bool Lethal = true, bool FireEvents = true, int WeaponIndex = 0)
{
    private const string AttackerHex = "wcc_attacker_hex";
    private const string DefenderHex = "wcc_defender_hex";
    private const string Enemy = "[filter_side]\n[enemy_of]\nside=$wcc_attacker_hex.actor.side\n[/enemy_of]\n[/filter_side]";
    private const string Range = "[and]\nx,y=$wcc_attacker_hex.x,$wcc_attacker_hex.y\nradius=$wcc_attacker_hex.weapon.max_range\n[/and]\n" +
        "[not]\nx,y=$wcc_attacker_hex.x,$wcc_attacker_hex.y\nradius=$( $wcc_attacker_hex.weapon.min_range - 1 )\n[/not]";

    public bool Valid(WccScenarioEventActionKind kind) => Target.IsValid && kind switch
    {
        WccScenarioEventActionKind.AttackUnit => Attacker?.IsValid == true && WeaponIndex >= 0,
        WccScenarioEventActionKind.HarmUnit => Attacker is null && Amount > 0,
        WccScenarioEventActionKind.KillUnit => Attacker is null,
        _ => false
    };

    public string Write(WccScenarioEventActionKind kind)
    {
        string events = FireEvents ? "yes" : "no";
        if (kind == WccScenarioEventActionKind.HarmUnit)
            return $"[harm_unit]\namount={Amount}\nkill={(Lethal ? "yes" : "no")}\nfire_event={events}\n{Target.Filter}\n[/harm_unit]";
        if (kind == WccScenarioEventActionKind.KillUnit)
            return $"[kill]\nfire_event={events}\n{Target.Body}\n[/kill]";
        var combat = $"[do_command]\n[attack]\nweapon={WeaponIndex}\n" +
            $"[source]\nx,y=${AttackerHex}.x,${AttackerHex}.y\n[/source]\n" +
            $"[destination]\nx,y=${DefenderHex}.x,${DefenderHex}.y\n[/destination]\n[/attack]\n[/do_command]";
        var defender = Location(DefenderHex, Target.Body + "\n" + Enemy, combat, Range);
        // All scratch data lives below the location variable scoped by random_placement.
        // Older weapon configs omit both range fields. The native defaults are one hex.
        var selectWeapon = "[store_unit]\n[filter]\nx,y=$wcc_attacker_hex.x,$wcc_attacker_hex.y\n[/filter]\n" +
            "variable=wcc_attacker_hex.actor\n[/store_unit]\n" +
            $"[if]\n[variable]\nname=wcc_attacker_hex.actor.attack.length\ngreater_than={WeaponIndex}\n[/variable]\n[then]\n" +
            "[set_variables]\nname=wcc_attacker_hex.weapon\n[value]\nmin_range=1\nmax_range=1\n[/value]\n[/set_variables]\n" +
            $"[set_variables]\nname=wcc_attacker_hex.weapon\nmode=merge\nto_variable=wcc_attacker_hex.actor.attack[{WeaponIndex}]\n[/set_variables]\n" +
            defender + "\n[/then]\n[/if]";
        return Location(AttackerHex, Attacker!.Body, selectWeapon);
    }

    private static string Location(string variable, string filter, string actions, string? locationLimits = null) =>
        $"[random_placement]\nnum_items=1\nvariable={variable}\nallow_less=yes\n[filter_location]\n[filter]\n{filter}\n[/filter]\n" +
        (locationLimits is null ? "" : locationLimits + "\n") + $"[/filter_location]\n[command]\n{actions}\n[/command]\n[/random_placement]";

    internal static WccEventCombat? Read(string source, WccScenarioEventActionKind kind)
    {
        var text = Normalize(source);
        WccEventCombat? result;
        if (kind == WccScenarioEventActionKind.AttackUnit)
        {
            var attacker = Body(source,"filter");
            var firstCommand = Body(source,"command");
            if (attacker is null || firstCommand is null) return null;
            var inner = Body(firstCommand,"random_placement");
            if (inner is null) return null;
            var defender = Body(inner,"filter");
            var weapon = Scalar(Normalize(Body(inner,"command") ?? ""), "weapon");
            var diplomacy = defender?.LastIndexOf("[filter_side]",StringComparison.Ordinal) ?? -1;
            if (defender is null || diplomacy < 0 || Normalize(defender[diplomacy..]) != Enemy ||
                !int.TryParse(weapon,NumberStyles.None,CultureInfo.InvariantCulture,out var weaponIndex)) return null;
            result = new(WccEventUnitTarget.FromBody(defender[..diplomacy]), WccEventUnitTarget.FromBody(attacker),WeaponIndex: weaponIndex);
        }
        else return ReadDamageOrDeath(source,kind);
        return result.Valid(kind) && Normalize(result.Write(kind)) == text ? result : null;
    }

    private static WccEventCombat? ReadDamageOrDeath(string source,WccScenarioEventActionKind kind)
    {
        bool harm = kind == WccScenarioEventActionKind.HarmUnit;
        var root = harm ? "harm_unit" : "kill";
        var body = Body(source, root);
        if (body is null) return null;
        var block = WmlEditableBlockParser.Parse(new(root,source),new HashSet<string> { "amount","kill","fire_event","animate" });
        if (block.Known.ContainsKey("animate")) return null;
        string? Flag(string key) => WmlTopLevelFieldAnalyzer.Analyze(block,key) is {Kind:WmlTopLevelFieldKind.Plain} entry
            ? entry.PlainValue?.Trim() : null;
        var fire = Flag("fire_event");
        var lethal = Flag("kill");
        if (fire is not (null or "no" or "yes" or "true" or "false") || lethal is not (null or "no" or "yes" or "true" or "false"))
            return null;
        if (harm)
        {
            if (!int.TryParse(Flag("amount"),NumberStyles.None,CultureInfo.InvariantCulture,out var amount) || amount <= 0 ||
                WccEventUnitTarget.Child(source,"filter") is not { } filter) return null;
            var shell = Body(source.Remove(filter.Start,filter.End-filter.Start),root)!;
            var keys = shell.ReplaceLineEndings("\n").Split('\n').Select(l => WmlInlineCommentSplitter.Split(l).Value.Trim())
                .Where(l => l.Length != 0).Select(l => l.Split('=',2)[0].Trim()).ToArray();
            if (keys.Any(k => k is not ("amount" or "kill" or "fire_event")) || keys.Distinct().Count() != keys.Length) return null;
            return new(WccEventUnitTarget.FromBody(source[filter.OpenEnd..filter.Close]),Amount:amount,
                Lethal:lethal is not ("no" or "false"),FireEvents:fire is "yes" or "true");
        }
        if (WmlTopLevelFieldAnalyzer.Analyze(block,"fire_event").Kind == WmlTopLevelFieldKind.ConditionalOrMultiple ||
            WccEventUnitTarget.Child(source,"secondary_unit") is not null || WccEventUnitTarget.Child(source,"primary_attack") is not null ||
            WccEventUnitTarget.Child(source,"secondary_attack") is not null) return null;
        if (block.Known.ContainsKey("fire_event"))
        {
            block.RemoveKnownValue("fire_event");
            body = Body(string.Join(block.NewLine,block.Lines),root)!;
        }
        return new(WccEventUnitTarget.FromBody(body),FireEvents:fire is "yes" or "true");
    }

    internal string Patch(WccScenarioEventActionKind kind,WccEventCombat original,string source)
    {
        if (this == original) return source;
        if (kind == WccScenarioEventActionKind.AttackUnit || kind == WccScenarioEventActionKind.KillUnit && original.Target != Target)
            return Write(kind);
        var root = kind == WccScenarioEventActionKind.KillUnit ? "kill" : "harm_unit";
        var editable = WmlEditableBlockParser.Parse(new(root,source),new HashSet<string> { "amount","kill","fire_event" });
        if (Amount != original.Amount) editable.SetKnownValue("amount",Amount.ToString(CultureInfo.InvariantCulture));
        if (Lethal != original.Lethal) editable.SetKnownValue("kill",Lethal ? "yes" : "no");
        if (FireEvents != original.FireEvents) editable.SetKnownValue("fire_event",FireEvents ? "yes" : "no");
        var changed = string.Join(editable.NewLine,editable.Lines);
        return original.Target == Target ? changed : Target.WithFilter(changed) ?? throw new InvalidOperationException("The selected unit filter cannot be changed.");
    }

    private static string Normalize(string source) => string.Join('\n',
        source.ReplaceLineEndings("\n").Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0));
    private static string? Body(string source,string tag)
    {
        var tags=WmlEditorAnalysis.Build(source).TagOccurrences;
        var open=tags.FirstOrDefault(t=>!t.IsClosing && t.Name==tag);
        return open?.MatchingTagIndex is { } end ? source[(open.StartOffset+open.Length)..tags[end].StartOffset].Trim() : null;
    }
    private static string? Scalar(string source,string key) =>
        source.Split('\n').FirstOrDefault(l=>l.StartsWith(key+"=",StringComparison.Ordinal))?[(key.Length+1)..];
}

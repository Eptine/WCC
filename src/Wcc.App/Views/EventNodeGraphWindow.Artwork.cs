using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Wcc.App.ViewModels;
using Wcc.App.Views.Controls;
using Wcc.Core.Scenarios;

namespace Wcc.App.Views;

public partial class EventNodeGraphWindow
{
    private static readonly Dictionary<string, Bitmap> Artwork = new(StringComparer.Ordinal);

    private static Bitmap LoadIcon(string? filename)
    {
        var path = filename is null ? "Wesnoth/UI/wesnoth-icon" : "Wcc/Icons/" + filename;
        if (Artwork.TryGetValue(path, out var existing)) return existing;
        using var stream = AssetLoader.Open(new Uri("avares://Wcc.App/Assets/" + path + ".png"));
        return Artwork[path] = new Bitmap(stream);
    }

    private static string? ActionIcon(string key) => key switch
    {
        "Message" => "EventEditor/Actions/action_dialogueMessage",
        "DialogueChoice" => "EventEditor/Actions/action_dialogueChoice",
        "HarmUnit" => "EventEditor/Actions/action_unitDamage",
        "KillUnit" => "EventEditor/Actions/action_unitKill",
        "AttackUnit" => "EventEditor/Actions/action_unitAttack",
        "ApplyEffects" => "EventEditor/Actions/action_unitEffect",
        "GiveObject" => "EventEditor/Actions/action_unitItem",
        "SpawnUnit" => "EventEditor/Actions/action_unitSpawn",
        "MoveUnit" => "EventEditor/Actions/action_unitMove",
        "CreateItem" => "EventEditor/Actions/action_mapCreateItem",
        "RemoveItem" => "EventEditor/Actions/action_mapItemRemove",
        "ScrollCamera" => "EventEditor/Actions/action_mapMoveCam",
        "EndLevel" => "EventEditor/Actions/action_scenarioEnd",
        "AdjustGold" => "EventEditor/Actions/action_scenarioGold",
        "Wait" => "EventEditor/Actions/action_scenarioWait",
        "DisableEvent" => "EventEditor/Actions/action_scenarioEventDisable",
        "Condition" => "EventEditor/Actions/action_conditionsFilter",
        "RawFilter" => "EventEditor/Actions/action_conditionsFilterRaw",
        "Difficulty" => "EventEditor/Actions/action_conditionsDifficulty",
        _ => null
    };

    private Bitmap NodeIcon(EventDialogueNodeVm node)
    {
        if (node.IsTrigger) return LoadIcon(_model?.SelectedTrigger.Value switch
        {
            WccScenarioEventTrigger.Prestart => "EventEditor/Trigger/Trigger_BeforeScenarioDisplay",
            WccScenarioEventTrigger.Start => "EventEditor/Trigger/Trigger_ScenarioStart",
            WccScenarioEventTrigger.Victory => "EventEditor/Trigger/Trigger_ScenarioWin",
            WccScenarioEventTrigger.Turn => "EventEditor/Trigger/Trigger_TurnNumber",
            WccScenarioEventTrigger.Die => "EventEditor/Trigger/Trigger_UnitDies",
            WccScenarioEventTrigger.MoveTo => "EventEditor/Trigger/Trigger_UnitOnLocation",
            _ => null
        });
        if (node.IsRawPath) return LoadIcon("code_code");
        var key = node.IsDifficultyBranch ? "Difficulty" : node.IsCondition && node.HasRawPredicate ? "RawFilter" : node.Kind.ToString();
        return LoadIcon(ActionIcon(key));
    }

    private static void SetTileArtwork(Button tile)
    {
        var label = tile.Content as string;
        var picture = new WccToolbarImage { Width = 25, Height = 25, Artwork = LoadIcon(ActionIcon((string)tile.Tag!)) };
        tile.Content = new StackPanel
        {
            Spacing = 1,
            Children =
            {
                picture,
                new TextBlock { Text = label, MaxWidth = 62, FontSize = 11, TextWrapping = TextWrapping.Wrap, MaxLines = 2, TextAlignment = TextAlignment.Center }
            }
        };
        AutomationProperties.SetName(tile, label);
        ToolTip.SetTip(tile, label + " · Click to add or drag onto the canvas");
    }

    private static Button PortButton(string name)
    {
        var button = new Button
        {
            Name = name, Width = 24, Height = 24, MinWidth = 0, MinHeight = 0,
            Padding = new Thickness(0), Content = new WccToolbarImage { Width = 18, Height = 18 },
            HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center
        };
        button.Classes.Add("eventPort");
        return button;
    }

    private static void SetPortArtwork(Button button, bool input, bool connected, bool pending)
    {
        var state = pending ? "Selected" : connected ? "Connected" : "NotConnected";
        ((WccToolbarImage)button.Content!).Artwork = LoadIcon("EventEditor/Actions/actionBox_" + (input ? "in" : "out") + state);
    }
}

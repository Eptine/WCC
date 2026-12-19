using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;
using Wcc.App.ViewModels;
using Wcc.App.Views.Controls;

namespace Wcc.App.Views;

public partial class EventNodeGraphWindow
{
    private static void Place(Canvas canvas, Control child, double x, double y)
    {
        Canvas.SetLeft(child, x);
        Canvas.SetTop(child, y);
        canvas.Children.Add(child);
    }

    private void AddCard(EventNodeGraphWindowViewModel model, EventDialogueNodeVm node)
    {
        var face = new Canvas();
        var card = new Border { Width = CardWidth, Height = node.CardHeight, Child = face, DataContext = node, Tag = node };
        var body = new Border
        {
            Width = CardWidth - 20, Height = node.CardHeight, CornerRadius = new CornerRadius(5),
            BorderThickness = new Thickness(1.5), Background = Brush(node.IsTrigger ? "#2B4038" : "#313936")
        };
        Place(face, body, 10, 0);
        var heading = new Grid { ColumnDefinitions = new("20,*,Auto"), ColumnSpacing = 3 };
        var icon = new Image { Width = 19, Height = 19 };
        heading.Children.Add(icon);
        var title = new TextBlock { FontSize = 12, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        Grid.SetColumn(title, 1);
        heading.Children.Add(title);
        var delete = new Button
        {
            Name = "EventGraphDelete_" + node.Key.ToString("N"), Tag = node, MinWidth = 0, MinHeight = 0, Width = 18, Height = 20,
            Padding = new Thickness(0), Content = "Remove action"
        };
        UseGraphIcon(delete, WccActionIcon.Close);
        delete.Click += DeleteNodeClicked;
        ToolTip.SetTip(delete, "Remove this action");
        Grid.SetColumn(delete, 2);
        heading.Children.Add(delete);
        var header = new Border
        {
            Width = CardWidth - 42, Height = 27, Child = heading, Background = Brushes.Transparent,
            Cursor = new Cursor(StandardCursorType.SizeAll), Tag = node
        };
        header.PointerPressed += NodePointerPressed;
        Place(face, header, 22, 4);
        var preview = new TextBlock
        {
            Width = CardWidth - 48, FontSize = 11, MaxLines = 2, MaxHeight = 34, Opacity = 0.85,
            TextWrapping = TextWrapping.Wrap, TextTrimming = TextTrimming.CharacterEllipsis,
            IsVisible = !node.HasFlowPaths
        };
        Place(face, preview, 23, 36);
        var input = PortButton("EventGraphInput_" + node.Key.ToString("N"));
        input.Tag = node; input.IsVisible = !node.IsTrigger; input.Click += InputPortClicked;
        AutomationProperties.SetName(input, "Incoming paths");
        Place(face, input, 0, EventNodeGraphWindowViewModel.InputY(node) - node.Y - 12);
        var output = PortButton("EventGraphOutput_" + node.Key.ToString("N"));
        output.Tag = node; output.IsVisible = !node.HasFlowPaths; output.Click += OutputPortClicked;
        AutomationProperties.SetName(output, "Outgoing path");
        Place(face, output, CardWidth - 24, node.CardHeight - 30);
        AddBranchPorts(face, node);
        card.PointerPressed += (_, args) =>
        {
            if (args.Source is Visual source && (source is Button || source.GetVisualAncestors().OfType<Button>().Any())) return;
            if (args.GetCurrentPoint(card).Properties.IsLeftButtonPressed) { model.SelectedNode = node; EventGraphCanvas.Focus(); }
        };
        Place(EventGraphCanvas, card, node.X - CanvasOrigin.X, node.Y - CanvasOrigin.Y);
        _cards.Add(node, card);
        _visuals.Add(node, new(body, header, title, icon, preview, input, output, delete));
    }

    private void UpdateCards()
    {
        foreach (var (node, card) in _visuals)
        {
            card.Body.BorderBrush = CardBrush(node);
            card.HeaderText.Text = node.KindLabel;
            card.Icon.Source = NodeIcon(node);
            card.Preview.Text = Summary(node);
            card.Input.IsEnabled = node.CanAcceptConnection;
            card.Output.IsEnabled = node.CanStartConnection;
            card.Delete.IsVisible = node.IsSelected && !node.IsTrigger;
            card.Delete.IsEnabled = node.CanEdit;
            ToolTip.SetTip(card.Header, node.ValidationProblem ?? node.Label);
        }
    }

    private static string Summary(EventDialogueNodeVm node)
    {
        if (node.IsMessage && node.SpeakerTarget is { } speaker)
            return "Speaker: " + (speaker.Mode == EventUnitSelectorVm.Id ? speaker.Value :
                speaker.HasValue ? speaker.Mode + " · " + speaker.Value : speaker.Mode);
        if (node.IsTrigger) return node.ConnectionLabel;
        if (node.IsSpawnUnit && node.Unit is { } unit) return "Unit: " + (unit.Preset?.Name ?? unit.Values.GetValueOrDefault("type"));
        return node.PreviewText;
    }

    private sealed record NodeCard(Border Body, Border Header, TextBlock HeaderText, Image Icon, TextBlock Preview,
        Button Input, Button Output, Button Delete);
}

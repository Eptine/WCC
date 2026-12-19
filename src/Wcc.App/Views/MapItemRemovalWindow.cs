using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Wcc.App.ViewModels;

namespace Wcc.App.Views;

internal sealed class MapItemRemovalWindow : Window
{
    internal MapItemRemovalWindow(MapItemRemovalDraft draft)
    {
        Title = "Remove map item";
        Width = 450;
        MaxHeight = 510;
        SizeToContent = SizeToContent.Height;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var body = new StackPanel { Spacing = 6 };
        foreach (var name in draft.Items) body.Children.Add(new TextBlock { Text = name, TextWrapping = TextWrapping.Wrap });
        if (draft.Events.Count > 0)
            body.Children.Add(new TextBlock { Text = "Also remove linked events", FontWeight = FontWeight.SemiBold,
                Margin = new Thickness(0, 10, 0, 0) });
        var choices = new Dictionary<CheckBox, MapItemRemovalEvent>();
        foreach (var entry in draft.Events)
        {
            var detail = entry.Included ? " · part of this preset" : entry.CanChoose ? "" : " · separate preset or generated event";
            var box = new CheckBox { Content = entry.Title + detail, IsChecked = entry.Included, IsEnabled = entry.CanChoose,
                HorizontalAlignment = HorizontalAlignment.Stretch };
            if (entry.CanChoose)
                ToolTip.SetTip(box, "Remove the whole handler and its actions from this scenario.");
            choices.Add(box, entry);
            body.Children.Add(box);
        }
        var error = new TextBlock { IsVisible = false, TextWrapping = TextWrapping.Wrap };
        var cancel = new Button { Content = "Cancel" };
        cancel.Click += (_, _) => Close();
        var remove = new Button { Content = "Remove" };
        remove.Click += (_, _) =>
        {
            try
            {
                draft.Apply(choices.Where(pair => pair.Key.IsChecked == true).Select(pair => pair.Value).ToArray());
                Close();
            }
            catch (InvalidOperationException failure) { error.Text = failure.Message; error.IsVisible = true; }
        };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        buttons.Children.Add(cancel);
        buttons.Children.Add(remove);
        var panel = new Grid { Margin = new Thickness(16), RowDefinitions = new RowDefinitions("*,Auto,Auto"), RowSpacing = 10 };
        panel.Children.Add(new ScrollViewer { Content = body, MaxHeight = 340 });
        Grid.SetRow(error, 1); panel.Children.Add(error);
        Grid.SetRow(buttons, 2); panel.Children.Add(buttons);
        Content = panel;
    }
}

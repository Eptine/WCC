using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Wcc.Core.Units;

namespace Wcc.App.Views;

internal sealed class AmlaPresetArgumentsWindow : Window
{
    public AmlaPresetArgumentsWindow(string name, IReadOnlyList<AmlaPresetMacro.Parameter> parameters)
    {
        Title = name;
        Width = 440;
        MaxHeight = 620;
        SizeToContent = SizeToContent.Height;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var fields = new StackPanel { Spacing = 6 };
        var inputs = new List<TextBox>();
        var add = new Button { Content = "Add preset", IsDefault = true, IsEnabled = false };
        string? Call() => AmlaPresetMacro.Invocation(name, parameters, inputs.Select(input => input.Text).ToArray());
        foreach (var parameter in parameters)
        {
            var input = new TextBox { Watermark = parameter.DefaultValue ?? "Required" };
            if (parameter.DefaultValue is not null) ToolTip.SetTip(input, "Leave blank to use the preset default.");
            fields.Children.Add(new TextBlock { Text = parameter.Name });
            fields.Children.Add(input);
            inputs.Add(input);
            input.TextChanged += (_, _) => add.IsEnabled = Call() is not null;
        }
        add.IsEnabled = Call() is not null;
        add.Click += (_, _) => { if (Call() is { } call) Close(call); };
        var cancel = new Button { Content = "Cancel", IsCancel = true };
        cancel.Click += (_, _) => Close();
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6,
            HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 10, 0, 0) };
        buttons.Children.Add(cancel);
        buttons.Children.Add(add);
        var panel = new DockPanel { Margin = new Thickness(14) };
        DockPanel.SetDock(buttons, Dock.Bottom);
        panel.Children.Add(buttons);
        panel.Children.Add(new ScrollViewer { Content = fields });
        Content = panel;
    }
}

using System;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Wcc.Core.Units;

namespace Wcc.App.Views.Controls;

internal static class AnimationValueDialog
{
    public static Task<string?> EditCurve(Window parent, string? expression)
    {
        var editor = new TextBox { Name = "TimedExpression", Text = expression, Watermark = "0~1:200,1:100" };
        var panel = new StackPanel { Spacing = 6 };
        panel.Children.Add(new TextBlock { Text = "Timed segments", FontWeight = FontWeight.SemiBold });
        panel.Children.Add(editor);
        panel.Children.Add(new TextBlock { Text = "Separate segments with commas. A segment such as 0~1:200 rises from 0 to 1 in 200 ms.", TextWrapping = TextWrapping.Wrap });
        return Show(parent, "Edit timed curve", panel, () => editor.Text?.Trim() ?? "");
    }

    public static Task<string?> ChooseColor(Window parent, string? original)
    {
        var hasColor = UnitAnimationPreviewAppearance.TryParseBlendColor(original, out var rgb);
        var picker = new ImageEditorColorPicker { Name = "BlendColorPicker",
            Color = hasColor ? Color.FromRgb(rgb.Red, rgb.Green, rgb.Blue) : Colors.White };
        var channels = new TextBox { Name = "RgbChannels", Text = hasColor ? original : "255,255,255" };
        var panel = new StackPanel { Spacing = 6 };
        panel.Children.Add(picker);
        panel.Children.Add(new TextBlock { Text = "Red, green, blue" });
        panel.Children.Add(channels);
        picker.ColorChanged += (_, _) =>
        {
            var value = picker.Color;
            channels.Text = FormattableString.Invariant($"{value.R},{value.G},{value.B}");
        };
        channels.PropertyChanged += (_, change) =>
        {
            if (change.Property == TextBox.TextProperty && UnitAnimationPreviewAppearance.TryParseBlendColor(channels.Text, out var c))
                picker.Color = Color.FromRgb(c.Red, c.Green, c.Blue);
        };
        return Show(parent, "Choose blend color", panel, () => UnitAnimationPreviewAppearance.TryParseBlendColor(channels.Text, out _)
            ? channels.Text!.Trim() : null, "Enter three RGB channels, each between 0 and 255.", allowInherit: true);
    }

    private static Task<string?> Show(Window parent, string title, Control editor, Func<string?> read,
        string? validationMessage = null, bool allowInherit = false)
    {
        var dialog = new Window { Title = title, Width = 350, MinWidth = 250, SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner };
        dialog.Classes.Add("wccShell");
        var content = new StackPanel { Margin = new Thickness(14), Spacing = 9 };
        content.Children.Add(editor);
        var error = new TextBlock { IsVisible = false, Text = validationMessage, TextWrapping = TextWrapping.Wrap };
        content.Children.Add(error);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7, HorizontalAlignment = HorizontalAlignment.Right };
        if (allowInherit)
        {
            var inherit = new Button { Content = "Inherit" };
            inherit.Click += (_, _) => dialog.Close("");
            actions.Children.Add(inherit);
        }
        var cancel = new Button { IsCancel = true, Content = "Cancel" };
        cancel.Click += (_, _) => dialog.Close();
        var accept = new Button { IsDefault = true, Content = "Apply" };
        accept.Click += (_, _) =>
        {
            if (read() is { } value) dialog.Close(value);
            else error.IsVisible = true;
        };
        actions.Children.Add(cancel);
        actions.Children.Add(accept);
        content.Children.Add(actions);
        dialog.Content = content;
        return dialog.ShowDialog<string?>(parent);
    }
}

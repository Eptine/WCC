using System;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Data;
using Avalonia.Layout;

namespace Wcc.App.Views;

public partial class UnitEffectsEditor
{
    private sealed class ExperienceChangeInput : Grid
    {
        private readonly TextBox _amount;
        private readonly ComboBox _unit;

        internal ExperienceChangeInput(string value, bool readOnly, string amountName, string unitName)
        {
            ColumnDefinitions = new("*,Auto");
            ColumnSpacing = 4;
            HorizontalAlignment = HorizontalAlignment.Left;
            var literal = value.Trim();
            var percent = literal.EndsWith('%');
            _amount = new TextBox { Name = amountName, Text = percent ? literal[..^1] : literal,
                Width = 70, IsReadOnly = readOnly };
            _unit = new ComboBox { Name = unitName, ItemsSource = new[] { "XP", "%" },
                SelectedIndex = percent ? 1 : 0, IsEnabled = !readOnly };
            ToolTip.SetTip(_unit, "XP changes the requirement by a fixed number of points. % changes it by a percentage.");
            Children.Add(_amount);
            Grid.SetColumn(_unit, 1);
            Children.Add(_unit);
            _amount.PropertyChanged += (sender, e) =>
            {
                if (e.Property != TextBox.TextProperty || _amount.Text?.Trim() is not { Length: > 1 } pasted ||
                    !pasted.EndsWith('%') || !int.TryParse(pasted.AsSpan(0, pasted.Length - 1),
                        NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out _)) return;
                _unit.SelectedIndex = 1;
                _amount.Text = pasted[..^1];
                _amount.CaretIndex = pasted.Length - 1;
            };
        }

        internal string Value
        {
            get
            {
                var number = _amount.Text?.Trim() ?? "";
                return number.Length == 0 || _unit.SelectedIndex == 0 ? number : number + "%";
            }
        }

        internal void Mirror(ExperienceChangeInput detail, bool writable)
        {
            var mode = writable ? BindingMode.TwoWay : BindingMode.OneWay;
            _amount.Bind(TextBox.TextProperty, new Binding(nameof(TextBox.Text)) { Source = detail._amount, Mode = mode });
            _unit.Bind(SelectingItemsControl.SelectedIndexProperty,
                new Binding(nameof(ComboBox.SelectedIndex)) { Source = detail._unit, Mode = mode });
        }
    }
}

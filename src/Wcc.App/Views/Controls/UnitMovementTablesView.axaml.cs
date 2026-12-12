using System;
using System.Collections.Generic;
using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Wcc.App.ViewModels;
using Wcc.Core.Units;

namespace Wcc.App.Views.Controls;

public partial class UnitMovementTablesView : UserControl
{
    private static readonly string[] Tags = ["defense","resistance","movement_costs","vision_costs","jamming_costs","unit_type"];
    private static readonly Dictionary<string,Bitmap> DamageIcons = new(StringComparer.Ordinal);
    private MainWindowViewModel? _model;
    private bool _refreshPending;
    private string? _displayedTable;

    public UnitMovementTablesView()
    {
        InitializeComponent();
        DataContextChanged += (_,_) => Bind();
        AttachedToVisualTree += (_,_) => Bind();
        DetachedFromVisualTree += (_,_) => { if (_model is not null) _model.PropertyChanged -= Changed; _model = null; };
        TableTabs.SelectionChanged += (_,_) => QueueRefresh();
        AddValue.Click += (_,_) =>
        {
            if (TagName is not { } tag || _model is null) return;
            if (Apply(_model,tag,NewKey.Text?.Trim() ?? "",NewValue.Text ?? "",AddCap.IsChecked == true))
            {
                NewKey.Text = NewValue.Text = "";
                AddCap.IsChecked = false;
            }
        };
    }

    private string? TagName => TableTabs.SelectedIndex is >= 0 and < 6 ? Tags[TableTabs.SelectedIndex] : null;
    private void Bind()
    {
        if (_model is not null) _model.PropertyChanged -= Changed;
        _model = DataContext as MainWindowViewModel;
        if (_model is not null) _model.PropertyChanged += Changed;
        QueueRefresh();
    }

    private void Changed(object? sender,PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MainWindowViewModel.SelectedUnit) or nameof(MainWindowViewModel.UnitMovementType) or
            nameof(MainWindowViewModel.UnitMovement) or nameof(MainWindowViewModel.UnitEffectiveDisplayInfo) or
            nameof(MainWindowViewModel.CanEditDocument) or nameof(MainWindowViewModel.CanPickMovementType) or
            nameof(MainWindowViewModel.IsUnitPresetContextRequested) or nameof(MainWindowViewModel.IsSavedUnitPresentationPending)) QueueRefresh();
    }

    private void QueueRefresh()
    {
        if (_refreshPending) return;
        _refreshPending = true;
        Dispatcher.UIThread.Post(() => { _refreshPending = false; Refresh(); },DispatcherPriority.Background);
    }

    private void Refresh()
    {
        if (!this.IsAttachedToVisualTree() || _model is { IsUnitPresetContextRequested: false }) return;
        if (_model is { IsSavedUnitPresentationPending: true } && _displayedTable == TagName) return;
        Notice.IsVisible = false;
        var tag = TagName;
        _displayedTable = tag;
        if (tag is null || _model is not { SelectedUnit: { } unit } model)
        { TableRows.Children.Clear(); return; }
        var oldOffset = TableScroll.Offset;
        TableRows.Children.Clear();
        var rows = model.GetUnitMovementRows(tag);
        KeyHeading.Text = tag switch { "unit_type" => "Setting", "resistance" => "Type", _ => "Terrain" };
        ValueHeading.Text = tag switch { "defense" => "Defense %", "resistance" => "Resist. %", _ => "Value" };
        MeaningHeading.Text = tag switch { "defense" => "Chance to hit", "resistance" => "Damage taken", _ => "In game" };
        ToolTip.SetTip(ValueHeading, tag switch { "defense" => "Terrain defense shown in game",
            "resistance" => "Damage resisted. Enter a negative value for a weakness.", _ => "WML value" });
        CapHeading.IsVisible = AddCap.IsVisible = tag == "defense";
        NewValue.Watermark = tag switch { "defense" => "Defense %", "resistance" => "Resist. %", _ => "Value" };
        NewKey.Watermark = tag == "resistance" ? "Damage type ID" : "Terrain ID";
        AddRow.IsVisible = tag != "unit_type" && model.CanEditDocument;
        if (model.UnitMovementNotice is { } notice) ShowNotice(notice);
        else if (rows.Count == 0) ShowNotice("No values available for this movement type.");
        foreach (var row in rows)
        {
            var grid = new Grid {ColumnDefinitions = new("1.3*,60,Auto,1.2*,1.3*,27"),ColumnSpacing=4,Margin=new Thickness(4,0)};
            var key = new Grid { ColumnDefinitions=new("Auto,*"),ColumnSpacing=4,VerticalAlignment=VerticalAlignment.Center };
            if (tag == "resistance" && row.Key is "arcane" or "blade" or "cold" or "fire" or "impact" or "pierce")
            {
                if (!DamageIcons.TryGetValue(row.Key,out var icon))
                {
                    using var stream = AssetLoader.Open(new Uri($"avares://Wcc.App/Assets/Wesnoth/UI/icons/profiles/{row.Key}.png"));
                    DamageIcons[row.Key] = icon = new Bitmap(stream);
                }
                key.Children.Add(new Image {Source=icon,Width=20,Height=20});
            }
            Put(key,new TextBlock {Text=row.Key,VerticalAlignment=VerticalAlignment.Center,TextTrimming=TextTrimming.CharacterEllipsis},1);
            ToolTip.SetTip(key,row.Key);
            Put(grid,key,0);
            var shown = UnitMovementTables.EditorValue(tag,row.Value,out var isCap,out var consequence);
            if (tag == "unit_type" && row.Key == "flying")
            {
                var options = new ComboBox { ItemsSource = new[] { "yes", "no" }, IsEnabled = model.CanEditDocument,
                    SelectedItem = row.Value is "true" or "yes" ? "yes" : row.Value is "false" or "no" ? "no" : null };
                options.SelectionChanged += (_,_) =>
                {
                    if (options.SelectedItem is string picked && options.IsAttachedToVisualTree() &&
                        ReferenceEquals(model.SelectedUnit,unit)) Apply(model,tag,row.Key,picked);
                };
                Put(grid,options,1);
            }
            else
            {
            var value = new TextBox {Text=shown,IsReadOnly=!model.CanEditDocument,MinWidth=54};
            ToolTip.SetTip(value,row.IsLocal ? "Unit override" : "Inherited from " + row.Origin);
            value.Classes.Set("inherited", !row.IsLocal);
            var cap = new CheckBox { IsChecked=isCap, IsEnabled=model.CanEditDocument, Width=29, MinWidth=0 };
            bool Commit()
            {
                if (TagName != tag || !ReferenceEquals(_model,model) || !ReferenceEquals(model.SelectedUnit,unit) ||
                    (value.Text == shown && cap.IsChecked == isCap) || value.Text is null || !value.IsAttachedToVisualTree()) return false;
                return Apply(model,tag,row.Key,value.Text,cap.IsChecked == true);
            }
            value.KeyDown += (_,args) => { if (args.Key == Key.Enter) { Commit(); args.Handled=true; } };
            value.LostFocus += (_,_) => Commit();
            Put(grid,value,1);
            if (tag == "defense")
            {
                ToolTip.SetTip(cap,"Limit defense on combined terrains");
                cap.Click += (_,_) => Commit();
                Put(grid,cap,2);
            }
            }
            Put(grid,ShortLabel(consequence ?? row.Meaning,row.Meaning),3);
            Put(grid,ShortLabel(row.Origin,row.Origin),4);
            if (row.IsLocal && model.CanEditDocument)
            {
                var reset = new Button { Content="Reset",Padding=new Thickness(1) };
                WccButtonIcon.SetAction(reset,WccActionIcon.Reset);
                WccButtonIcon.SetIsCompact(reset,true);
                ToolTip.SetTip(reset,"Remove this unit override");
                reset.Click += (_,_) => { if (ReferenceEquals(model.SelectedUnit,unit)) Apply(model,tag,row.Key,null); };
                Put(grid,reset,5);
            }
            TableRows.Children.Add(grid);
        }
        TableScroll.Offset = oldOffset;
    }

    private static TextBlock ShortLabel(string? text,string? full)
    {
        var label = new TextBlock { Text=text,VerticalAlignment=VerticalAlignment.Center,TextTrimming=TextTrimming.CharacterEllipsis };
        ToolTip.SetTip(label,full);
        return label;
    }

    private static void Put(Grid row,Control child,int column)
    {
        Grid.SetColumn(child,column);
        row.Children.Add(child);
    }

    private bool Apply(MainWindowViewModel model,string tag,string key,string? value,bool cap = false)
    {
        if (value is not null)
        {
            if (!UnitMovementTables.TryEncodeEditorValue(tag,value,cap,out var raw,out var problem))
            { ShowNotice(problem); return false; }
            value = raw;
        }
        if (!model.TrySetUnitMovementValue(tag,key,value,out var reason))
        { ShowNotice(reason); return false; }
        QueueRefresh();
        return true;
    }

    private void ShowNotice(string? message)
    {
        Notice.Text=message;
        Notice.IsVisible=!string.IsNullOrEmpty(message);
    }
}

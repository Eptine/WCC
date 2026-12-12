using System;
using System.ComponentModel;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Wcc.App.ViewModels;
using Wcc.App.ViewModels.Wcc;
using Wcc.Core.Units;

namespace Wcc.App.Views.Controls;

public partial class UnitTraitsView : UserControl
{
    private MainWindowViewModel? _host;
    private bool _refreshPending;
    private int _displayedInheritance;

    public UnitTraitsView()
    {
        InitializeComponent();
        Inheritance.ItemsSource = new[] { "Inherit", "Include", "Ignore" };
        AttachedToVisualTree += (_,_) => Attach(DataContext as MainWindowViewModel);
        DetachedFromVisualTree += (_,_) => Attach(null);
        DataContextChanged += (_,_) => { if (VisualRoot is not null) Attach(DataContext as MainWindowViewModel); };
        Rows.SelectionChanged += (_,_) => UpdateButtons();
        Add.Click += (_,_) => OpenCode(null,"[trait]\n    id=new_trait\n    name= _ \"New trait\"\n[/trait]");
        Edit.Click += (_,_) => { if (Rows.SelectedItem is UnitTraitRow row) OpenCode(row,row.Code); };
        Remove.Click += (_,_) =>
        {
            if (_host is not null && Rows.SelectedItem is UnitTraitRow row &&
                !_host.TryChangeUnitTrait(row,null,out var problem)) Message.Text=problem;
        };
        SaveSettings.Click += (_,_) =>
        {
            if (_host is null) return;
            var count = string.IsNullOrWhiteSpace(Count.Text) ? null : Count.Text.Trim();
            var ignore = Inheritance.SelectedIndex == _displayedInheritance ? _host.UnitAuthoredIgnoreRaceTraits :
                Inheritance.SelectedIndex switch { 1 => "no", 2 => "yes", _ => null };
            if (!_host.TrySetUnitTraitSettings(count,ignore,out var problem)) Message.Text=problem;
            else QueueRefresh();
        };
        Preset.Click += async (_,_) =>
        {
            if (_host is not { } host || TopLevel.GetTopLevel(this) is not Window owner) return;
            var guard = host.CaptureRawEditorApplyGuard();
            var options=host.UnitTraitPresetNames().Select(name=>new CatalogPickerOptionVm
                { ValueId=name, DisplayName=name, EmissionKind=CatalogPickerEmissionKind.MacroInvocation });
            var picker=new CatalogPickerWindow(new CatalogPickerWindowViewModel(options,null,false,
                "Trait presets","Select a trait macro for this unit."));
            await picker.ShowDialog(owner);
            if (!picker.WasAccepted || picker.SelectedCsv is not { Length: >0 } selected) return;
            if (!ReferenceEquals(host,_host) || !guard()) { Message.Text="The unit changed. Reopen its trait picker."; return; }
            var args=host.UnitTraitPresetArguments(selected);
            if (args.Count>0) OpenCode(null,"{"+string.Join(" ",new[]{selected}.Concat(args))+"}");
            else if (!host.TryAddUnitTrait("{"+selected+"}",out var problem)) Message.Text=problem;
        };
    }

    private void Attach(MainWindowViewModel? host)
    {
        if (_host is not null) _host.PropertyChanged -= HostChanged;
        _host=host;
        if (_host is not null) _host.PropertyChanged += HostChanged;
        QueueRefresh();
    }

    private void HostChanged(object? sender,PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(MainWindowViewModel.SelectedUnit) or nameof(MainWindowViewModel.CanEditDocument)
            or nameof(MainWindowViewModel.EditVersion) or nameof(MainWindowViewModel.UnitRace) or nameof(MainWindowViewModel.UnitAlignment)
            or nameof(MainWindowViewModel.UnitEffectiveDisplayInfo) or nameof(MainWindowViewModel.IsUnitPresetContextRequested))
            QueueRefresh();
    }

    private void QueueRefresh()
    {
        if (_host is not { IsUnitPresetContextRequested: true } || _refreshPending) return;
        _refreshPending=true;
        Dispatcher.UIThread.Post(() =>
        {
            _refreshPending=false;
            if (_host is not { IsUnitPresetContextRequested: true } host) return;
            Rows.ItemsSource=host.UnitTraits;
            var authored=host.UnitAuthoredIgnoreRaceTraits;
            _displayedInheritance=authored switch { "yes" or "true"=>2, "no" or "false"=>1, null=>0, _=>3 };
            Inheritance.ItemsSource = _displayedInheritance == 3 ? new[] { "Inherit", "Include", "Ignore", "WML: "+authored } :
                new[] { "Inherit", "Include", "Ignore" };
            Inheritance.SelectedIndex=_displayedInheritance;
            Count.Text=host.UnitAuthoredTraitCount;
            InheritedSettings.Text=host.UnitTraitSettingsSummary;
            Message.Text=null;
            UpdateButtons();
        });
    }

    private void UpdateButtons()
    {
        var writable=_host is { CanEditDocument:true, SelectedUnit:not null };
        Add.IsEnabled=Preset.IsEnabled=SaveSettings.IsEnabled=Inheritance.IsEnabled=Count.IsEnabled=writable;
        Edit.IsEnabled=Remove.IsEnabled=writable && Rows.SelectedItem is UnitTraitRow { CanChange:true };
        var preset = Rows.SelectedItem is UnitTraitRow selected && selected.Code.StartsWith('{');
        Remove.Content = preset ? "Remove preset" : "Remove";
        ToolTip.SetTip(Remove,preset ? "Remove this invocation and all traits it supplies." : "Remove the selected inline trait.");
    }

    private void OpenCode(UnitTraitRow? row,string initial)
    {
        if (_host is not { } host || TopLevel.GetTopLevel(this) is not Window owner) return;
        var guard=host.CaptureRawEditorApplyGuard();
        var window=new RawCodeEditorWindow(row is null ? "Add unit trait" : "Edit unit trait",initial,
            onSave:MainWindowViewModel.GuardRawEditorApply(()=>ReferenceEquals(_host,host) && guard(),initial,code=>
            {
                string? problem;
                if (!(row is null ? host.TryAddUnitTrait(code,out problem) : host.TryChangeUnitTrait(row,code,out problem)))
                    throw new InvalidOperationException(problem);
            }));
        window.Show(owner);
    }
}

using System.ComponentModel;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Wcc.App.ViewModels;
using Wcc.App.ViewModels.Wcc;
using Wcc.Core.Presets;
using Wcc.Core.Units;
using Wcc.Core.Wml;

namespace Wcc.App.Views;

public partial class PresetManagerView : UserControl
{
    private long _duplicateHostEpoch;
    public PresetManagerView()
    {
        InitializeComponent();
        DataContextChanged += (_, _) => _duplicateHostEpoch++;
    }

    private async void NewClicked(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not PresetManagerWindowViewModel vm)
            return;

        if (vm.IsItemManager && TopLevel.GetTopLevel(this) is Window itemOwner)
        {
            var template = vm.BuildNewTemplate();
            if (ItemPresetArtworkEdit.TryCreateNew(template) is { } edit)
            {
                var epoch = _duplicateHostEpoch;
                var document = vm.CreateNewItemDocument(template, () => epoch == _duplicateHostEpoch && ReferenceEquals(DataContext, vm));
                await new MapItemEditorWindow(document, edit, vm.ItemArtwork(creating: true)).ShowDialog(itemOwner);
                return;
            }
        }

        if (vm.IsAmlaManager && TopLevel.GetTopLevel(this) is Window owner)
        {
            var name = WmlMacroDefinitionScanner.Scan(vm.BuildNewTemplate()).Single().Name;
            var host = _duplicateHostEpoch;
            var editor = new AmlaEditorWindow(AmlaEditorDocument.NewSource, presetName: name, pickerContext: vm.AmlaPickerContext);
            if (await editor.ShowDialog<string?>(owner) is { } source && editor.PresetName is { } chosen &&
                _duplicateHostEpoch == host && ReferenceEquals(DataContext, vm))
                vm.SaveNew(AmlaPresetMacro.Wrap(chosen, source));
            return;
        }

        ShowEditor(new RawCodeEditorWindow(
            "Create WCC Entry",
            vm.BuildNewTemplate(),
            vm.SaveNew,
            isReadOnly: false,
            descriptionText: "Edit the WML below. This creates a new entry in the WCC managed package."));
    }

    private async void DuplicateClicked(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not PresetManagerWindowViewModel vm)
        {
            return;
        }

        var hostEpoch = _duplicateHostEpoch;
        var request = await vm.CreateDuplicateRequestAsync();
        if (request is null || hostEpoch != _duplicateHostEpoch || !ReferenceEquals(DataContext, vm))
            return;

        if (!request.CopiesManagedMacro)
        {
            ShowEditor(new RawCodeEditorWindow("Clone to WCC", request.InitialText, request.LegacySave,
                isReadOnly: false, descriptionText: "This creates an editable WCC-owned copy; the source package remains unchanged."));
            return;
        }

        RawCodeEditorWindow? editor = null;
        long draftEpoch = 0;
        var closed = false;
        editor = new RawCodeEditorWindow(
            "Clone to WCC",
            request.InitialText,
            isReadOnly: false,
            descriptionText: "Create an editable WCC-owned copy with its required helpers and resources.",
            onSaveAsync: text =>
            {
                var epoch = draftEpoch;
                return request.SaveAsync(text, () => !closed && hostEpoch == _duplicateHostEpoch && ReferenceEquals(DataContext, vm)
                    && epoch == draftEpoch && editor?.DataContext is WmlEditorDocumentViewModel document && document.Text == text);
            });
        var document = (WmlEditorDocumentViewModel)editor.DataContext!;
        void DraftChanged(object? source, PropertyChangedEventArgs args)
        { if (args.PropertyName == nameof(WmlEditorDocumentViewModel.Text)) draftEpoch++; }
        document.PropertyChanged += DraftChanged;
        editor.Closed += (_, _) => { closed = true; document.PropertyChanged -= DraftChanged; };
        ShowEditor(editor);
    }

    private async void ViewOrEditClicked(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not PresetManagerWindowViewModel vm) return;
        var host = _duplicateHostEpoch;
        bool Current() => host == _duplicateHostEpoch && ReferenceEquals(DataContext, vm);
        var graphicalItem = vm.IsItemManager && !ReferenceEquals(sender, PresetSourceButton);
        if (await vm.CreateSourceDocumentForHostAsync(Current, graphicalItem ? WmlEditorClosePolicy.ExplicitApply :
                WmlEditorClosePolicy.ApplyOnClose) is not { } document) return;
        if (graphicalItem && ItemPresetArtworkEdit.TryCreate(document.Text) is { } item &&
            TopLevel.GetTopLevel(this) is Window itemOwner)
        {
            await new MapItemEditorWindow(document, item, vm.ItemArtwork()).ShowDialog(itemOwner);
            return;
        }
        var blocks = vm.IsAmlaManager ? AmlaPresetMacro.LiteralBlocks(document.Text) : [];
        if (ReferenceEquals(sender, PresetSourceButton) || blocks.Count == 0 || TopLevel.GetTopLevel(this) is not Window owner)
        {
            ShowEditor(!document.IsReadOnly && document.ClosePolicy == WmlEditorClosePolicy.ExplicitApply
                ? new ValidatedRawCodeEditorWindow(document) : new RawCodeEditorWindow(document));
            return;
        }

        var selected = blocks[0];
        if (blocks.Count > 1)
        {
            var options = blocks.Select((block, i) => vm.AmlaPickerContext!.CreateAmlaChoice(i.ToString(), block.Label, block.Image));
            var picker = new CatalogPickerWindow(new CatalogPickerWindowViewModel(options, null, false,
                "Choose advancement", "Choose an advancement from this preset."));
            await picker.ShowDialog(owner);
            if (!Current() || !picker.WasAccepted || !int.TryParse(picker.SelectedCsv, out var index)) return;
            selected = blocks[index];
        }
        var siblings = blocks.Where(block => block.Id is not null)
            .Select(block => vm.AmlaPickerContext!.CreateAmlaChoice(block.Id!, block.Label, block.Image)).ToArray();
        var result = await new AmlaEditorWindow(selected.Source, document.IsReadOnly, prerequisiteChoices: siblings,
            pickerContext: vm.AmlaPickerContext).ShowDialog<string?>(owner);
        if (!Current() || document.IsReadOnly || result is null || result == selected.Source) return;
        document.Text = selected.ReplaceIn(document.Text, result);
        if (!document.TryApply()) ShowEditor(new RawCodeEditorWindow(document));
    }

    private void DeleteClicked(object? sender, RoutedEventArgs e)
    {
        if (DataContext is PresetManagerWindowViewModel vm)
            vm.DeleteSelected();
    }

    private void ShowEditor(Window editor)
    {
        if (TopLevel.GetTopLevel(this) is Window owner)
            editor.Show(owner);
        else
            editor.Show();
    }
}

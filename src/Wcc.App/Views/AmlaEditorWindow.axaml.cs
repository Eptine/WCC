using System;
using System.Collections.Generic;
using Avalonia.Controls;
using Wcc.App.ViewModels;
using Wcc.App.ViewModels.Wcc;
using Wcc.Core.Units;

namespace Wcc.App.Views;

public partial class AmlaEditorWindow : Window
{
    private readonly UnitEffectsEditor _editor;
    public string? PresetName => _editor.PresetName;

    public AmlaEditorWindow() : this(AmlaEditorDocument.NewSource) { }

    public AmlaEditorWindow(string source, bool readOnly = false, string? presetName = null,
        IReadOnlyList<CatalogPickerOptionVm>? prerequisiteChoices = null, MainWindowViewModel? pickerContext = null,
        Func<string,AmlaEditorDocument>? readDocument = null)
    {
        InitializeComponent();
        _editor = new(source, readOnly, presetName, prerequisiteChoices, pickerContext, readDocument);
        _editor.Finished += result => Close(result);
        Content = _editor;
        Title = _editor.EditorTitle;
    }
}

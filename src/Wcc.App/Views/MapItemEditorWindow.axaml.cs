using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Wcc.App.ViewModels;
using Wcc.App.ViewModels.Wcc;
using Wcc.App.Views.Controls;
using Wcc.Core.Presets;
using Wcc.Core.Scenarios;
using Wcc.Core.Wml;

namespace Wcc.App.Views;

public partial class MapItemEditorWindow : Window
{
    public MapItemEditorWindow(WmlEditorDocumentViewModel draft) : this(draft, null) { }

    internal MapItemEditorWindow(WmlEditorDocumentViewModel draft, ItemPresetArtworkEdit? presetEdit = null,
        ScenarioMapItemArtwork? artwork = null, ScenarioWindowViewModel? scenario = null,
        WmlEditorReferenceContext? referenceContext = null, ScenarioMapItemRowVm? placement = null,
        Action<string, IReadOnlyList<string>>? placeNewItem = null, IReadOnlyList<string>? declaredDifficulties = null)
    {
        InitializeComponent();
        Title = draft.Title;
        var fields = new MapItemEditorFields(draft, presetEdit, artwork, scenario, referenceContext, placement, placeNewItem, declaredDifficulties);
        fields.Finished += Close;
        FieldsHost.Content = fields;
    }

    internal static System.Threading.Tasks.Task<string?> ChooseArtwork(Window owner, string? current, ScenarioMapItemArtwork? artwork, Action<string> showProblem) =>
        MapItemEditorFields.ChooseArtwork(owner, current, artwork, showProblem);
}

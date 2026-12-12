using Avalonia.Controls;
using Avalonia.Interactivity;
using Wcc.App.ViewModels;

namespace Wcc.App.Views;

public partial class AppShellWindow
{
    private async void AddMissingMacroClicked(object? sender, RoutedEventArgs args)
    {
        if (DataContext is not AppShellViewModel shell || sender is not Button button) return;
        button.IsEnabled = false;
        try
        {
            if (await shell.OpenMissingMacroEditorAsync() is not { } draft || !ReferenceEquals(DataContext, shell)) return;
            var editor = new RawCodeEditorWindow("Add macro — " + draft.Name, draft.Template,
                descriptionText: $"Save the definition in {draft.DestinationPath}. This definition can affect every call in the campaign.",
                initialSelectionStart: draft.Template.IndexOf('\n') + 1, onSaveAsync: draft.SaveAsync, asyncApplyLabel: "Save");
            await editor.ShowDialog(this);
        }
        finally { button.IsEnabled = true; }
    }

    private async void StageProblemFormattingClicked(object? sender, RoutedEventArgs args)
    {
        if (DataContext is AppShellViewModel shell) await shell.StageSelectedProblemFormattingAsync();
    }

    private async void StageMacroCorrectionClicked(object? sender, RoutedEventArgs args)
    {
        if (DataContext is AppShellViewModel shell) await shell.StageSelectedMacroNameCorrectionAsync();
    }
}

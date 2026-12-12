using Avalonia.Controls;
using Avalonia.Interactivity;
using Wcc.App.ViewModels;

namespace Wcc.App.Views.Controls;

public partial class UnitEditorView
{
    private void EditAbilityOverviewRawClicked(object? sender, RoutedEventArgs e) => OpenApplicationSource(false);
    private void EditSpecialOverviewRawClicked(object? sender, RoutedEventArgs e) => OpenApplicationSource(true);

    private void OpenApplicationSource(bool special)
    {
        if (DataContext is not MainWindowViewModel editor || TopLevel.GetTopLevel(this) is not Window owner) return;
        var row = special ? editor.SelectedAttackSpecialApplication : editor.SelectedAbilityApplication;
        if (row is null || editor.GetApplicationSource(row, special) is not { } source) return;
        var guard = editor.CaptureRawEditorApplyGuard();
        var window = new RawCodeEditorWindow((special ? "Weapon special · " : "Ability · ") + row.OverviewName, source.Text,
            onSave: source.Apply is null ? null : MainWindowViewModel.GuardRawEditorApply(
                () => ReferenceEquals(DataContext, editor) && guard(), source.Text, source.Apply),
            isReadOnly: source.Apply is null);
        window.Show(owner);
    }
}

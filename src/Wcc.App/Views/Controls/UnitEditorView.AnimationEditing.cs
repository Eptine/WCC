using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Interactivity;
using Wcc.App.ViewModels;
using Wcc.Core.References;

namespace Wcc.App.Views.Controls;

public partial class UnitEditorView
{
    private void OpenAnimationEditorClicked(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainWindowViewModel host || TopLevel.GetTopLevel(this) is not Window owner) return;
        ConfigureAnimationCanvas(host);
        if (host.CreateAnimationEditor(() => ReferenceEquals(DataContext, host)) is { } model)
            ShowAnimationEditor(host, owner, model);
    }

    private async void AddAnimationClicked(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainWindowViewModel host || !host.CanAddAnimation ||
            TopLevel.GetTopLevel(this) is not Window owner) return;
        var guard = host.CaptureRawEditorApplyGuard();
        var text = await AnimationSettingsWindow.CreateAsync(owner, host.AnimationAttackNames);
        if (text is null || !ReferenceEquals(host, DataContext) || !guard()) return;
        ConfigureAnimationCanvas(host);
        if (host.CreateNewAnimationEditor(text, () => ReferenceEquals(DataContext, host)) is { } model)
            ShowAnimationEditor(host, owner, model);
    }

    private static void ConfigureAnimationCanvas(MainWindowViewModel host)
    {
        if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime
            { MainWindow.DataContext: AppShellViewModel shell })
            host.AnimationCanvasSettings = shell.AnimationCanvasSettings;
    }

    private static void ShowAnimationEditor(MainWindowViewModel host, Window owner, AnimationEditorWindowViewModel model)
    {
        var animationWindow = new AnimationEditorWindow(model);
        model.EditSelectedImageAsync = async editor =>
        {
            if (editor.SelectedSourceFrame is not { } frame || !editor.CanEditSelectedFrame) return;
            var context = host.CaptureAnimationFrameImageContext(editor);
            var expression = editor.FrameImage;
            var resolution = context.Resolve(expression);
            if (!resolution.IsResolved)
            { editor.ReportStatus("Choose a resolved image clip to edit its image effects."); return; }
            var imageModel = new ImageEditorWindowViewModel(expression, resolution.ResolvedAbsolutePath,
                context.IsCurrent, context.RenderForReviewAsync);
            imageModel.ConfigureAttachmentRendering(context.InstallPath);
            imageModel.SetPreviewContext(context.CapturePreviewContext());
            imageModel.SetPreviewImageResolver(value => context.Resolve(value).ResolvedAbsolutePath);
            var result = await new ImageEditorWindow(imageModel).ShowDialog<string?>(animationWindow);
            if (result is not null && context.IsCurrent()) editor.TrySetSelectedFrameValue("image", result);
        };
        model.RefreshCapabilities();
        animationWindow.Show(owner);
    }
}

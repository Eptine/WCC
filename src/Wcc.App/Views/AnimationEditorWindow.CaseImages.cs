using System.Linq;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;

namespace Wcc.App.Views;

public partial class AnimationEditorWindow
{
    internal async void ReplaceVariationImagesClicked(object? sender, RoutedEventArgs e)
    {
        if (!_model.CanReplaceVariationImages || !_model.CommitSelectedFrame()) return;
        var source = _model.Document;
        var selected = _model.SelectedFrame;
        var files = await StorageProvider.OpenFilePickerAsync(new()
        {
            Title = "Replace this case’s images in file selection order",
            AllowMultiple = true,
            FileTypeFilter = [new FilePickerFileType("Images") { Patterns = TrackImagePatterns }]
        });
        if (files.Count == 0) return;
        if (_model.Document != source || _model.SelectedFrame != selected)
        { _model.ShowStatus("The selected case changed. Select its images again."); return; }
        var paths = files.Select(file => file.TryGetLocalPath()).OfType<string>().ToArray();
        if (paths.Length != files.Count) { _model.ShowStatus("Choose images from a local folder."); return; }
        await _model.ReplaceVariationImagesAsync(paths);
    }
}

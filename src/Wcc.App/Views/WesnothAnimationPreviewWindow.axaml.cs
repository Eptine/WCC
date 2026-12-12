using Avalonia.Controls;
using Avalonia.Interactivity;

namespace Wcc.App.Views;

public partial class WesnothAnimationPreviewWindow : Window
{
    public WesnothAnimationPreviewWindow() => InitializeComponent();
    private void CloseClicked(object? sender, RoutedEventArgs e) => Close();
}

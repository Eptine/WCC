using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Wcc.App.ViewModels;

namespace Wcc.App.Views;

public partial class EventGraphNodeListWindow : Window
{
    public EventGraphNodeListWindow() => InitializeComponent();

    public EventGraphNodeListWindow(EventNodeGraphWindowViewModel model) : this()
    {
        DataContext = model;
        EventGraphNodes.SelectedItem = model.SelectedNode;
        Opened += (_, _) => EventGraphNodes.ScrollIntoView(model.SelectedNode);
    }

    private void CloseList(object? sender, RoutedEventArgs args) => Close();
    private void ShowSelected(object? sender, RoutedEventArgs args) => Close(EventGraphNodes.SelectedItem);
    private void ShowNode(object? sender, TappedEventArgs args) => Close(EventGraphNodes.SelectedItem);
    private void NodeKeyDown(object? sender, KeyEventArgs args)
    {
        if (args.Key != Key.Enter) return;
        Close(EventGraphNodes.SelectedItem);
        args.Handled = true;
    }
}

using System;
using System.IO;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Wcc.App.ViewModels;

namespace Wcc.App.Views;

public partial class AppShellWindow
{
    private async void RemoveUnitDefinitionClicked(object? sender,RoutedEventArgs args)
    {
        if (DataContext is not AppShellViewModel shell || shell.CaptureSidebarUnitRemoval() is not { } target) return;
        var source = target.Removal.Source.Path;
        var body = new StackPanel { Margin=new Thickness(16),Spacing=12 };
        body.Children.Add(new TextBlock { Text=$"Remove the definition of {target.Removal.Id} from {Path.GetFileName(source)}?",
            TextWrapping=TextWrapping.Wrap,FontWeight=FontWeight.Bold });
        body.Children.Add(new TextBlock { Text=source,TextWrapping=TextWrapping.Wrap });
        body.Children.Add(new TextBlock { Text="The CFG stays in the campaign. References to this unit ID may need updating.",
            TextWrapping=TextWrapping.Wrap });
        if (target.SavePendingFirst) body.Children.Add(new TextBlock { Text="There are unsaved edits. Confirming runs Global Save for all pending edits before removing this definition.",
            TextWrapping=TextWrapping.Wrap });
        var buttons=new StackPanel { Orientation=Orientation.Horizontal,HorizontalAlignment=HorizontalAlignment.Right,Spacing=8 };
        var cancel=new Button { Content="Cancel", IsCancel=true };
        var remove=new Button { Content=target.SavePendingFirst ? "Save and remove definition" : "Remove definition" };
        buttons.Children.Add(cancel); buttons.Children.Add(remove); body.Children.Add(buttons);
        var dialog=new Window { Title="Remove unit definition",SizeToContent=SizeToContent.Height,Width=460,
            CanResize=false,WindowStartupLocation=WindowStartupLocation.CenterOwner,Content=body };
        cancel.Click+=(_,_)=>dialog.Close(false);
        remove.Click+=(_,_)=>dialog.Close(true);
        if (await dialog.ShowDialog<bool>(this) && ReferenceEquals(DataContext,shell))
            await shell.RemoveSidebarUnitDefinitionAsync(target);
    }
}

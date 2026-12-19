using System;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Wcc.App.ViewModels;
using Wcc.Core.Scenarios;

namespace Wcc.App.Views;

public partial class EventNodeGraphWindow
{
    // Shared map/unit providers belong to the outer graph. Open their modal
    // windows on the path from which the user invoked the picker.
    internal EventNodeGraphWindow ActivePathWindow =>
        OwnedWindows.OfType<EventNodeGraphWindow>().LastOrDefault(window => window.IsVisible)?.ActivePathWindow ?? this;

    private async void EditConditionWml(object? sender, RoutedEventArgs args)
    {
        if (_model?.SelectedNode is { IsCondition: true } node) await OpenPredicate(node);
    }

    private async Task OpenPredicate(EventDialogueNodeVm node)
    {
        if (!node.CanEdit || node.Conditional is not { } condition) return;
        await new ValidatedRawCodeEditorWindow("Filter condition", node.RawPredicateDraft ?? condition.Predicate,
            "Enter the condition tags that Wesnoth evaluates inside [if].",
            text => condition.WithPredicate(text) is null ? "Enter complete WML condition tags." : null,
            text =>
            {
                if (!ReferenceEquals(_model?.SelectedNode, node) || condition.WithPredicate(text) is null) return;
                node.FilterCategory = "Custom WML";
                node.RawPredicateDraft = text;
            }).ShowDialog(this);
    }

}

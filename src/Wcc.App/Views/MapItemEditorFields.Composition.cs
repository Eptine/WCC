using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;
using Wcc.App.ViewModels;
using Wcc.Core.Presets;
using Wcc.Core.Scenarios;

namespace Wcc.App.Views;

public sealed record MapItemPresetEventRow(ItemPresetEvent Event, string Origin = "", bool IsShared = false,
    string? LinkedSymbol = null, int LinkIndex = -1)
{
    public bool HasOrigin => Origin.Length != 0;
    public string Name => Event.Name;
    public string Trigger => Event.Trigger;
    public string Actions => Event.Actions;
}

public partial class MapItemEditorFields
{
    private readonly CampaignPresetCreationForm? _composition;
    private readonly Action? _reloadSource;

    internal static MapItemEditorFields? ForCampaignPreset(CampaignPresetCreationForm form,
        WmlEditorDocumentViewModel draft, Action reload)
    {
        var link = ItemPresetArtworkEdit.ReadReferences(draft.Text).FirstOrDefault(reference => reference.IsBase);
        var source = link is null ? null : form.AvailableItemReferences().FirstOrDefault(entry =>
            entry.Role == WccCampaignLocalPresetRole.Item && entry.Name == link.Symbol);
        var seen = new HashSet<Guid>();
        while (source?.Payload?.Item?.BaseItem is { } next && seen.Add(source.Id)) source = next;
        var item = source?.Payload?.Item;
        var external = item is null ? ReadExternal(form, draft.Text, link) : item.ExternalBase;
        var inherited = external?.ItemText ?? (item is null ? null : ItemPresetArtworkEdit.ForManagedItem(
            CampaignItemPresetContent.EditorSource(item.Body))?.ItemText);
        var edit = ItemPresetArtworkEdit.ForManagedItem(draft.Text, inherited ?? CampaignItemPresetContent.NewBody);
        if (edit is null) return null;
        var fields = new MapItemEditorFields(draft, edit, form.ItemArtwork, difficultyProvider: () => form.EventDeclaredDifficultyDefines,
            composition: form, reloadSource: reload);
        if (external is { ItemTexts.Count: > 1 }) fields.ShowInheritedLayers(external);
        fields.Embed();
        return fields;
    }

    private void ShowInheritedLayers(CampaignExternalItemBase source)
    {
        var layers = source.ItemTexts.Select(text => new MapItemAppearanceDraft(text)).ToArray();
        ArtworkLayer.ItemsSource = layers.Select((layer, index) =>
        {
            var image = layer.Fields["image"].Value;
            var halo = MapItemAppearanceDraft.FirstHaloFrame(layer.Fields["halo"].Value);
            var name = CampaignLocalPresetRow.FileName(image.Length > 0 ? image : halo);
            return string.IsNullOrEmpty(name) ? $"Layer {index + 1}" : $"{index + 1} · {name}";
        }).ToArray();
        ArtworkLayer.SelectedIndex = source.ItemTexts.ToList().IndexOf(source.ItemText);
        ArtworkLayer.SelectionChanged += (_, _) =>
        {
            if (ArtworkLayer.SelectedIndex is var index && index >= 0 && index < layers.Length)
                DisplayAppearance(layers[index]);
        };
        ArtworkLayerRow.IsVisible = true;
    }

    private static CampaignExternalItemBase? ReadExternal(CampaignPresetCreationForm form, string text, ItemPresetReference? link)
    {
        if (link is null || form.ExternalItems is null) return null;
        try { return form.ExternalItems.Resolve(text.Substring(link.Offset, link.Length)); }
        catch (ArgumentException) { return null; }
    }

    private void RefreshCompositionControls()
    {
        if (_composition is null) return;
        ItemReferenceActions.IsVisible = PickEventReference.IsVisible = true;
        var available = _composition.AvailableItemReferences();
        var link = ItemPresetArtworkEdit.ReadReferences(_draft.Text).FirstOrDefault(reference => reference.IsBase);
        OwnItemArtwork.IsVisible = BaseItemLabel.IsVisible = link is not null;
        BaseItemLabel.Text = link is null ? "" : available.Any(entry => entry.Name == link.Symbol && entry.Role == WccCampaignLocalPresetRole.Item) ||
            ReadExternal(_composition, _draft.Text, link) is not null
            ? "From " + link.Symbol : link.Symbol + " (unavailable in this scope)";
        PickItemReference.IsEnabled = _composition.ExternalItemChoices is not null || available.Any(entry => entry.Role == WccCampaignLocalPresetRole.Item);
        PickEventReference.IsEnabled = available.Any(entry => entry.Role == WccCampaignLocalPresetRole.Event);
        ToolTip.SetTip(PickItemReference, PickItemReference.IsEnabled ? "Use the artwork, settings and linked events from a campaign, Core or add-on item preset."
            : "Save an item preset available in this scope to use it here.");
        ToolTip.SetTip(PickEventReference, PickEventReference.IsEnabled ? "Register a saved event with its original trigger and filters."
            : "Save an event preset available in this scope to use it here.");
    }

    private async void PickReferenceClicked(object? sender, RoutedEventArgs args)
    {
        if (_composition is null || _reloadSource is null) return;
        var role = ReferenceEquals(sender, PickItemReference) ? WccCampaignLocalPresetRole.Item : WccCampaignLocalPresetRole.Event;
        try
        {
            ((Button)sender!).IsEnabled = false;
            IReadOnlyList<CampaignItemBaseOption> external = role == WccCampaignLocalPresetRole.Item &&
                _composition.ExternalItemChoices is { } items ? await items.Value : [];
            if (!this.IsAttachedToVisualTree() || _composition.BeginItemReferencePick(role, external) is not { } pickerModel) return;
            var picker = new WccCampaignPresetPickerWindow(pickerModel) { Title = pickerModel.TitleText };
            await picker.ShowDialog(Owner);
            if (!this.IsAttachedToVisualTree() || !picker.WasAccepted || !pickerModel.Binding.IsCurrent) return;
            if (role == WccCampaignLocalPresetRole.Item)
            {
                string invocation;
                if (external.FirstOrDefault(row => row.Key == picker.SelectedCsv) is { } selected)
                {
                    if (await PickArguments(selected) is not { } call) return;
                    invocation = call;
                }
                else if (pickerModel.GetPresetSelection() is { } managed) invocation = "{" + managed.Entry.Name + " {X} {Y}}";
                else return;
                if (!this.IsAttachedToVisualTree() || !pickerModel.Binding.IsCurrent || !Prepare() || CurrentPlacement() is not { } placement) return;
                if (!placement.HasInheritedArtwork) _composition.PreviousOwnArtwork = placement.ItemText;
                _draft.Text = placement.UsePlacementInvocation(invocation);
            }
            else if (pickerModel.GetPresetSelection() is { } choice && Prepare())
                _draft.Text = ItemPresetArtworkEdit.AddEventReference(_draft.Text, choice.Entry.Name);
            else return;
            _reloadSource();
        }
        catch (Exception issue) when (issue is ArgumentException or InvalidOperationException) { ShowProblem(issue.Message); }
        finally { if (this.IsAttachedToVisualTree()) RefreshCompositionControls(); }
    }

    private async System.Threading.Tasks.Task<string?> PickArguments(CampaignItemBaseOption selected)
    {
        var preset = selected.Preset;
        string Validate(IReadOnlyDictionary<string, string> values)
        {
            var invocation = MapItemPlacementSource.ForwardedInvocation(preset, values);
            if (_composition?.ExternalItems is not { } sources || !sources.Contains(preset.Name, selected.Path, selected.StartLine))
                throw new InvalidOperationException("The selected definition changed. Reopen Pick item.");
            var chosen = sources.Resolve(invocation);
            if (!string.Equals(chosen.Definition.Source.Path, selected.Path, OperatingSystem.IsWindows()
                    ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal) ||
                chosen.Definition.Source.Text.AsSpan(0, chosen.Definition.StartOffset).Count('\n') != selected.StartLine)
                throw new InvalidOperationException("This symbol resolves to a different definition in the selected campaign.");
            return invocation;
        }
        var operands = preset.Parameters.Where((_, index) => index != preset.XArgument && index != preset.YArgument).ToArray();
        if (operands.Length == 0) return Validate(new Dictionary<string, string>());
        var dialog = new Window { Title = preset.Name, Classes = { "wccShell" }, Width = 470, Height = 355,
            MinWidth = 340, MinHeight = 250, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        var fields = new StackPanel { Spacing = 6 };
        var boxes = new Dictionary<string, TextBox>(StringComparer.Ordinal);
        foreach (var parameter in operands)
        {
            fields.Children.Add(new TextBlock { Text = parameter, Classes = { "sectionHeading" } });
            var box = new TextBox { Watermark = parameter };
            ToolTip.SetTip(box, $"Value supplied to {parameter} each time this item is placed.");
            fields.Children.Add(box);
            boxes.Add(parameter, box);
        }
        var problem = new TextBlock { Foreground = Brushes.IndianRed, TextWrapping = TextWrapping.Wrap, IsVisible = false };
        fields.Children.Add(problem);
        var cancel = new Button { Content = "Cancel", IsCancel = true };
        cancel.Click += (_, _) => dialog.Close();
        var accept = new Button { Content = "Use item", Classes = { "primary" }, IsDefault = true };
        accept.Click += (_, _) =>
        {
            try { dialog.Close(Validate(boxes.ToDictionary(pair => pair.Key, pair => pair.Value.Text ?? ""))); }
            catch (Exception issue) when (issue is ArgumentException or InvalidOperationException)
            { problem.Text = issue.Message; problem.IsVisible = true; problem.BringIntoView(); }
        };
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 8, Margin = new Avalonia.Thickness(0, 10, 0, 0), Children = { cancel, accept } };
        DockPanel.SetDock(actions, Dock.Bottom);
        dialog.Content = new DockPanel { Margin = new Avalonia.Thickness(16), Children = { actions, new ScrollViewer { Content = fields } } };
        return await dialog.ShowDialog<string?>(Owner);
    }

    private void RestoreOwnArtworkClicked(object? sender, RoutedEventArgs args)
    {
        if (_composition is null || !Prepare() || CurrentPlacement() is not { HasInheritedArtwork: true } placement) return;
        _draft.Text = placement.ChangePlacement(null, _composition.PreviousOwnArtwork);
        _reloadSource?.Invoke();
    }

    private ItemPresetArtworkEdit? CurrentPlacement() =>
        ItemPresetArtworkEdit.ForManagedItem(_draft.Text, _preset?.ItemText ?? CampaignItemPresetContent.NewBody);

    private bool RemoveEventReference(MapItemPresetEventRow row)
    {
        if (!row.IsShared) return false;
        if (row.LinkedSymbol is null || !Prepare()) return true;
        var link = ItemPresetArtworkEdit.ReadReferences(_draft.Text).Where(reference => !reference.IsBase).ElementAtOrDefault(row.LinkIndex);
        if (link is not null && link.Symbol == row.LinkedSymbol)
        {
            _draft.Text = _draft.Text.Remove(link.Offset, link.Length);
            _reloadSource?.Invoke();
        }
        return true;
    }

    private IReadOnlyList<MapItemPresetEventRow> VisibleEventRows(string source, IReadOnlyList<ItemPresetEvent> events)
    {
        if (_composition is null) return events.Select(entry => new MapItemPresetEventRow(entry)).ToArray();
        var choices = _composition.AvailableItemReferences();
        return Rows(source, events, null, choices, new HashSet<Guid>()).ToArray();

        IEnumerable<MapItemPresetEventRow> Rows(string text, IReadOnlyList<ItemPresetEvent> native,
            string? inheritedFrom, IReadOnlyList<WccCampaignLocalPresetEntry> choices, HashSet<Guid> path)
        {
            var result = native.Select(row => (row.Offset, Row: new MapItemPresetEventRow(row, inheritedFrom ?? "This preset",
                IsShared: inheritedFrom is not null))).ToList();
            var linkIndex = 0;
            foreach (var link in ItemPresetArtworkEdit.ReadReferences(text))
            {
                var role = link.IsBase ? WccCampaignLocalPresetRole.Item : WccCampaignLocalPresetRole.Event;
                var selected = choices.FirstOrDefault(entry => entry.Role == role && entry.Name == link.Symbol);
                if (link.IsBase)
                {
                    if (selected is null)
                    {
                        if (ReadExternal(_composition, text, link) is { } external)
                        {
                            var eventText = CampaignItemPresetContent.EditorSource(string.Join("\n", external.EventTexts));
                            result.AddRange(ItemPresetArtworkEdit.ReadEvents(eventText).Select(row =>
                                (link.Offset, new MapItemPresetEventRow(row, "From " + link.Symbol, true))));
                        }
                        continue;
                    }
                    if (!path.Add(selected.Id)) continue;
                    var source = selected.DefinitionRange.Text;
                    var inherited = Rows(source, ItemPresetArtworkEdit.ReadEvents(source), "From " + selected.Name, choices, path);
                    result.AddRange(inherited.Select(row => (link.Offset, row)));
                    path.Remove(selected.Id);
                }
                else
                {
                    var row = selected is null ? null : ItemPresetArtworkEdit.ReadEvents(selected.DefinitionRange.Text).FirstOrDefault();
                    row ??= new(0, link.Offset, "{" + link.Symbol + "}", link.Symbol, "Unavailable", "");
                    var origin = inheritedFrom is null ? link.Symbol : inheritedFrom + " · " + link.Symbol;
                    result.Add((link.Offset, new(row, origin, true, inheritedFrom is null ? link.Symbol : null, linkIndex++)));
                }
            }
            return result.OrderBy(pair => pair.Offset).Select(pair => pair.Row);
        }
    }
}

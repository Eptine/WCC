using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Templates;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace Wcc.App.Views.Controls;

/// <summary>Explicit action meanings with reviewed, bundled artwork; never inferred from button text.</summary>
public enum WccActionIcon
{
    None, Add, Remove, Delete, Copy, Browse, Info, Help, Close, Undo, Redo,
    Previous, Next, Up, Down, Preview, Play, Pause, Stop, Settings,
    Accept, Edit, EditCode, FieldSettings, Locate, Manage, Preset, Reset, Save, Select, ViewCode, ImageEditor, Tester,
    Arrange, NodeList, EditEvent, EditLinkedEvent, EditEventRaw, PresetManager, AddPreset, EditPreset, PickPreset,
    AddAnimation, EditAnimation, RemoveAnimation, PickAnimation, Animation, AddCode, PickCode, RemoveCode, Code, Refresh, Custom
}

public enum WccFieldStatusIcon { None, Absent, Macro, Override, Unresolved, Value }
public enum WccEditorTabIcon { None, InitialSettings, MapEvents }

/// <summary>
/// Opt-in button content presentation. The original Content, bindings, command,
/// native control template and focus behavior remain owned by the button.
/// </summary>
public sealed class WccButtonIcon : AvaloniaObject
{
    public static readonly AttachedProperty<WccActionIcon> ActionProperty =
        AvaloniaProperty.RegisterAttached<WccButtonIcon, Button, WccActionIcon>("Action");
    public static readonly AttachedProperty<bool> ShowLabelProperty =
        AvaloniaProperty.RegisterAttached<WccButtonIcon, Button, bool>("ShowLabel");
    public static readonly AttachedProperty<bool> IsCompactProperty =
        AvaloniaProperty.RegisterAttached<WccButtonIcon, Button, bool>("IsCompact", true);
    public static readonly AttachedProperty<double> IconSizeProperty =
        AvaloniaProperty.RegisterAttached<WccButtonIcon, Button, double>("IconSize", 25);
    public static readonly AttachedProperty<WccFieldStatusIcon> FieldStatusProperty =
        AvaloniaProperty.RegisterAttached<WccButtonIcon, Button, WccFieldStatusIcon>("FieldStatus");
    public static readonly AttachedProperty<bool> IsBlockedProperty =
        AvaloniaProperty.RegisterAttached<WccButtonIcon, Button, bool>("IsBlocked");
    public static readonly AttachedProperty<WccEditorTabIcon> TabProperty =
        AvaloniaProperty.RegisterAttached<WccButtonIcon, Button, WccEditorTabIcon>("Tab");
    public static readonly AttachedProperty<bool> IsSelectedProperty =
        AvaloniaProperty.RegisterAttached<WccButtonIcon, Button, bool>("IsSelected");
    public static readonly AttachedProperty<bool> HasPendingChangesProperty =
        AvaloniaProperty.RegisterAttached<WccButtonIcon, Button, bool>("HasPendingChanges", true);

    private static readonly ConditionalWeakTable<Button, Presentation> Presentations = new();
    private static readonly Dictionary<string, Bitmap> Images = new(StringComparer.Ordinal);

    static WccButtonIcon()
    {
        ActionProperty.Changed.AddClassHandler<Button>((button, _) => Update(button));
        ShowLabelProperty.Changed.AddClassHandler<Button>((button, _) => Update(button));
        IsCompactProperty.Changed.AddClassHandler<Button>((button, _) => Update(button));
        IconSizeProperty.Changed.AddClassHandler<Button>((button, _) => Update(button));
        FieldStatusProperty.Changed.AddClassHandler<Button>((button, _) => Update(button));
        IsBlockedProperty.Changed.AddClassHandler<Button>((button, _) => Update(button));
        TabProperty.Changed.AddClassHandler<Button>((button, _) => Update(button));
        IsSelectedProperty.Changed.AddClassHandler<Button>((button, _) => Update(button));
        HasPendingChangesProperty.Changed.AddClassHandler<Button>((button, _) => Update(button));
    }

    private WccButtonIcon() { }
    public static WccActionIcon GetAction(Button button) => button.GetValue(ActionProperty);
    public static void SetAction(Button button, WccActionIcon action) => button.SetValue(ActionProperty, action);
    public static bool GetShowLabel(Button button) => button.GetValue(ShowLabelProperty);
    public static void SetShowLabel(Button button, bool value) => button.SetValue(ShowLabelProperty, value);
    public static bool GetIsCompact(Button button) => button.GetValue(IsCompactProperty);
    public static void SetIsCompact(Button button, bool value) => button.SetValue(IsCompactProperty, value);
    public static double GetIconSize(Button button) => button.GetValue(IconSizeProperty);
    public static void SetIconSize(Button button, double value) => button.SetValue(IconSizeProperty, value);
    public static WccFieldStatusIcon GetFieldStatus(Button button) => button.GetValue(FieldStatusProperty);
    public static void SetFieldStatus(Button button, WccFieldStatusIcon value) => button.SetValue(FieldStatusProperty, value);
    public static bool GetIsBlocked(Button button) => button.GetValue(IsBlockedProperty);
    public static void SetIsBlocked(Button button, bool value) => button.SetValue(IsBlockedProperty, value);
    public static WccEditorTabIcon GetTab(Button button) => button.GetValue(TabProperty);
    public static void SetTab(Button button, WccEditorTabIcon value) => button.SetValue(TabProperty, value);
    public static bool GetIsSelected(Button button) => button.GetValue(IsSelectedProperty);
    public static void SetIsSelected(Button button, bool value) => button.SetValue(IsSelectedProperty, value);
    public static bool GetHasPendingChanges(Button button) => button.GetValue(HasPendingChangesProperty);
    public static void SetHasPendingChanges(Button button, bool value) => button.SetValue(HasPendingChangesProperty, value);

    private static void Update(Button button)
    {
        if (GetAction(button) == WccActionIcon.None && GetFieldStatus(button) == WccFieldStatusIcon.None && GetTab(button) == WccEditorTabIcon.None)
        {
            if (Presentations.TryGetValue(button, out var prior))
            { Presentations.Remove(button); prior.Dispose(); }
            return;
        }
        Presentations.GetValue(button, static owner => new Presentation(owner)).Refresh();
    }

    private static Bitmap? ArtworkFor(Button button)
    {
        const string custom = "avares://Wcc.App/Assets/Wcc/Icons/";
        const string engine = "avares://Wcc.App/Assets/Wesnoth/UI/icons/action/";
        var action = GetAction(button);
        var enabled = button.IsEffectivelyEnabled;
        var pressed = enabled && button.IsPressed;
        var hover = enabled && button.IsPointerOver;
        var state = pressed ? "_pressed" : hover ? "_hover" : "";
        if (GetTab(button) is { } tab && tab != WccEditorTabIcon.None)
        {
            var selected = enabled && (GetIsSelected(button) || pressed);
            var file = tab == WccEditorTabIcon.InitialSettings
                ? selected ? "IS_active" : hover ? "IS_hover" : "IS_inactive"
                : selected ? "ME_active" : hover ? "ME_hover" : "ME_inactive";
            return ImageFor(custom + file + ".png");
        }

        if (GetFieldStatus(button) is { } status && status != WccFieldStatusIcon.None)
            return Ordinary(custom + "Fields/status_" + status.ToString().ToLowerInvariant() +
                (GetIsBlocked(button) ? "_blocked.png" : ".png"));
        if (action == WccActionIcon.Save)
        {
            if (!enabled || !GetHasPendingChanges(button)) return ImageFor(custom + "save_inactive.png");
            return pressed ? ImageFor(custom + "save_pressed.png") : Ordinary(custom + "save_pending.png");
        }
        if (action == WccActionIcon.Accept)
            return ImageFor(custom + "Buttons/accept" + (state.Length == 0 ? "_accept" : state) + ".png");
        if (action == WccActionIcon.Close)
            return ImageFor(custom + "Buttons/decline" + state + ".png");
        if (action == WccActionIcon.Help || action == WccActionIcon.Stop)
            return Ordinary(engine + (action == WccActionIcon.Help ? "help_25.png" : "stop_25.png"));

        var fileName = action switch
        {
            WccActionIcon.Add => "Buttons/add",
            WccActionIcon.Remove => "Buttons/remove",
            WccActionIcon.Delete => "Buttons/delete",
            WccActionIcon.Copy => "Buttons/copy",
            WccActionIcon.Browse => "Buttons/openFile",
            WccActionIcon.Info => "Buttons/information",
            WccActionIcon.Undo => "Buttons/undo",
            WccActionIcon.Redo => "Buttons/redo",
            WccActionIcon.Previous => "Buttons/arrow_left",
            WccActionIcon.Next => "Buttons/arrow_right",
            WccActionIcon.Up => "Buttons/arrow_up",
            WccActionIcon.Down => "Buttons/arrow_down",
            WccActionIcon.Preview => "Buttons/visibility_show",
            WccActionIcon.Play => "AnimationEditor/play_play",
            WccActionIcon.Pause => "AnimationEditor/play_pause",
            WccActionIcon.Settings => "settings",
            WccActionIcon.Edit => "Buttons/edit",
            WccActionIcon.EditCode => "code_edit",
            WccActionIcon.FieldSettings => "Fields/settings",
            WccActionIcon.Locate => "locate",
            WccActionIcon.Manage => "Manage",
            WccActionIcon.Preset or WccActionIcon.PickPreset => "Presets/presetsPick",
            WccActionIcon.Reset => "Buttons/reset",
            WccActionIcon.Select => "Buttons/select",
            WccActionIcon.ViewCode => "code_view",
            WccActionIcon.ImageEditor => "ImageEditor/ImageEditor",
            WccActionIcon.Tester => "Tester",
            WccActionIcon.Arrange => "EventEditor/Arrange",
            WccActionIcon.NodeList => "EventEditor/NodeList",
            WccActionIcon.EditEvent => "EventEditor/EditEvent",
            WccActionIcon.EditLinkedEvent => "EventEditor/EditEventLink",
            WccActionIcon.EditEventRaw => "EventEditor/EditEventRaw",
            WccActionIcon.PresetManager => "Presets/presets",
            WccActionIcon.AddPreset => "Presets/presetsAdd",
            WccActionIcon.EditPreset => "Presets/presetsEdit",
            WccActionIcon.AddAnimation => "AnimationEditor/animation_add",
            WccActionIcon.EditAnimation => "AnimationEditor/animation_edit",
            WccActionIcon.RemoveAnimation => "AnimationEditor/animation_remove",
            WccActionIcon.PickAnimation => "AnimationEditor/animation_pick",
            WccActionIcon.Animation => "AnimationEditor/animation_animation",
            WccActionIcon.AddCode => "code_add",
            WccActionIcon.PickCode => "code_pick",
            WccActionIcon.RemoveCode => "code_remove",
            WccActionIcon.Code => "code_code",
            WccActionIcon.Refresh => "Buttons/refresh",
            WccActionIcon.Custom => "Buttons/custom",
            _ => throw new ArgumentOutOfRangeException(nameof(action))
        };
        return Ordinary(custom + fileName + ".png");

        Bitmap? Ordinary(string path) => ImageFor(path) is { } bitmap ? WccIconTint.ForButton(bitmap, button) : null;
    }

    private static Bitmap? ImageFor(string path)
    {
        lock (Images)
        {
            if (Images.TryGetValue(path, out var bitmap)) return bitmap;
            try
            {
                // These fixed application assets never depend on a live install,
                // package/profile, image-import path or mutable Library record.
                var loader = new StandardAssetLoader();
                using var stream = loader.Open(new Uri(path));
                bitmap = new Bitmap(stream);
                Images.Add(path, bitmap);
                return bitmap;
            }
            catch (Exception failure) when (failure is System.IO.IOException or InvalidOperationException
                or ArgumentException or NotSupportedException)
            { return null; }
        }
    }

    private sealed class Presentation : IDisposable
    {
        private readonly Button _button;
        private readonly IDisposable? _templateLease;
        private readonly List<IDisposable> _compactLeases = [];
        private readonly List<WeakReference<StackPanel>> _views = [];
        private IDisposable? _nameLease, _tipLease;
        private bool _subscribed, _refreshing, _disposed;
        private bool? _canShowIcon;

        public Presentation(Button button)
        {
            _button = button;
            var template = new FuncDataTemplate(_ => true, (_, _) => BuildView());
            // A reversible presentation overlay leaves existing values/bindings
            // in the store. Removing the opt-in reveals their current values.
            _templateLease = button.SetValue(ContentControl.ContentTemplateProperty, template, BindingPriority.Animation);
            button.AttachedToVisualTree += Attached;
            button.DetachedFromVisualTree += Detached;
            Subscribe();
        }

        private Control BuildView()
        {
            var panel = new StackPanel
            {
                Orientation = Orientation.Horizontal, Spacing = 6,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                IsHitTestVisible = false
            };
            panel.Children.Add(new Image { Width = 25, Height = 25, Stretch = Stretch.Uniform, IsHitTestVisible = false });
            panel.Children.Add(new ContentPresenter
            {
                RecognizesAccessKey = true,
                VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false
            });
            _views.Add(new(panel));
            RefreshView(panel);
            return panel;
        }

        public void Refresh()
        {
            if (_disposed || _refreshing) return;
            _refreshing = true;
            try
            {
                RefreshViews();
                foreach (var lease in _compactLeases) lease.Dispose();
                _compactLeases.Clear();
                if (GetIsCompact(_button) && !GetShowLabel(_button) && _canShowIcon != false)
                {
                    var width = double.IsNaN(_button.Width) ? 28 : Math.Min(_button.Width, 28);
                    var height = double.IsNaN(_button.Height) ? 28 : Math.Min(_button.Height, 28);
                    Add(_button.SetValue(Layoutable.WidthProperty, width, BindingPriority.Animation));
                    Add(_button.SetValue(Layoutable.MinWidthProperty, width, BindingPriority.Animation));
                    Add(_button.SetValue(Layoutable.HeightProperty, height, BindingPriority.Animation));
                    Add(_button.SetValue(Layoutable.MinHeightProperty, height, BindingPriority.Animation));
                    Add(_button.SetValue(Button.PaddingProperty, new Thickness(0), BindingPriority.Animation));
                }
                // Measure against the current mode, after releasing any compact
                // overlay. Native toolbar and rail dimensions remain owned by XAML.
                RefreshViews();
                RefreshAccessibility();
            }
            finally { _refreshing = false; }
            void Add(IDisposable? lease) { if (lease is not null) _compactLeases.Add(lease); }
        }

        private void RefreshViews()
        {
            for (var index = _views.Count - 1; index >= 0; index--)
                if (_views[index].TryGetTarget(out var view)) RefreshView(view);
                else _views.RemoveAt(index);
        }

        private void RefreshView(StackPanel panel)
        {
            if (_disposed) return;
            var image = (Image)panel.Children[0];
            image.Source = ArtworkFor(_button);
            image.IsVisible = image.Source is not null;
            var hasDedicatedState = GetFieldStatus(_button) != WccFieldStatusIcon.None || GetTab(_button) != WccEditorTabIcon.None
                || GetAction(_button) == WccActionIcon.Save;
            image.Opacity = _button.IsEffectivelyEnabled || hasDedicatedState ? 1 : 0.45;
            // Keep the complete source canvas. Larger rail artwork is explicit;
            // ordinary field/list icons keep their existing 25px presentation.
            var size = GetIconSize(_button);
            if (!double.IsFinite(size) || size <= 0) size = 25;
            var width = double.IsNaN(_button.Width) ? size : Math.Max(1, _button.Width - _button.BorderThickness.Left - _button.BorderThickness.Right - _button.Padding.Left - _button.Padding.Right);
            var height = double.IsNaN(_button.Height) ? size : Math.Max(1, _button.Height - _button.BorderThickness.Top - _button.BorderThickness.Bottom - _button.Padding.Top - _button.Padding.Bottom);
            image.Width = image.Height = Math.Min(size, Math.Min(width, height));
            var label = (ContentPresenter)panel.Children[1];
            label.ContentTemplate = _button.GetBaseValue(ContentControl.ContentTemplateProperty).GetValueOrDefault();
            label.Content = _button.Content;
            label.IsVisible = GetShowLabel(_button) || image.Source is null;
            var changed = _canShowIcon != image.IsVisible;
            _canShowIcon = image.IsVisible;
            if (changed && !_refreshing) Refresh();
        }

        private void RefreshAccessibility()
        {
            _nameLease?.Dispose(); _nameLease = null;
            _tipLease?.Dispose(); _tipLease = null;
            var fallback = GetFieldStatus(_button) != WccFieldStatusIcon.None ? GetFieldStatus(_button).ToString()
                : GetTab(_button) != WccEditorTabIcon.None ? GetTab(_button).ToString() : GetAction(_button).ToString();
            var label = HumanText(ToolTip.GetTip(_button)) ?? HumanText(_button.Content) ?? fallback;
            if (!_button.IsSet(AutomationProperties.NameProperty)
                && BindingOperations.GetBindingExpressionBase(_button, AutomationProperties.NameProperty) is null)
                _nameLease = _button.SetValue(AutomationProperties.NameProperty, label, BindingPriority.Style);
            if (!_button.IsSet(ToolTip.TipProperty)
                && BindingOperations.GetBindingExpressionBase(_button, ToolTip.TipProperty) is null)
                _tipLease = _button.SetValue(ToolTip.TipProperty, label, BindingPriority.Style);
        }

        private static string? HumanText(object? value) => value is string text && text.Any(char.IsLetterOrDigit) ? text : null;
        private void Subscribe()
        { if (!_subscribed && !_disposed) { _button.PropertyChanged += Changed; _subscribed = true; } }
        private void Attached(object? sender, VisualTreeAttachmentEventArgs args) { Subscribe(); Refresh(); }
        private void Detached(object? sender, VisualTreeAttachmentEventArgs args)
        { _button.PropertyChanged -= Changed; _subscribed = false; }
        private void Changed(object? sender, AvaloniaPropertyChangedEventArgs args)
        {
            if (_disposed || _refreshing) return;
            if (args.Property == ContentControl.ContentProperty || args.Property == ContentControl.ContentTemplateProperty || args.Property == ToolTip.TipProperty
                || args.Property == AutomationProperties.NameProperty) Refresh();
            else if (args.Property == Button.IsPressedProperty || args.Property == InputElement.IsPointerOverProperty
                || args.Property == InputElement.IsKeyboardFocusWithinProperty || args.Property == InputElement.IsEffectivelyEnabledProperty)
                RefreshViews();
            else if (args.Property == Layoutable.WidthProperty || args.Property == Layoutable.HeightProperty
                || args.Property == Button.PaddingProperty || args.Property == Button.BorderThicknessProperty)
                RefreshViews();
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _button.PropertyChanged -= Changed;
            _button.AttachedToVisualTree -= Attached;
            _button.DetachedFromVisualTree -= Detached;
            _nameLease?.Dispose(); _tipLease?.Dispose();
            foreach (var lease in _compactLeases) lease.Dispose();
            _templateLease?.Dispose();
            _views.Clear();
        }
    }
}

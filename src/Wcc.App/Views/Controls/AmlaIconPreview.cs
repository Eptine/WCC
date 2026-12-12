using System;
using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Media;
using Avalonia.VisualTree;
using Wcc.App.ViewModels;
using Wcc.App.ViewModels.Wcc;

namespace Wcc.App.Views.Controls;

public sealed class AmlaIconPreview : Image
{
    public static readonly StyledProperty<string?> ExpressionProperty =
        AvaloniaProperty.Register<AmlaIconPreview, string?>(nameof(Expression));
    public static readonly StyledProperty<MainWindowViewModel?> PickerContextProperty =
        AvaloniaProperty.Register<AmlaIconPreview, MainWindowViewModel?>(nameof(PickerContext));
    public string? Expression { get => GetValue(ExpressionProperty); set => SetValue(ExpressionProperty, value); }
    public MainWindowViewModel? PickerContext { get => GetValue(PickerContextProperty); set => SetValue(PickerContextProperty, value); }
    private IDisposable? _binding;
    private CatalogPickerOptionVm? _option;
    private MainWindowViewModel? _owner;

    public AmlaIconPreview()
    {
        Width = Height = 32;
        Stretch = Stretch.Uniform;
        AttachedToVisualTree += (_, _) => Refresh();
        DetachedFromVisualTree += (_, _) => Clear();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (VisualRoot is not null && (change.Property == ExpressionProperty || change.Property == PickerContextProperty)) Refresh();
    }

    private void ContextChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainWindowViewModel.AmlaImageContextVersion)) Refresh();
    }

    private void Clear()
    {
        if (_owner is not null) _owner.PropertyChanged -= ContextChanged;
        _owner = null;
        _binding?.Dispose();
        _binding = null;
        Source = null;
        _option?.RetirePreview();
        _option = null;
    }

    private void Refresh()
    {
        Clear();
        ToolTip.SetTip(this, Expression);
        var vm = PickerContext ?? this.FindAncestorOfType<UnitAmlaView>()?.DataContext as MainWindowViewModel;
        if (vm is null || string.IsNullOrWhiteSpace(Expression)) return;
        _owner = vm;
        _owner.PropertyChanged += ContextChanged;
        _option = vm.CreateAmlaChoice("", "", Expression);
        if (PickerContext is null)
        {
            var selected = vm.SelectedUnit;
            _option.PreviewLoadStarted = work => _ = vm.ObserveUnitRowImageAsync(selected, work);
        }
        _binding = this.Bind(SourceProperty, new Binding(nameof(CatalogPickerOptionVm.PreviewBitmap)) { Source = _option });
    }
}

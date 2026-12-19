using System;
using System.ComponentModel;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Wcc.App.Preview;
using Wcc.Core.Library;

namespace Wcc.App.ViewModels.Wcc;

public sealed class CatalogPickerOptionVm : ViewModelBase
{
    public required string ValueId { get; init; }
    public required string DisplayName { get; init; }
    public CatalogPickerEmissionKind EmissionKind { get; init; }
    public WccEntityId? LibraryEntityId { get; init; }
    public WccPackageId? LibraryPackageId { get; init; }
    public WccSourceFileId? LibrarySourceFileId { get; init; }
    public WccPackageRevisionId? LibraryPackageRevisionId { get; init; }
    public string? LibraryContentHash { get; init; }
    public string? ResourceSourceLabel { get; init; }
    public string? ResourceSourceHint { get; init; }
    public bool HasResourceSourceLabel => !string.IsNullOrWhiteSpace(ResourceSourceLabel);

    public CatalogPickerSelection ToSelection() => new(ValueId, LibraryEntityId, LibraryPackageId, EmissionKind)
    {
        LibrarySourceFileId = LibrarySourceFileId,
        LibraryPackageRevisionId = LibraryPackageRevisionId,
        LibraryContentHash = LibraryContentHash
    };

    public string? PreviewPath { get; init; }
    public Func<string?>? PreviewPathResolver { get; init; }
    public Func<CancellationToken, Task<string?>>? PreviewPathResolverAsync { get; init; }
    internal Func<CancellationToken, Task<Bitmap?>>? ItemArtworkPreview { get; init; }
    private bool HasManagedPreview => PreviewPathResolverAsync is not null || CapturedUnitPreview is not null || ItemArtworkPreview is not null;
    /// <summary>Optional display expression for the shared bounded bitmap decoder.</summary>
    public string? PreviewImageExpression { get; init; }
    public Func<string?>? PreviewImageExpressionResolver { get; init; }
    public string? PreviewHint { get; init; }
    // Null means this is an ordinary catalog. Unit options supply an empty race
    // when unknown, keeping grouping truthful without altering the selected ID.
    private string? _authoredRace;
    private string? _capturedRace;
    private UnitTypeCatalogEntryVm? _libraryUnit;
    internal Func<UnitTypeCatalogEntryVm?>? FindLibraryUnit { get; init; }
    internal Func<CancellationToken, Task<UnitPickerPreview?>>? CapturedUnitPreview { get; init; }
    public string? RaceId { get => _libraryUnit?.RaceId ?? _capturedRace ?? _authoredRace; init => _authoredRace = value; }
    public string RaceHeading => string.IsNullOrWhiteSpace(RaceId) ? "(race not set)" : RaceId;
    private bool _showsRaceHeading;
    public bool ShowsRaceHeading { get => _showsRaceHeading; set => SetField(ref _showsRaceHeading, value); }

    // Unit IDs have one representation. The registry/macro distinction belongs
    // to catalogs such as abilities and specials, while the receipt stays exact.
    public string SourceKindLabel => RaceId is not null ? string.Empty : EmissionKind switch
    {
        CatalogPickerEmissionKind.MacroInvocation => "Macro",
        CatalogPickerEmissionKind.RegistryId => "Registry ID",
        _ => string.Empty
    };

    public bool HasSourceKindLabel => SourceKindLabel.Length > 0;

    private Bitmap? _previewBitmap;
    private bool _previewTried;
    private Task? _previewLoadTask;
    internal Action<Task>? PreviewLoadStarted { get; set; }
    private CancellationTokenSource? _previewLoadCancellation;
    private int _previewGeneration;
    private bool _previewRetired;
    private readonly object _previewLifetimeSync = new();
    private static readonly SemaphoreSlim PreviewLoadGate = new(4, 4);

    public Bitmap? PreviewBitmap
    {
        get
        {
            if (_libraryUnit is not null) return _libraryUnit.PreviewBitmap;
            if (!_previewTried && !_previewRetired)
            {
                _previewTried = true;
                if (HasManagedPreview || PreviewPathResolver is not null || PreviewImageExpressionResolver is not null)
                {
                    var cancellation = new CancellationTokenSource();
                    lock (_previewLifetimeSync) _previewLoadCancellation = cancellation;
                    _previewLoadTask = LoadPreviewAsync(_previewGeneration, cancellation);
                    PreviewLoadStarted?.Invoke(_previewLoadTask);
                }
                else _previewBitmap = BitmapFileLoader.TryLoad(PreviewPath, PreviewImageExpression);
            }

            return _previewBitmap;
        }
    }

    // The source package's sidebar owns the resolved thumbnail, including its
    // lifetime across a late inheritance summary or a revision change.
    internal void BindLibraryUnit(UnitTypeCatalogEntryVm? unit)
    {
        if (_libraryUnit is not null) _libraryUnit.PropertyChanged -= LibraryUnitChanged;
        _libraryUnit = unit;
        if (unit is not null) unit.PropertyChanged += LibraryUnitChanged;
    }

    private void LibraryUnitChanged(object? sender, PropertyChangedEventArgs change)
    {
        if (change.PropertyName == nameof(UnitTypeCatalogEntryVm.PreviewBitmap))
            OnPropertyChanged(nameof(PreviewBitmap));
        else if (change.PropertyName == nameof(UnitTypeCatalogEntryVm.RaceId))
        {
            OnPropertyChanged(nameof(RaceId));
            OnPropertyChanged(nameof(RaceHeading));
        }
    }

    internal void RefreshPreview()
    {
        // Ordinary static catalog art is unaffected by campaign context changes.
        if (!HasManagedPreview || _previewRetired) return;
        _previewGeneration++;
        CancelPreviewLoad();
        _previewTried = false;
        _previewBitmap?.Dispose();
        _previewBitmap = null;
        SetCapturedRace(null);
        // An active binding reads the new image on notification. An option
        // whose picker has closed has no reason to open the new unit context.
        OnPropertyChanged(nameof(PreviewBitmap));
    }

    internal void RetirePreview()
    {
        if (!HasManagedPreview || _previewRetired) return;
        _previewRetired = true;
        _previewGeneration++;
        CancelPreviewLoad();
        _previewBitmap?.Dispose();
        _previewBitmap = null;
        SetCapturedRace(null);
    }

    private void SetCapturedRace(string? race)
    {
        if (SetField(ref _capturedRace, race, nameof(RaceId))) OnPropertyChanged(nameof(RaceHeading));
    }

    private void CancelPreviewLoad()
    {
        lock (_previewLifetimeSync)
        {
            _previewLoadCancellation?.Cancel();
            _previewLoadCancellation = null;
        }
    }

    private async Task LoadPreviewAsync(int generation, CancellationTokenSource cancellation)
    {
        var token = cancellation.Token;
        Bitmap? bitmap = null;
        var entered = false;
        try
        {
            // Waiting for shared context preparation must not occupy a bitmap slot.
            var unit = CapturedUnitPreview is { } resolveUnit ? await resolveUnit(token) : null;
            var path = CapturedUnitPreview is not null ? unit?.Path : PreviewPathResolverAsync is { } resolveAsync
                ? await resolveAsync(token) : PreviewPathResolver is { } resolve ? await Task.Run(resolve, token) : PreviewPath;
            await PreviewLoadGate.WaitAsync(token);
            entered = true;
            bitmap = ItemArtworkPreview is { } load ? await load(token) : await Task.Run(() => BitmapFileLoader.TryLoad(path,
                PreviewImageExpressionResolver is { } expression ? expression() : PreviewImageExpression), token);
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (token.IsCancellationRequested || generation != _previewGeneration) return;
                SetCapturedRace(unit?.Race);
                _previewBitmap = bitmap;
                bitmap = null;
                OnPropertyChanged(nameof(PreviewBitmap));
            });
        }
        catch (OperationCanceledException) { }
        catch { }
        finally
        {
            if (entered) PreviewLoadGate.Release();
            bitmap?.Dispose();
            lock (_previewLifetimeSync)
            {
                if (ReferenceEquals(_previewLoadCancellation, cancellation)) _previewLoadCancellation = null;
                cancellation.Dispose();
            }
        }
    }

    private bool _isChecked;
    public bool IsChecked
    {
        get => _isChecked;
        set => SetField(ref _isChecked, value);
    }
}

internal sealed record UnitPickerPreview(string? Race, string? Path);

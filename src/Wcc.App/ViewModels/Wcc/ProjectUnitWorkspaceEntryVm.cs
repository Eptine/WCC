using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Wcc.App.Preview;
using Wcc.Core.Library;
using Wcc.Core.Projects;

namespace Wcc.App.ViewModels.Wcc;

public enum ProjectUnitWorkspaceEntryKind
{
    ProjectOwned,
    Referenced,
    Unresolved
}

/// <summary>
/// One row in the project Unit Type workspace. Project-owned definitions retain
/// their live parsed asset/document identity; linked rows retain only the indexed
/// entity identity and are loaded lazily for read-only inspection.
/// </summary>
public sealed class ProjectUnitWorkspaceEntryVm : ViewModelBase
{
    private static readonly SemaphoreSlim PreviewLoadGate = new(4, 4);
    private readonly Func<string?>? _previewPathResolver;
    private readonly Func<CancellationToken, Task<string?>>? _previewPathResolverAsync;
    private Bitmap? _previewBitmap;
    private bool _previewLoadStarted;
    private CancellationTokenSource? _previewLoadCancellation;
    private int _previewGeneration;
    private Task? _previewLoadTask;
    private bool _previewRetired;
    private readonly object _previewLifetimeSync = new();
    private bool _isSelected;

    private ProjectUnitWorkspaceEntryVm(
        ProjectUnitWorkspaceEntryKind kind,
        string selectionKey,
        string unitTypeId,
        string displayName,
        string raceId,
        string originLabel,
        string detailLabel,
        UnitFileAsset? ownedAsset,
        string? ownedDocumentInternalId,
        WccEntityId? libraryEntityId,
        IReadOnlyList<WccEntityId>? candidateEntityIds,
        string? candidateSummary,
        Func<string?>? previewPathResolver,
        Func<CancellationToken, Task<string?>>? previewPathResolverAsync = null,
        string? packageSearchFields = null)
    {
        Kind = kind;
        SelectionKey = selectionKey;
        UnitTypeId = unitTypeId;
        DisplayName = displayName;
        RaceId = raceId;
        OriginLabel = originLabel;
        DetailLabel = detailLabel;
        SearchText = string.Join(" ", unitTypeId, displayName, raceId, originLabel, detailLabel, packageSearchFields);
        OwnedAsset = ownedAsset;
        OwnedDocumentInternalId = ownedDocumentInternalId;
        LibraryEntityId = libraryEntityId;
        CandidateEntityIds = candidateEntityIds ?? Array.Empty<WccEntityId>();
        CandidateSummary = candidateSummary;
        _previewPathResolver = previewPathResolver;
        _previewPathResolverAsync = previewPathResolverAsync;
    }

    public ProjectUnitWorkspaceEntryKind Kind { get; }
    public string SelectionKey { get; }
    public string UnitTypeId { get; }
    public string DisplayName { get; }
    public string RaceId { get; }
    public string OriginLabel { get; }
    public string DetailLabel { get; }
    public UnitFileAsset? OwnedAsset { get; }
    public string? OwnedDocumentInternalId { get; }
    public WccEntityId? LibraryEntityId { get; }
    public IReadOnlyList<WccEntityId> CandidateEntityIds { get; }
    public string? CandidateSummary { get; }

    public bool IsProjectOwned => Kind == ProjectUnitWorkspaceEntryKind.ProjectOwned;
    public bool IsReferenced => Kind == ProjectUnitWorkspaceEntryKind.Referenced;
    public bool IsUnresolved => Kind == ProjectUnitWorkspaceEntryKind.Unresolved;
    public bool CanOpen => !IsUnresolved;
    public bool HasDependencyCandidates => CandidateEntityIds.Count > 0;
    public string KindBadge => IsProjectOwned ? "P" : IsReferenced ? "L" : "?";
    public string KindTooltip => IsProjectOwned
        ? "Project definition"
        : IsReferenced
            ? "Linked definition (read-only)"
            : "Unresolved or dynamic reference";

    public IBrush TileBackground => IsProjectOwned
        ? new SolidColorBrush(Color.Parse("#243C35"))
        : IsReferenced
            ? new SolidColorBrush(Color.Parse("#263B50"))
            : new SolidColorBrush(Color.Parse("#493E2A"));

    public IBrush TileBorderBrush => IsSelected
        ? new SolidColorBrush(Color.Parse("#BDAC7D"))
        : new SolidColorBrush(Color.Parse("#76674B"));

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (SetField(ref _isSelected, value))
                OnPropertyChanged(nameof(TileBorderBrush));
        }
    }

    public Bitmap? PreviewBitmap
    {
        get
        {
            StartPreviewLoadIfNeeded();
            return _previewBitmap;
        }
    }

    public bool HasNoPreviewBitmap => _previewBitmap is null;

    public string SearchText { get; }

    public static ProjectUnitWorkspaceEntryVm CreateOwned(
        UnitFileAsset asset,
        string documentInternalId,
        string? unitTypeId,
        string? displayName,
        string? raceId,
        Func<string?>? previewPathResolver = null,
        string? packageSearchFields = null)
    {
        var normalizedId = string.IsNullOrWhiteSpace(unitTypeId) ? "(unnamed)" : unitTypeId.Trim();
        var normalizedName = string.IsNullOrWhiteSpace(displayName) ? normalizedId : displayName.Trim();
        var normalizedRace = string.IsNullOrWhiteSpace(raceId) ? "(race not set)" : raceId.Trim();
        return new ProjectUnitWorkspaceEntryVm(
            ProjectUnitWorkspaceEntryKind.ProjectOwned,
            $"owned:{asset.InternalId}:{documentInternalId}",
            normalizedId,
            normalizedName,
            normalizedRace,
            "Current project",
            $"Editable definition - {asset.FileName}",
            asset,
            documentInternalId,
            null,
            null,
            null,
            previewPathResolver, packageSearchFields: packageSearchFields);
    }

    public static ProjectUnitWorkspaceEntryVm CreateReferenced(
        WccEntityId entityId,
        string? unitTypeId,
        string? displayName,
        string? raceId,
        string packageName,
        string sourceFileName,
        Func<string?>? previewPathResolver = null,
        Func<CancellationToken, Task<string?>>? previewPathResolverAsync = null,
        string? packageSearchFields = null)
    {
        var normalizedId = string.IsNullOrWhiteSpace(unitTypeId) ? "(unnamed)" : unitTypeId.Trim();
        var normalizedName = string.IsNullOrWhiteSpace(displayName) ? normalizedId : displayName.Trim();
        var normalizedRace = string.IsNullOrWhiteSpace(raceId) ? "(race not set)" : raceId.Trim();
        return new ProjectUnitWorkspaceEntryVm(
            ProjectUnitWorkspaceEntryKind.Referenced,
            $"linked:{entityId.Value}",
            normalizedId,
            normalizedName,
            normalizedRace,
            packageName,
            $"Linked definition (read-only) - {sourceFileName}",
            null,
            null,
            entityId,
            null,
            null,
            previewPathResolver,
            previewPathResolverAsync, packageSearchFields);
    }

    public static ProjectUnitWorkspaceEntryVm CreateUnresolved(
        string lookupValue,
        WccReferenceResolutionState state,
        string sourceFileName,
        IReadOnlyList<WccEntityId>? candidateEntityIds = null,
        string? candidateSummary = null)
    {
        var normalized = string.IsNullOrWhiteSpace(lookupValue) ? "(dynamic unit reference)" : lookupValue.Trim();
        return new ProjectUnitWorkspaceEntryVm(
            ProjectUnitWorkspaceEntryKind.Unresolved,
            $"unresolved:{state}:{normalized}",
            normalized,
            normalized,
            "(unknown)",
            "Unresolved project reference",
            string.IsNullOrWhiteSpace(candidateSummary)
                ? $"{state} - referenced by {sourceFileName}"
                : $"{state} - referenced by {sourceFileName} - {candidateSummary}",
            null,
            null,
            null,
            candidateEntityIds,
            candidateSummary,
            null);
    }

    private void StartPreviewLoadIfNeeded()
    {
        if (_previewRetired || _previewLoadStarted || _previewPathResolver is null && _previewPathResolverAsync is null)
            return;

        _previewLoadStarted = true;
        var cancellation = new CancellationTokenSource();
        lock (_previewLifetimeSync) _previewLoadCancellation = cancellation;
        _previewLoadTask = LoadPreviewAsync(_previewGeneration, cancellation);
    }

    internal void RefreshPreview()
    {
        if (_previewPathResolverAsync is null || _previewRetired) return;
        _previewGeneration++;
        CancelPreviewLoad();
        _previewLoadStarted = false;
        _previewBitmap?.Dispose();
        _previewBitmap = null;
        OnPropertyChanged(nameof(PreviewBitmap));
        OnPropertyChanged(nameof(HasNoPreviewBitmap));
    }

    internal void RetirePreview()
    {
        if (_previewPathResolverAsync is null || _previewRetired) return;
        _previewRetired = true;
        _previewGeneration++;
        CancelPreviewLoad();
        _previewBitmap?.Dispose();
        _previewBitmap = null;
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
            var path = _previewPathResolverAsync is { } resolveAsync
                ? await resolveAsync(token) : await Task.Run(() => _previewPathResolver?.Invoke(), token);
            await PreviewLoadGate.WaitAsync(token);
            entered = true;
            bitmap = await Task.Run(() => BitmapFileLoader.TryLoad(path), token);
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (token.IsCancellationRequested || generation != _previewGeneration) return;
                _previewBitmap = bitmap;
                bitmap = null;
                OnPropertyChanged(nameof(PreviewBitmap));
                OnPropertyChanged(nameof(HasNoPreviewBitmap));
            });
        }
        catch
        {
            bitmap?.Dispose();
            bitmap = null;
        }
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
}

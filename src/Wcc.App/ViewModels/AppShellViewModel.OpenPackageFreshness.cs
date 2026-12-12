using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Wcc.Core.Library;
using Wcc.Core.Projects;
using Wcc.Core.Scenarios;

namespace Wcc.App.ViewModels;

public partial class AppShellViewModel
{
    private Task<WccOpenPackageFreshness?> _openPackageBaseline = Task.FromResult<WccOpenPackageFreshness?>(null);
    private SemaphoreSlim _openPackageAssetTransfer = new(1, 1);
    private CancellationTokenSource? _openingPackageBaseline;
    private const string PackageChangedDuringCheck = "The open campaign changed during the source check. Your drafts are retained.";

    private void StartOpenPackageFreshness()
    {
        lock (_libraryRefreshRequestGate) _mediaAwaitingRefresh.Clear();
        _openPackageAssetTransfer = new(1, 1);
        _openingPackageBaseline?.Cancel();
        _openingPackageBaseline?.Dispose();
        _openingPackageBaseline = null;
        if (CampaignEditor.CurrentProject is not { Kind: WccProjectKind.Campaign, SourcePath: { } main } project ||
            !ProjectSession.CanWrite || Path.GetDirectoryName(Path.GetFullPath(main)) is not { } root)
        {
            _openPackageBaseline = Task.FromResult<WccOpenPackageFreshness?>(null);
            return;
        }
        var loaded = new List<(string Path, string Text)>();
        if (project.CampaignRawTextSnapshot is { } mainText) loaded.Add((main, mainText));
        foreach (var file in project.ProjectScenarioFiles)
            if (file.SourcePath is { } path && file.RawTextSnapshot is { } text) loaded.Add((path, text));
        foreach (var file in project.ProjectUnitFiles)
            if (file.SourcePath is { } path && file.RawTextSnapshot is { } text) loaded.Add((path, text));
        _openingPackageBaseline = new();
        var token = _openingPackageBaseline.Token;
        _openPackageBaseline = Task.Run<WccOpenPackageFreshness?>(() => WccOpenPackageFreshness.Open(root, loaded, token), token);
    }

    internal async Task<string?> CheckOpenPackageFreshnessAsync(CancellationToken cancellationToken = default)
    {
        var opening = _openPackageBaseline;
        var transfer = _openPackageAssetTransfer;
        await transfer.WaitAsync(cancellationToken);
        try { return await CheckOpenPackageBaselineAsync(opening, cancellationToken); }
        finally { transfer.Release(); }
    }

    private async Task<string?> CheckOpenPackageBaselineAsync(Task<WccOpenPackageFreshness?> opening, CancellationToken cancellationToken)
    {
        var package = await opening.WaitAsync(cancellationToken);
        if (!ReferenceEquals(opening, _openPackageBaseline)) return PackageChangedDuringCheck;
        if (package is null) return null;
        var diagnostic = await Task.Run(() => package.Check(cancellationToken), cancellationToken);
        if (diagnostic is not null && ReferenceEquals(opening, _openPackageBaseline)) Problems.Invalidate();
        return ReferenceEquals(opening, _openPackageBaseline) ? diagnostic : PackageChangedDuringCheck;
    }

    internal string? CheckOpenPackageFreshness()
    {
        var opening = _openPackageBaseline;
        if (!opening.IsCompletedSuccessfully) return "The open campaign's source inventory is not ready. Wait for the campaign to finish opening.";
        var transfer = _openPackageAssetTransfer;
        if (!transfer.Wait(0)) return "The campaign is checking or importing files. Save again when it finishes.";
        try
        {
            var problem = opening.Result?.Check();
            if (problem is not null) Problems.Invalidate();
            return problem;
        }
        finally { transfer.Release(); }
    }

    private async Task<IDisposable?> EnterOpenPackageAssetTransferAsync(string root)
    {
        if (!ProjectSession.CanWrite || ProjectSession.RootPath is not { } current || !PathsEqual(root, current)) return null;
        var gate = _openPackageAssetTransfer;
        await gate.WaitAsync();
        return new AssetTransferLease(gate);
    }

    private sealed class AssetTransferLease(SemaphoreSlim gate) : IDisposable
    {
        private SemaphoreSlim? _gate = gate;
        public void Dispose() => Interlocked.Exchange(ref _gate, null)?.Release();
    }

    internal void RecordOpenPackageTextWrite(string path, string writtenText) =>
        RecordOpenPackageFileWrite(path, WccCommittedFileContentKind.Text, WccContentHash.ComputeText(writtenText));

    internal void RecordOpenPackageBinaryWrite(string path, string sha256) =>
        RecordOpenPackageFileWrite(path, WccCommittedFileContentKind.Binary, sha256);

    private void RecordOpenPackageFileWrite(string path, WccCommittedFileContentKind kind, string hash)
    {
        var opening = _openPackageBaseline;
        if (opening.IsCompletedSuccessfully && opening.Result is { } package && package.Contains(path))
        {
            package.RecordWritten(path, kind, hash);
            SavedCampaignProblemsChanged();
        }
    }

    private async Task<JsonWccProjectMetadataStore> CreateOpenPackageMetadataStoreAsync(string root)
    {
        var opening = _openPackageBaseline;
        var package = await opening;
        if (package is null || !PathsEqual(package.Root, root) || !ReferenceEquals(opening, _openPackageBaseline))
            throw new IOException(PackageChangedDuringCheck);
        return new(root, (staged, destination, overwrite) =>
        {
            if (!ReferenceEquals(opening, _openPackageBaseline)) throw new IOException(PackageChangedDuringCheck);
            package.PublishMetadata(staged, destination, overwrite);
        });
    }
}

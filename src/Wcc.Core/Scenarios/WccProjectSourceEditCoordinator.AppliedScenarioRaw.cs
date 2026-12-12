using Wcc.Core.Projects;
using Wcc.Core.Units;
using Wcc.Core.Wml;

namespace Wcc.Core.Scenarios;

public sealed partial class WccProjectSourceEditCoordinator
{
    private sealed record AppliedRawSession(string ProjectRoot, WmlStaticSource Source, bool IsWritable)
    {
        internal int? ScenarioIndex { get; init; }
        internal bool WholeFile { get; init; }
        internal WccAppliedScenarioRawEdit? ScenarioEdit { get; init; }
        internal IReadOnlyList<WccAppliedCampaignRawEdit>? CampaignEdits { get; init; }
        internal WccAppliedScenarioRawEdit? CompanionScenario { get; init; }
        internal WccUnitDefinitionRemoval? UnitRemoval { get; init; }
    }

    /// <summary>Bind the exact accepted sequence of physical scenario edits, including each side and nested leader occurrence.</summary>
    public void SetAppliedScenarioRawSession(string projectRoot, WccAppliedScenarioRawEdit edit, bool isWritable)
    {
        ArgumentNullException.ThrowIfNull(edit);
        if (!edit.Source.IsAuthored || !Path.IsPathFullyQualified(projectRoot) || edit.ScenarioIndex < 0)
            throw new ArgumentException("An authored project scenario file and selected document are required.");
        BindAppliedRaw(new(Path.TrimEndingDirectorySeparator(Path.GetFullPath(projectRoot)), edit.Source, isWritable)
            { ScenarioIndex = edit.ScenarioIndex, WholeFile = edit.WholeFile, ScenarioEdit = edit });
    }

    /// <summary>Publish the physical file and scope the project editor opened. RAW can repair incomplete gameplay source.</summary>
    public void SetAppliedScenarioRawSession(string projectRoot, WmlStaticSource source, int scenarioIndex, bool isWritable, bool wholeFile)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (!source.IsAuthored || !Path.IsPathFullyQualified(projectRoot) || !Path.IsPathFullyQualified(source.Path) || scenarioIndex < 0)
            throw new ArgumentException("An authored project scenario file and selected document are required.");
        BindAppliedRaw(new(Path.TrimEndingDirectorySeparator(Path.GetFullPath(projectRoot)), source, isWritable)
            { ScenarioIndex = scenarioIndex, WholeFile = wholeFile });
    }

    /// <summary>Publish the original main, the scopes applied by its editor, and any independently opened scenario edit.</summary>
    public void SetAppliedCampaignRawSession(string projectRoot, WmlStaticSource main, IReadOnlyList<WccAppliedCampaignRawEdit> edits,
        bool isWritable, WccAppliedScenarioRawEdit? scenarioEdit = null)
    {
        ArgumentNullException.ThrowIfNull(main);
        ArgumentNullException.ThrowIfNull(edits);
        if (!main.IsAuthored || !Path.IsPathFullyQualified(projectRoot))
            throw new ArgumentException("An authored campaign main and its project root are required.");
        BindAppliedRaw(new(Path.TrimEndingDirectorySeparator(Path.GetFullPath(projectRoot)), main, isWritable)
            { CampaignEdits = Array.AsReadOnly(edits.ToArray()), CompanionScenario = scenarioEdit });
    }

    private void BindAppliedRaw(AppliedRawSession raw)
    {
        lock (_stateGate)
        {
            InvalidateSession();
            _binding = new([], [], string.Empty) { AppliedRaw = raw };
        }
    }

    public void SetUnitDefinitionRemovalSession(string projectRoot,WccUnitDefinitionRemoval removal,bool isWritable)
    {
        ArgumentNullException.ThrowIfNull(removal);
        if (!Path.IsPathFullyQualified(projectRoot) || !Path.IsPathFullyQualified(removal.Source.Path))
            throw new ArgumentException("The selected unit needs an authored working-copy CFG.");
        BindAppliedRaw(new(Path.TrimEndingDirectorySeparator(Path.GetFullPath(projectRoot)),removal.Source,isWritable)
            { UnitRemoval=removal });
    }

    public ValueTask<WccProjectSourceEditResult> PrepareUnitDefinitionRemovalAsync(WccUnitDefinitionRemoval removal,
        CancellationToken token=default) => PrepareAppliedRawCoreAsync(null,null,null,token,null,removal);

    public ValueTask<WccProjectSourceEditResult> PrepareAppliedScenarioRawAsync(WccAppliedScenarioRawEdit edit,
        CancellationToken cancellationToken = default) => PrepareAppliedRawAsync(edit, null, null, cancellationToken);

    public ValueTask<WccProjectSourceEditResult> PrepareAppliedCampaignRawAsync(WmlStaticSource main, string candidateText,
        CancellationToken cancellationToken = default) => PrepareAppliedRawAsync(null, main, candidateText, cancellationToken);

    private ValueTask<WccProjectSourceEditResult> PrepareAppliedRawAsync(WccAppliedScenarioRawEdit? scenario,
        WmlStaticSource? main, string? candidateText, CancellationToken token) => _collectDiagnostics
        ? ObserveAsync("ProjectPrepare", diagnostics => PrepareAppliedRawCoreAsync(scenario, main, candidateText, token, diagnostics))
        : PrepareAppliedRawCoreAsync(scenario, main, candidateText, token, null);

    /// <summary>Recheck the exact prepared RAW revision before an independently committed companion write.</summary>
    public bool IsAppliedScenarioRawTicketCurrent(WccProjectSourceEditTicket ticket)
    {
        if (ticket is null || ticket.IsConsumed || !ticket.BelongsTo(this) ||
            ticket.Proof is not Prepared { Binding.AppliedRaw.ScenarioIndex: not null, Disks: [var disk] } prepared) return false;
        lock (_stateGate) if (CheckBinding(prepared.Binding) is not null) return false;
        if (RecheckDisk(disk) is not null) return false;
        lock (_stateGate) return !ticket.IsConsumed && CheckBinding(prepared.Binding) is null;
    }

    private async ValueTask<WccProjectSourceEditResult> PrepareAppliedRawCoreAsync(WccAppliedScenarioRawEdit? scenario,
        WmlStaticSource? main, string? candidateText, CancellationToken token, WccSourceSaveDiagnosticCollector? diagnostics,
        WccUnitDefinitionRemoval? removal = null)
    {
        using (diagnostics?.Measure(WccSourceSavePhase.QueueWait)) await _operations.WaitAsync(token).ConfigureAwait(false);
        try
        {
            Binding binding;
            lock (_stateGate)
            {
                if (CheckBinding() is { } refusal) return refusal;
                binding = _binding!;
            }
            List<WccProjectComposedFile> files = [];
            IReadOnlyList<WccTextDiskFileAbsence> absences = [];
            if (binding.AppliedRaw is not { } raw)
                return new(WccProjectSourceEditStatus.InvalidRequest, "No applied working-copy RAW source is bound.");
            if (raw.UnitRemoval is not null || removal is not null)
            {
                if (removal is null || !ReferenceEquals(raw.UnitRemoval,removal))
                    return new(WccProjectSourceEditStatus.InvalidRequest,"The selected definition changed before removal.");
                files.Add(removal.Compose());
                if (removal.ComposeOwnerBindings(raw.ProjectRoot) is { } sidecar) files.Add(sidecar);
                else
                {
                    var path=new JsonWccProjectMetadataStore(raw.ProjectRoot).MetadataPath;
                    var capture=WccTextDiskRevisionCapture.CaptureCreationAbsence(raw.ProjectRoot,path);
                    if (capture.Absence is not { } absent)
                        return new(WccProjectSourceEditStatus.DiskRevisionRefused,capture.ErrorMessage ?? "The project sidecar changed.");
                    absences=[absent];
                }
            }
            else if (raw.CampaignEdits is { } edits)
            {
                if (main is null || candidateText is null || !SameSource(raw.Source, main) || main.Text != raw.Source.Text)
                    return new(WccProjectSourceEditStatus.InvalidRequest, "The applied main differs from its opened source.");
                files.Add(WccAppliedCampaignRawEdit.Compose(raw.Source, edits, candidateText, token));
                diagnostics?.Add(WccSourceSaveCount.RequestedRawPatches, edits.Count);
                if (raw.CompanionScenario is { } companion)
                {
                    if (companion.Source is not { IsAuthored: true } other || PathComparer.Equals(other.Path, main.Path))
                        return new(WccProjectSourceEditStatus.InvalidRequest, "The applied scenario requires a separate authored file.");
                    files.Add(companion.Compose(allowUnchanged: true, token));
                    diagnostics?.Add(WccSourceSaveCount.RequestedRawPatches, companion.StepCount);
                }
            }
            else
            {
                if (scenario?.Source is not { } source || !SameSource(source, raw.Source) ||
                    source.Text != raw.Source.Text || scenario.ScenarioIndex != raw.ScenarioIndex || scenario.WholeFile != raw.WholeFile ||
                    (raw.ScenarioEdit is not null ? !ReferenceEquals(raw.ScenarioEdit, scenario) : scenario.StepCount != 1 || scenario.SideIndex.HasValue))
                    return new(WccProjectSourceEditStatus.InvalidRequest, "The applied RAW edit differs from the opened scenario, source or editing scope.");
                files.Add(scenario.Compose(allowUnchanged: raw.ScenarioEdit is not null, token));
                diagnostics?.Add(WccSourceSaveCount.RequestedRawPatches, scenario.StepCount);
            }
            diagnostics?.Add(WccSourceSaveCount.RequestedFiles, files.Count);
            List<WccTextDiskRevision> disks = [];
            using (diagnostics?.Measure(WccSourceSavePhase.DiskCapture))
            {
                foreach (var file in files)
                {
                    token.ThrowIfCancellationRequested();
                    var source = file.Request.Source;
                    diagnostics?.Add(WccSourceSaveCount.DiskCaptures);
                    var capture = WccTextDiskRevisionCapture.Capture(raw.ProjectRoot, source.Path, source.Text);
                    if (!capture.IsCaptured || capture.Revision is null) return DiskRefused(capture);
                    disks.Add(capture.Revision);
                    diagnostics?.Add(WccSourceSaveCount.CapturedDiskBytes, capture.Revision.RawByteLength);
                }
            }
            if (disks.Count > 1 && disks[0].SourceIdentity == disks[1].SourceIdentity)
                return new(WccProjectSourceEditStatus.ReviewRefused, "The campaign and scenario refer to the same physical file.");
            var proof = new WccProjectPreparedReview(new(files.Select(file => file.FileResult(file.Request.Source.ContentHash))),
                files, raw.Source.ContentHash, []);
            lock (_stateGate)
            {
                token.ThrowIfCancellationRequested();
                if (CheckBinding(binding) is { } refusal) return refusal;
                diagnostics?.Add(WccSourceSaveCount.LocalSourceReviews, files.Count);
                return new(WccProjectSourceEditStatus.Prepared, "The applied working-copy RAW source is ready to write.",
                    new(this, new Prepared(binding, proof, disks) { Absences=absences }), proof.Candidate);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or NotSupportedException)
        {
            return new(WccProjectSourceEditStatus.ReviewRefused, "The applied working-copy RAW edit could not be reviewed. " + exception.Message);
        }
        finally { _operations.Release(); }
    }

}

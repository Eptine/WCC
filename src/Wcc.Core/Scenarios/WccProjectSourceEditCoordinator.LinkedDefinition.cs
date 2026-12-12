using Wcc.Core.Projects;

namespace Wcc.Core.Scenarios;

public sealed partial class WccProjectSourceEditCoordinator
{
    // Called only after the source tab validates the replacement against its captured physical declaration.
    internal ValueTask<WccProjectSourceEditResult> PrepareLinkedDefinitionAsync(WccRawMacroDefinitionEditSession session, string replacement)
    {
        var opened = new Binding([], [], string.Empty) { LinkedDefinition = session };
        lock (_stateGate)
        {
            InvalidateSession();
            _binding = opened;
        }
        return _collectDiagnostics ? ObserveAsync("ProjectPrepare", Prepare) : Prepare(null);

        async ValueTask<WccProjectSourceEditResult> Prepare(WccSourceSaveDiagnosticCollector? diagnostics)
        {
            using (diagnostics?.Measure(WccSourceSavePhase.QueueWait)) await _operations.WaitAsync().ConfigureAwait(false);
            try
            {
                lock (_stateGate)
                    if (CheckBinding(opened) is { } refusal) return refusal;
                diagnostics?.Add(WccSourceSaveCount.RequestedFiles);
                diagnostics?.Add(WccSourceSaveCount.RequestedRawPatches);
                var disk = session.OpeningRevision;
                if (RecheckDiskWithDiagnostics(disk, diagnostics) is { } changed) return changed;
                return PrepareDefinitionRange(opened, disk, new(session.Definition, replacement), CancellationToken.None, diagnostics);
            }
            finally { _operations.Release(); }
        }
    }

    internal void ReleaseLinkedDefinition(WccRawMacroDefinitionEditSession session)
    {
        lock (_stateGate)
            if (ReferenceEquals(_binding?.LinkedDefinition, session)) InvalidateSession();
    }
}

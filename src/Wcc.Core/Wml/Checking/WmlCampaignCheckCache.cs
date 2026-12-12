namespace Wcc.Core.Wml.Checking;

/// <summary>Read-only Tester work retained for one open campaign. Each run still captures its
/// sources and resource inventory, and runs the campaign checks against that capture.</summary>
public sealed class WmlCampaignCheckCache
{
    private const long MaxContextBytes = 96L * 1024 * 1024;
    private const int MaxFormattingCharacters = 2_000_000;
    private readonly SemaphoreSlim _gate = new(1);
    private State _previous = new();

    internal sealed class State
    {
        internal readonly Dictionary<string, WmlCheckDocument> Documents = new(StringComparer.Ordinal);
        internal readonly Dictionary<WmlCheckDocument, WmlCheckDiagnostic[]> Formatting = new();
        internal readonly Dictionary<string, WmlCheckedEvaluation> Contexts = new(StringComparer.Ordinal);
        internal SavedFindings? Findings;
    }

    internal sealed record SavedFindings(string Key, IReadOnlyList<WmlCheckDiagnostic> Diagnostics,
        IReadOnlyList<WmlCheckMacroResolution> Resolutions);

    public Run Begin(CancellationToken token)
    {
        _gate.Wait(token);
        return new(this);
    }

    public sealed class Run : IDisposable
    {
        private readonly WmlCampaignCheckCache _owner;
        private readonly State _next = new();
        private long _sourceCharacters, _contextBytes, _formattingCharacters;
        private bool _disposed;
        internal Run(WmlCampaignCheckCache owner) => _owner = owner;
        public int DocumentsAnalyzed { get; private set; }
        public int DocumentsReused { get; private set; }
        public int ContextsEvaluated { get; private set; }
        public int ContextsReused { get; private set; }
        public long EstimatedRetainedContextBytes => _contextBytes;
        public bool ReusedFindings { get; private set; }

        public WmlCheckReport? ReuseFindings(string key, IReadOnlyList<WmlCheckSource> targets,
            IReadOnlyList<WmlCheckModuleId> modules, WmlCheckReferenceContext context, CancellationToken token)
        {
            var started = System.Diagnostics.Stopwatch.GetTimestamp();
            if (_owner._previous.Findings is not { } previous || previous.Key != key) return null;
            token.ThrowIfCancellationRequested();
            _next.Findings = previous;
            // Same sources and targets, including paths, order and content hashes.
            foreach (var pair in _owner._previous.Documents) _next.Documents.Add(pair.Key, pair.Value);
            foreach (var pair in _owner._previous.Formatting) _next.Formatting.Add(pair.Key, pair.Value);
            ReusedFindings = true;
            return new(targets, modules.ToArray(), previous.Diagnostics, System.Diagnostics.Stopwatch.GetElapsedTime(started))
            { ReferenceContext = context, MacroResolutions = previous.Resolutions };
        }

        public void RememberFindings(string key, WmlCheckReport report, CancellationToken token)
        {
            long size = 0;
            foreach (var finding in report.Diagnostics)
            {
                token.ThrowIfCancellationRequested();
                size += 256L + 2L * (finding.Message.Length + finding.Details.Length + finding.Location.Path.Length) +
                    128L * finding.RelatedLocations.Count;
                if (size > 8L * 1024 * 1024) return;
            }
            foreach (var resolution in report.MacroResolutions)
            {
                size += 256L + 2L * (resolution.Name.Length + resolution.Declaration.Path.Length + resolution.Invocation.Path.Length)
                    + 96L * resolution.ContextLabels.Count;
                if (size > 8L * 1024 * 1024) return;
            }
            _next.Findings = new(key, report.Diagnostics, report.MacroResolutions);
        }

        internal WmlCheckDocument Document(WmlCheckSource source, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (_next.Documents.TryGetValue(source.Path, out var current) && current.Source.Text == source.Text)
                return current;
            WmlCheckDocument document;
            if (_owner._previous.Documents.TryGetValue(source.Path, out var prior) && prior.Source.Text == source.Text)
            { document = prior; DocumentsReused++; }
            else { document = new(source, token); DocumentsAnalyzed++; }
            // The lexical object graph includes tokens, ranges and line maps. Bound both
            // the number and total input size of retained files, prioritizing target files.
            if (_next.Documents.Count < 2048 && _sourceCharacters + source.Text.Length <= 2_000_000 &&
                _next.Documents.TryAdd(source.Path, document)) _sourceCharacters += source.Text.Length;
            return document;
        }

        internal void CheckFormatting(WmlFormattingCheckModule module, WmlCheckDocument document,
            ICollection<WmlCheckDiagnostic> diagnostics, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (!_owner._previous.Formatting.TryGetValue(document, out var findings))
            {
                var collected = new List<WmlCheckDiagnostic>();
                module.Check([document], collected, token);
                findings = collected.ToArray();
            }
            long characters = 0;
            foreach (var item in findings)
            {
                token.ThrowIfCancellationRequested();
                diagnostics.Add(item);
                characters += item.Details.Length + item.Message.Length + 128L + 64L * item.RelatedLocations.Count;
            }
            if (_next.Documents.GetValueOrDefault(document.Source.Path) == document &&
                _formattingCharacters + characters <= MaxFormattingCharacters)
            {
                _next.Formatting[document] = findings;
                _formattingCharacters += characters;
            }
        }

        public WmlStaticEvaluationResult Evaluate(string slot, WmlStaticEvaluationRequest request, CancellationToken token)
        {
            // The slot only locates a candidate. Rebind verifies the actual definitions,
            // preludes, every reached source, ordered include members and negative probes.
            var prior = _owner._previous.Contexts.GetValueOrDefault(slot);
            var result = prior?.TryRebind(request, token);
            if (result is null)
            {
                ContextsEvaluated++;
                result = new WmlStaticEvaluator().Evaluate(request, token);
                prior = WmlCheckedEvaluation.TryCapture(result, MaxContextBytes - _contextBytes, token);
            }
            else ContextsReused++;
            if (prior is not null && _contextBytes + prior.EstimatedBytes <= MaxContextBytes)
            {
                _next.Contexts[slot] = prior;
                _contextBytes += prior.EstimatedBytes;
            }
            return result;
        }

        public void Complete() => _owner._previous = _next;
        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _owner._gate.Release();
        }
    }
}

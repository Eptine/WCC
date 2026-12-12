using System.Runtime.CompilerServices;
using Wcc.Core.References;
using Wcc.Core.Wml;

namespace Wcc.Core.Library;

public sealed partial class WccLibraryUnitPreviewPlan
{
    private const int MaximumResourceReceipts = 16;
    private static readonly object ResourceReceiptGate = new();
    private static readonly Dictionary<string, WccCapturedImageResourceContext.VerifiedMounts> ResourceReceipts = new(StringComparer.Ordinal);
    private static readonly Queue<string> ResourceReceiptOrder = new();
    private static readonly ConditionalWeakTable<WccStaticSourceCaptureResult, Dictionary<string, WccCapturedImageResourceContext>> CaptureResourceContexts = new();

    private bool HasTrailingBinaryPaths(CancellationToken cancellationToken)
    {
        var retainedEnd = _prefixSlices.Select(slice => slice.MainStart + slice.Length).DefaultIfEmpty(0).Max();
        var structure = WmlAuthoredStructureScanner.Scan(_main.Text);
        return structure.Problem is null && ReadBlocks(structure.MaskedText, cancellationToken) is { } blocks &&
            blocks.Any(block => block.Depth == 0 && block.Name == "binary_path" && block.Start >= retainedEnd);
    }

    // Called during background scope preparation. A skipped scenario suffix may
    // change a later binary gate, so copying only its literal path tags is unsafe.
    // Evaluate the actual main once with existing bounds; retain only verified
    // mount strings and never the expanded scenarios/units or a capture graph.
    private WccCapturedImageResourceContext CreateMainImageResourceContext(CancellationToken cancellationToken)
    {
        var preludes = new[] { _builtins }.Concat(_capture.PreludeSources).Concat(_capture.CoreUnitPreludeSources).ToArray();
        var contextKey = string.Join("\u001f", new[] { _main.Path, _main.ContentHash, Context.SemanticKey, _capture.CoreVersion ?? "" }
            .Concat(UndefinedSymbols).Concat(preludes.Select(source => source.Path + ":" + source.ContentHash)));
        var identity = WccStaticSourceCapture.GetCapturedContentIdentity(_capture);
        var key = identity is null ? null : identity + "\u001e" + contextKey;
        Dictionary<string, WccCapturedImageResourceContext> local;
        lock (ResourceReceiptGate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (key is not null && ResourceReceipts.TryGetValue(key, out var receipt) && receipt.Rebind(_capture) is { } rebound)
                return rebound;
            local = CaptureResourceContexts.GetValue(_capture, _ => new(StringComparer.Ordinal));
            if (local.TryGetValue(contextKey, out var retained)) return retained;
        }
        // Existing worker limits bound duplicate cold computations. Keep expensive
        // evaluation and projection outside the global cache lock so unrelated
        // packages and cancellation are never serialized behind this main file.
        var request = new WmlStaticEvaluationRequest(_main, Context, preludes, UndefinedSymbols,
            IsInitialEnvironmentComplete: true, IncludeResolver: _capture.IncludeResolver,
            Limits: WmlStaticEvaluationLimits.Campaign);
        var evaluation = new WmlStaticEvaluator().Evaluate(request, cancellationToken);
        var resources = WccCapturedImageResourceContext.CreateForLibraryMain(_capture, evaluation,
            _main, Context, preludes, UndefinedSymbols, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (!resources.HasAuthoritativeSearchOrder) return resources; // Do not retain failures or cancellation.
        lock (ResourceReceiptGate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (key is not null && ResourceReceipts.TryGetValue(key, out var winner) && winner.Rebind(_capture) is { } rebound)
                return rebound;
            if (key is null && local.TryGetValue(contextKey, out var retained)) return retained;
            if (key is not null && WccCapturedImageResourceContext.VerifiedMounts.FromContext(resources) is { } verified)
            {
                while (ResourceReceipts.Count >= MaximumResourceReceipts && ResourceReceiptOrder.TryDequeue(out var oldest))
                    ResourceReceipts.Remove(oldest);
                ResourceReceipts[key] = verified;
                ResourceReceiptOrder.Enqueue(key);
            }
            else local[contextKey] = resources;
            return resources;
        }
    }
}

using System;
using Wcc.Core.Projects;
using Wcc.Core.References;

namespace Wcc.App.ViewModels;

/// <summary>
/// One frozen display route. Resolve is worker-safe; callers inspect IsCurrent
/// on their owner before work and again before publishing or applying results.
/// </summary>
internal sealed class WccImageResourceDisplayTicket
{
    private readonly WccCapturedImageResourceContext? _resources;
    private readonly Func<bool>? _isCurrent;
    private readonly string? _sourcePath;
    private readonly string? _installPath;
    private readonly string? _unavailableReason;

    private WccImageResourceDisplayTicket(string contextSemanticKey, WccCapturedImageResourceContext? resources,
        bool requiresCapturedResources, Func<bool>? isCurrent, string? sourcePath = null,
        string? installPath = null, string? unavailableReason = null)
    {
        ContextSemanticKey = contextSemanticKey;
        _resources = resources;
        RequiresCapturedResources = requiresCapturedResources;
        _isCurrent = isCurrent;
        _sourcePath = sourcePath;
        _installPath = installPath;
        _unavailableReason = unavailableReason;
    }

    // This nonce separates display caches. It is not source or persistence evidence.
    internal string Identity { get; } = Guid.NewGuid().ToString("N");
    internal string ContextSemanticKey { get; }
    internal bool RequiresCapturedResources { get; }
    internal bool AuthorizesPersistence => false;

    /// <summary>Owner-thread check, separate from frozen resource lookup.</summary>
    internal bool IsCurrent => _isCurrent?.Invoke() ?? true;

    internal static WccImageResourceDisplayTicket Captured(string semanticKey,
        WccCapturedImageResourceContext? resources, Func<bool>? isCurrent = null, string? unavailableReason = null) =>
        new(semanticKey, resources, true, isCurrent, unavailableReason: unavailableReason);

    internal static WccImageResourceDisplayTicket Legacy(string semanticKey, string? sourcePath, string? installPath) =>
        new(semanticKey, null, false, null, sourcePath, installPath);

    internal WccImageResourceDisplayTicket WithCurrentGuard(Func<bool> ownerIsCurrent)
    {
        ArgumentNullException.ThrowIfNull(ownerIsCurrent);
        var resourceIsCurrent = _isCurrent;
        return new(ContextSemanticKey, _resources, RequiresCapturedResources,
            () => ownerIsCurrent() && (resourceIsCurrent?.Invoke() ?? true), _sourcePath, _installPath, _unavailableReason);
    }

    /// <summary>
    /// Uses only frozen resources or explicit legacy path facts. It never calls
    /// owner/currentness delegates, marshals to a UI thread or grants edit authority.
    /// </summary>
    internal WccUnitPreviewResolution Resolve(string expression)
    {
        if (!RequiresCapturedResources)
            return WccUnitPreviewPathResolver.ResolveRawImageExpression(_sourcePath, WccSourceOrigin.ImportedExternal,
                expression, WccAssetReferenceKind.Image, _installPath);
        return _resources is { } resources
            ? resources.Resolve(expression, "Captured Story image")
            : new() { HasReference = !string.IsNullOrWhiteSpace(expression), RawExpression = expression,
                SourceLabel = "Captured Story image", UnavailableReason = _unavailableReason ??
                    "The captured Story image resources are unavailable for this context. Reopen Story after context preparation finishes." };
    }
}

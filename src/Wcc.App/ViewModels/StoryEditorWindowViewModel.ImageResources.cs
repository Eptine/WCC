using System;
using System.Collections.Generic;
using System.Linq;
using Wcc.Core.References;
using Wcc.Core.Scenarios;

namespace Wcc.App.ViewModels;

public sealed partial class StoryEditorWindowViewModel
{
    internal sealed record StoryImageCacheKey(string Define, string ContextSemanticKey, string ResourceIdentity,
        string Expression, string? UploadIdentity);

    /// <summary>Frozen worker inputs; currentness is checked separately on the owner.</summary>
    internal sealed class StoryImagePreviewResources(string define, WccImageResourceDisplayTicket ticket,
        IReadOnlyDictionary<string, string> uploads, IReadOnlyDictionary<string, string> uploadIdentities,
        IReadOnlyDictionary<string, WccScenarioStoryUploadReceipt> uploadReceipts, Func<bool> uploadsAreCurrent)
    {
        internal string Define => define;
        internal string Identity => ticket.Identity;
        internal string ContextSemanticKey => ticket.ContextSemanticKey;
        internal bool RequiresCapturedResources => ticket.RequiresCapturedResources;
        internal bool IsCurrent => ticket.IsCurrent && uploadsAreCurrent();
        internal StoryImageCacheKey Key(string expression) => new(define, ContextSemanticKey, Identity, expression,
            uploadIdentities.GetValueOrDefault(UploadBase(expression)));
        internal WccUnitPreviewResolution Resolve(string expression) => uploads.TryGetValue(UploadBase(expression), out var upload)
            ? new() { HasReference = true, RawExpression = expression, ResolvedAbsolutePath = upload, SourceLabel = "Pending Story image" }
            : ticket.Resolve(expression);
        internal byte[]? UploadBytes(string expression) =>
            uploadReceipts.GetValueOrDefault(UploadBase(expression))?.SourceRevision.CopyBytes();
    }

    internal StoryImagePreviewResources CapturePreviewImageResources(string define)
    {
        var uploads = new Dictionary<string, string>(_uploadPreviewPaths, StringComparer.Ordinal);
        var identities = new Dictionary<string, string>(_uploadPreviewIdentities, StringComparer.Ordinal);
        return new(define, Session.CaptureImageResourceTicket(define), uploads, identities,
            _uploads.GroupBy(upload => upload.RelativeReference, StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.Last(), StringComparer.Ordinal),
            () => uploads.Count == _uploadPreviewPaths.Count && identities.Count == _uploadPreviewIdentities.Count &&
                uploads.All(pair => _uploadPreviewPaths.TryGetValue(pair.Key, out var path) && path == pair.Value) &&
                identities.All(pair => _uploadPreviewIdentities.TryGetValue(pair.Key, out var identity) && identity == pair.Value));
    }
}

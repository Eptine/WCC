using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using Wcc.App.Services;
using Wcc.Core.References;
using Wcc.Core.Units;

namespace Wcc.App.ViewModels;

public partial class MainWindowViewModel
{
    // Only the visible layers can exceed the cache budget. A large still image
    // has a different memory cost from an ordinary unit sprite.
    private const int LookaheadFrames = 12;
    private const long LocalArtBudget = 64L * 1024 * 1024;
    private const int LocalArtLimit = 1024;
    private sealed class LocalArt(WccLocalAnimationImageRenderer.Result result, long use)
    {
        public WccLocalAnimationImageRenderer.Result Result { get; } = result;
        public long Bytes { get; } = (long)result.Bitmap.PixelSize.Width * result.Bitmap.PixelSize.Height * 4;
        public long Use { get; set; } = use;
    }

    private ImmutableDictionary<string, LocalArt> _localArt = ImmutableDictionary<string, LocalArt>.Empty;
    // This alias is valid only inside the same resolved timeline. A draft, mount,
    // palette or selection refresh captures and fingerprints its inputs again.
    private readonly record struct LocalImageReference(string Path, string Expression);
    private readonly Dictionary<LocalImageReference, string> _localImageIdentities = [];
    private readonly Dictionary<int, int> _earliestContinuousFrame = [];
    private bool _continuousLocalPlayback;
    private int _lastLocalTrack = -1;
    private AnimationFrameCacheKey? _prefetchLimit;
    private readonly HashSet<AnimationFrameCacheKey> _localAttempted = [];
    private AnimationFrameCacheKey[] _localSchedule = [];
    private (int Start, AnimationFrameCacheKey Key)[]? _localFrameStarts;
    private Task _localWork = Task.CompletedTask;
    private bool _localWorking;
    private AnimationFrameCacheKey? _localCurrentKey;
    private CancellationTokenSource? _localJob;
    private long _localArtUse;
    internal int LocalAnimationRenderCount { get; private set; }

    internal async Task WaitForLocalAnimationFramesAsync()
    {
        Task current;
        do { current = _localWork; await current; }
        while (!ReferenceEquals(current, _localWork));
    }
    private AnimationFrameCacheKey[] GetAnimationLookahead(UnitAnimationPreviewTimeline timeline,
        IReadOnlyList<AnimationFrameCacheKey> active)
    {
        _localFrameStarts ??= timeline.Tracks.SelectMany((track, trackIndex) => track.Frames
            .Select((frame, index) => (Frame: frame, Key: new AnimationFrameCacheKey(trackIndex, index)))
            .Where(item => item.Frame.HasImage)
            .Select(item => (Start: item.Frame.StartTimeMs, item.Key))).OrderBy(item => item.Start).ToArray();
        var first = 0;
        var end = _localFrameStarts.Length;
        while (first < end)
        {
            var middle = first + (end - first) / 2;
            if (_localFrameStarts[middle].Start <= AnimationPreviewPositionMs) first = middle + 1;
            else end = middle;
        }
        var future = _localFrameStarts.Skip(first).Take(LookaheadFrames)
            .Select(item => (Delay: item.Start - AnimationPreviewPositionMs, item.Key));
        if (AnimationPreviewLoop && _localFrameStarts.Length - first < LookaheadFrames)
            future = future.Concat(_localFrameStarts.Take(LookaheadFrames - (_localFrameStarts.Length - first))
                .Select(item => (item.Start - AnimationPreviewPositionMs + timeline.DurationMs, item.Key)));
        // A paused scrub or prepared comparison uses only the authored lookahead.
        // During playback a short particle can repeat inside that same interval.
        var repeating = IsAnimationPreviewPlaying
            ? active.SelectMany(key => NextCycleFrames(timeline.Tracks[key.TrackIndex], key, timeline.EndTimeMs))
            : Enumerable.Empty<(double Delay, AnimationFrameCacheKey Key)>();
        var next = active.Concat(future.Concat(repeating).OrderBy(item => item.Delay)
            .Select(item => item.Key).Distinct().Take(LookaheadFrames));
        return next.Distinct().ToArray();
    }

    private IEnumerable<(double Delay, AnimationFrameCacheKey Key)> NextCycleFrames(UnitAnimationPreviewTrack track,
        AnimationFrameCacheKey key, int endTimeMs)
    {
        if ((!track.Cycles && !track.IsUnitHalo) || track.Frames.Count < 2) yield break;
        var period = track.EndTimeMs - (double)track.StartTimeMs;
        if (period <= 0) yield break;
        var clock = track.FrameClock(ParticleClock(track));
        for (var step = 1; step < track.Frames.Count && step <= LookaheadFrames; step++)
        {
            var index = (key.FrameIndex + step) % track.Frames.Count;
            var frame = track.Frames[index];
            if (!frame.HasImage) continue;
            var delay = frame.StartTimeMs - clock + (index < key.FrameIndex ? period : 0);
            if (AnimationPreviewPositionMs + delay >= (track.HoldUntilTimeMs ?? endTimeMs)) yield break;
            yield return (delay, new(key.TrackIndex, index));
        }
    }

    private void QueueLocalAnimationFrames(UnitAnimationPreviewTimeline timeline, int generation,
        IReadOnlyList<AnimationFrameCacheKey> active)
    {
        if (generation != _animationPreviewGeneration || !ReferenceEquals(timeline, _animationPreviewTimeline)) return;
        var position = AnimationPreviewPositionMs;
        bool Current() => generation == _animationPreviewGeneration && position == AnimationPreviewPositionMs;
        if (!_continuousLocalPlayback) _earliestContinuousFrame.Clear();
        foreach (var track in _earliestContinuousFrame.Keys.Where(index => !active.Any(key => key.TrackIndex == index)).ToArray())
            _earliestContinuousFrame.Remove(track);
        foreach (var key in active) _earliestContinuousFrame.TryAdd(key.TrackIndex, key.FrameIndex);
        var schedule = GetAnimationLookahead(timeline, active);
        var changed = !_localSchedule.SequenceEqual(schedule);
        _localSchedule = schedule;
        if (changed) _prefetchLimit = null;
        if (!_continuousLocalPlayback && _localCurrentKey is { } working && (!schedule.Contains(working) ||
            !active.Contains(working) && active.Any(key => !_localAttempted.Contains(key))))
            _localJob?.Cancel();
        if (!Current()) return;
        foreach (var old in _animationFrameResolutions.Keys.Where(key => !schedule.Contains(key)).ToArray())
        {
            _animationFrameResolutions.Remove(old);
            _animationFrameBitmaps.Remove(old);
            _animationFrameIndicators.Remove(old);
            _animationFrameStatuses.Remove(old);
        }
        _localAttempted.RemoveWhere(key => !schedule.Contains(key) || changed &&
            !_animationFrameBitmaps.ContainsKey(key) && !_animationFrameStatuses.ContainsKey(key));
        foreach (var key in active)
        {
            if (!_animationFrameResolutions.ContainsKey(key))
            {
                var resolved = ResolveAnimationFrameImage(timeline.Tracks[key.TrackIndex].Frames[key.FrameIndex]);
                if (!Current()) return;
                _animationFrameResolutions[key] = resolved;
            }
            if (!_animationFrameBitmaps.ContainsKey(key) && _animationFrameResolutions[key] is { ResolvedAbsolutePath: { } file } resolution &&
                TryGetLocalArt(new(file, resolution.RawExpression ?? file), out var art))
                BindLocalArt(key, art);
            if (!_animationFrameBitmaps.ContainsKey(key) && !_animationFrameStatuses.ContainsKey(key)) _localAttempted.Remove(key);
        }
        if (_localWorking) return;
        _localWorking = true;
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _localWork = completion.Task;
        _ = PrepareLocalQueue(completion);
    }

    private async Task PrepareLocalQueue(TaskCompletionSource completed)
    {
        // Observable preview state belongs to the caller. A desktop dispatcher
        // resumes publications on the UI thread while decoding runs off-thread.
        // A standalone caller without that dispatcher completes work inline.
        var background = SynchronizationContext.Current is AvaloniaSynchronizationContext;
        try
        {
            while (_animationPreviewRenderCancellation is { IsCancellationRequested: false } scope &&
                   _animationPreviewTimeline is { } current && NextLocalFrame() is { } key)
            {
                _lastLocalTrack = key.TrackIndex;
                var version = _animationPreviewGeneration;
                _localCurrentKey = key;
                using var job = CancellationTokenSource.CreateLinkedTokenSource(scope.Token);
                _localJob = job;
                try
                {
                    await PrepareLocalFrame(current, key, version, background, job.Token);
                    if (!job.IsCancellationRequested && version == _animationPreviewGeneration && _localSchedule.Contains(key)) _localAttempted.Add(key);
                }
                catch (OperationCanceledException) when (job.IsCancellationRequested) { }
                finally { _localCurrentKey = null; _localJob = null; }
            }
            completed.TrySetResult();
        }
        catch (Exception error) { completed.TrySetException(error); }
        finally { _localWorking = false; }
    }

    private AnimationFrameCacheKey? NextLocalFrame()
    {
        // During playback, costly tracks may advance while another is decoding.
        // Give each missing visible track a turn before preparing future artwork.
        var active = _activeAnimationFrameKeys.Where(key => !_localAttempted.Contains(key)).ToArray();
        foreach (var key in active)
            if (key.TrackIndex > _lastLocalTrack) return key;
        if (active.Length != 0) return active[0];
        foreach (var key in _localSchedule)
        {
            if (key == _prefetchLimit) break;
            if (!_localAttempted.Contains(key)) return key;
        }
        return null;
    }

    private async Task PrepareLocalFrame(UnitAnimationPreviewTimeline timeline, AnimationFrameCacheKey key,
        int generation, bool background, CancellationToken token)
    {
        bool Current() => !token.IsCancellationRequested && generation == _animationPreviewGeneration &&
            ReferenceEquals(timeline, _animationPreviewTimeline) && _animationEditorSourceIsCurrent?.Invoke() != false &&
            (!_requiresCapturedImageResources || _capturedImageResourcesAreCurrent?.Invoke() == true);
        Task<T> Work<T>(Func<T> work) => background ? Task.Run(work, token) : Task.FromResult(work());
        try
        {
            if (!Current()) return;
            var frame = timeline.Tracks[key.TrackIndex].Frames[key.FrameIndex];
            var resolved = _animationFrameResolutions.GetValueOrDefault(key) ?? ResolveAnimationFrameImage(frame);
            if (!Current()) return;
            _animationFrameResolutions[key] = resolved;
            if (resolved.ResolvedAbsolutePath is not { } path)
            {
                SetAnimationFramePreviewState(key, resolved.UnavailableReason ?? $"The {resolved.SourceLabel} image could not be resolved.", "!");
                return;
            }
            var referenceKey = new LocalImageReference(path, resolved.RawExpression ?? path);
            if (TryGetLocalArt(referenceKey, out var reused))
            {
                PublishLocalArt(key, reused);
                return;
            }
            var expression = WccImageExpressionParser.TryParse(resolved.RawExpression);
            var nested = new Dictionary<string, string>(StringComparer.Ordinal);
            if (expression is { HasModifiers: true })
                foreach (var reference in WccImageExpressionNestedReferenceScanner.FindBaseReferences(expression).Distinct(StringComparer.Ordinal).Take(32))
                {
                    var child = ResolveAnimationFrameImage(new(-1, 0, 0, 1, reference, false) { IsPreviewOpponent = frame.IsPreviewOpponent });
                    if (!Current()) return;
                    if (child.ResolvedAbsolutePath is { } nestedFile) nested[reference] = nestedFile;
                }
            var installation = _wesnothInstallPath;
            // An immutable membership snapshot lets a new image be captured and
            // decoded in one worker visit. Bitmap ownership stays on the UI thread.
            var knownArt = _localArt;
            var (inputs, rendered) = await Work(() =>
            {
                var capture = WccLocalAnimationImageRenderer.Capture(path, expression?.NormalizedExpression ?? path,
                    expression?.HasModifiers == true, nested, installation, token);
                return (capture, knownArt.ContainsKey(capture.Identity) ? null : WccLocalAnimationImageRenderer.Render(capture, token));
            });
            if (!Current()) { rendered?.Bitmap.Dispose(); return; }
            if (!_localArt.TryGetValue(inputs.Identity, out var art))
            {
                // A seek may evict a previously known image while its inputs are read.
                rendered ??= await Work(() => WccLocalAnimationImageRenderer.Render(inputs, token));
                if (!Current()) { rendered.Bitmap.Dispose(); return; }
                LocalAnimationRenderCount++;
                _localArt = _localArt.Add(inputs.Identity, art = new LocalArt(rendered, ++_localArtUse));
            }
            else rendered?.Bitmap.Dispose();
            _localImageIdentities[referenceKey] = inputs.Identity;
            PublishLocalArt(key, art);
            if (Current())
            {
                TrimLocalArt();
                if (_localSchedule.Contains(key) && !_localArt.ContainsKey(inputs.Identity)) _prefetchLimit = key;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or NotSupportedException)
        {
            if (Current() && _localSchedule.Contains(key))
                SetAnimationFramePreviewState(key, "Local animation image unavailable: " + error.Message, "!");
        }
    }

    private bool TryGetLocalArt(LocalImageReference key, out LocalArt art)
    {
        art = null!;
        return _localImageIdentities.TryGetValue(key, out var identity) && _localArt.TryGetValue(identity, out art!);
    }

    private void BindLocalArt(AnimationFrameCacheKey key, LocalArt art)
    {
        art.Use = ++_localArtUse;
        _animationFrameBitmaps[key] = art.Result.Bitmap;
        _animationFrameStatuses[key] = art.Result.Complete ? "Local animation preview." : "Partial local preview: " + art.Result.Notes;
        _animationFrameIndicators[key] = art.Result.Complete ? "✓" : "△";
        _localAttempted.Add(key);
    }

    private void PublishLocalArt(AnimationFrameCacheKey key, LocalArt art)
    {
        if (_localSchedule.Contains(key))
        {
            BindLocalArt(key, art);
            if (_activeAnimationFrameKeys.Contains(key)) RefreshActiveAnimationPreviewPresentation();
        }
        else if (_continuousLocalPlayback)
        {
            // A long decode can finish behind the clock. It can still advance the
            // displayed image on that track while its next frame is being loaded.
            RefreshActiveAnimationPreviewPresentation(key, art.Result.Bitmap);
        }
    }
    private void TrimLocalArt()
    {
        var bytes = _localArt.Values.Sum(art => art.Bytes);
        if (bytes <= LocalArtBudget && _localArt.Count <= LocalArtLimit) return;
        var active = _activeAnimationFrameKeys.Where(_animationFrameBitmaps.ContainsKey).Select(key => _animationFrameBitmaps[key]).ToHashSet();
        active.UnionWith(AnimationPreviewLayers.Select(layer => layer.Bitmap));
        var distance = new Dictionary<Avalonia.Media.Imaging.Bitmap, int>();
        for (int i = 0; i < _localSchedule.Length; i++)
            if (_animationFrameBitmaps.TryGetValue(_localSchedule[i], out var bitmap)) distance.TryAdd(bitmap, i);
        foreach (var (id, art) in _localArt.OrderByDescending(item => distance.GetValueOrDefault(item.Value.Result.Bitmap, int.MaxValue))
                     .ThenBy(item => item.Value.Use).ToArray())
        {
            if (active.Contains(art.Result.Bitmap)) continue;
            foreach (var key in _animationFrameBitmaps.Keys.Where(key => ReferenceEquals(_animationFrameBitmaps[key], art.Result.Bitmap)).ToArray())
            {
                _animationFrameBitmaps.Remove(key);
                _animationFrameIndicators.Remove(key);
                _animationFrameStatuses.Remove(key);
            }
            _localArt = _localArt.Remove(id);
            foreach (var alias in _localImageIdentities.Where(item => item.Value == id).Select(item => item.Key).ToArray())
                _localImageIdentities.Remove(alias);
            bytes -= art.Bytes;
            art.Result.Bitmap.Dispose();
            if (bytes <= LocalArtBudget && _localArt.Count <= LocalArtLimit) break;
        }
    }

    private void ResetLocalAnimationQueue()
    {
        _continuousLocalPlayback = false;
        _lastLocalTrack = -1;
        _prefetchLimit = null;
        _localImageIdentities.Clear();
        _earliestContinuousFrame.Clear();
        _localSchedule = [];
        _localFrameStarts = null;
        _localAttempted.Clear();
        _localJob?.Cancel();
    }

    private void ReleaseLocalAnimationArt()
    {
        foreach (var art in _localArt.Values) art.Result.Bitmap.Dispose();
        _localArt = _localArt.Clear();
    }
}

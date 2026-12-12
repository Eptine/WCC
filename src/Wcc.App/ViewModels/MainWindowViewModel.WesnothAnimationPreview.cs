using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Media.Imaging;
using Wcc.App.Services;
using Wcc.App.ViewModels.Wcc;
using Wcc.Core.References;
using Wcc.Core.Units;

namespace Wcc.App.ViewModels;

public partial class MainWindowViewModel
{
    private readonly record struct EngineImage(string? Expression, bool Default, bool Opponent = false);
    private sealed record EngineResult(string? Path, string Message, string? ContentHash = null);
    private sealed record EngineArt(Bitmap Bitmap, long Use)
    {
        public long Bytes { get; } = (long)Bitmap.PixelSize.Width * Bitmap.PixelSize.Height * 4;
    }
    private readonly Dictionary<EngineImage, EngineResult> _engineImages = new();
    private readonly Dictionary<string, EngineArt> _engineArt = new(StringComparer.Ordinal);
    // Desktop continuations return to Avalonia. A host without a dispatcher
    // can close the modal from another thread while a render is completing.
    // Protect image/progress state only. Host guards, cancellation callbacks
    // and presentation notifications must always run outside this lock.
    private readonly object _engineArtGate = new();
    private EngineImage[] _engineDemand = [];
    private bool _engineDecoding;
    private long _engineUse;
    private CancellationTokenSource? _enginePreparation;
    private CancellationToken _engineToken;
    private UnitAnimationPreviewTimeline? _engineTimeline;
    private (string Key, string Value)[]? _engineConditions;
    private bool _engineNeutralStart, _engineNeutralEnd;
    private string? _engineTerrainCode;
    private bool _engineTailPose;
    private bool _engineOpponent;
    private bool _isEngineAnimationPreview, _engineClosed;
    private int _engineCompleted, _engineTotal;
    private string _engineStatus = "Preparing animation images…";
    public string EnginePreviewStatus => _engineStatus;
    public string EnginePreviewCloseLabel => EnginePreviewReady || _engineClosed ? "Close" : "Cancel";
    public bool HasEnginePreviewFailures => EnginePreviewFailures.Count > 0;
    public ImmutableList<string> EnginePreviewFailures { get; private set; } = ImmutableList<string>.Empty;
    public int EnginePreviewPercent => _engineTotal == 0 ? (EnginePreviewReady ? 100 : 0) : (int)(100L * _engineCompleted / _engineTotal);
    public bool EnginePreviewReady { get; private set; }
    internal Task EnginePreparationTask { get; private set; } = Task.CompletedTask;
    internal bool CanCreateEnginePreview => _animationEditorFrameResolver is not null && _animationEditorSourceIsCurrent?.Invoke() == true;

    internal MainWindowViewModel CreateEnginePreview(string text, Func<bool> draftCurrent)
    {
        if (IsAnimationPreviewPlaying) ToggleAnimationPreviewPlayback();
        var preview = new MainWindowViewModel
        {
            _isEngineAnimationPreview = true, _isReadOnly = true,
            _imageExpressionRenderer = _imageExpressionRenderer,
            _wesnothInstallPath = _wesnothInstallPath, _animationEditorFrameResolver = _animationEditorFrameResolver,
            _animationEditorUnitHalo = _animationEditorUnitHalo,
            _detachedAnimationFlight = _detachedAnimationFlight,
            _detachedAnimationScope = GetAnimationMacroScope(),
            _opponentWeapons = PreviewWeapons.ToArray(), _animationPreviewShowOpponent = AnimationPreviewShowOpponent,
            _animationEditorSourceIsCurrent = () => draftCurrent() && _animationEditorSourceIsCurrent?.Invoke() == true,
            AnimationCanvasSettings = AnimationCanvasSettings,
            _sourceTerrainOptions = _sourceTerrainOptions, _animationPreviewTerrain = AnimationPreviewTerrain,
            _previewTerrainCatalog = _previewTerrainCatalog, _previewTerrainInstallation = _previewTerrainInstallation,
            _animationPreviewTake = _animationPreviewTake,
            AnimationPreviewDirection = AnimationPreviewDirection, AnimationPreviewOutcome = AnimationPreviewOutcome,
            AnimationPreviewLoop = AnimationPreviewLoop, AnimationPreviewSpeedPercent = AnimationPreviewSpeedPercent,
            AnimationPreviewNeutralStart = AnimationPreviewNeutralStart, AnimationPreviewNeutralEnd = AnimationPreviewNeutralEnd,
            AnimationPreviewNeutralAudioTail = AnimationPreviewNeutralAudioTail,
            AnimationPreviewWaitForAudio = AnimationPreviewWaitForAudio,
            AnimationSoundEnabled = AnimationSoundEnabled
        };
        preview._currentSourceMacroDefinitions.AddRange(_currentSourceMacroDefinitions);
        if (_animationSoundResolver is not null)
            preview.ConfigureAnimationSoundPreview(new WccAnimationAudioPlayer(_wesnothInstallPath), _animationSoundResolver);
        var document = UnitTypeImporter.ImportSingleAnimationFromRawText(text);
        var expansion = ExpandAnimationEditorSource(text);
        preview.SelectedUnit = new UnitDocVm(UnitTypeImporter.ImportAllFromText("[unit_type]\nid=__wcc_animation_preview\n[/unit_type]").Single());
        var effective = UnitTypeImporter.ImportSingleAnimationFromRawText(expansion.ExpandedText);
        preview._disabledAnimationTracks.UnionWith(_disabledAnimationTracks);
        preview._hiddenPresetCalls.UnionWith(_hiddenPresetCalls);
        preview.UpdateAnimationTerrainImage();
        preview.SelectPreviewAnimation(new(document, effective, 0, null, expansion), SnapshotAnimationConditions());
        preview.AnimationPreviewPositionMs = AnimationPreviewPositionMs;
        return preview;
    }

    private void QueueEngineFrames(UnitAnimationPreviewTimeline timeline, int generation)
    {
        if (_engineClosed || generation != _animationPreviewGeneration) return;
        var tail = _audioTailPose is not null && !AnimationPreviewLoop && AnimationPreviewNeutralAudioTail && AnimationSoundEnabled;
        if (!ReferenceEquals(timeline, _engineTimeline) || tail != _engineTailPose)
        {
            _engineTimeline = timeline;
            var conditions = AnimationPreviewConditions.Where(c => c.EffectiveValue is not null)
                .Select(c => (c.Key, Value: c.EffectiveValue!)).ToArray();
            if (_engineConditions is null || !conditions.SequenceEqual(_engineConditions) || _engineOpponent != AnimationPreviewShowOpponent ||
                _engineNeutralStart != AnimationPreviewNeutralStart || _engineNeutralEnd != AnimationPreviewNeutralEnd ||
                _engineTerrainCode != AnimationPreviewTerrainCode || tail != _engineTailPose)
            {
                _engineConditions = conditions;
                _engineNeutralStart = AnimationPreviewNeutralStart;
                _engineOpponent = AnimationPreviewShowOpponent;
                _engineNeutralEnd = AnimationPreviewNeutralEnd;
                _engineTerrainCode = AnimationPreviewTerrainCode;
                _engineTailPose = tail;
                var next = new CancellationTokenSource();
                CancellationTokenSource? previous;
                var token = next.Token;
                lock (_engineArtGate)
                {
                    if (_engineClosed) { next.Dispose(); return; }
                    previous = _enginePreparation;
                    _enginePreparation = next;
                    _engineToken = token;
                }
                previous?.Cancel();
                previous?.Dispose();
                var work = PrepareEngineImagesAsync(conditions.ToDictionary(c => c.Key, c => c.Value,
                    StringComparer.OrdinalIgnoreCase), _engineNeutralStart, _engineNeutralEnd, _engineTerrainCode, tail ? _audioTailPose?.Frames[0] : null, token);
                lock (_engineArtGate)
                    if (OwnsEngineRun(token)) EnginePreparationTask = work;
            }
        }
        ShowEngineImages();
    }

    private bool EngineCurrent(CancellationToken token) => !token.IsCancellationRequested &&
        _animationEditorSourceIsCurrent?.Invoke() == true && !token.IsCancellationRequested;

    // Called only under _engineArtGate. Checking the ticket also covers the
    // interval between installing a new run and cancelling its predecessor.
    private bool OwnsEngineRun(CancellationToken token) => !_engineClosed && token == _engineToken && !token.IsCancellationRequested;

    private void NotifyEngineProgress()
    {
        OnPropertyChanged(nameof(EnginePreviewStatus));
        OnPropertyChanged(nameof(EnginePreviewPercent));
        OnPropertyChanged(nameof(EnginePreviewReady));
        OnPropertyChanged(nameof(EnginePreviewCloseLabel));
    }

    private void NotifyEngineFailures()
    {
        OnPropertyChanged(nameof(EnginePreviewFailures));
        OnPropertyChanged(nameof(HasEnginePreviewFailures));
    }

    private async Task PrepareEngineImagesAsync(IReadOnlyDictionary<string,string> conditions, bool neutralStart,
        bool neutralEnd, string? terrainCode, UnitAnimationPreviewFrame? tailPose, CancellationToken token)
    {
        var animation = SelectedAnimation!;
        var opponent = GetPreviewOpponent();
        var weapons = PreviewWeapons;
        lock (_engineArtGate)
        {
            if (!OwnsEngineRun(token)) return;
            EnginePreviewReady = false;
            _engineCompleted = _engineTotal = 0;
            _engineImages.Clear();
            EnginePreviewFailures = ImmutableList<string>.Empty;
            _engineStatus = "Collecting images across directions and strike outcomes…";
        }
        NotifyEngineFailures();
        NotifyEngineProgress();
        try
        {
            var frames = await Task.Run(() =>
            {
                var distinct = new Dictionary<EngineImage,UnitAnimationPreviewFrame>();
                if (tailPose is not null) distinct[new(tailPose.ImageExpression, tailPose.UsesUnitDefaultImage)] = tailPose;
                foreach (var direction in AnimationPreviewDirectionOptions)
                    foreach (var outcome in AnimationPreviewOutcomeOptions.Select(ParsePreviewOutcome))
                    {
                        token.ThrowIfCancellationRequested();
                        var branch = UnitAnimationPreviewTimelineBuilder.Build(animation.PreviewDocument,
                            new(direction, outcome, conditions, neutralStart, neutralEnd, TerrainCode: terrainCode), animation.MacroExpansion);
                        Collect(branch);
                        for (var take = 1; take < branch.MatchingTakeCount; ++take)
                        {
                            token.ThrowIfCancellationRequested();
                            Collect(UnitAnimationPreviewTimelineBuilder.Build(animation.PreviewDocument,
                                new(direction, outcome, conditions, neutralStart, neutralEnd, TerrainCode: terrainCode, MatchingTake: take),
                                animation.MacroExpansion));
                        }

                        void Collect(UnitAnimationPreviewTimeline candidate)
                        {
                            opponent?.AddTo(candidate, ElvishFighterPreview.AttackRange(animation.PreviewDocument, weapons, candidate), direction, outcome);
                            _animationEditorUnitHalo?.AddTo(candidate);
                            foreach (var track in candidate.Tracks)
                                foreach (var frame in track.Frames.Where(frame => frame.HasImage))
                                    distinct.TryAdd(new(frame.ImageExpression, frame.UsesUnitDefaultImage, frame.IsPreviewOpponent), frame);
                        }
                    }
                return distinct;
            }, token);
            if (!EngineCurrent(token)) return;
            var inputs = new Dictionary<(string Expression, string? Path, string? Error, bool Opponent),List<EngineImage>>();
            foreach (var (image, frame) in frames)
            {
                var source = ResolveAnimationFrameImage(frame);
                if (!source.HasReference && frame.UsesUnitDefaultImage && frame.SourceFrameOrdinal < 0)
                    continue;
                var input = (source.RawExpression ?? image.Expression ?? "(unit image)", source.ResolvedAbsolutePath,
                    source.IsResolved ? null : source.UnavailableReason ?? "Image could not be resolved.", frame.IsPreviewOpponent);
                if (!inputs.TryGetValue(input, out var matching)) inputs[input] = matching = [];
                matching.Add(image);
            }
            foreach (var (input, matching) in inputs)
            {
                if (!EngineCurrent(token)) return;
                lock (_engineArtGate)
                {
                    if (!OwnsEngineRun(token)) return;
                    _engineTotal = inputs.Count;
                    _engineStatus = $"Preparing image {_engineCompleted + 1} of {_engineTotal} · {input.Expression}";
                }
                OnPropertyChanged(nameof(EnginePreviewStatus));
                EngineResult result;
                if (input.Error is not null) result = new(null, input.Error);
                else
                {
                    var operands = new Dictionary<string,string>(StringComparer.Ordinal);
                    var parsed = WccImageExpressionParser.TryParse(input.Expression);
                    if (parsed?.HasModifiers == true)
                        foreach (var nested in WccImageExpressionNestedReferenceScanner.FindBaseReferences(parsed))
                            if (ResolveAnimationFrameImage(new(-1, 0, 0, 1, nested, false) { IsPreviewOpponent = input.Opponent }).ResolvedAbsolutePath is { } path)
                                operands[nested] = path;
                    var prepared = await Task.Run(async () =>
                    {
                        var rendered = await _imageExpressionRenderer.PrepareAnimationPreview(_wesnothInstallPath,
                            input.Expression, input.Path, operands).RenderAsync(token).ConfigureAwait(false);
                        if (!rendered.IsSuccess || rendered.RenderedPath is not { } output)
                            return (Result: new EngineResult(null, rendered.Diagnostic ?? rendered.Status.ToString()), Art: (Bitmap?)null);
                        token.ThrowIfCancellationRequested();
                        return ReadEngineBitmap(output, rendered.Status == WccImageExpressionRenderStatus.Unmodified
                            ? "Source image" : "Wesnoth image");
                    }, token);
                    if (!EngineCurrent(token)) { prepared.Art?.Dispose(); return; }
                    lock (_engineArtGate)
                    {
                        if (!OwnsEngineRun(token)) { prepared.Art?.Dispose(); return; }
                        result = prepared.Result;
                        if (prepared.Art is { } bitmap && result.ContentHash is { } hash)
                        {
                            if (!_engineArt.TryAdd(hash, new(bitmap, ++_engineUse))) bitmap.Dispose();
                            TrimEngineArt();
                        }
                    }
                }
                if (!EngineCurrent(token)) return;
                lock (_engineArtGate)
                {
                    if (!OwnsEngineRun(token)) return;
                    foreach (var image in matching) _engineImages[image] = result;
                    if (result.Path is null)
                        EnginePreviewFailures = EnginePreviewFailures.Add(input.Expression + " — " + result.Message);
                    _engineCompleted++;
                }
                if (result.Path is null) NotifyEngineFailures();
                OnPropertyChanged(nameof(EnginePreviewPercent));
            }
            if (!EngineCurrent(token)) return;
            lock (_engineArtGate)
            {
                if (!OwnsEngineRun(token)) return;
                EnginePreviewReady = true;
                _engineStatus = inputs.Count == 0 ? "This animation has no visual images." :
                    $"Prepared {_engineCompleted} of {_engineTotal} distinct images · {EnginePreviewFailures.Count} failed";
            }
            NotifyEngineProgress();
            if (!EngineCurrent(token)) return;
            ShowEngineImages();
            if (EngineCurrent(token)) RefreshActiveAnimationPreviewPresentation();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (!EngineCurrent(token)) return;
            lock (_engineArtGate)
            {
                if (!OwnsEngineRun(token)) return;
                _engineStatus = "Could not prepare the animation images. " + error.Message;
            }
            OnPropertyChanged(nameof(EnginePreviewStatus));
        }
    }

    private void ShowEngineImages()
    {
        lock (_engineArtGate)
        {
            if (!EnginePreviewReady || _engineClosed || _engineTimeline is not { } timeline) return;
            BindEngineBitmaps(timeline);
            var demand = GetAnimationLookahead(timeline, _activeAnimationFrameKeys).Select(key =>
            {
                var frame = timeline.Tracks[key.TrackIndex].Frames[key.FrameIndex];
                return new EngineImage(frame.ImageExpression, frame.UsesUnitDefaultImage, frame.IsPreviewOpponent);
            }).Distinct().ToArray();
            if (!_engineDemand.SequenceEqual(demand)) _engineDemand = demand;
            if (_engineDecoding || !demand.Any(image => _engineImages.TryGetValue(image, out var result) &&
                    result.ContentHash is { } hash && !_engineArt.ContainsKey(hash))) return;
            _engineDecoding = true;
        }
        _ = DecodeEngineLookaheadAsync();
    }

    private void BindEngineBitmaps(UnitAnimationPreviewTimeline timeline)
    {
        _animationFrameBitmaps.Clear();
        foreach (var key in _activeAnimationFrameKeys)
        {
            var frame = timeline.Tracks[key.TrackIndex].Frames[key.FrameIndex];
            var image = new EngineImage(frame.ImageExpression, frame.UsesUnitDefaultImage, frame.IsPreviewOpponent);
            if (!_engineImages.TryGetValue(image, out var result)) continue;
            _animationFrameStatuses[key] = result.Message;
            _animationFrameIndicators[key] = result.Path is null ? "!" : "✓";
            if (result.ContentHash is not { } hash || !_engineArt.TryGetValue(hash, out var art)) continue;
            _engineArt[hash] = art with { Use = ++_engineUse };
            _animationFrameBitmaps[key] = art.Bitmap;
        }
        TrimEngineArt();
    }

    private async Task DecodeEngineLookaheadAsync()
    {
        EngineImage[]? last = null;
        HashSet<EngineImage> attempted = [];
        try
        {
            while (true)
            {
                EngineImage image = default;
                EngineResult? result = null;
                CancellationToken token;
                lock (_engineArtGate)
                {
                    token = _engineToken;
                    if (!EnginePreviewReady || !OwnsEngineRun(token)) return;
                    if (!ReferenceEquals(last, _engineDemand)) { last = _engineDemand; attempted.Clear(); }
                    foreach (var wanted in _engineDemand)
                    {
                        if (!_engineImages.TryGetValue(wanted, out var found) || found.ContentHash is not { } hash ||
                            _engineArt.ContainsKey(hash) || !attempted.Add(wanted)) continue;
                        image = wanted; result = found; break;
                    }
                    if (result is null) return;
                }
                if (!EngineCurrent(token)) return;
                var decoded = await Task.Run(() => ReadEngineBitmap(result.Path!, result.Message, result.ContentHash));
                if (!EngineCurrent(token)) { decoded.Art?.Dispose(); continue; }
                lock (_engineArtGate)
                {
                    if (!OwnsEngineRun(token) || !_engineDemand.Contains(image) || _engineTimeline is not { } timeline)
                    { decoded.Art?.Dispose(); continue; }
                    if (decoded.Art is { } bitmap)
                    {
                        if (!_engineArt.TryAdd(result.ContentHash!, new(bitmap, ++_engineUse))) bitmap.Dispose();
                    }
                    else
                    {
                        _engineImages[image] = decoded.Result;
                        if (!EnginePreviewFailures.Contains(decoded.Result.Message))
                            EnginePreviewFailures = EnginePreviewFailures.Add(decoded.Result.Message);
                        _engineStatus = $"Prepared {_engineCompleted} of {_engineTotal} distinct images · {EnginePreviewFailures.Count} failed";
                    }
                    BindEngineBitmaps(timeline);
                }
                if (decoded.Art is null) { NotifyEngineFailures(); OnPropertyChanged(nameof(EnginePreviewStatus)); }
                if (EngineCurrent(token)) RefreshActiveAnimationPreviewPresentation();
            }
        }
        finally { lock (_engineArtGate) _engineDecoding = false; }
    }

    private static (EngineResult Result, Bitmap? Art) ReadEngineBitmap(string path, string label, string? expected = null)
    {
        try
        {
            using var stream = File.OpenRead(path);
            var hash = Convert.ToHexString(SHA256.HashData(stream));
            if (expected is not null && hash != expected)
                return (new(null, "The prepared image changed. Reopen the preview: " + path), null);
            stream.Position = 0;
            return (new(path, label, hash), new Bitmap(stream));
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            return (new(null, "Could not decode " + path + ". " + error.Message), null);
        }
    }

    private void TrimEngineArt()
    {
        const int decodedImageLimit = 48;
        var bytes = _engineArt.Values.Sum(art => art.Bytes);
        if (_engineArt.Count <= decodedImageLimit && bytes <= LocalArtBudget) return;
        var visible = _animationFrameBitmaps.Values.ToHashSet();
        foreach (var (key, art) in _engineArt.OrderBy(pair => pair.Value.Use).ToArray())
        {
            if (visible.Contains(art.Bitmap)) continue;
            _engineArt.Remove(key);
            bytes -= art.Bytes;
            art.Bitmap.Dispose();
            if (_engineArt.Count <= decodedImageLimit && bytes <= LocalArtBudget) break;
        }
    }

    internal void CloseEnginePreview()
    {
        CancellationTokenSource? preparation;
        lock (_engineArtGate)
        {
            if (_engineClosed) return;
            _engineClosed = true;
            preparation = _enginePreparation;
            _enginePreparation = null;
            EnginePreviewReady = false;
            _engineCompleted = _engineTotal = 0;
            EnginePreviewFailures = ImmutableList<string>.Empty;
            _engineImages.Clear();
            _engineDemand = [];
            _engineStatus = "Preview closed. Reopen it for the current animation.";
        }
        preparation?.Cancel();
        preparation?.Dispose();
        CloseAnimationEditorPreview();
        lock (_engineArtGate)
        {
            foreach (var art in _engineArt.Values) art.Bitmap.Dispose();
            _engineArt.Clear();
        }
        NotifyEngineFailures();
        NotifyEngineProgress();
    }
}

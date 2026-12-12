using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Wcc.App.Services;
using Wcc.App.ViewModels.Wcc;
using Wcc.Core.Library;
using Wcc.Core.Projects;
using Wcc.Core.References;
using Wcc.Core.Units;
using Wcc.Core.Wml;
using Wcc.Core.Wml.Checking;

namespace Wcc.App.ViewModels;

public partial class MainWindowViewModel
{
    internal UnitAnimationPreviewTimeline? AnimationEditorPreviewTimeline => _animationPreviewTimeline;
    internal WmlMacroExpansionResult ExpandAnimationEditorSource(string text) =>
        _macroExpansionService.Expand(text, BuildCurrentSourceMacroExpansionDefinitions(), GetAnimationMacroScope().Resolver);
    internal string ExpandAnimationEditorFrames(string text) => ExpandAnimationEditorSource(text).ExpandedText;
    private string? ResolveAnimationSoundValue(string raw)
    {
        if (_animationEditorSourceIsCurrent?.Invoke() == false ||
            _requiresCapturedImageResources && !HasCurrentCapturedImageResourceContext) return null;
        var value = _macroExpansionService.ResolveValue(raw, BuildCurrentSourceMacroExpansionDefinitions(), GetAnimationMacroScope().Resolver);
        return value.State == WmlResolvedValueState.Resolved && value.EffectiveValue.IndexOfAny(['\r', '\n']) < 0 &&
            value.MacroUses.All(use => use.CandidateDefinitions is [var definition] && definition.Name == use.MacroName)
            ? value.EffectiveValue : null;
    }
    private Func<UnitAnimationPreviewFrame, WccUnitPreviewResolution>? _animationEditorFrameResolver;
    private Func<bool>? _animationEditorSourceIsCurrent;

    private IWccAnimationAudioPlayer? _animationAudioPlayer;
    private Func<string, string?>? _animationSoundResolver;
    private readonly Dictionary<string, int> _previousAnimationSoundChoices = new(StringComparer.Ordinal);
    private bool _animationSoundEnabled = true;
    private readonly HashSet<(string Track, bool Audio, AnimationTrackCondition Condition)> _disabledAnimationTracks = [];
    private static readonly AnimationTrackCondition[] StrikeOutcomes =
        [AnimationTrackCondition.Hit, AnimationTrackCondition.Miss, AnimationTrackCondition.Kill];
    private readonly HashSet<(int Line, string Raw)> _hiddenPresetCalls = [];
    internal void ResetPresetVisibility() => _hiddenPresetCalls.Clear();
    internal bool PresetIsEnabled(AnimationPresetCall call) => !_hiddenPresetCalls.Contains((call.Line, call.RawCall.ReplaceLineEndings("\n")));
    internal void SetPresetPreviewEnabled(AnimationPresetCall call, bool enabled)
    {
        var key = (call.Line, call.RawCall.ReplaceLineEndings("\n"));
        if (enabled) _hiddenPresetCalls.Remove(key); else _hiddenPresetCalls.Add(key);
        UpdateAudioTailRange();
        ShowAnimationFrameAtCurrentPosition(force: true);
    }
    private bool PresetFrameIsEnabled(WmlMacroExpansionProvenance? origin)
    {
        if (origin is null || _hiddenPresetCalls.Count == 0) return true;
        var outer = origin.Depth == 0 ? origin : _animationPreviewTimeline?.MacroExpansions.FirstOrDefault(
            call => call.Depth == 0 && call.InvocationLineIndex == origin.InvocationLineIndex);
        return outer is null || !_hiddenPresetCalls.Contains((outer.InvocationLineIndex, outer.RawInvocation.ReplaceLineEndings("\n")));
    }
    internal bool TrackIsEnabled(string track, bool audio, AnimationTrackCondition condition)
    {
        if (condition is AnimationTrackCondition.Hit or AnimationTrackCondition.Miss or AnimationTrackCondition.Kill)
            return !_disabledAnimationTracks.Contains((track, audio, condition));
        return StrikeOutcomes.Any(outcome => condition.Includes(outcome) && !_disabledAnimationTracks.Contains((track, audio, outcome)));
    }
    private AnimationTrackCondition PlayingTrackOutcome => (AnimationTrackCondition)SelectedStrikeOutcome.AsStrikeResult();
    internal void SetTrackPreviewEnabled(string track, bool audio, AnimationTrackCondition condition, bool enabled)
    {
        foreach (var outcome in StrikeOutcomes)
        {
            if (!condition.Includes(outcome)) continue;
            if (enabled) _disabledAnimationTracks.Remove((track, audio, outcome));
            else if (_disabledAnimationTracks.Add((track, audio, outcome)) && audio)
                _animationAudioPlayer?.StopTrack(track + ":" + outcome);
        }
        if (audio)
        {
            UpdateAudioTailRange();
        }
        else ShowAnimationFrameAtCurrentPosition(force: true);
    }
    private bool _animationSoundIncludesStart;
    private bool _preserveAnimationSoundTail;
    private bool _finishedAnimationPlayback;
    private bool _neutralDuringAudioTail = true;
    private bool _waitForAnimationAudio = true;
    private UnitAnimationPreviewTrack? _audioTailPose;
    private double _predictedAudioEndMs = double.NegativeInfinity;
    private double _runningAudioEndMs = double.NegativeInfinity;
    private long _playingSoundUntil;
    private string _animationSoundStatus = "Sound preview is available in the Animation Editor.";
    public bool CanOpenAnimationEditor => SelectedUnit is not null && SelectedAnimation is not null;
    public bool AnimationSoundEnabled
    {
        get => _animationSoundEnabled;
        set
        {
            if (!SetField(ref _animationSoundEnabled, value)) return;
            if (!value) { _animationAudioPlayer?.Stop(); ResetRunningSoundClock(); }
            UpdateAudioTailRange();
        }
    }

    public bool AnimationPreviewNeutralAudioTail
    {
        get => _neutralDuringAudioTail;
        set
        {
            if (SetField(ref _neutralDuringAudioTail, value) && _animationPreviewTimeline is not null)
                ShowAnimationFrameAtCurrentPosition(force: true);
        }
    }

    public bool AnimationPreviewWaitForAudio
    {
        get => _waitForAnimationAudio;
        set
        {
            if (SetField(ref _waitForAnimationAudio, value)) UpdateAudioTailRange();
        }
    }

    private bool AudioTailAt(UnitAnimationPreviewTimeline timeline, double position) =>
        !AnimationPreviewLoop && AnimationPreviewMaximumMs > timeline.EndTimeMs && position >= timeline.EndTimeMs;

    private void ResetRunningSoundClock(bool keepObservedRange = false)
    {
        _finishedAnimationPlayback = false;
        _playingSoundUntil = 0;
        if (!keepObservedRange)
        {
            var previous = AnimationPreviewMaximumMs;
            _runningAudioEndMs = double.NegativeInfinity;
            if (previous != AnimationPreviewMaximumMs)
            {
                OnPropertyChanged(nameof(AnimationPreviewMaximumMs));
                OnPropertyChanged(nameof(AnimationPreviewPositionLabel));
            }
        }
    }

    private void AnimationSoundStarted(string path)
    {
        if (AnimationPreviewLoop || _animationAudioPlayer?.TryGetDurationMs(path, out var duration) != true ||
            !double.IsFinite(duration) || duration <= 0) return;
        _playingSoundUntil = Math.Max(_playingSoundUntil, Stopwatch.GetTimestamp() + (long)(duration / 1000d * Stopwatch.Frequency));
        ExtendRunningSoundRange(AnimationPreviewPositionMs + duration * AnimationPreviewSpeedPercent / 100d);
    }

    private void ExtendRunningSoundRange(double end)
    {
        var previous = AnimationPreviewMaximumMs;
        _runningAudioEndMs = Math.Max(_runningAudioEndMs, end);
        if (AnimationPreviewMaximumMs <= previous || _animationPreviewTimeline is not { } timeline) return;
        EnsureAudioTailPose(timeline);
        OnPropertyChanged(nameof(AnimationPreviewMaximumMs));
    }

    private void EnsureAudioTailPose(UnitAnimationPreviewTimeline timeline)
    {
        if (timeline.NoMatchingAnimation || _audioTailPose is not null || AnimationPreviewMaximumMs <= timeline.EndTimeMs) return;
        _audioTailPose = UnitAnimationPreviewTimelineBuilder.CreateAudioTailPose(timeline);
        timeline.Tracks.Add(_audioTailPose);
        _localFrameStarts = null;
    }

    private void UpdateAudioTailRange(bool notify = true)
    {
        if (_animationPreviewTimeline is not { } timeline) return;
        var end = double.NegativeInfinity;
        if (!AnimationPreviewLoop && AnimationSoundEnabled && _animationAudioPlayer is not null)
        {
            foreach (var group in timeline.SoundEvents.Where(cue => TrackIsEnabled(cue.TrackTagName, true, PlayingTrackOutcome) &&
                         PresetFrameIsEnabled(cue.MacroProvenance)).GroupBy(cue => cue.SoundExpression))
            {
                if (MeasureAnimationSound(group.First().Alternatives, requireAll: false) is { } duration)
                    end = Math.Max(end, group.Max(cue => cue.StartTimeMs) + duration * AnimationPreviewSpeedPercent / 100d);
            }
        }
        if (!ReferenceEquals(timeline, _animationPreviewTimeline)) return;
        _predictedAudioEndMs = end;
        EnsureAudioTailPose(timeline);
        if (!notify) return;
        OnPropertyChanged(nameof(AnimationPreviewMaximumMs));
        OnPropertyChanged(nameof(AnimationPreviewPositionLabel));
        if (AnimationPreviewPositionMs > AnimationPreviewMaximumMs)
            SetAnimationPreviewPosition(AnimationPreviewMaximumMs, fromPlayback: false);
        ShowAnimationFrameAtCurrentPosition(force: true);
    }
    public string AnimationSoundStatus { get => _animationSoundStatus; private set => SetField(ref _animationSoundStatus, value); }

    internal AnimationEditorWindowViewModel? CreateAnimationEditor(Func<bool>? hostIsCurrent = null)
    {
        if (SelectedUnit is not { } unit || SelectedAnimation is not { } animation) return null;
        return OpenAnimationDraft(unit, animation, false, hostIsCurrent);
    }

    internal IReadOnlyList<string> AnimationAttackNames => PreviewWeapons.Select(attack => attack.Attack.Name?.Trim().Trim('"'))
        .Where(name => !string.IsNullOrWhiteSpace(name)).Select(name => name!).Distinct(StringComparer.Ordinal).ToArray();

    internal AnimationEditorWindowViewModel? CreateNewAnimationEditor(string text, Func<bool>? hostIsCurrent = null)
    {
        if (!CanAddAnimation || SelectedUnit is not { } unit || hostIsCurrent?.Invoke() == false) return null;
        var document = UnitTypeImporter.ImportSingleAnimationFromRawText(text);
        var row = new UnitAnimationVm(document, document, -1, null)
        {
            UnitHalo = ReadHalo((_unitEffectiveDisplay?.PreviewDocument ?? unit.Document).EditableBlock, null)
        };
        return OpenAnimationDraft(unit, row, true, hostIsCurrent);
    }

    private AnimationEditorWindowViewModel OpenAnimationDraft(UnitDocVm unit, UnitAnimationVm animation, bool creating, Func<bool>? hostIsCurrent)
    {
        var selected = SelectedAnimation;
        var source = creating ? animation.Document : GetSelectedAnimationDocument();
        var writable = creating ? CanAddAnimation : CanEditSelectedAnimationRaw && !animation.IsInherited && !UnitHasBaseUnit &&
            source is not null && ReferenceEquals(source, animation.Document);
        var initial = (writable ? source! : animation.PreviewDocument).EditableBlock.ToRawText();
        var draft = RenderPatchedFile();
        var guard = CaptureRawEditorApplyGuard();
        var displayContext = CaptureUnitPickerDisplayContext();
        var resources = _capturedImageResources;
        var resourcesCurrent = _capturedImageResourcesAreCurrent;
        var requiresResources = _requiresCapturedImageResources;
        var installation = _wesnothInstallPath;
        var sourcePath = animation.EffectiveSourcePath ?? _currentSourcePath;
        var sourceOrigin = _currentSourceOrigin;
        var macros = _currentSourceMacroDefinitions.ToArray();
        var snapshot = _macroLibrarySnapshot;
        var scope = _macroVisibleRevisionIds;
        var resolver = _macroDefinitionResolver;
        var closed = false;
        bool DisplayCurrent() => !closed && (hostIsCurrent?.Invoke() ?? true) &&
            Equals(displayContext, CaptureUnitPickerDisplayContext()) && ReferenceEquals(unit, SelectedUnit) &&
            ReferenceEquals(selected, SelectedAnimation) && ReferenceEquals(snapshot, _macroLibrarySnapshot) &&
            ReferenceEquals(scope, _macroVisibleRevisionIds) && ReferenceEquals(resolver, _macroDefinitionResolver) &&
            ReferenceEquals(resources, _capturedImageResources) && requiresResources == _requiresCapturedImageResources &&
            ReferenceEquals(resourcesCurrent, _capturedImageResourcesAreCurrent) &&
            (!requiresResources || resources is not null && resourcesCurrent?.Invoke() == true);
        bool Current() => DisplayCurrent() && writable && guard() &&
            string.Equals(draft, RenderPatchedFile(), StringComparison.Ordinal);
        var imported = new Dictionary<string, string>(StringComparer.Ordinal);
        var importedSounds = new Dictionary<string, string>(StringComparer.Ordinal);
        var defaultImage = ResolveUnitAnimationFrameImage(new(-1, 0, 0, 1, null, true), animation);
        WccUnitPreviewResolution Resolve(UnitAnimationPreviewFrame frame)
        {
            if (!DisplayCurrent()) return new() { HasReference = true, UnavailableReason = "The animation source changed. Reopen its editor." };
            if (frame.UsesUnitDefaultImage)
            {
                var expression = defaultImage.RawExpression;
                if (!string.IsNullOrWhiteSpace(frame.ImageExpression)) expression += frame.ImageExpression;
                return new() { HasReference = defaultImage.HasReference, RawExpression = expression,
                    ResolvedAbsolutePath = defaultImage.ResolvedAbsolutePath, SourceLabel = "unit image",
                    UnavailableReason = defaultImage.UnavailableReason };
            }
            var expressionInfo = WccImageExpressionParser.TryParse(frame.ImageExpression);
            if (expressionInfo is not null && imported.TryGetValue(expressionInfo.BaseReference, out var path))
                return new() { HasReference = true, RawExpression = expressionInfo.NormalizedExpression,
                    ResolvedAbsolutePath = path, SourceLabel = "imported animation image" };
            if (requiresResources)
                return resources is not null && resourcesCurrent?.Invoke() == true
                    ? resources.Resolve(frame.ImageExpression, "animation frame")
                    : new() { HasReference = true, RawExpression = frame.ImageExpression,
                        UnavailableReason = "The campaign image context changed. Reopen its Animation Editor." };
            return WccUnitPreviewPathResolver.ResolveRawImageExpression(sourcePath, sourceOrigin,
                frame.ImageExpression, WccAssetReferenceKind.Image, installation, macros, "animation frame");
        }
        var preview = new MainWindowViewModel
        {
            _imageExpressionRenderer = _imageExpressionRenderer,
            _currentSourcePath = sourcePath, _currentSourceOrigin = sourceOrigin,
            _wesnothInstallPath = installation, _macroLibrarySnapshot = snapshot,
            _detachedAnimationScope = GetAnimationMacroScope(),
            _detachedAnimationFlight = new(() => DisplayCurrent() ? ReadAnimationFlight(animation) : AnimationFlight.Unknown),
            _macroVisibleRevisionIds = scope, _macroDefinitionResolver = resolver,
            _animationEditorFrameResolver = Resolve, AnimationCanvasSettings = this.AnimationCanvasSettings,
            AnimationPreviewDirection = AnimationPreviewDirection, AnimationPreviewOutcome = AnimationPreviewOutcome,
            _sourceTerrainOptions = _sourceTerrainOptions, _animationPreviewTerrain = AnimationPreviewTerrain,
            _previewTerrainCatalog = _previewTerrainCatalog, _previewTerrainInstallation = _previewTerrainInstallation,
            _animationPreviewTake = _animationPreviewTake,
            _animationEditorUnitHalo = animation.UnitHalo,
            _opponentWeapons = PreviewWeapons.ToArray(), _animationPreviewShowOpponent = AnimationPreviewShowOpponent,
            _animationEditorSourceIsCurrent = DisplayCurrent,
            _isReadOnly = true, AnimationPreviewNeutralStart = false, AnimationPreviewNeutralEnd = false
        };
        preview._currentSourceMacroDefinitions.AddRange(macros);
        preview.UpdateAnimationTerrainImage();
        var previewUnit = UnitTypeImporter.ImportAllFromText("[unit_type]\nid=__wcc_animation_preview\n[/unit_type]").Single();
        preview.Units.Add(new UnitDocVm(previewUnit));
        preview.SelectedUnit = preview.Units[0];
        void Update(string text)
        {
            var wasPlaying = preview.IsAnimationPreviewPlaying;
            var position = preview.AnimationPreviewPositionMs;
            var take = preview.AnimationPreviewTake;
            var conditions = preview.SelectedAnimation is null
                ? (creating ? null : SnapshotAnimationConditions()) : preview.SnapshotAnimationConditions();
            var document = UnitTypeImporter.ImportSingleAnimationFromRawText(text);
            previewUnit.AnimationDocuments.Clear(); previewUnit.AnimationDocuments.Add(document);
            preview.RebuildAnimationViewModels();
            preview._animationPreviewTake = take;
            preview.SelectPreviewAnimation(preview.Animations.FirstOrDefault(), conditions);
            preview.AnimationPreviewPositionMs = Math.Clamp(position, preview.AnimationPreviewMinimumMs, preview.AnimationPreviewMaximumMs);
            if (wasPlaying && !preview.IsAnimationPreviewPlaying) preview.ToggleAnimationPreviewPlayback();
        }
        Update(initial);
        preview.ConfigureAnimationSoundPreview(new WccAnimationAudioPlayer(installation), filename =>
        {
            if (!DisplayCurrent()) return null;
            if (importedSounds.TryGetValue(filename, out var importedSound)) return importedSound;
            if (requiresResources) return resources is not null && resourcesCurrent?.Invoke() == true
                ? resources.ResolveSound(filename).ResolvedAbsolutePath : null;
            return WccAssetPathResolver.ResolveReference(sourcePath, sourceOrigin, new()
            { Kind = WccAssetReferenceKind.Sound, OwnerBlockKind = "animation", SourceFieldKey = "sound", RawValue = filename, LookupPath = filename }, installation).ResolvedAbsolutePath;
        });
        string? Apply(string text)
        {
            if (!creating && text == initial) return null;
            if (!Current()) return "The unit source or editing context changed. Reopen its Animation Editor.";
            try
            {
                var scene = preview.SnapshotAnimationScene();
                if (creating) StageNewAnimation(text, scene);
                else StageSelectedAnimationText(text, scene);
                return null;
            }
            catch (Exception exception) when (exception is ArgumentException or InvalidOperationException) { return exception.Message; }
        }
        var notice = writable
            ? "Edits stay in this window until Apply. Save in WCC writes the pending unit changes."
            : animation.IsUnitAppearance ? "This preview uses the unit type's image and halo fields."
            : animation.IsInherited ? "Inherited animation: preview and inspect. Local override authoring follows in a later slice."
            : UnitHasBaseUnit ? "This unit inherits animation content. Preview and inspect the effective animation; local override authoring follows in a later slice."
            : animation.IsMacroGenerated ? "Generated animation: inspect the resolved preview. Its macro call remains unchanged."
            : "This animation source is read-only. Preview and inspection remain available.";
        var editor = new AnimationEditorWindowViewModel("Animation Editor — " + animation.DisplayName, initial,
            preview, Update, writable ? Apply : null, !writable, notice)
            { IsNewAnimation = creating, AvailableAttackNames = AnimationAttackNames };
        editor.ResolveSoundDurationMs = filename => preview.MeasureAnimationSound([filename], requireAll: true);
        editor.IsSoundScopeCurrent = DisplayCurrent;
        editor.ReadSoundChoices = () =>
        {
            if (!DisplayCurrent()) return [];
            var choices = requiresResources ? resources?.ListSounds() ?? [] :
                WccAssetPathResolver.ListStandaloneSounds(sourcePath, sourceOrigin, installation, WritablePackageAssetRoot);
            return importedSounds.Select(item => new WccSoundFileChoice(item.Key, "Package", item.Value))
                .Concat(choices).DistinctBy(item => item.Name, StringComparer.Ordinal)
                .OrderBy(item => item.Name, StringComparer.Ordinal).ToArray();
        };
        editor.RefreshSoundDurations();
        PropertyChangedEventHandler revoke = (_, _) =>
        {
            if (closed || DisplayCurrent()) return;
            preview.CloseAnimationEditorPreview();
            editor.ReportStatus("The unit source or preview context changed. Reopen its Animation Editor before applying edits.");
        };
        PropertyChanged += revoke;
        editor.ClosePreview = () => { closed = true; PropertyChanged -= revoke; preview.CloseAnimationEditorPreview(); };
        if (writable && WritablePackageAssetRoot is { } root &&
            WmlResourceValueTextDecoder.TryDecode(UnitId, out var unitId, out _) && WccUnitResourcePathPolicy.GetUnitIdProblem(unitId) is null)
        {
            editor.ImportImagesAsync = paths => ImportMedia(paths, false);
            editor.ImportSoundsAsync = paths => ImportMedia(paths, true);
            async Task<AnimationEditorImageImportResult> ImportMedia(IReadOnlyList<string> paths, bool audio)
            {
                if (!Current()) return new([], "The animation source changed. Reopen its editor.");
                if (paths.Count > UnitAnimationEditorDocument.MaximumSequenceFrames)
                    return new([], $"Import at most {UnitAnimationEditorDocument.MaximumSequenceFrames} files at a time.");
                var project = UseManagedPackageImageImporter ? null : ProjectImageTransfer?.Invoke(root);
                if (!UseManagedPackageImageImporter && ProjectImageTransfer is not null && project is null)
                    return new([], "The unit's project changed. Reopen the file picker.");
                using var transfer = EnterPackageImageTransferAsync is { } enter ? await enter(root) : null;
                if (CheckPackageBeforeImageImportAsync is { } check && await check(root) is { } change)
                    return new([], change);
                var pathsInWml = new List<string>();
                foreach (var path in paths)
                {
                    if (!Current()) return new([], "The source changed. Files already imported remain available in the package.");
                    if (audio)
                    {
                        var sound = await (project?.Writer ?? _imageImportCoordinator).ImportProjectSoundAsync(root, path,
                            () => (project?.IsCurrent() ?? true) && !closed && ReferenceEquals(unit, SelectedUnit) && !IsReadOnly);
                        project?.Publish(sound.CommittedChanges);
                        if (!sound.IsSuccess || sound.WmlPath is null || sound.DestinationPath is null)
                            return new([], sound.Problem ?? "Sound import failed.");
                        if (sound.ImportedSha256 is { } digest) PackageImageWritten?.Invoke(sound.DestinationPath, digest);
                        importedSounds[sound.WmlPath] = sound.DestinationPath;
                        pathsInWml.Add(sound.WmlPath);
                        continue;
                    }
                    var result = await ImportUnitImageAsync(root, path, WccPackageImageTarget.UnitImage, unitId, project);
                    if (!result.IsSuccess || result.WmlPath is null || result.DestinationPath is null)
                        return new([], (result.ErrorMessage ?? "Image import failed.") + " Images already imported remain in the package.");
                    imported[result.WmlPath] = result.DestinationPath; pathsInWml.Add(result.WmlPath);
                }
                return Current() ? new(pathsInWml, null) : new([], "The source changed. Imported files remain in the package.");
            }
        }
        return editor;
    }

    internal ImageEditorFieldContext CaptureAnimationFrameImageContext(AnimationEditorWindowViewModel editor)
    {
        var frame = editor.SelectedSourceFrame;
        var clip = editor.SelectedClip;
        var generation = editor.DraftGeneration;
        var preview = editor.Preview;
        bool Current() => editor.CanEditSelectedFrame && editor.DraftGeneration == generation &&
            ReferenceEquals(frame, editor.SelectedSourceFrame) && preview._animationEditorFrameResolver is not null &&
            Equals(clip, editor.SelectedClip) &&
            preview._animationEditorSourceIsCurrent?.Invoke() == true;
        return new(_wesnothInstallPath, expression => preview._animationEditorFrameResolver?.Invoke(new(-1, 0, 0, 1, expression, false)) ?? new(),
            Current, true);
    }

    internal void ConfigureAnimationSoundPreview(IWccAnimationAudioPlayer player, Func<string, string?> resolver)
    {
        _animationAudioPlayer?.Dispose(); _animationAudioPlayer = player; _animationSoundResolver = resolver;
        _previousAnimationSoundChoices.Clear();
        AnimationSoundStatus = "Sound plays with the animation. Scrubbing is silent.";
        UpdateAudioTailRange();
    }

    private double? GetAnimationSoundDurationMs(string expression) =>
        _animationPreviewTimeline?.SoundEvents.FirstOrDefault(cue => cue.SoundExpression == expression) is { } cue
            ? MeasureAnimationSound(cue.Alternatives, requireAll: true) : null;

    private double? MeasureAnimationSound(IEnumerable<string> references, bool requireAll)
    {
        if (_animationEditorSourceIsCurrent?.Invoke() == false || _animationAudioPlayer is null ||
            _requiresCapturedImageResources && _capturedImageResourcesAreCurrent?.Invoke() != true) return null;
        var alternatives = references.Distinct(StringComparer.Ordinal).Take(33).ToArray();
        if (alternatives is not { Length: > 0 and <= 32 }) return null;
        double longest = 0;
        foreach (var reference in alternatives)
        {
            var path = _animationSoundResolver?.Invoke(reference);
            if (path is null || !_animationAudioPlayer.TryGetDurationMs(path, out var duration) || !double.IsFinite(duration) || duration <= 0)
            {
                if (requireAll) return null;
                continue;
            }
            longest = Math.Max(longest, duration);
        }
        return longest > 0 ? longest : null;
    }

    private void ObserveAnimationSounds(double previous, double current, bool fromPlayback, long completedLoops)
    {
        if (!fromPlayback) { _animationAudioPlayer?.Stop(); _animationSoundIncludesStart = true; return; }
        if (!IsAnimationPreviewPlaying || !AnimationSoundEnabled || _animationAudioPlayer is null || _animationPreviewTimeline is null) return;
        var timeline = _animationPreviewTimeline;
        var includeStart = _animationSoundIncludesStart;
        _animationSoundIncludesStart = false;
        var continuous = !AnimationPreviewNeutralStart && !AnimationPreviewNeutralEnd;
        var offset = continuous ? _unitHaloLoopOffset : 0;
        var previousOffset = continuous ? offset - completedLoops * (double)timeline.DurationMs : 0;
        var crossed = timeline.SoundsBetween(previous, completedLoops > 0 ? timeline.EndTimeMs : current, includeStart, previousOffset);
        if (completedLoops > 0)
        {
            var intervening = (int)Math.Min(completedLoops - 1, 32);
            crossed = crossed.Concat(Enumerable.Range(1, intervening).SelectMany(i =>
                timeline.SoundsBetween(timeline.StartTimeMs, timeline.EndTimeMs, true,
                    continuous ? previousOffset + i * (double)timeline.DurationMs : 0)))
                .Concat(timeline.SoundsBetween(timeline.StartTimeMs, current, true, offset));
        }
        foreach (var cue in crossed.Take(32))
        {
            if (!TrackIsEnabled(cue.TrackTagName, true, PlayingTrackOutcome) || !PresetFrameIsEnabled(cue.MacroProvenance)) continue;
            if (cue.Alternatives.Count == 0) { AnimationSoundStatus = "Sound is unresolved in this preview context: " + cue.SoundExpression; continue; }
            var choice = 0;
            if (cue.Alternatives.Count > 1)
            {
                if (_previousAnimationSoundChoices.TryGetValue(cue.SoundExpression, out var previousChoice) && previousChoice < cue.Alternatives.Count)
                {
                    choice = Random.Shared.Next(cue.Alternatives.Count - 1);
                    if (choice >= previousChoice) ++choice;
                }
                else choice = Random.Shared.Next(cue.Alternatives.Count);
                _previousAnimationSoundChoices[cue.SoundExpression] = choice;
            }
            var reference = cue.Alternatives[choice];
            var path = _animationSoundResolver?.Invoke(reference);
            if (path is null) { AnimationSoundStatus = "Sound could not be resolved in the active package context: " + reference; continue; }
            if (_animationAudioPlayer.TryPlayFromTrack(path, cue.TrackTagName + ":" + PlayingTrackOutcome, out var reason))
            {
                AnimationSoundStarted(path);
                AnimationSoundStatus = "Playing " + reference;
            }
            else AnimationSoundStatus = reason ?? "Audio preview is unavailable.";
        }
    }

    internal void CloseAnimationEditorPreview()
    {
        AnimationCanvasSettings.PropertyChanged -= AnimationPreferenceChanged;
        StopAnimationPreviewPlayback();
        Interlocked.Increment(ref _animationPreviewGeneration);
        _animationPreviewRenderCancellation?.Cancel(); _animationPreviewRenderCancellation?.Dispose(); _animationPreviewRenderCancellation = null;
        _animationAudioPlayer?.Dispose(); _animationAudioPlayer = null;
        _previousAnimationSoundChoices.Clear();
        ClearAnimationFramePreviewCache();
        ReleaseLocalAnimationArt();
        ReleaseUnitArtwork();
        foreach (var slot in Enum.GetValues<UnitVisualPreviewSlot>()) SetArtworkBitmap(slot, null);
    }
}

using System.Text;
using System.Globalization;
using Wcc.Core.Wml;

namespace Wcc.Core.Scenarios;

internal static partial class WccScenarioFieldStaticReviewer
{
    // With the same playback options and number of tracks, the ordinary composer
    // preserves the template roles and replaces their literal filename arguments.
    // Authenticate the calls through their actual music children and original
    // definitions. Unrelated event and unit subtrees need no settings projection.
    private static (ScenarioInitialMusicProjection? Playlist, string? ContextProblem) FindLoadedPlaylistArgumentSource(
        WccScenarioInitialSettingsEdit settings, IEnumerable<LoadedScenarioView> views, CancellationToken token)
    {
        if (settings.Music is not { LetIntroFinish: false } edit || settings.Schedule is not null || settings.Events.Count != 0) return default;
        var range = settings.ScenarioRange;
        var playlist = ScenarioInitialMusicEditor.Project(range.Text, settings.Definitions);
        if (!playlist.CanEdit || playlist.Representation != ScenarioInitialMusicRepresentation.CoreMacros ||
            playlist.LetIntroFinish || playlist.HasIntro != edit.MakeFirstIntro || playlist.Tracks.Count != edit.Tracks.Count ||
            edit.Shuffle is not null && edit.Shuffle != playlist.Shuffle || playlist.SourceEntries.Count == 0 ||
            edit.Tracks.Any(track => track.SourceId is null || !playlist.TrackSources.ContainsKey(track.SourceId))) return default;
        var entries = playlist.SourceEntries;
        var introTracks = playlist.HasIntro ? 1 : 0;
        if (playlist.Tracks.Count != entries.Count + introTracks) return default;
        var introName = playlist.HasIntro ? playlist.Tracks[0].Name : playlist.DefaultIntroTrackName;
        foreach (var view in views)
        {
            token.ThrowIfCancellationRequested();
            if (!MatchesView(view))
                return (null, "The captured playlist or its macro definitions differ in " +
                    view.Projection.SourceEvaluation!.SourceContext!.DisplayName + ". All declared contexts require review.");
        }
        return (playlist, null);

        bool MatchesView(LoadedScenarioView view)
        {
            var directMusic = view.Scenario.DirectChildren.Where(owner => owner.TagName == "music").Take(2).ToArray();
            if (directMusic.Length != 1 || !MatchesTrack(directMusic[0], entries[0], introName)) return false;
            WmlStaticScalarOwner? playback = null;
            foreach (var owner in view.Scenario.DirectChildren.Where(owner => owner.TagName == "event" &&
                         owner.DirectChildren.Any(child => child.TagName == "music")))
            {
                var name = owner.GetKnownValue("name");
                if (name is null || !WccScenarioFieldValueCodec.IsSupportedLiteralWml(name)) return false;
                var triggers = WccScenarioFieldValueCodec.DecodeLiteral(name);
                if (!triggers.Split(',', StringSplitOptions.TrimEntries).Contains("prestart", StringComparer.Ordinal)) continue;
                if (triggers != "prestart" || playback is not null || !MatchesCall(owner, entries[0])) return false;
                playback = owner;
            }
            if (playback is null || playback.DirectChildren.Count != entries.Count) return false;
            for (var index = 0; index < entries.Count; index++)
                if (!MatchesTrack(playback.DirectChildren[index], entries[index], playlist.Tracks[index + introTracks].Name)) return false;
            return true;
        }

        bool MatchesTrack(WmlStaticScalarOwner owner, ScenarioContentSourceEntry entry, string? name) =>
            owner.TagName == "music" && !owner.IsAmended && owner.DirectChildren.Count == 0 &&
            owner.Fields.TryGetValue("name", out var field) && field.Contributions.Count == 1 &&
            field.IsKnown && WccScenarioFieldValueCodec.DecodeLiteral(field.ValueText) == name && MatchesCall(owner, entry);

        bool MatchesCall(WmlStaticScalarOwner owner, ScenarioContentSourceEntry entry) =>
            owner.StructureKnown && playlist.TrustedDefinitions.TryGetValue(entry.Name, out var definition) &&
            owner.OpeningExpansionStack.Any(frame => frame.MacroName == entry.Name && frame.InvocationOrigins is [var origin] &&
                origin.StartOffset == range.StartOffset + entry.StartOffset && origin.Length == entry.EndOffsetExclusive - entry.StartOffset &&
                WccScenarioFieldRouteAnalyzer.SameSource(origin.Source, range.Source) &&
                ScenarioInitialSettingsCapturedContext.FindActiveDefinition([definition], entry.Name, frame.Definition) is not null);
    }

    // Contextual review compares the original and proposed settings within the same gameplay context.
    private static IReadOnlyList<(WmlStaticSourceRange Before, WmlStaticSourceRange After)>
        ValidateCapturedInitialSettings(WccProjectComposedFile file, PairedEvaluation before, PairedEvaluation after,
            WmlEvaluationContext context, WccScenarioFieldSourceChange change,
            IReadOnlyDictionary<WmlMacroExpansionDefinition, WmlStaticSourceRange> definitionRanges)
        => ValidateCapturedInitialSettings(file, before, after, context, change, definitionRanges, null, null);

    private static IReadOnlyList<(WmlStaticSourceRange Before, WmlStaticSourceRange After)>
        ValidateCapturedInitialSettings(WccProjectComposedFile file, PairedEvaluation before, PairedEvaluation after,
            WmlEvaluationContext context, WccScenarioFieldSourceChange change,
            IReadOnlyDictionary<WmlMacroExpansionDefinition, WmlStaticSourceRange> definitionRanges,
            HashSet<(string Folder, string Value)>? previousResources,
            HashSet<(string Folder, string Value)>? requestedResources)
    {
        var settings = file.Request.InitialSettings;
        if (settings?.CapturedContext is null || context.CampaignDefine is null) return [];
        var original = settings.ScenarioRange;
        var candidate = file.Candidate.MapRange(original)
            ?? throw new InvalidOperationException("The initial settings lost their exact candidate scenario range.");
        var candidateDefinitions = MapCapturedSettingsDefinitions(settings.Definitions, definitionRanges, change);
        var preserved = new List<(WmlStaticSourceRange Before, WmlStaticSourceRange After)>();
        if (settings.Music is { } music)
        {
            var oldMusic = ScenarioInitialMusicEditor.Project(original, before.Projection, settings.Definitions);
            var newMusic = ScenarioInitialMusicEditor.Project(candidate, after.Projection, candidateDefinitions);
            if (!oldMusic.CanEdit || !newMusic.CanEdit)
                throw new InvalidOperationException(oldMusic.Problem ?? newMusic.Problem ?? "The captured playlist has no exact source recipe.");
            if (!newMusic.Tracks.Select(track => track.Name).SequenceEqual(music.Tracks.Select(track => track.Name), StringComparer.Ordinal) ||
                newMusic.HasIntro != music.MakeFirstIntro || newMusic.LetIntroFinish != music.LetIntroFinish ||
                music.Shuffle is { } shuffle && newMusic.Shuffle != shuffle)
                throw new InvalidOperationException("The candidate initial playlist differs from its requested tracks or playback intent.");
            preserved.AddRange(ValidatePreservedMusicCalls(oldMusic, newMusic, change));
            previousResources?.UnionWith(oldMusic.Tracks.Select(track => ("music", track.Name)));
            requestedResources?.UnionWith(newMusic.Tracks.Select(track => ("music", track.Name)));
            if (oldMusic.DefaultIntroTrackName is { } oldIntro) previousResources?.Add(("music", oldIntro));
            if (newMusic.DefaultIntroTrackName is { } newIntro) requestedResources?.Add(("music", newIntro));
        }
        if (settings.Schedule is { } schedule)
        {
            var oldSchedule = ScenarioInitialScheduleEditor.Project(original, before.Projection, settings.Definitions, settings.SourceTextDomain);
            var newSchedule = ScenarioInitialScheduleEditor.Project(candidate, after.Projection, candidateDefinitions, settings.SourceTextDomain);
            if (!oldSchedule.CanCompose || !newSchedule.CanCompose)
                throw new InvalidOperationException(oldSchedule.Diagnostic ?? newSchedule.Diagnostic ?? "The captured schedule has no exact source recipe.");
            var intended = ScenarioInitialScheduleEditor.Compose(oldSchedule, schedule);
            if (!intended.IsSuccess || intended.Preview is not { } preview)
                throw new InvalidOperationException(intended.Diagnostic ?? "The intended schedule cannot be reconstructed from its original source.");
            if (!preview.Times.Select(CapturedTimeShape).SequenceEqual(newSchedule.Times.Select(time => CapturedTimeShape(time, requestedResources)), StringComparer.Ordinal) ||
                preview.StartIsKnown != newSchedule.StartIsKnown || preview.StartIndex != newSchedule.StartIndex ||
                preview.IsRandomStart != newSchedule.IsRandomStart || !preview.RandomStartIndices.SequenceEqual(newSchedule.RandomStartIndices) ||
                !SameCapturedStartChoice(preview.ResolvedStartChoice, newSchedule.ResolvedStartChoice))
                throw new InvalidOperationException("The candidate initial times or starting choice differ from the requested schedule.");
            if (schedule.Kind == ScenarioInitialScheduleEditKind.Preset &&
                newSchedule.PresetInvocation?.Trim() != schedule.PresetInvocation?.Trim())
                throw new InvalidOperationException("The candidate schedule does not retain the requested exact preset invocation.");
            if (previousResources is not null)
                foreach (var time in oldSchedule.Times) CapturedTimeShape(time, previousResources);
        }
        return preserved;
    }

    private static IReadOnlyList<WmlMacroExpansionDefinition> MapCapturedSettingsDefinitions(
        IReadOnlyList<WmlMacroExpansionDefinition> definitions,
        IReadOnlyDictionary<WmlMacroExpansionDefinition, WmlStaticSourceRange> verifiedRanges,
        WccScenarioFieldSourceChange change)
    {
        var result = new List<WmlMacroExpansionDefinition>(definitions.Count);
        foreach (var definition in definitions)
        {
            if (!verifiedRanges.TryGetValue(definition, out var original))
                throw new InvalidOperationException("A captured initial-settings definition has no verified physical source range.");
            var mapped = change.MapRange(original);
            if (ReferenceEquals(mapped, original))
            {
                // This immutable file and its preceding directives were verified during capture.
                // The active expansion in each gameplay context is still checked below by Project.
                result.Add(definition.SourcePath == original.Source.Path ? definition : definition with { SourcePath = original.Source.Path });
                continue;
            }
            if (mapped is null || mapped.Text != original.Text || !PathComparer.Equals(mapped.Source.Path, original.Source.Path))
                throw new InvalidOperationException("An initial-settings definition changed instead of retaining its exact mapped bytes.");
            var line = 0;
            for (var index = 0; index < mapped.StartOffset; index++)
                if (mapped.Source.Text[index] == '\n' || mapped.Source.Text[index] == '\r' &&
                    (index + 1 >= mapped.Source.Text.Length || mapped.Source.Text[index + 1] != '\n')) line++;
            var domain = WmlTextDomainCapture.BeforeOffset(mapped.Source.Text, mapped.StartOffset);
            // The original declaration was already scanned/authenticated and its
            // entire mapped bytes are unchanged. Candidate Project still matches
            // this updated line/path to the exact active definition frame.
            if (domain != definition.TextDomain)
                throw new InvalidOperationException("The mapped initial-settings definition changed its translation domain.");
            result.Add(definition with { SourcePath = mapped.Source.Path, SourceStartLine = line, TextDomain = domain });
        }
        return result;
    }

    private static IReadOnlyList<(WmlStaticSourceRange Before, WmlStaticSourceRange After)> ValidatePreservedMusicCalls(
        ScenarioInitialMusicProjection before, ScenarioInitialMusicProjection after, WccScenarioFieldSourceChange change)
    {
        if (before.PreservedMusicEntries.Count != after.PreservedMusicEntries.Count ||
            !ScenarioInitialMusicEditor.HasVerifiedPreservedMusicEntries(before) ||
            !ScenarioInitialMusicEditor.HasVerifiedPreservedMusicEntries(after))
            throw new InvalidOperationException("Unchanged music plumbing no longer targets the exact initial playback owner.");
        var result = new List<(WmlStaticSourceRange Before, WmlStaticSourceRange After)>();
        foreach (var entry in before.PreservedMusicEntries)
        {
            var oldContext = before.CapturedContext!;
            var newContext = after.CapturedContext!;
            var range = new WmlStaticSourceRange(oldContext.Range.Source,
                oldContext.Range.StartOffset + entry.StartOffset, entry.EndOffsetExclusive - entry.StartOffset);
            var mapped = change.MapRange(range);
            var matches = after.PreservedMusicEntries.Where(candidate => mapped is not null &&
                candidate.StartOffset + newContext.Range.StartOffset == mapped.StartOffset &&
                candidate.EndOffsetExclusive - candidate.StartOffset == mapped.Length && candidate.Text == entry.Text).Take(2).ToArray();
            if (mapped is null || mapped.Text != range.Text || matches.Length != 1 ||
                !ScenarioInitialSettingsCapturedContext.SameSource(mapped.Source, newContext.Range.Source) ||
                oldContext.Capture(entry)?.Invocation is not { Definition: { } oldDefinition } oldCall ||
                newContext.Capture(matches[0])?.Invocation is not { Definition: { } newDefinition } newCall ||
                oldCall.Name != newCall.Name || oldCall.Outcome != newCall.Outcome ||
                !SameMappedRange(oldDefinition, newDefinition, change) ||
                !SameMappedOrigins(oldCall.InvocationOrigins, newCall.InvocationOrigins, change) ||
                !SameMappedFrames(oldCall.ExpansionStack, newCall.ExpansionStack, change))
                throw new InvalidOperationException("Unchanged music plumbing changed its exact call, definition or invocation ancestry.");
            // These paired unchanged calls are comparison normalization only.
            // They are never writer patches or permission for an authored edit.
            result.Add((range, mapped));
        }
        return result;
    }

    private static bool SameCapturedStartChoice(ScenarioInitialScheduleStartChoice? left,
        ScenarioInitialScheduleStartChoice? right) => left is null || right is null ? left is null && right is null :
        left.Kind == right.Kind && left.SlotIndex == right.SlotIndex &&
        (left.RandomSlotIndices ?? []).SequenceEqual(right.RandomSlotIndices ?? []);

    // Only the already rendered literal [time] payload is evaluated here. This
    // independent shape comparison retains every scalar/child, not just UI keys.
    private static string CapturedTimeShape(ScenarioInitialTimeSlot time)
        => CapturedTimeShape(time, null);

    private static string CapturedTimeShape(ScenarioInitialTimeSlot time, HashSet<(string Folder, string Value)>? resources)
    {
        var source = new WmlStaticSource("wcc:requested-initial-time", time.RawWml, isAuthored: false);
        var evaluation = new WmlStaticEvaluator().Evaluate(new(source, new(), IsInitialEnvironmentComplete: true,
            Limits: new(MaxOutputCharacters: 2 * 1024 * 1024, MaxSourceCharacters: 2 * 1024 * 1024)));
        var projection = WmlStaticScalarProjection.Create(evaluation);
        var roots = projection.Owners.Where(owner => owner.Parent is null).Take(2).ToArray();
        if (!evaluation.IsComplete || projection.Diagnostics.Count != 0 || roots.Length != 1 || roots[0].TagName != "time")
            throw new InvalidOperationException("A requested initial time lacks a complete literal shape.");
        var text = new StringBuilder();
        var count = 0;
        Append(roots[0], 0);
        return text.ToString();

        void Append(WmlStaticScalarOwner owner, int depth)
        {
            if (++count > 4096 || depth > 128 || !owner.StructureKnown || owner.IsAmended)
                throw new InvalidOperationException("The initial time shape is unresolved or exceeds its bounded tree.");
            Add(text, owner.TagName);
            Add(text, owner.Fields.Count.ToString(CultureInfo.InvariantCulture));
            foreach (var pair in owner.Fields.OrderBy(pair => pair.Key, StringComparer.Ordinal))
            {
                if (!pair.Value.IsKnown || pair.Value.ValueText is not { } value)
                    throw new InvalidOperationException("A requested initial time has an unresolved value.");
                Add(text, pair.Key); Add(text, value);
                if (resources is not null && !string.IsNullOrWhiteSpace(value))
                {
                    var kind = Wcc.Core.Wml.Checking.WmlResourceFieldCatalog.Find(owner, pair.Key);
                    var folder = kind switch
                    {
                        Wcc.Core.Wml.Checking.WmlResourceFieldKind.Image => "images",
                        Wcc.Core.Wml.Checking.WmlResourceFieldKind.Sound => "sounds",
                        null => null,
                        _ => "" // A resource with another lookup contract needs its own review.
                    };
                    if (folder is not null) resources.Add((folder, WccScenarioFieldValueCodec.DecodeLiteral(value)));
                }
            }
            Add(text, owner.DirectChildren.Count.ToString(CultureInfo.InvariantCulture));
            foreach (var child in owner.DirectChildren) Append(child, depth + 1);
        }
    }
}

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Wcc.App.ViewModels;
using Wcc.App.Views.Controls;
using Wcc.App.ViewModels.Wcc;
using Wcc.Core.References;
using Wcc.Core.Units;
using Wcc.Core.Wml;

namespace Wcc.App.Views;

public partial class AnimationTrackDialog : Window
{
    private readonly AnimationEditorWindowViewModel _editor;
    private readonly IReadOnlyList<string> _files;
    private readonly AnimationEditorTimelineLane? _lane;
    private readonly UnitAnimationEditorTrack[] _targets;
    private readonly AnimationEditorTimelineLane[] _caseTargets;
    private readonly UnitAnimationEditorDocument _openedDocument;
    private AnimationEditorTimelineLane? CaseDestination => Destination.SelectedIndex > _targets.Length
        ? _caseTargets[Destination.SelectedIndex - _targets.Length - 1] : null;
    private readonly AnimationTrackSettings _defaults;
    private const string Body = "Unit body  [frame]", Projectile = "Projectile  [missile_frame]", Named = "Named image track", Audio = "Audio track";
    private readonly List<string> _additionalSounds = [];
    private readonly List<WccSoundFileChoice> _chosenSounds = [];
    private bool IsAudio => Equals(Role.SelectedItem, Audio);
    private bool _reading;
    private UnitAnimationEditorTrack? Target => _lane?.Track ?? CaseDestination?.Track ??
        (Destination.SelectedIndex > 0 ? _targets[Destination.SelectedIndex - 1] : null);
    private bool _saving;

    public AnimationTrackDialog() : this(new AnimationEditorWindowViewModel("Track", "[animation]\n[/animation]",
        new MainWindowViewModel(), _ => { }, null, isReadOnly: true), [], AnimationTrackMedia.Images) { }

    public AnimationTrackDialog(AnimationEditorWindowViewModel editor, IReadOnlyList<string> files,
        AnimationTrackMedia media, AnimationEditorTimelineLane? lane = null, string? preferredEmptyTrack = null,
        AnimationEditorTimelineLane? preferredCase = null)
    {
        InitializeComponent();
        _editor = editor;
        _openedDocument = editor.Document;
        _files = files;
        _lane = lane;
        UsePreset.IsVisible = editor.CanEdit && files.Count == 0 && lane is null;
        _defaults = new(files.Count == 0 ? "" : Path.GetFileNameWithoutExtension(files[0]), media);
        _targets = editor.TimelineLanes
            .Where(row => !row.IsVariationChild && row.Track?.CanAppendMedia == true && row.Track.Settings.Media == media &&
                !row.PreviewTrack.EndsWith(" halo", StringComparison.Ordinal))
            .Select(row => row.Track!).DistinctBy(track => track.Tag).ToArray();
        Title = lane is not null ? "Track settings" : files.Count == 0 ? "Add track" : "Add media to track";
        Outcome.ItemsSource = Enum.GetValues<AnimationTrackCondition>();
        Outcome.ItemTemplate = new FuncDataTemplate<AnimationTrackCondition>((condition, _) =>
            new TextBlock { Text = condition.Label() });
        _caseTargets = files.Count == 0 ? [] : editor.TimelineLanes.Where(row => row.IsVariationChild && row.Track is not null &&
            row.IsSound == (media == AnimationTrackMedia.Audio) && !row.PreviewTrack.EndsWith(" halo", StringComparison.Ordinal)).ToArray();
        Destination.ItemsSource = new[] { "New track" }.Concat(_targets.Select(track => track.Settings.Name == track.Tag ?
            $"[{track.Tag}]" : $"{track.Settings.Name}  [{track.Tag}]")).Concat(_caseTargets.Select(row => $"{row.Track!.Settings.Name} · {row.RowLabel}")).ToArray();
        DestinationPanel.IsVisible = files.Count > 0 && (_targets.Length > 0 || _caseTargets.Length > 0);
        var preferred = preferredEmptyTrack ?? (files.Count > 0 && media == AnimationTrackMedia.Images ? "frame" : null);
        Destination.SelectedIndex = 1 + Array.FindIndex(_targets, track => track.Tag == preferred);
        if (preferredCase is not null && Array.IndexOf(_caseTargets, preferredCase) is var index && index >= 0)
            Destination.SelectedIndex = 1 + _targets.Length + index;
        Destination.SelectionChanged += (_, _) => ReadSettings();
        ReplaceFrames.IsCheckedChanged += (_, _) => UpdateImportDuration();
        Role.SelectionChanged += (_, _) => { if (!_reading) ShowRole(); };
        ReadSettings();
        Closing += (_, args) => args.Cancel = _saving;
    }

    private void ReadSettings()
    {
        var target = Target;
        var settings = target?.Settings ?? _defaults;
        _reading = true;
        var hasBody = _editor.Document.TrackTagNames.Contains("frame") || _editor.Document.DeclaredTracks.Any(track => track.Tag == "frame");
        var canChooseMedia = _files.Count == 0 && (target is null || target.IsEmpty && target.CanEditNameAndCondition);
        Role.ItemsSource = canChooseMedia ? new[] { Body, Projectile, Named, Audio } :
            settings.Media == AnimationTrackMedia.Audio ? [Audio] : [Body, Projectile, Named];
        Role.SelectedItem = settings.Media == AnimationTrackMedia.Audio ? Audio : target?.Tag switch
        {
            "frame" => Body, "missile_frame" => Projectile, null when !hasBody => Body, _ => Named
        };
        Role.IsEnabled = _editor.CanEdit && Role.ItemCount > 1 && (target is null || _lane is not null && target.CanEditRole);
        TrackName.Text = settings.Name;
        Outcome.SelectedItem = settings.Condition;
        TrackName.IsEnabled = Outcome.IsEnabled = _editor.CanEdit && target?.CanEditNameAndCondition != false;
        var start = target is null && Equals(Role.SelectedItem, Body) ? _editor.Document.GetTrackStartTime("frame") ?? 0 : settings.StartTimeMs;
        Start.Watermark = start.ToString(CultureInfo.InvariantCulture) + " (inherited)";
        Start.Text = target is null || target.InheritsStartTime ? "" : start.ToString(CultureInfo.InvariantCulture);
        Start.IsEnabled = _editor.CanEdit && target?.CanEditClock != false;
        var offset = target is null ? "" : _editor.Document.ReadTrackPresentation(target.Tag, "offset");
        var layer = target is null ? "" : _editor.Document.ReadTrackPresentation(target.Tag, "layer");
        TargetOffset.Text = offset;
        DrawingLayer.Text = layer;
        OffsetChoices.IsEnabled = TargetOffset.IsEnabled = Start.IsEnabled && offset is not null;
        DrawingLayer.IsEnabled = Start.IsEnabled && layer is not null;
        foreach (var (field, key) in new[] { (TrackAlpha, "alpha"), (TrackBlendColor, "blend_color"), (TrackBlendRatio, "blend_ratio"), (TrackSubmerge, "submerge") })
        {
            var value = target is null ? "" : _editor.Document.ReadTrackPresentation(target.Tag, key);
            field.Text = value;
            field.IsEnabled = Start.IsEnabled && value is not null;
        }
        Feedback.Text = target?.Reason;
        Feedback.IsVisible = !string.IsNullOrEmpty(Feedback.Text);
        AcceptTrack.IsVisible = _editor.CanEdit && target?.CanEditClock != false;
        DeleteTrack.IsVisible = _editor.CanEdit && _lane is not null;
        DeleteTrack.IsEnabled = target?.CanDelete == true && _lane?.Clips.All(clip => clip.FrameOrdinal >= 0) == true;
        ReplaceFrames.IsVisible = _files.Count > 0 && target?.CanReplaceFrames == true && !target.IsEmpty;
        ReplaceFrames.IsChecked = false;
        CancelTrack.Content = AcceptTrack.IsVisible ? "Cancel" : "Close";
        _reading = false;
        ShowRole();
        var caseImport = CaseDestination is not null;
        TrackIdentityAndAppearance.IsVisible = !caseImport;
        if (caseImport)
        {
            AcceptTrack.IsVisible = true;
            CancelTrack.Content = "Cancel";
            Feedback.IsVisible = false;
            Series.IsVisible = true;
            ReplaceFrames.IsVisible = !IsAudio && CaseDestination!.Clips.Count > 0;
            Alternatives.IsVisible = false;
        }
        UpdateImportDuration();
    }

    private void UpdateImportDuration()
    {
        var applicable = CaseDestination is null || !IsAudio && ReplaceFrames.IsChecked != true;
        Duration.IsVisible = DurationLabel.IsVisible = applicable;
    }

    private void ShowRole()
    {
        var target = Target;
        var role = Role.SelectedItem as string;
        TrackAppearance.IsVisible = !IsAudio;
        var prefix = role == Body ? "" : role == Projectile ? "missile" : "effect";
        var tag = _editor.Document.TagName;
        DrawingLayer.Watermark = DrawingLayer.IsEnabled ? $"Inherited · {UnitAnimationPreviewTimelineBuilder.DefaultLayer(tag, prefix)}" : "From authored WML";
        var hasMissile = _editor.Preview.AnimationEditorPreviewTimeline?.Tracks.Any(track => track.TagName == "missile_frame") == true;
        var motion = (tag, role) switch {
            ("attack_anim", Projectile) => "0~0.8",
            ("attack_anim", Body) when !hasMissile => "0~0.6,0.6~0",
            ("movement_anim", Body) => "0~1",
            _ => "0"
        };
        TargetOffset.Watermark = TargetOffset.IsEnabled ? "Inherited · " + motion : "From authored WML";
        AudioInput.IsVisible = IsAudio && _lane is null && _editor.CanEdit;
        BrowseSounds.IsEnabled = _editor.ReadSoundChoices is not null;
        ImportSounds.IsEnabled = _editor.ImportSoundsAsync is not null;
        Series.IsVisible = _files.Count > 0 || AudioInput.IsVisible;
        ImageOptions.IsVisible = !IsAudio;
        Alternatives.IsVisible = IsAudio;
        DurationLabel.Text = IsAudio ? "Cue spacing (ms)" : "Duration per image (ms)";
        Selection.Text = string.Join(", ", _files.Concat(IsAudio ? _additionalSounds : []).Select(Path.GetFileName));
        Selection.IsVisible = !string.IsNullOrEmpty(Selection.Text);
        RoleHelp.Text = role switch
        {
            Body => "Replaces the unit sprite. A missing image uses the base unit. Use misc/blank-hex.png to hide it.",
            Projectile => "Wesnoth’s projectile track. Attack animations can move it toward the target.",
            Audio => target is null ? "A separate WML frame track for sound cues. Leave Sounds empty to start an empty track." :
                $"Sound cues in [{target.Tag}] share the track clock.",
            _ => "An independent image effect alongside the unit. Secondary images flip vertically for southern facings by default."
        };
        if (target is not null)
        {
            TrackName.IsEnabled = _editor.CanEdit && (target.CanEditNameAndCondition ||
                Role.IsEnabled && role is Named or Audio && target.Tag is "frame" or "missile_frame");
            if (Role.IsEnabled && role is Named or Audio && target.Tag is "frame" or "missile_frame" &&
                TrackName.Text == target.Tag) TrackName.Text = IsAudio ? "Sound" : "effect";
            return;
        }
        var nativeName = role switch { Body => "frame", Projectile => "missile_frame", _ => null };
        TrackName.IsEnabled = nativeName is null && _editor.CanEdit;
        if (nativeName is not null) TrackName.Text = nativeName;
        else if (TrackName.Text is "frame" or "missile_frame") TrackName.Text = _defaults.Name;
        if (IsAudio && string.IsNullOrWhiteSpace(TrackName.Text))
        {
            var name = "Sound";
            for (var n = 2; _editor.Document.DeclaredTracks.Any(track => string.Equals(name, track.Settings.Name, StringComparison.OrdinalIgnoreCase)); n++)
                name = "Sound " + n.ToString(CultureInfo.InvariantCulture);
            TrackName.Text = name;
        }
        var inherited = nativeName is null ? 0 : _editor.Document.GetTrackStartTime(nativeName) ?? 0;
        Start.Watermark = inherited.ToString(CultureInfo.InvariantCulture) + " (inherited)";
    }

    private async void BrowseSoundsClicked(object? sender, RoutedEventArgs e)
    {
        if (_editor.ReadSoundChoices is not { } read || !AudioInput.IsVisible) return;
        try
        {
            var choices = read();
            var catalog = new CatalogPickerWindowViewModel(choices.Select(sound => new CatalogPickerOptionVm
                { ValueId = sound.Name, DisplayName = sound.Name, ResourceSourceLabel = sound.Source }),
                null, true, "Choose sound effects", "Select sounds from this unit’s available resources.");
            var picker = new CatalogPickerWindow(catalog);
            await picker.ShowDialog(this);
            if (!picker.WasAccepted) return;
            var selected = picker.SelectedSelections.Select(item => item.EmittedValue).ToHashSet(StringComparer.Ordinal);
            var picked = choices.Where(item => selected.Contains(item.Name)).ToArray();
            _chosenSounds.RemoveAll(item => selected.Contains(item.Name));
            _chosenSounds.AddRange(picked);
            var lines = new[] { SoundReferences.Text?.TrimEnd() }.Where(line => !string.IsNullOrEmpty(line)).Concat(picked.Select(item => item.Name));
            SoundReferences.Text = string.Join(Environment.NewLine, lines);
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or InvalidOperationException)
        { Feedback.Text = failure.Message; Feedback.IsVisible = true; }
    }

    private async void ImportSoundsClicked(object? sender, RoutedEventArgs e)
    {
        var files = await StorageProvider.OpenFilePickerAsync(new() { Title = "Choose sound effects", AllowMultiple = true,
            FileTypeFilter = [new FilePickerFileType("Sounds") { Patterns = WccPackageMusicImporter.FilePatterns }] });
        _additionalSounds.AddRange(files.Select(file => file.TryGetLocalPath()).OfType<string>());
        ShowRole();
    }

    private void DeleteClicked(object? sender, RoutedEventArgs e)
    {
        if (_lane is null || _saving) return;
        if (_editor.DeleteTrack(_lane)) Close();
        else { Feedback.Text = _editor.Status; Feedback.IsVisible = true; }
    }

    private void CancelClicked(object? sender, RoutedEventArgs e) => Close();
    private void OffsetClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string value }) TargetOffset.Text = value;
    }
    private async void AcceptClicked(object? sender, RoutedEventArgs e)
    {
        if (_saving || !AcceptTrack.IsVisible) return;
        var start = Target?.Settings.StartTimeMs ?? _editor.Document.GetTrackStartTime(TrackName.Text ?? "") ?? 0;
        var duration = 100;
        if (!string.IsNullOrWhiteSpace(Start.Text) && !int.TryParse(Start.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out start) ||
            !string.IsNullOrWhiteSpace(Duration.Text) && !int.TryParse(Duration.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out duration))
        { Feedback.Text = "Enter whole milliseconds for the clock and duration."; Feedback.IsVisible = true; return; }
        var files = _files.Concat(IsAudio ? _additionalSounds : []).ToArray();
        var references = AudioInput.IsVisible ? (SoundReferences.Text ?? "").ReplaceLineEndings("\n")
            .Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries) : [];
        if (references.Length > 0 && _chosenSounds.Count > 0 && _editor.ReadSoundChoices is { } read)
        {
            try
            {
                var current = read().ToHashSet();
                var names = references.SelectMany(line => WmlResourceReferenceSyntax.ParseSound(line).Filenames).ToHashSet(StringComparer.Ordinal);
                if (_chosenSounds.Any(item => names.Contains(item.Name) && !current.Contains(item)))
                { Feedback.Text = "A selected sound’s provider changed. Choose the sound again."; Feedback.IsVisible = true; return; }
            }
            catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or InvalidOperationException)
            { Feedback.Text = failure.Message; Feedback.IsVisible = true; return; }
        }
        var settings = new AnimationTrackSettings(TrackName.Text ?? "", IsAudio ? AnimationTrackMedia.Audio : AnimationTrackMedia.Images,
            (AnimationTrackCondition)Outcome.SelectedItem!, start);
        if (!IsAudio)
        {
            string? Changed(AnimationValueEditor field, string property)
            {
                var old = Target is { } track ? _editor.Document.ReadTrackPresentation(track.Tag, property) : "";
                var value = field.Text?.Trim() ?? "";
                return field.IsEnabled && old is not null && old != value ? value : null;
            }
            settings = settings with { TargetOffset = Changed(TargetOffset, "offset"), DrawingLayer = Changed(DrawingLayer, "layer"),
                Alpha = Changed(TrackAlpha, "alpha"), BlendColor = Changed(TrackBlendColor, "blend_color"), BlendRatio = Changed(TrackBlendRatio, "blend_ratio"),
                Submerge = Changed(TrackSubmerge, "submerge") };
        }
        var series = new AnimationTrackSeries(duration, Modifiers.Text ?? "", Alternatives.IsChecked == true)
            { ReplaceFrames = ReplaceFrames.IsVisible && ReplaceFrames.IsChecked == true };
        var target = Target;
        string? destinationTag = null;
        if (_lane is not null && Role.IsEnabled && target is not null)
            destinationTag = Role.SelectedItem switch
            {
                Body => "frame", Projectile => "missile_frame",
                _ when target.Tag is "frame" or "missile_frame" => UnitAnimationEditorDocument.TagForTrackName(settings.Name),
                _ => target.Tag
            };
        if (target?.CanEditNameAndCondition == false && destinationTag != target.Tag)
            settings = settings with { Name = target.Settings.Name };
        if (files.Length == 0 && references.Length == 0 && _lane?.Track?.Settings == settings && (destinationTag is null || destinationTag == target?.Tag)) { Close(); return; }
        _saving = true;
        IsEnabled = false;
        bool saved;
        try { saved = CaseDestination is { } variation
                ? await _editor.ImportCaseMediaAsync(_openedDocument, variation, files, references, series)
                : await _editor.WriteTrackAsync(settings, series, files, target?.Tag, _lane?.Clips.FirstOrDefault()?.FrameOrdinal, destinationTag, references); }
        finally { _saving = false; IsEnabled = true; }
        if (saved) Close();
        else { Feedback.Text = _editor.Status; Feedback.IsVisible = true; }
    }
}

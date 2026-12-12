using System;
using System.Collections.Generic;
using System.IO;
using Wcc.Core.Projects;
using Wcc.Core.References;
using Wcc.Core.Units;

namespace Wcc.App.ViewModels;

public partial class MainWindowViewModel
{
    private bool _animationPreviewShowOpponent;
    private string? _opponentInstallation;
    private ElvishFighterPreview? _previewFighter;
    private IReadOnlyList<AttackDocument>? _opponentWeapons;
    private IReadOnlyList<AttackDocument> PreviewWeapons => _opponentWeapons ??
        (_unitEffectiveDisplay?.PreviewDocument ?? SelectedUnit?.Document)?.AttackDocuments ?? [];

    public bool CanPreviewOpponent => SelectedAnimation is { } animation && ElvishFighterPreview.IsAttack(animation.PreviewDocument);
    public bool AnimationPreviewShowOpponent
    {
        get => _animationPreviewShowOpponent;
        set
        {
            if (SetField(ref _animationPreviewShowOpponent, value))
                RefreshSelectedAnimationPreview(preservePlayback: true);
        }
    }

    private ElvishFighterPreview? GetPreviewOpponent()
    {
        if (!AnimationPreviewShowOpponent || !CanPreviewOpponent) return null;
        if (_opponentInstallation != _wesnothInstallPath)
        {
            _previewFighter = ElvishFighterPreview.Load(_wesnothInstallPath);
            _opponentInstallation = _wesnothInstallPath;
        }
        return _previewFighter;
    }

    private WccUnitPreviewResolution ResolveOpponentImage(string? expression)
    {
        string? imagePath = null;
        var parsed = WccImageExpressionParser.TryParse(expression);
        if (_wesnothInstallPath is { Length: > 0 } installation && parsed?.BaseReference is { Length: > 0 } relative)
        {
            try
            {
                var root = Path.GetFullPath(Path.Combine(WccCoreInstallPaths.GetCoreDataRoot(installation), "images"));
                var path = Path.GetFullPath(Path.Combine(root, relative));
                if (!Path.IsPathRooted(relative) &&
                    path.StartsWith(root + Path.DirectorySeparatorChar, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal) &&
                    File.Exists(path))
                    imagePath = path;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { }
        }
        return new() { RawExpression = expression, ResolvedAbsolutePath = imagePath, HasReference = true,
            SourceLabel = "Core Elvish Fighter", UnavailableReason = imagePath is null ? "The Core Elvish Fighter image is unavailable." : null };
    }
}

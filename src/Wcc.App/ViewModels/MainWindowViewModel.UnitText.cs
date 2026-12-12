using System;
using System.Runtime.CompilerServices;
using Wcc.Core.Scenarios;
using Wcc.Core.Wml;

namespace Wcc.App.ViewModels;

public partial class MainWindowViewModel
{
    // Display plain literals, while the model/backing fields retain exact authored WML.
    private static string? UnitLiteralText(string? raw)
        => WccWmlPlainTextCodec.TryReadLiteral(raw, out var text, out _) ? text : raw;

    public string? VisualImagePath
    {
        get => UnitLiteralText(VisualImage);
        set => SetVisualPath(VisualImage, value, VisualImageIsEditable, encoded => VisualImage = encoded);
    }

    public string? VisualProfilePath
    {
        get => UnitLiteralText(VisualProfile);
        set => SetVisualPath(VisualProfile, value, VisualProfileIsEditable, encoded => VisualProfile = encoded);
    }

    public string? VisualSmallProfilePath
    {
        get => UnitLiteralText(VisualSmallProfile);
        set => SetVisualPath(VisualSmallProfile, value, VisualSmallProfileIsEditable, encoded => VisualSmallProfile = encoded);
    }

    private void SetVisualPath(string? previous, string? value, bool editable, Action<string?> apply)
    {
        if (IsSynchronizingUi || !editable || value is null || UnitLiteralText(previous) == value || previous == value) return;
        if (value.Length == 0) { apply(null); return; }
        if (!TryEncodeUnitLiteral(value, false, previous, out var encoded)) return;
        // The image editor supplies the logical expression. Retain the source's bare
        // spelling when that expression is itself an exact single-line WML literal.
        var bare = (string.IsNullOrEmpty(previous) || previous == UnitLiteralText(previous)) &&
            WmlResourceValueTextDecoder.TryDecode(value, out var decoded, out _) && decoded == value &&
            WccWmlPlainTextCodec.TryReadAuthoringLiteral(value, out var text, out var translated) && !translated && text == value;
        apply(bare ? value : encoded);
    }

    private void SetUnitLiteral(ref string? direct, string? value, string key, bool translatedText, bool editable,
        [CallerMemberName] string? property = null)
    {
        if (IsSynchronizingUi)
        {
            SetRootDisplayValue(ref direct, value, key, property);
            return;
        }
        if (!editable) return;
        var previous = RootDisplayValue(direct, key);
        if (UnitLiteralText(key is "description" or "name" ? DisplayMacroScalar(previous) : previous) == value) return;
        if (!TryEncodeUnitLiteral(value ?? "", translatedText, previous, out var encoded)) return;
        SetRootDisplayValue(ref direct, encoded, key, property);
    }

    private void SetVisualName(ref string? direct, string? value, [CallerMemberName] string? property = null)
    {
        if (IsSynchronizingUi)
        {
            SetVisualDisplayValue(ref direct, value, "name", property);
            return;
        }
        if (!VisualNameIsEditable) return;
        var previous = VisualDisplayValue(direct, "name");
        if (UnitLiteralText(DisplayMacroScalar(previous)) == value) return;
        if (!TryEncodeUnitLiteral(value ?? "", true, previous, out var encoded)) return;
        SetVisualDisplayValue(ref direct, encoded, "name", property);
    }

    private bool TryEncodeUnitLiteral(string value, bool translatedText, string? previous, out string encoded)
    {
        encoded = value;
        var translate = translatedText;
        if (previous is not null)
        {
            if (!WccWmlPlainTextCodec.TryReadLiteral(previous, out _, out var wasTranslated))
            {
                Status = "This value contains custom WML. Preserve it or edit its RAW source.";
                return false;
            }
            translate = translatedText && wasTranslated;
        }
        if (!WccWmlPlainTextCodec.TryEncodeInput(value, translate, previous, out encoded, out var problem))
        {
            Status = problem;
            return false;
        }
        if (!translatedText && (!WccWmlPlainTextCodec.TryReadLiteral(encoded, out var plain, out var translated)
            || translated || plain.IndexOfAny(['\r', '\n']) >= 0))
        {
            Status = "Enter one untranslated scalar value. Preserve expressions in RAW source.";
            return false;
        }
        return true;
    }
}

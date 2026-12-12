using System;
using System.Linq;
using Wcc.App.ViewModels.Wcc;
using Wcc.Core.Wml;
using Wcc.Core.Wml.Checking;

namespace Wcc.App.ViewModels;

public partial class MainWindowViewModel
{
    internal (AttackVm Row, string? Field)? ProblemAttackTarget { get; private set; }

    internal void SelectUnitProblemLocation(string source, WmlCheckLocation location)
    {
        ProblemAttackTarget = null;
        if (SelectedUnit?.Document is not { } doc || doc.OriginalText != source ||
            location.StartOffset < doc.BlockSpan.StartIndex || location.StartOffset >= doc.BlockSpan.EndIndexExclusive ||
            location.Length <= 0 || location.Length > doc.BlockSpan.EndIndexExclusive - location.StartOffset) return;
        SelectedAbilityApplication = null;
        var prefix = source.AsSpan(doc.BlockSpan.StartIndex, location.StartOffset - doc.BlockSpan.StartIndex);
        var line = prefix.Count('\n');
        var lineStart = doc.BlockSpan.StartIndex + prefix.LastIndexOf('\n') + 1;
        var lastLine = line + source.AsSpan(location.StartOffset, location.Length - 1).Count('\n');
        var attacks = doc.AttackDocuments.Where(attack => attack.Span.StartLineIndex <= line &&
            lastLine < attack.Span.EndLineIndexExclusive).Take(2).ToArray();
        if (attacks is [var attack] && Attacks.Where(row => !row.IsInherited &&
                ReferenceEquals(row.Attack, attack.Attack)).Take(2).ToArray() is [var row])
        {
            SelectedAttack = row;
            var localLine = line - attack.Span.StartLineIndex;
            string? field = null;
            if (line == lastLine && (uint)localLine < attack.EditableBlock.Lines.Count)
            {
                var raw = attack.EditableBlock.Lines[localLine];
                var equals = raw.IndexOf('=');
                var key = equals > 0 ? raw[..equals].Trim() : "";
                if (key.Length != 0 && lineStart <= source.Length - raw.Length && source.AsSpan(lineStart, raw.Length).SequenceEqual(raw) &&
                    (attack.EditableBlock.Known.TryGetValue(key, out var plain) && plain.LineIndex == localLine ||
                        row.Attack.FieldStates.TryGetValue(key, out var state) && state is { HasRawEditor: true, RawEditRegion: { } region } &&
                        localLine >= region.StartLineIndex && localLine < region.EndLineIndexExclusive &&
                        WmlTopLevelFieldAnalyzer.Analyze(attack.EditableBlock, key).Occurrences.Any(found => found.LineIndex == localLine)))
                {
                    var rhs = raw[(equals + 1)..];
                    var start = lineStart + raw.Length - rhs.TrimStart().Length;
                    var length = WmlInlineCommentSplitter.Split(rhs).Value.Length;
                    if (location.StartOffset >= start && location.StartOffset + location.Length <= start + length) field = key;
                }
            }
            ProblemAttackTarget = (row, field);
            return;
        }
        var editable = doc.EditableBlock;
        var calls = WmlMacroExtractor.FindFirstContainerMacroLines(editable, "abilities");
        var index = calls.IndexOf(line);
        if (index < 0) return;
        var authored = editable.Lines[line].Trim();
        var callStart = lineStart + editable.Lines[line].Length - editable.Lines[line].TrimStart().Length;
        if (callStart > source.Length - authored.Length || location.StartOffset < callStart ||
            location.StartOffset + location.Length > callStart + authored.Length ||
            !source.AsSpan(callStart, authored.Length).SequenceEqual(authored)) return;

        var rows = AbilityApplications.Where(row => row.EmissionKind == CatalogPickerEmissionKind.MacroInvocation).ToArray();
        if (rows.Select(row => row.ValueId).SequenceEqual(calls.Select(i => editable.Lines[i].Trim()), StringComparer.Ordinal))
            SelectedAbilityApplication = rows[index];
    }
}

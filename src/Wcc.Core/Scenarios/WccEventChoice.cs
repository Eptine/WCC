using Wcc.Core.Wml;

namespace Wcc.Core.Scenarios;

public sealed record WccEventChoiceOption(string Label, string Body, bool ReturnsToMenu, bool EndsEvent = false, bool SkipsSharedActions = false);

/// <summary>Editable source ranges for one native message and its ordered answers.</summary>
public sealed partial class WccEventChoice
{
    private sealed record Tag(string Name, int Start, int OpenEnd, int CloseStart, int End, List<Tag> Children);
    private sealed record Field(int Start, int End, string Raw, string Value, bool Translated);
    private sealed record Answer(Tag Option, Field Label, Tag? Command, Tag? Continue, Tag? EndEvent, Tag? Skip)
    { public Tag? Terminal => Continue ?? EndEvent ?? Skip; }
    private readonly string source;
    private readonly Tag message;
    private readonly Field? speaker;
    private readonly Field? speakerType;
    private readonly Field? prompt;
    private readonly Answer[] answers;
    private readonly bool loop;
    private readonly Tag? loopExit;
    public string SharedActions { get; }
    private string Newline => source.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";

    public string Speaker => speaker?.Value ?? "";
    public string? SpeakerType => speakerType?.Value;
    public string Text => prompt?.Value ?? "";
    public IReadOnlyList<WccEventChoiceOption> Options { get; }

    private WccEventChoice(string source, Tag message, Field? speaker, Field? speakerType, Field? prompt, Answer[] answers, Tag? loopExit)
    {
        this.source = source;
        this.message = message;
        this.speaker = speaker;
        this.speakerType = speakerType;
        this.prompt = prompt;
        this.answers = answers;
        this.loopExit = loopExit;
        loop = loopExit is not null;
        SharedActions = loopExit is null ? "" : source[message.End..loopExit.Start];
        Options = Array.AsReadOnly(answers.Select(a => new WccEventChoiceOption(a.Label.Value,
            a.Command is { } cmd ? source[cmd.OpenEnd..(a.Terminal?.Start ?? cmd.CloseStart)] : "",
            a.Continue is not null, a.EndEvent is not null, a.Skip is not null)).ToArray());
    }

    public static string New() =>
        "[message]\n    speaker=narrator\n    [option]\n        label=_ \"\"\n    [/option]\n[/message]";

    public static WccEventChoice? Read(string source)
    {
        if (source.Length > WccScenarioEventGraphEditor.MaximumEventCharacters) return null;
        var analysis = WmlEditorAnalysis.Build(source);
        var tags = analysis.TagOccurrences;
        if (tags.Count == 0 || tags[0].Name is not ("message" or "while") ||
            tags[0].MatchingTagIndex != tags.Count - 1 || !WmlSingleBlockValidator.Validate(source, tags[0].Name).IsValid)
            return null;
        var nodes = new Stack<Tag>();
        Tag? root = null;
        foreach (var tag in tags)
        {
            if (!tag.IsComplete || tag.IsComputedName || tag.MatchingTagIndex is not { } pair ||
                tag.StartOffset + 1 < source.Length && source[tag.StartOffset + 1] == '+') return null;
            if (tag.IsClosing) { nodes.Pop(); continue; }
            if (nodes.Count > WccScenarioEventGraphEditor.MaximumMessages) return null;
            var close = tags[pair];
            var node = new Tag(tag.Name, tag.StartOffset, tag.StartOffset + tag.Length, close.StartOffset,
                close.StartOffset + close.Length, []);
            if (nodes.TryPeek(out var parent)) parent.Children.Add(node);
            else root = node;
            nodes.Push(node);
        }
        var message = root!;
        var loop = message.Name == "while";
        Tag? loopExit = null;
        if (loop)
        {
            // Only unwrap a menu whose loop carries no other predicates, actions or metadata.
            if (message.Children is not [{ Name: "true" } yes, { Name: "do" } body] ||
                body.Children is not [{ Name: "message" } inner, .., { Name: "break" } stop] ||
                !Bare(source, message) || !Bare(source, yes) || !Bare(source, body) || !Bare(source, stop) ||
                body.Children.Skip(1).SkipLast(1).Any(child => ContainsUnscopedFlow(child))) return null;
            message = inner;
            loopExit = stop;
        }
        if (message.Children.Count is 0 or > WccScenarioEventGraphEditor.MaximumMessages ||
            message.Children.Any(c => c.Name != "option")) return null;
        var syntax = WmlAuthoredStructureScanner.Scan(source);
        var lineOffsets = syntax.Lines.Select(line => line.StartOffset).ToArray();
        var block = Block(message, "speaker", "type", "message");
        var speaker = ReadField(message, block, "speaker");
        var type = ReadField(message, block, "type");
        var text = ReadField(message, block, "message");
        if (speaker?.Translated == true || type?.Translated == true || speaker is not null && type is not null ||
            block.Known.ContainsKey("speaker") != (speaker is not null) || block.Known.ContainsKey("type") != (type is not null) ||
            block.Known.ContainsKey("message") != (text is not null)) return null;
        var answers = new List<Answer>();
        foreach (var opt in message.Children)
        {
            if (opt.Children.Count(c => c.Name == "command") > 1 || opt.Children.Any(c => c.Name is not ("show_if" or "command")))
                return null;
            var optBlock = Block(opt, "label", "message", "description");
            var key = new[] { "label", "message", "description" }.FirstOrDefault(optBlock.Known.ContainsKey);
            if (key is null || ReadField(opt, optBlock, key) is not { } label) return null;
            var cmd = opt.Children.FirstOrDefault(c => c.Name == "command");
            var tail = cmd?.Children.LastOrDefault();
            var again = loop && tail is { Name: "continue", Children.Count: 0 } && Bare(source, tail) &&
                string.IsNullOrWhiteSpace(source[tail.End..cmd!.CloseStart]) ? tail : null;
            var endEvent = tail is { Name: "return", Children.Count: 0 } &&
                source[tail.OpenEnd..tail.CloseStart].Trim() == WccEventLocalExit.Marker &&
                string.IsNullOrWhiteSpace(source[tail.End..cmd!.CloseStart]) ? tail : null;
            var skip = loop && tail is { Name: "break", Children.Count: 0 } && Bare(source, tail) &&
                string.IsNullOrWhiteSpace(source[tail.End..cmd!.CloseStart]) ? tail : null;
            answers.Add(new(opt, label, cmd, again, endEvent, skip));
        }
        // A directive or invocation outside a command or a show_if can generate options,
        // remove them, or split the surrounding message. Such choices keep their RAW source.
        if (analysis.Tokens.Any(token => token.Kind is WmlEditorTokenKind.MacroInvocation or WmlEditorTokenKind.Directive &&
            !message.Children.SelectMany(option => option.Children).Any(child =>
                child.OpenEnd <= token.StartOffset && token.StartOffset + token.Length <= child.CloseStart))) return null;
        if (loop && (answers.All(a => a.Continue is not null) ||
            answers.Any(a => a.Command is not null && ContainsUnscopedFlow(a.Command, a.Terminal)))) return null;
        return new(source, message, speaker, type, text, answers.ToArray(), loopExit);

        WmlEditableBlock Block(Tag tag, params string[] keys) => WmlEditableBlockParser.Parse(
            new(tag.Name, source[tag.Start..tag.End]), keys.ToHashSet(StringComparer.Ordinal));
        Field? ReadField(Tag tag, WmlEditableBlock editable, string key)
        {
            if (!WmlBoundedLiteralAssignment.TryRead(editable, key, out var assignment)) return null;
            var baseLine = Array.BinarySearch(lineOffsets, tag.Start);
            if (baseLine < 0) baseLine = ~baseLine - 1;
            var first = syntax.Lines[baseLine + assignment.StartLineIndex];
            var last = syntax.Lines[baseLine + assignment.EndLineIndexExclusive - 1];
            int start = source.IndexOf('=', first.StartOffset, first.ContentEndOffset - first.StartOffset) + 1;
            int end = last.ContentEndOffset - assignment.InlineCommentSuffix.Length;
            while (start < end && char.IsWhiteSpace(source[start])) start++;
            while (end > start && char.IsWhiteSpace(source[end - 1])) end--;
            if (end <= start) return null;
            var raw = source[start..end];
            return WccWmlPlainTextCodec.TryReadAuthoringLiteral(raw, out var value, out var translated)
                ? new(start, end, raw, value, translated) : null;
        }
    }

    private static bool Bare(string text, Tag tag)
    {
        int start = tag.OpenEnd;
        foreach (var child in tag.Children)
        {
            if (!text.AsSpan(start, child.Start - start).Trim().IsEmpty) return false;
            start = child.End;
        }
        return text.AsSpan(start, tag.CloseStart - start).Trim().IsEmpty;
    }

    public string? WithText(string text) => prompt is not null ? SetText(prompt, text) :
        text.Length == 0 ? source : Checked(source.Insert(message.OpenEnd, Newline + "    message=" +
            WccScenarioEventGraphEditor.EncodeText(text, true, null, Newline)));
    public string? WithLabel(int index, string label) => Valid(index) ? SetText(answers[index].Label, label) : null;
    public string? WithSpeaker(string value)
    {
        return SetSpeaker("speaker",value);
    }
    public string? WithSpeakerType(string value) => SetSpeaker("type",value);

    private string? SetSpeaker(string key, string value)
    {
        if (value.Length != 0 && WccScenarioEventGraphEditor.ValidateId(value) is not null) return null;
        var slot = speaker ?? speakerType;
        var oldKey = speaker is null ? "type" : "speaker";
        if (slot is null && value.Length == 0 || slot?.Value == value && key == oldKey) return source;
        var assignment = key + "=" + WccScenarioEventGraphEditor.EncodeSpeaker(value);
        if (slot is null) return Checked(source.Insert(message.OpenEnd, Newline + "    " + assignment));
        if (key == oldKey && value.Length != 0)
            return Checked(Replace(slot.Start, slot.End, WccScenarioEventGraphEditor.EncodeSpeaker(value)));
        var keyStart = source.LastIndexOf(oldKey, slot.Start, slot.Start - message.OpenEnd, StringComparison.Ordinal);
        return keyStart < 0 ? null : Checked(Replace(keyStart, slot.End, value.Length == 0 ? "" : assignment));
    }

    private string? SetText(Field field, string value)
    {
        if (value == field.Value) return source;
        if (value.Length > WccScenarioEventGraphEditor.MaximumTextCharacters ||
            value.Contains('\0')) return null;
        return Checked(Replace(field.Start, field.End, WccScenarioEventGraphEditor.EncodeText(value, field.Translated, field.Raw, Newline)));
    }

    public string? WithPath(int index, string actions)
    {
        if (!Valid(index)) return null;
        if (actions.Trim() == Options[index].Body.Trim()) return source;
        var answer = answers[index];
        var result = answer.Command is { } cmd
            ? ReplaceContent(cmd.OpenEnd, answer.Terminal?.Start ?? cmd.CloseStart, actions)
            : InsertCommand(answer.Option, actions);
        var read = Read(result);
        return read?.Options.Count == Options.Count && read.Options[index].Body.Trim() == actions.Trim() &&
            read.Options[index].ReturnsToMenu == Options[index].ReturnsToMenu &&
            read.Options[index].EndsEvent == Options[index].EndsEvent ? result : null;
    }

    public string? WithEnd(int index, bool endEvent)
    {
        if (!Valid(index)) return null;
        if (Options[index].EndsEvent == endEvent) return source;
        if (endEvent && Options[index].ReturnsToMenu)
            return WithReturn(index, false) is { } once ? Read(once)?.WithEnd(index, true) : null;
        if (endEvent && Options[index].SkipsSharedActions)
            return WithSkip(index, false) is { } plain ? Read(plain)?.WithEnd(index, true) : null;
        var answer = answers[index];
        if (!endEvent) return Checked(Replace(answer.EndEvent!.Start, answer.EndEvent.End, ""));
        var marker = "[return]" + Newline + WccEventLocalExit.Marker + Newline + "[/return]";
        return Checked(answer.Command is { } cmd ? InsertBeforeClose(cmd, marker) : InsertCommand(answer.Option, marker));
    }

    public string? WithReturn(int index, bool returnsToMenu)
    {
        if (!Valid(index)) return null;
        if (Options[index].ReturnsToMenu == returnsToMenu) return source;
        if (returnsToMenu && Options[index].EndsEvent)
            return WithEnd(index, false) is { } once ? Read(once)?.WithReturn(index, true) : null;
        if (returnsToMenu && Options[index].SkipsSharedActions)
            return WithSkip(index, false) is { } plain ? Read(plain)?.WithReturn(index, true) : null;
        if (returnsToMenu && Options.Where((_, i) => i != index).All(o => o.ReturnsToMenu)) return null;
        var answer = answers[index];
        var marker = "[continue]" + Newline + "[/continue]";
        string proposed;
        if (returnsToMenu)
        {
            if (!loop && ContainsUnscopedFlow(message)) return null;
            proposed = answer.Command is { } cmd ? InsertBeforeClose(cmd, marker) : InsertCommand(answer.Option, marker);
            if (!loop)
                proposed = "[while]" + Newline + "[true]" + Newline + "[/true]" + Newline + "[do]" + Newline +
                    proposed + Newline + "[break]" + Newline + "[/break]" + Newline + "[/do]" + Newline + "[/while]";
        }
        else
        {
            var markerTag = answer.Continue!;
            if (answers.Count(a => a.Continue is not null) == 1 && string.IsNullOrWhiteSpace(SharedActions) &&
                !answers.Any(a => a.Skip is not null))
            {
                if (ContainsUnscopedFlow(message, markerTag)) return null;
                proposed = source[message.Start..markerTag.Start] + source[markerTag.End..message.End];
            }
            else proposed = Replace(markerTag.Start, markerTag.End, "");
        }
        return Checked(proposed);
    }

    // A one-pass loop lets selected answers bypass the local shared actions
    // and still reach the next action in the enclosing sequence.
    public string? WithSharedActions(string actions, IReadOnlySet<int> skipping)
    {
        if (skipping.Any(i => !Valid(i) || Options[i].ReturnsToMenu || Options[i].EndsEvent)) return null;
        var choice = this;
        var result = source;
        if (actions.Trim() != SharedActions.Trim())
        {
            if (!loop && ContainsUnscopedFlow(message)) return null;
            result = loopExit is { } stop ? ReplaceContent(message.End, stop.Start, actions)
                : "[while]" + Newline + "[true]" + Newline + "[/true]" + Newline + "[do]" + Newline +
                    source + Newline + actions.Trim() + Newline + "[break]" + Newline + "[/break]" +
                    Newline + "[/do]" + Newline + "[/while]";
            if (Read(result) is not { } parsed || parsed.SharedActions.Trim() != actions.Trim()) return null;
            choice = parsed;
        }
        for (var i = 0; i < Options.Count; i++)
        {
            if (choice.Options[i].SkipsSharedActions == skipping.Contains(i)) continue;
            if (choice.WithSkip(i, skipping.Contains(i)) is not { } changed || Read(changed) is not { } parsed) return null;
            result = changed;
            choice = parsed;
        }
        return result;
    }

    private string? WithSkip(int index, bool skipping)
    {
        var answer = answers[index];
        if (!skipping && answer.Skip is { } skip) return Checked(Replace(skip.Start, skip.End, ""));
        if (!loop || answer.Terminal is not null) return null;
        var marker = "[break]" + Newline + "[/break]";
        return Checked(answer.Command is { } cmd ? InsertBeforeClose(cmd, marker) : InsertCommand(answer.Option, marker));
    }

    // Wrapping a message must preserve the targets of any existing RAW loop controls.
    private static bool ContainsUnscopedFlow(Tag tag, Tag? except = null)
    {
        if (tag == except || tag.Name is "while" or "foreach" or "for" or "repeat" or "random_placement") return false;
        return tag.Name is "break" or "continue" || tag.Children.Any(child => ContainsUnscopedFlow(child, except));
    }

    public string? AddOption(string label)
    {
        if (answers.Length >= WccScenarioEventGraphEditor.MaximumMessages ||
            label.Length > WccScenarioEventGraphEditor.MaximumTextCharacters || label.Contains('\0')) return null;
        var option = "[option]" + Newline + "    label=" + WccScenarioEventGraphEditor.EncodeText(label, true, null, Newline) +
            Newline + "[/option]";
        return Checked(InsertBeforeClose(message, option));
    }

    public string? RemoveOption(int index)
    {
        if (!Valid(index) || answers.Length <= 1 || loop && Options.Where((_, i) => i != index).All(o => o.ReturnsToMenu)) return null;
        if (Options[index].ReturnsToMenu && Options.Count(o => o.ReturnsToMenu) == 1)
            return WithReturn(index, false) is { } plain ? Read(plain)?.RemoveOption(index) : null;
        var opt = answers[index].Option;
        return Checked(Replace(opt.Start, opt.End, ""));
    }

    public string? MoveOption(int index, int destination)
    {
        if (!Valid(index) || !Valid(destination)) return null;
        if (index == destination) return source;
        var blocks = answers.Select(a => source[a.Option.Start..a.Option.End]).ToList();
        var moved = blocks[index];
        blocks.RemoveAt(index);
        blocks.Insert(destination, moved);
        var result = source;
        for (int i = answers.Length - 1; i >= 0; i--)
        {
            var tag = answers[i].Option;
            result = result.Remove(tag.Start, tag.End - tag.Start).Insert(tag.Start, blocks[i]);
        }
        return Checked(result);
    }

    private bool Valid(int index) => index >= 0 && index < answers.Length;
    private static string? Checked(string proposed) => Read(proposed) is null ? null : proposed;
    private string Replace(int start, int end, string replacement) => source[..start] + replacement + source[end..];
    private string ReplaceContent(int start, int end, string contents) =>
        Replace(start, end, Newline + contents.Trim() + Newline + IndentAt(end));
    private string InsertCommand(Tag option, string contents) =>
        InsertBeforeClose(option, "[command]" + Newline + contents.Trim() + Newline + "[/command]");
    private string InsertBeforeClose(Tag tag, string contents)
    {
        var indent = IndentAt(tag.CloseStart);
        var startOfIndent = tag.CloseStart - indent.Length;
        var prefix = startOfIndent > 0 && source[startOfIndent - 1] is not ('\r' or '\n') ? Newline : "";
        return source.Insert(tag.CloseStart, prefix + contents + Newline + indent);
    }
    private string IndentAt(int offset)
    {
        var start = offset;
        while (start > 0 && source[start - 1] is ' ' or '\t') start--;
        return source[start..offset];
    }
}

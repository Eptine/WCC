namespace Wcc.Core.Wml;

/// <summary>Determines which reached failures can be handled in Problems while opening existing
/// authored content. This supplies no values, macro bodies, registration or write authority.</summary>
public static class WmlInvocationReadRecovery
{
    public static IReadOnlySet<WmlStaticDiagnostic> FindRecoverableDiagnostics(WmlStaticEvaluationResult evaluation,
        WmlStaticScalarProjection projection, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var recoverable = new HashSet<WmlStaticDiagnostic>(ReferenceEqualityComparer.Instance);
        if (evaluation.OutputLimitExceeded || !ReferenceEquals(evaluation, projection.SourceEvaluation) ||
            !evaluation.Diagnostics.Any(issue => issue.Kind == WmlStaticDiagnosticKind.InvocationFailure)) return recoverable;

        var sites = evaluation.Diagnostics.Where(issue => issue.Kind == WmlStaticDiagnosticKind.InvocationFailure &&
                issue.IsBlocking && issue.Origin is { Source.IsAuthored: true }).Select(issue => issue.Origin!).ToHashSet();
        var reached = new HashSet<WmlStaticSourceRange>();
        var ambiguous = new HashSet<WmlStaticSourceRange>();
        foreach (var call in evaluation.Invocations)
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var origin in call.InvocationOrigins)
                if (sites.Contains(origin))
                {
                    if (IsDirectAuthoringFailure(call)) reached.Add(origin);
                    else ambiguous.Add(origin);
                }
        }
        reached.ExceptWith(ambiguous);
        if (reached.Count == 0) return recoverable;
        var bounded = new HashSet<WmlStaticSourceRange>();
        var scopesBySource = new Dictionary<WmlStaticSource, IReadOnlyList<(int Start, int End)>>();
        bool IsBounded(WmlStaticSourceRange origin)
        {
            var source = origin.Source;
            if (!scopesBySource.TryGetValue(source, out var scopes))
            {
                scopes = source.IsAuthored && evaluation.Sources.Contains(source) && !evaluation.Sources.Any(other =>
                    string.Equals(other.Path, source.Path, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase :
                        StringComparison.Ordinal) && other.Text != source.Text)
                    ? PhysicalAuthoringScopes(source, cancellationToken) : [];
                scopesBySource.Add(source, scopes);
            }
            return IsInside(origin, scopes);
        }
        for (var index = 0; index < evaluation.Diagnostics.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var issue = evaluation.Diagnostics[index];
            if (!issue.IsBlocking || issue.Origin is not { } origin) continue;
            var direct = issue.Kind == WmlStaticDiagnosticKind.InvocationFailure && reached.Contains(origin);
            var dependent = issue.DefinitionFailureDiagnosticIndex is { } cause && cause >= 0 && cause < index &&
                evaluation.Diagnostics[cause].InvalidatesDefinitionEnvironment && recoverable.Contains(evaluation.Diagnostics[cause]);
            if ((!direct && !dependent) || !IsBounded(origin)) continue;
            bounded.Add(origin);
            recoverable.Add(issue);
        }
        foreach (var issue in projection.Diagnostics)
            if (issue.Kind == WmlStaticDiagnosticKind.UnresolvedOwnership && issue.Origin is { } origin &&
                (bounded.Contains(origin) || IsBoundScalarAssignment(origin, bounded)))
                recoverable.Add(issue);
        return recoverable;
    }

    private static bool IsBoundScalarAssignment(WmlStaticSourceRange statement, HashSet<WmlStaticSourceRange> failures)
    {
        if (statement.StartOffset < 0 || statement.Length <= 0 ||
            statement.StartOffset > statement.Source.Text.Length - statement.Length) return false;
        var text = statement.Source.Text.AsSpan(statement.StartOffset, statement.Length);
        var equals = text.IndexOf('=');
        if (equals <= 0) return false;
        var key = text[..equals].Trim();
        if (key.IsEmpty || !(char.IsAsciiLetter(key[0]) || key[0] == '_')) return false;
        foreach (var c in key)
            if (!char.IsAsciiLetterOrDigit(c) && c != '_') return false;
        var value = text[(equals + 1)..].Trim();
        if (value.IsEmpty) return false;
        var start = statement.StartOffset + text.Length - text[(equals + 1)..].TrimStart().Length;
        return failures.Contains(new(statement.Source, start, value.Length));
    }

    internal static bool IsDirectAuthoringFailure(WmlStaticInvocationTrace call) =>
        call.InvocationOrigins.Count == 1 && call.ExpansionStack.Count == 0 &&
        WmlEditorAnalysis.ClassifyReference(call.Name) == WmlEditorReferenceKind.Macro &&
        (call.Outcome is WmlStaticInvocationOutcome.Unresolved or WmlStaticInvocationOutcome.IncludeUnresolved ||
         call is { Outcome: WmlStaticInvocationOutcome.Unsupported, Definition: not null, ArgumentBindingFailure: not null });

    private static bool IsInside(WmlStaticSourceRange origin, IReadOnlyList<(int Start, int End)> scopes) =>
        origin.Length > 0 && scopes.Any(scope => origin.StartOffset >= scope.Start &&
            origin.StartOffset <= scope.End - origin.Length);

    internal static IReadOnlyList<(int Start, int End)> PhysicalAuthoringScopes(WmlStaticSource source, CancellationToken token)
    {
        var structure = WmlAuthoredStructureScanner.Scan(source.Text, token);
        if (structure.Problem is not null) return [];
        var tags = WmlEditorAnalysis.ReadResourceStructure(structure.MaskedText, token).TagOccurrences;
        var scopes = new List<(int, int)>();
        foreach (var tag in tags)
        {
            token.ThrowIfCancellationRequested();
            if (!tag.IsComplete || tag.IsComputedName || tag.MatchingTagIndex is not { } index) return [];
            if (!tag.IsClosing && tag.Name is "scenario" or "unit_type" or "campaign")
                scopes.Add((tag.StartOffset + tag.Length, tags[index].StartOffset));
        }
        return scopes;
    }
}

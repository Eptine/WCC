using System.Text.Json;
using Wcc.Core.Campaigns;
using Wcc.Core.Library;
using Wcc.Core.Projects;
using Wcc.Core.Wml;

namespace Wcc.Core.Scenarios;

/// <summary>One authored missing invocation and the saved source scope in which the user opened it.</summary>
public sealed class WccMissingMacroDraft
{
    private static readonly StringComparer Paths = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    private readonly WmlStaticSource? _storage;
    private readonly int? _includeOffset;
    private readonly WmlStaticSource _environment;
    private readonly ContextEvidence[] _contexts;
    private readonly (string? Campaign, string Context)[] _menuContexts;
    private readonly WmlCampaignEvaluationPlan _menuPlan;
    internal WccStaticSourceCaptureResult Capture { get; }
    internal WccLibrarySnapshot Snapshot { get; }
    internal string ManifestHash { get; }
    internal string Root { get; }
    public string DestinationPath { get; }
    public string Name { get; }
    public string Template { get; }

    private sealed record ContextEvidence(WmlEvaluationContext Context, string[] Undefined, WmlStaticSourceRange[] Missing,
        WmlStaticDiagnostic[] OtherProblems);

    private WccMissingMacroDraft(WccStaticSourceCaptureResult capture, WccLibrarySnapshot snapshot,
        string root, WmlStaticSourceRange call, string name, int arguments, string destination,
        WmlStaticSource? storage, int? includeOffset, WmlStaticSource environment, ContextEvidence[] contexts,
        WccCampaignEntryCatalogProjection catalog)
    {
        Capture = capture;
        Snapshot = snapshot;
        ManifestHash = WccContentHash.ComputeText(JsonSerializer.Serialize(snapshot.Manifest));
        Root = root;
        Name = name;
        DestinationPath = destination;
        _storage = storage;
        _includeOffset = includeOffset;
        _environment = environment;
        _contexts = contexts;
        _menuContexts = MenuContexts(catalog).ToArray();
        _menuPlan = catalog.Entries[0].Plan!;
        var parameters = string.Concat(Enumerable.Range(1, arguments).Select(index => " ARG" + index));
        var newline = Newline(storage ?? call.Source);
        Template = $"#define {name}{parameters}{newline}{newline}#enddef";
    }

    public static WccMissingMacroDraft Open(WccStaticSourceCaptureResult capture, IReadOnlyList<WmlCampaignEvaluationPlan> plans,
        string projectRoot, string sourcePath, string sourceHash, int callOffset, string missingName)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(projectRoot));
        if (!capture.IsCaptureComplete || capture.EntrySource is not { } main ||
            capture.CaptureSnapshot?.TryGetTarget(out var snapshot) != true || snapshot is null)
            throw new InvalidOperationException("The saved campaign source index is no longer available. Reopen the finding.");
        if (!Paths.Equals(WccStaticSourceCapture.CapturedSourceRoot(capture, main), root) ||
            !snapshot.RevisionsById.TryGetValue(capture.CaptureRootRevision, out var revision) ||
            !snapshot.PackagesById.TryGetValue(revision.PackageId, out var package) || package.CurrentRevisionId != revision.Id ||
            package.SourceKind != WccPackageSourceKinds.WccProject || package.StorageMode != WccPackageStorageMode.WorkingCopy ||
            !package.IsAvailable || package.ParentPackageId is not null ||
            package.ContentKind != WccPackageContentKinds.Campaign && package.ContentKind != WccPackageContentKinds.Project)
            throw new InvalidOperationException("The finding must belong to the current writable campaign revision.");
        if (!WmlPreprocessorToken.IsLiteralMacroName(missingName))
            throw new InvalidOperationException("A literal macro name is required.");
        if (!WmlStaticSingleplayerEnvironment.TryCreate(capture.CoreVersion, out var environment))
            throw new InvalidOperationException("The pinned Core version does not provide a known singleplayer environment.");
        var source = capture.Sources.SingleOrDefault(item => Paths.Equals(item.Path, sourcePath) &&
            string.Equals(item.ContentHash, sourceHash, StringComparison.OrdinalIgnoreCase));
        if (source is null || !Paths.Equals(WccStaticSourceCapture.CapturedSourceRoot(capture, source), root))
            throw new InvalidOperationException("The selected call does not match a saved campaign source.");
        var call = WmlMacroInvocationSyntaxScanner.Scan(source.Text).SingleOrDefault(item => item.Name == missingName &&
            callOffset >= item.Span.StartOffset && callOffset <= item.Span.StartOffset + 1 + item.Name.Length);
        if (call is null) throw new InvalidOperationException("The reported macro invocation has changed.");
        var site = new WmlStaticSourceRange(source, call.Span.StartOffset, call.Span.Length);
        var allSources = capture.Sources.Concat(capture.PreludeSources).Append(environment!.DefinitionsSource).Distinct();
        if (allSources.Any(item => ContainsDefinition(item.Text, missingName)))
            throw new InvalidOperationException("A definition with this name already exists. Check its include order and conditions.");

        var catalog = WccCampaignEntryCatalog.Project(capture, plans.FirstOrDefault());
        if (!catalog.IsComplete || catalog.Entries.Count == 0)
            throw new InvalidOperationException("The campaign's declared gameplay contexts could not be established.");
        var environments = catalog.Entries.SelectMany(entry => entry.Plan!.Contexts.Select(context => (Context: context,
            Undefined: entry.Plan.Difficulties.Select(row => row.Define).Concat(["EDITOR", "MULTIPLAYER"])
                .Where(symbol => !context.IsDefined(symbol)).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray())))
            .DistinctBy(item => (item.Context.SemanticKey, string.Join(" ", item.Undefined)));
        var reached = new HashSet<string>(Paths);
        var evidence = new List<ContextEvidence>();
        var directories = new HashSet<string>(Paths);
        var affectedDefines = new HashSet<string?>(StringComparer.Ordinal);
        foreach (var (context, undefined) in environments)
        {
            var evaluation = Evaluate(capture, context, undefined, environment.DefinitionsSource, default);
            reached.UnionWith(evaluation.Sources.Select(item => item.Path));
            CheckBounded(evaluation);
            var missing = evaluation.Invocations.Where(trace => trace.Name == missingName && trace.HasProvenMissingProvider)
                .SelectMany(trace => trace.InvocationOrigins).ToArray();
            if (missing.Any(range => SameSite(range, site)))
            {
                affectedDefines.Add(context.CampaignDefine);
                foreach (var include in evaluation.Includes)
                    if (WccStaticSourceCapture.IncludedWorkingDirectory(capture, include) is { } directory &&
                        Path.GetFileName(directory) is "utils" or "macros")
                        directories.Add(directory);
            }
            evidence.Add(new(context, undefined, missing, evaluation.Diagnostics.Where(issue => issue.IsBlocking &&
                !missing.Any(range => issue.Origin is { } origin && SameSite(range, origin))).ToArray()));
        }
        if (affectedDefines.Count == 0)
            throw new InvalidOperationException("The exact call no longer has a proven missing provider in the declared contexts.");

        var existing = capture.Sources.Where(item => Paths.Equals(Path.GetFileName(item.Path), "utils.cfg") &&
            Paths.Equals(WccStaticSourceCapture.CapturedSourceRoot(capture, item), root)).ToArray();
        string[] destinations = existing.Length != 0 ? existing.Select(item => item.Path).ToArray()
            : (directories.Count != 0 ? directories.ToArray() : [root]).Select(dir => Path.Combine(dir, "utils.cfg")).ToArray();
        WccMissingMacroDraft? selected = null;
        string? reason = null;
        foreach (var destination in destinations)
        {
            var storage = existing.SingleOrDefault(item => Paths.Equals(item.Path, destination));
            int? includeOffset = null;
            if (storage is null ? directories.Count == 0 : !reached.Contains(destination))
            {
                if (destinations.Length != 1 || storage is not null && !OnlyComments(storage))
                {
                    reason = "The existing utility file is outside the active include order. Include it before the missing call.";
                    continue;
                }
                if (affectedDefines.Count != 1 || affectedDefines.Single() is not { } define ||
                    !Paths.Equals(Path.GetDirectoryName(destination), root) || !Paths.Equals(root, Path.GetDirectoryName(main.Path)))
                    throw new InvalidOperationException("A new utility include needs a shared campaign gate before the reported call.");
                var scan = WmlAuthoredStructureScanner.Scan(main.Text);
                var gates = scan.Directives.Where(item => item.DefinitionDepth == 0 && item.Name == "ifdef").Select(item => scan.Lines[item.Line])
                    .Where(line => WmlInlineCommentSplitter.Split(main.Text[line.StartOffset..line.ContentEndOffset].TrimStart()[1..]).Value
                        .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).SequenceEqual(new[] { "ifdef", define })).ToArray();
                if (scan.Problem is not null || gates.Length != 1)
                    throw new InvalidOperationException("A unique active campaign gate is required to register utils.cfg.");
                includeOffset = gates[0].EndOffsetExclusive;
            }
            var draft = new WccMissingMacroDraft(capture, snapshot, root, site, missingName, call.Arguments.Count, destination,
                storage, includeOffset, environment.DefinitionsSource, evidence.ToArray(), catalog);
            try { _ = draft.Review(draft.Template, default, checkDestinationOnly: true); }
            catch (InvalidOperationException error) { reason = error.Message; continue; }
            if (selected is not null)
                throw new InvalidOperationException("Several utility locations are active before this call. Choose the intended source in RAW.");
            selected = draft;
        }
        return selected ?? throw new InvalidOperationException(reason ?? "No campaign utility file is included before the missing call.");

        static bool OnlyComments(WmlStaticSource storage) =>
            WmlAuthoredStructureScanner.Scan(storage.Text) is { Problem: null, Directives.Count: 0 } &&
            storage.Text.Split('\n').All(line => line.Trim().Length == 0 || line.TrimStart().StartsWith('#'));
    }

    private static bool ContainsDefinition(string text, string name)
    {
        if (!text.Contains(name, StringComparison.Ordinal) || !text.Contains("#define", StringComparison.Ordinal)) return false;
        var structure = WmlAuthoredStructureScanner.Scan(text);
        foreach (var directive in structure.Directives.Where(item => item.Name == "define"))
        {
            var line = structure.Lines[directive.Line];
            var words = text[line.StartOffset..line.ContentEndOffset].TrimStart().TrimStart('\uFEFF').TrimStart()
                .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (words.Length >= 2 && words[0] == "#define" && words[1] == name) return true;
        }
        return false;
    }

    private static WmlStaticEvaluationResult Evaluate(WccStaticSourceCaptureResult inputs, WmlEvaluationContext context,
        string[] undefined, WmlStaticSource environment, CancellationToken token) => new WmlStaticEvaluator().Evaluate(new(inputs.EntrySource!, context,
        new[] { environment }.Concat(inputs.PreludeSources).Concat(inputs.CoreUnitPreludeSources).ToArray(), undefined, true,
        inputs.IncludeResolver, WmlStaticEvaluationLimits.Campaign), token);

    private static void CheckBounded(WmlStaticEvaluationResult result)
    {
        if (!result.IsComplete && !result.HasOnlyLocalInvocationFailures)
            throw new InvalidOperationException("The campaign has an unresolved include or preprocessing error outside a known invocation.");
    }

    private static bool SameSite(WmlStaticSourceRange left, WmlStaticSourceRange right) =>
        Paths.Equals(left.Source.Path, right.Source.Path) && left.Source.ContentHash == right.Source.ContentHash &&
        left.StartOffset == right.StartOffset && left.Length == right.Length;

    private static string Newline(WmlStaticSource source) => source.Text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";

    internal WccProjectSourceEditCandidate Review(string definition, CancellationToken token, bool checkDestinationOnly = false)
    {
        var raw = definition.TrimEnd('\r', '\n');
        var source = new WmlStaticSource(DestinationPath, raw);
        if (!WccRawMacroDefinitionEditSession.TryAuthenticateDefinition(new(source, 0, raw.Length), out var name, out var problem) || name != Name)
            throw new InvalidOperationException(problem ?? $"Enter one complete #define {Name} definition.");
        if (WmlSingleBlockValidator.ValidateSourceStructure(raw) is { IsValid: false } invalid)
            throw new InvalidOperationException(invalid.Problem);
        var changes = new List<WccProjectSourceFileCandidate>();
        var main = Capture.EntrySource!;
        if (_includeOffset is int offset) changes.Add(Insert(main, offset, "{./utils.cfg}" + Newline(main)));
        var newline = Newline(_storage ?? main);
        var separator = _storage is null || _storage.Text.Length == 0 ? "" :
            _storage.Text.EndsWith('\n') || _storage.Text.EndsWith('\r') ? newline : newline + newline;
        var append = separator + definition + (definition.EndsWith('\n') || definition.EndsWith('\r') ? "" : newline);
        var provider = new WmlStaticSource(DestinationPath, (_storage?.Text ?? "") + append);
        if (_storage is not null) changes.Add(Insert(_storage, _storage.Text.Length, append));
        var candidate = new WccProjectSourceEditCandidate(changes) { SourceCreates = _storage is null ? [provider] : [] };
        var proposed = WccStaticSourceCapture.CreateCandidateCapture(Capture, Capture.CaptureRootRevision,
            changes.Select(change => change.CandidateSource).ToArray(), candidate.SourceCreates);
        if (!checkDestinationOnly)
        {
            var menu = WccCampaignEntryCatalog.Project(proposed, _menuPlan, token);
            if (!menu.IsComplete || !_menuContexts.SequenceEqual(MenuContexts(menu)))
                throw new InvalidOperationException("The new definition changes the campaign menu or its declared difficulty environments.");
        }
        foreach (var context in _contexts)
        {
            var evaluation = Evaluate(proposed, context.Context, context.Undefined, _environment, token);
            if (!checkDestinationOnly) CheckBounded(evaluation);
            foreach (var original in context.Missing)
            {
                var mapped = candidate.MapRange(original);
                var observed = evaluation.Invocations.Where(call => call.Name == Name && mapped is not null &&
                    call.InvocationOrigins.Any(origin => SameSite(origin, mapped))).ToArray();
                if (observed.Length == 0 || observed.Any(call => !checkDestinationOnly && call.Outcome != WmlStaticInvocationOutcome.Expanded ||
                    call.Definition is not { } defined || !Paths.Equals(defined.Source.Path, provider.Path) ||
                    defined.Source.ContentHash != provider.ContentHash || defined.StartOffset < (_storage?.Text.Length ?? 0)))
                    throw new InvalidOperationException($"The new definition in {DestinationPath} must be included before {{{Name}}} and accept its arguments.");
            }
            if (checkDestinationOnly) continue;
            foreach (var issue in evaluation.Diagnostics.Where(issue => issue.IsBlocking))
                if (issue.Origin is not { } origin || !context.OtherProblems.Any(old => old.Message == issue.Message &&
                    old.Origin is not null && candidate.MapRange(old.Origin) is { } mapped && SameSite(origin, mapped)))
                    throw new InvalidOperationException("The proposed definition introduces a preprocessing error. " + issue.Message);
            var projection = WmlStaticScalarProjection.Create(evaluation, token);
            if (projection.Diagnostics.Count != 0)
                throw new InvalidOperationException("The proposed expansion has incomplete WML structure. " + projection.Diagnostics[0].Message);
        }
        return candidate;
    }

    private static IEnumerable<(string? Campaign, string Context)> MenuContexts(WccCampaignEntryCatalogProjection catalog) =>
        catalog.Entries.SelectMany(entry => entry.Plan!.Contexts.Select(context => (entry.CampaignId, context.SemanticKey)));

    private static WccProjectSourceFileCandidate Insert(WmlStaticSource source, int offset, string insertion) =>
        new(source, new(source.Path, source.Text.Insert(offset, insertion)), [new(offset, 0, insertion)]);
}

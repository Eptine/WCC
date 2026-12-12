using System.Security.Cryptography;

namespace Wcc.Core.References;

/// <summary>Ephemeral source-to-engine resource binding from one fresh review, never write authority.</summary>
public sealed record WccImageRenderResourcePin(string LogicalReference, string AbsolutePath, string Sha256)
{
    // The bridge compares the original source; Core separately checks the exact
    // existing staged copy (or Core image) which this engine invocation consumes.
    internal string EnginePath { get; init; } = AbsolutePath;
}
public sealed record WccWesnothImageRenderContext(
    string ImageExpression,
    string UserDataDirectory,
    string CacheIdentity,
    bool HasUnresolvedNestedReferences)
{
    public IReadOnlyList<WccImageRenderResourcePin> ReviewedResources { get; init; } = [];
    internal bool UsesCoreImages { get; init; }
}

/// <summary>
/// Creates an isolated Wesnoth userdata image root for resolved non-Core assets.
/// Wesnoth always searches &lt;userdata&gt;/images for logical image references, so
/// this avoids modifying the game installation or loading unrelated add-ons.
/// </summary>
public sealed class WccWesnothImageRenderContextBuilder
{
    private readonly string _userDataDirectory;

    public WccWesnothImageRenderContextBuilder(string userDataDirectory)
    {
        if (string.IsNullOrWhiteSpace(userDataDirectory))
        {
            throw new ArgumentException(
                "A Wesnoth render-context userdata directory is required.",
                nameof(userDataDirectory));
        }

        _userDataDirectory = Path.GetFullPath(userDataDirectory);
    }

    public WccWesnothImageRenderContext Build(
        string executablePath,
        WccImageExpression expression,
        string resolvedBaseImagePath) => Build(executablePath, expression, resolvedBaseImagePath, null);

    internal WccWesnothImageRenderContext Build(string executablePath, WccImageExpression expression,
        string resolvedBaseImagePath, IReadOnlyDictionary<string, string>? resolvedOperands)
    {
        Directory.CreateDirectory(_userDataDirectory);

        var coreExpression = WccWesnothImageExpressionMapper.TryMapCoreExpression(
            executablePath,
            expression,
            resolvedBaseImagePath);
        var absoluteSourcePath = Path.GetFullPath(resolvedBaseImagePath);
        var nestedReferences = WccImageExpressionNestedReferenceScanner.FindBaseReferences(expression);
        if (coreExpression is not null && nestedReferences.Count == 0)
            return new(coreExpression, _userDataDirectory, "core", false)
            {
                UsesCoreImages = true,
                ReviewedResources = resolvedOperands is null ? [] :
                    [new(expression.BaseReference, absoluteSourcePath, ResourceHash(absoluteSourcePath))]
            };
        var baseReference = WccImageExpressionParser.TryParse(coreExpression)?.BaseReference ?? expression.BaseReference;
        var imageRoot = TryInferImageRoot(absoluteSourcePath, baseReference);
        var resolvedNested = new List<(string LogicalPath, string SourcePath, string ContentHash)>();
        var hasUnresolvedNestedReferences = false;
        foreach (var nestedReference in nestedReferences)
        {
            string? nestedSourcePath;
            if (resolvedOperands is not null)
            {
                if (!resolvedOperands.TryGetValue(nestedReference, out nestedSourcePath) || !File.Exists(nestedSourcePath) ||
                    !SafeLogicalPath(nestedReference))
                    throw new InvalidOperationException("The animation image operand is unavailable: " + nestedReference);
            }
            else if (imageRoot is null || !TryResolveNestedReference(imageRoot, nestedReference, out nestedSourcePath))
            {
                hasUnresolvedNestedReferences = true;
                continue;
            }

            var nestedHash = ResourceHash(nestedSourcePath);
            resolvedNested.Add((NormalizeLogicalPath(nestedReference), nestedSourcePath, nestedHash));
        }

        var contextIdentity = ComputeContextIdentity(
            imageRoot,
            resolvedNested,
            hasUnresolvedNestedReferences);
        if (coreExpression is not null && resolvedOperands is null)
            // Ordinary Core rendering lets the engine resolve missing operands.
            // The explicit review path below checks each operand independently.
            return new(coreExpression, _userDataDirectory, "core-" + contextIdentity, false) { UsesCoreImages = true };

        var contentHash = ResourceHash(absoluteSourcePath);
        var contextUserDataDirectory = resolvedNested.Count > 0
            ? Path.Combine(_userDataDirectory, "contexts", contextIdentity)
            : _userDataDirectory;
        var extension = Path.GetExtension(absoluteSourcePath);
        var logicalPath = $"wcc/{contentHash}{extension}";
        var stagedPath = Path.Combine(
            contextUserDataDirectory,
            "images",
            "wcc",
            contentHash + extension);
        StageFile(absoluteSourcePath, stagedPath);
        foreach (var nested in resolvedNested)
        {
            StageFile(
                nested.SourcePath,
                Path.Combine(
                    contextUserDataDirectory,
                    "images",
                    nested.LogicalPath.Replace('/', Path.DirectorySeparatorChar)));
        }

        var context = new WccWesnothImageRenderContext(
            logicalPath + expression.ModifierSuffix,
            contextUserDataDirectory,
            contextIdentity,
            hasUnresolvedNestedReferences);
        if (resolvedOperands is null) return context;
        var pins = new List<WccImageRenderResourcePin> { new(expression.BaseReference, absoluteSourcePath, contentHash) { EnginePath = stagedPath } };
        foreach (var nested in resolvedNested)
            pins.Add(new(nested.LogicalPath, nested.SourcePath, nested.ContentHash)
                { EnginePath = Path.Combine(contextUserDataDirectory, "images", nested.LogicalPath) });
        return context with { ReviewedResources = pins.AsReadOnly() };
    }

    private static bool SafeLogicalPath(string reference)
    {
        var logical = reference.Replace('\\', '/');
        return logical.Length > 0 && !logical.StartsWith('~') && !Path.IsPathRooted(logical) && !logical.Contains(':') &&
               logical.Split('/').All(part => part.Length > 0 && part is not ("." or "..") &&
                   part.IndexOfAny(Path.GetInvalidFileNameChars()) < 0);
    }

    /// <summary>Fresh editor review must account for nested resources even when the base is Core-mapped.
    /// This proves only the existing same-Core/same-package boundary, never another caller's override.</summary>
    public WccWesnothImageRenderContext BuildForReview(string executablePath,
        WccImageExpression expression, string resolvedBaseImagePath)
    {
        var context = Build(executablePath, expression, resolvedBaseImagePath);
        var mapped = WccImageExpressionParser.TryParse(context.ImageExpression)
            ?? throw new InvalidOperationException("The reviewed engine expression has no exact image base.");
        var core = context.UsesCoreImages;
        var source = Path.GetFullPath(resolvedBaseImagePath);
        var root = TryInferImageRoot(source, core ? mapped.BaseReference : expression.BaseReference);
        var engineRoot = core ? root : Path.Combine(context.UserDataDirectory, "images");
        var pins = new List<WccImageRenderResourcePin>();
        if (engineRoot is null || !TryResolveNestedReference(engineRoot, mapped.BaseReference, out var engineBase))
            throw new InvalidOperationException("The reviewed base image has no exact engine-input mapping.");
        pins.Add(ReviewPin(expression.BaseReference, source, engineBase));
        var unresolved = context.HasUnresolvedNestedReferences;
        foreach (var reference in WccImageExpressionNestedReferenceScanner.FindBaseReferences(expression))
        {
            if (root is null || !TryResolveNestedReference(root, reference, out var nestedSource)
                || !TryResolveNestedReference(engineRoot, reference, out var nestedEngine))
            { unresolved = true; continue; }
            pins.Add(ReviewPin(reference, nestedSource, nestedEngine));
        }
        return context with { HasUnresolvedNestedReferences = unresolved, ReviewedResources = Array.AsReadOnly(pins.ToArray()) };
    }

    private static WccImageRenderResourcePin ReviewPin(string reference, string source, string engineInput)
    {
        var sourceHash = ResourceHash(source);
        if (ResourceHash(engineInput) != sourceHash)
            throw new InvalidOperationException("A staged image differs from its reviewed physical source: " + reference);
        return new(reference, Path.GetFullPath(source), sourceHash) { EnginePath = Path.GetFullPath(engineInput) };
    }

    internal static void ValidateReviewResources(IReadOnlyList<WccImageRenderResourcePin> resources)
    {
        if (resources.Count == 0) throw new InvalidOperationException("Fresh image review has no resource receipt.");
        foreach (var resource in resources)
            if (ResourceHash(resource.AbsolutePath) != resource.Sha256 || ResourceHash(resource.EnginePath) != resource.Sha256)
                throw new InvalidOperationException("A reviewed source or engine-input image changed during engine review: " + resource.LogicalReference);
    }

    private static string ResourceHash(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }
    private static string? TryInferImageRoot(string absoluteSourcePath, string logicalBaseReference)
    {
        var logicalPath = NormalizeLogicalPath(logicalBaseReference);
        if (logicalPath.Length == 0 || logicalPath.StartsWith('~') || Path.IsPathRooted(logicalPath))
            return null;

        var relativePath = logicalPath.Replace('/', Path.DirectorySeparatorChar);
        if (!absoluteSourcePath.EndsWith(
                relativePath,
                OperatingSystem.IsWindows()
                    ? StringComparison.OrdinalIgnoreCase
                    : StringComparison.Ordinal))
        {
            return null;
        }

        var rootLength = absoluteSourcePath.Length - relativePath.Length;
        if (rootLength <= 0)
            return null;
        return absoluteSourcePath[..rootLength].TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    private static bool TryResolveNestedReference(
        string imageRoot,
        string logicalReference,
        out string sourcePath)
    {
        sourcePath = string.Empty;
        var logicalPath = NormalizeLogicalPath(logicalReference);
        if (logicalPath.Length == 0 || logicalPath.StartsWith('~') || Path.IsPathRooted(logicalPath))
            return false;

        var root = Path.GetFullPath(imageRoot);
        var candidate = Path.GetFullPath(Path.Combine(
            root,
            logicalPath.Replace('/', Path.DirectorySeparatorChar)));
        var rootPrefix = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) +
                         Path.DirectorySeparatorChar;
        if (!candidate.StartsWith(
                rootPrefix,
                OperatingSystem.IsWindows()
                    ? StringComparison.OrdinalIgnoreCase
                    : StringComparison.Ordinal) ||
            !File.Exists(candidate))
        {
            return false;
        }

        sourcePath = candidate;
        return true;
    }

    private static string NormalizeLogicalPath(string value)
    {
        var parsed = WccImageExpressionParser.TryParse(value);
        return (parsed?.BaseReference ?? value)
            .Trim()
            .Trim('"', '\'')
            .Replace('\\', '/')
            .TrimStart('/');
    }

    private static string ComputeContextIdentity(
        string? imageRoot,
        IReadOnlyList<(string LogicalPath, string SourcePath, string ContentHash)> resolvedNested,
        bool hasUnresolvedNestedReferences)
    {
        var identity = string.Join(
            '\n',
            new[]
            {
                "wcc-same-package-image-context-v1",
                imageRoot ?? string.Empty,
                hasUnresolvedNestedReferences ? "unresolved" : "complete"
            }.Concat(resolvedNested
                .OrderBy(x => x.LogicalPath, StringComparer.Ordinal)
                .Select(x => $"{x.LogicalPath}\t{x.ContentHash}")));
        return Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(identity)))
            .ToLowerInvariant();
    }

    private static void StageFile(string sourcePath, string stagedPath)
    {
        if (File.Exists(stagedPath))
            return;

        var directory = Path.GetDirectoryName(stagedPath) ??
                        throw new InvalidOperationException(
                            "The staged image path has no containing directory.");
        Directory.CreateDirectory(directory);

        var temporaryPath = Path.Combine(
            directory,
            $".{Path.GetFileName(stagedPath)}.{Guid.NewGuid():N}.wcc-stage");
        try
        {
            File.Copy(sourcePath, temporaryPath, overwrite: false);
            try
            {
                File.Move(temporaryPath, stagedPath, overwrite: false);
            }
            catch (IOException) when (File.Exists(stagedPath))
            {
                // Another render request published the same content-addressed file.
            }
        }
        finally
        {
            if (File.Exists(temporaryPath))
                File.Delete(temporaryPath);
        }
    }
}

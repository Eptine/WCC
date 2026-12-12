using System.Security.Cryptography;
using System.Text.Json;

namespace Wcc.Core.Projects;

public sealed partial class JsonWccProjectMetadataStore
{
    // Schema 2 retains the schema 1 members. Change only the version token so
    // extension data, authored formatting and even the original BOM survive.
    private async Task<WccProjectMetadata> LoadOrUpgradeAsync(CancellationToken token)
    {
        var original = await File.ReadAllBytesAsync(MetadataPath, token).ConfigureAwait(false);
        var metadata = ReadMetadata(original, out var versionOffset);
        if (metadata.FormatVersion == WccProjectMetadataFormat.CurrentVersion) return metadata;
        if (metadata.FormatVersion != 1 || original[versionOffset] != (byte)'1')
            throw new NotSupportedException($"No upgrade is available for project metadata format {metadata.FormatVersion}.");
        EnsureWritableUpgradeSource();
        var candidate = original.ToArray();
        candidate[versionOffset] = (byte)'2';
        var upgraded = ReadMetadata(candidate, out _);
        var directory = Path.GetDirectoryName(MetadataPath)!;
        var hash = Convert.ToHexString(SHA256.HashData(original));
        var backup = Path.Combine(directory, $"project.format-1.{hash}.json.bak");
        if (!File.Exists(backup))
        {
            try { await PublishMetadataBytesAsync(backup, original, overwrite: false, token).ConfigureAwait(false); }
            catch (IOException) when (File.Exists(backup)) { /* Verify the competing or retried backup below. */ }
        }
        if (File.GetAttributes(backup).HasFlag(FileAttributes.ReparsePoint) ||
            !(await File.ReadAllBytesAsync(backup, token).ConfigureAwait(false)).AsSpan().SequenceEqual(original))
            throw new IOException("The project metadata backup differs from the original. The sidecar was left in place.");
        await PublishMetadataBytesAsync(MetadataPath, candidate, overwrite: true, token, original).ConfigureAwait(false);
        return upgraded;
    }

    private async Task PublishMetadataBytesAsync(string destination, byte[] bytes, bool overwrite,
        CancellationToken token, byte[]? expected = null)
    {
        var temporary = Path.Combine(Path.GetDirectoryName(MetadataPath)!, $".{MetadataFileName}.{Guid.NewGuid():N}.tmp");
        try
        {
            await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                bufferSize: 81920, useAsync: true))
            {
                await stream.WriteAsync(bytes, token).ConfigureAwait(false);
                await stream.FlushAsync(token).ConfigureAwait(false);
            }
            EnsureWritableUpgradeSource();
            if (expected is not null &&
                !(await File.ReadAllBytesAsync(MetadataPath, token).ConfigureAwait(false)).AsSpan().SequenceEqual(expected))
                throw new IOException("Project metadata changed before it could be saved. Reopen the campaign.");
            token.ThrowIfCancellationRequested();
            _publish(temporary, destination, overwrite);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    private void EnsureDirectMetadataLocation()
    {
        var directory = new DirectoryInfo(Path.GetDirectoryName(MetadataPath)!);
        var file = new FileInfo(MetadataPath);
        if (directory.LinkTarget is not null || file.LinkTarget is not null ||
            directory.Exists && directory.Attributes.HasFlag(FileAttributes.ReparsePoint) ||
            file.Exists && file.Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new IOException("The project metadata must be a direct file inside the campaign's .wcc directory.");
    }

    private void EnsureWritableUpgradeSource()
    {
        EnsureDirectMetadataLocation();
        if (File.GetAttributes(MetadataPath).HasFlag(FileAttributes.ReadOnly))
            throw new UnauthorizedAccessException("The project metadata is read-only.");
    }

    private static WccProjectMetadata ReadMetadata(byte[] bytes, out int versionOffset)
    {
        var bom = bytes.AsSpan().StartsWith("\uFEFF"u8) ? 3 : 0;
        var json = bytes.AsSpan(bom);
        var reader = new Utf8JsonReader(json);
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            throw new InvalidDataException("Project metadata must be a JSON object.");
        versionOffset = -1;
        var hasProjectId = false;
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            var isVersion = reader.ValueTextEquals("formatVersion"u8);
            hasProjectId |= reader.ValueTextEquals("projectId"u8);
            reader.Read();
            if (isVersion)
            {
                if (versionOffset >= 0 || reader.TokenType != JsonTokenType.Number || !reader.TryGetInt32(out var version))
                    throw new InvalidDataException("Project metadata needs one integer formatVersion.");
                EnsureSupportedVersion(version);
                versionOffset = checked(bom + (int)reader.TokenStartIndex);
            }
            reader.Skip();
        }
        if (versionOffset < 0 || !hasProjectId)
            throw new InvalidDataException("Project metadata is missing its formatVersion or projectId.");
        var metadata = JsonSerializer.Deserialize<WccProjectMetadata>(json, JsonOptions);
        if (metadata is null || metadata.ProjectId.Value == Guid.Empty || metadata.EntityBindings.Any(b => b is null))
            throw new InvalidDataException("Project metadata has an invalid project identity or binding.");
        return metadata;
    }
}

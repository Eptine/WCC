using System;
using System.Buffers.Binary;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Wcc.Core.Wml.Checking;

namespace Wcc.App.Services;

internal sealed record CampaignProblemsInputs(string? Install, string? Version, WmlTesterCampaignOptions Options)
{
    public WmlTesterCheckModules Modules { get; init; } = WmlTesterCheckModules.All;
}

/// <summary>Private redirected pipes for one editor and its own headless Tester process.</summary>
internal static class CampaignProblemsWorker
{
    internal const string Switch = "--campaign-problems-worker";
    internal sealed record Command(long Id, CampaignProblemsInputs? Check);
    internal sealed record Reply(long Id, CampaignProblemsReport? Report, string? Error, bool Cancelled);
    internal const int MaxCommandBytes = 1024 * 1024;
    private static readonly JsonSerializerOptions Json = new() { IgnoreReadOnlyProperties = true };

    internal static int Run()
    {
        if (!Console.IsInputRedirected || !Console.IsOutputRedirected) return 2;
        using var input = Console.OpenStandardInput();
        using var output = Console.OpenStandardOutput();
        var cache = new WmlCampaignCheckCache();
        CancellationTokenSource? stop = null;
        var active = Task.CompletedTask;
        long latest = 0;
        try
        {
            while (true)
            {
                var next = ReadAsync<Command>(input, MaxCommandBytes);
                // A failed reply must release the editor even while it is waiting for that
                // reply and has no reason to send another command.
                if (!active.IsCompletedSuccessfully && Task.WhenAny(active, next).GetAwaiter().GetResult() == active)
                    active.GetAwaiter().GetResult();
                var command = next.GetAwaiter().GetResult();
                if (command is null) return 0; // The owning process closed its input pipe.
                if (command.Check is null)
                {
                    if (command.Id != latest || stop is null) return 2;
                    stop.Cancel();
                    continue;
                }
                if (command.Id <= latest || command.Check.Options is not { CheckWholeCampaign: true } options ||
                    !Path.IsPathFullyQualified(options.EntryPath)) return 2;
                // Only one request can be outstanding. The editor waits for its complete reply.
                active.GetAwaiter().GetResult();
                stop?.Dispose();
                stop = new CancellationTokenSource();
                latest = command.Id;
                var token = stop.Token;
                active = Task.Run(async () =>
                {
                    Reply reply;
                    try
                    {
                        var runner = new WmlTesterCampaignContextRunner(command.Check.Install,
                            command.Check.Version is { } version ? "Wesnoth " + version : "Campaign installation",
                            options, command.Check.Version, cache: cache);
                        var result = CampaignProblemsReport.Capture(options.EntryPath, runner.CheckCaptured, command.Check.Modules, token);
                        token.ThrowIfCancellationRequested();
                        reply = new(command.Id, result, null, false);
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested)
                    { reply = new(command.Id, null, null, true); }
                    catch (Exception ex) { reply = new(command.Id, null, ex.Message, false); }
                    // Reports can contain many diagnostics. Stream JSON directly so the editor
                    // does not allocate their full encoded representation before reading them.
                    await JsonSerializer.SerializeAsync(output, reply, Json);
                    await output.WriteAsync("\n"u8.ToArray());
                    await output.FlushAsync();
                });
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or ArgumentException) { return 2; }
        finally { stop?.Cancel(); }
    }

    internal static async Task<Reply> ReadReplyAsync(Stream stream)
    {
        // One request outstanding. No bytes from a subsequent reply can be buffered here.
        await foreach (var reply in JsonSerializer.DeserializeAsyncEnumerable<Reply>(stream, topLevelValues: true, Json)
                           .ConfigureAwait(false))
            return reply ?? throw new InvalidDataException("The Problems worker returned an empty response.");
        throw new EndOfStreamException("The Problems worker exited.");
    }

    internal static async Task<T?> ReadAsync<T>(Stream stream, int limit) where T : class
    {
        var header = new byte[sizeof(int)];
        if (await stream.ReadAsync(header.AsMemory(0, 1)).ConfigureAwait(false) == 0) return null;
        await stream.ReadExactlyAsync(header.AsMemory(1)).ConfigureAwait(false);
        var size = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (size <= 0 || size > limit) throw new InvalidDataException("The Problems worker sent an invalid message length.");
        var bytes = new byte[size];
        await stream.ReadExactlyAsync(bytes).ConfigureAwait(false);
        return JsonSerializer.Deserialize<T>(bytes, Json) ?? throw new InvalidDataException("The Problems worker sent an empty message.");
    }

    internal static async Task WriteAsync<T>(Stream stream, T value, int limit)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value, Json);
        if (bytes.Length > limit) throw new InvalidDataException("The Problems result or request exceeds the worker transfer limit.");
        var header = new byte[sizeof(int)];
        BinaryPrimitives.WriteInt32LittleEndian(header, bytes.Length);
        await stream.WriteAsync(header).ConfigureAwait(false);
        await stream.WriteAsync(bytes).ConfigureAwait(false);
        await stream.FlushAsync().ConfigureAwait(false);
    }
}

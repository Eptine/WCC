using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;

namespace Wcc.App.Services;

/// <summary>One lazy child per open project. The view serializes checks, including cancelled checks.</summary>
internal sealed class CampaignProblemsWorkerClient : IDisposable
{
    private readonly object _gate = new();
    private Process? _process;
    private long _sequence;
    private bool _disposed;

    internal async Task<CampaignProblemsReport> CheckAsync(CampaignProblemsInputs inputs, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Process process;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_process is { HasExited: true } exited) Stop(exited);
            process = _process ??= Process.Start(StartInfo()) ?? throw new IOException("The Problems worker could not start.");
        }
        var id = ++_sequence;
        CampaignProblemsWorker.Reply reply;
        try
        {
            var input = process.StandardInput.BaseStream;
            var output = process.StandardOutput.BaseStream;
            await CampaignProblemsWorker.WriteAsync(input, new CampaignProblemsWorker.Command(id, inputs),
                CampaignProblemsWorker.MaxCommandBytes).ConfigureAwait(false);
            var read = CampaignProblemsWorker.ReadReplyAsync(output);
            try { reply = await read.WaitAsync(token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                // Preserve the warm cache when a newer Save supersedes this scan. A stuck
                // scanner cannot indefinitely delay the replacement or project teardown.
                try
                {
                    await CampaignProblemsWorker.WriteAsync(input, new CampaignProblemsWorker.Command(id, null),
                        CampaignProblemsWorker.MaxCommandBytes).ConfigureAwait(false);
                    await read.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
                }
                catch (Exception) { Stop(process); }
                finally
                {
                    // Observe any broken pipe after Stop unblocks the pending read.
                    try { await read.ConfigureAwait(false); } catch (Exception) { }
                }
                throw;
            }
            if (reply.Id != id || reply.Cancelled || ((reply.Report is null) == (reply.Error is null)))
                throw new InvalidDataException("The Problems worker returned an unexpected response.");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            Stop(process);
            token.ThrowIfCancellationRequested();
            throw new IOException("Communication with the Problems worker failed. Run the check again. " + ex.Message, ex);
        }
        if (reply.Error is not null) throw new InvalidOperationException(reply.Error);
        return reply.Report!;
    }

    private static ProcessStartInfo StartInfo()
    {
        var app = typeof(Program).Assembly;
        var executable = Environment.ProcessPath ?? throw new IOException("The WCC executable path is unavailable.");
        var start = new ProcessStartInfo
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true
        };
        if (Assembly.GetEntryAssembly() == app &&
            !string.Equals(Path.GetFileNameWithoutExtension(executable), "dotnet", StringComparison.OrdinalIgnoreCase))
            start.FileName = executable; // Includes WCC's portable native launcher and the Rider apphost.
        else
        {
            // Framework-dependent launch, including test/probe hosts which load Wcc.App.
            // Use the runtime installation that is already running this editor.
            var runtime = new DirectoryInfo(Path.GetDirectoryName(typeof(object).Assembly.Location)!);
            var host = Path.Combine(runtime.Parent!.Parent!.Parent!.FullName, OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");
            start.FileName = host;
            start.ArgumentList.Add("exec");
            if (!File.Exists(Path.ChangeExtension(app.Location, ".runtimeconfig.json")) &&
                Assembly.GetEntryAssembly() is { Location.Length: > 0 } entry)
            {
                start.ArgumentList.Add("--runtimeconfig");
                start.ArgumentList.Add(Path.ChangeExtension(entry.Location, ".runtimeconfig.json"));
                start.ArgumentList.Add("--depsfile");
                start.ArgumentList.Add(Path.ChangeExtension(entry.Location, ".deps.json"));
            }
            start.ArgumentList.Add(app.Location);
        }
        start.ArgumentList.Add(CampaignProblemsWorker.Switch);
        return start;
    }

    private void Stop(Process process)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(_process, process)) return;
            _process = null;
            try { if (!process.HasExited) process.Kill(); }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
            { /* Exiting concurrently also closes our pipes. */ }
            finally
            {
                process.StandardInput.BaseStream.Dispose();
                process.StandardOutput.BaseStream.Dispose();
                process.Dispose();
            }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            if (_process is { } process) Stop(process);
        }
    }
}

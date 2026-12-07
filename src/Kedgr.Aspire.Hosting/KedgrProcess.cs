using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Text;
using Aspire.Hosting;

namespace Kedgr.Aspire.Hosting;

/// <summary>The one place that starts a CLI: kedgr for a deploy, docker or podman for a digest.</summary>
/// <remarks>
/// The child inherits the AppHost's environment, which is how kedgr finds its config and token. Arguments go through
/// ArgumentList, so no shell quoting applies. Standard input is closed at once: nothing can prompt.
/// </remarks>
internal static class KedgrProcess
{
    /// <summary>Runs kedgr and hands each output line to its sink; returns the exit code.</summary>
    public static Task<int> RunAsync(string path, IReadOnlyList<string> arguments, Action<string> stdout, Action<string> stderr,
        CancellationToken cancellationToken) =>
        RunCoreAsync(path, arguments, $"Could not start {path}: install the Kedgr CLI, or pass its path to WithDeployment.",
            stdout, stderr, cancellationToken);

    /// <summary>Runs a CLI and returns its exit code and standard output; standard error is discarded.</summary>
    public static async Task<(int Code, string Stdout)> RunForOutputAsync(string path, IReadOnlyList<string> arguments,
        string startFailure, CancellationToken cancellationToken)
    {
        var output = new StringBuilder();
        var code = await RunCoreAsync(path, arguments, startFailure, line => output.AppendLine(line), _ => { }, cancellationToken)
            .ConfigureAwait(false);
        return (code, output.ToString());
    }

    private static async Task<int> RunCoreAsync(string path, IReadOnlyList<string> arguments, string startFailure,
        Action<string> stdout, Action<string> stderr, CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo(path)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = new Process { StartInfo = startInfo };
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            process.Start();
        }
        catch (Win32Exception ex)
        {
            throw new DistributedApplicationException(startFailure, ex);
        }

        process.StandardInput.Close();

        var output = new Output();
        var readStdout = output.PumpAsync(process.StandardOutput, stdout);
        var readStderr = output.PumpAsync(process.StandardError, stderr);
        var drain = Task.WhenAll(readStdout, readStderr);
        try
        {
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);

            // A descendant the child left behind can hold the pipes open after the exit: the drain still ends on cancellation.
            await drain.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            if (!process.HasExited)
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (InvalidOperationException) when (process.HasExited)
                {
                    // It exited between the check and the kill.
                }

                // Wait for the exit, so no caller deletes a folder the child still uses.
                await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            }

            // No wait for the pipes: a descendant may hold them open. The pumps stop delivering and end on their own.
            output.Detach();
            Observe(readStdout);
            Observe(readStderr);
            Observe(drain);
            throw;
        }

        if (output.SinkFailure is { } failure)
        {
            ExceptionDispatchInfo.Throw(failure);
        }

        return process.ExitCode;
    }

    // A pump, or the drain that combines them, is never awaited after a cancellation; reading its exception keeps a
    // later fault from going unobserved.
    private static void Observe(Task task) =>
        _ = task.ContinueWith(static faulted => _ = faulted.Exception, CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

    /// <summary>
    /// Hands the lines of both streams to their sinks, one at a time. A sink that throws stops the delivery, not the
    /// reading: a child that fills a pipe nobody reads would block, and the run would never end. The runner rethrows
    /// the first sink failure after the exit.
    /// </summary>
    private sealed class Output
    {
        private readonly Lock _gate = new();
        private Exception? _sinkFailure;
        private bool _detached;

        public Exception? SinkFailure
        {
            get
            {
                lock (_gate)
                {
                    return _sinkFailure;
                }
            }
        }

        /// <summary>
        /// Stops the delivery for good. After a cancellation a pump may go on reading a pipe that a descendant holds
        /// open past the runner's return. Process.Dispose leaves the streams it handed out open, so the read ends at
        /// the pipe's end of file; a read that fails after this call ends the pump quietly. No line is delivered.
        /// </summary>
        public void Detach()
        {
            lock (_gate)
            {
                _detached = true;
            }
        }

        public async Task PumpAsync(StreamReader reader, Action<string> sink)
        {
            try
            {
                while (await reader.ReadLineAsync().ConfigureAwait(false) is { } line)
                {
                    Deliver(sink, line);
                }
            }
            catch (Exception) when (IsDetached)
            {
                // The runner has returned after a cancellation, and nothing reads this result.
            }
        }

        private bool IsDetached
        {
            get
            {
                lock (_gate)
                {
                    return _detached;
                }
            }
        }

        private void Deliver(Action<string> sink, string line)
        {
            lock (_gate)
            {
                if (_detached || _sinkFailure is not null)
                {
                    return;
                }

                try
                {
                    sink(line);
                }
                catch (Exception exception)
                {
                    _sinkFailure = exception;
                }
            }
        }
    }
}

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;

namespace Kedgr.Aspire.Hosting.Tests;

/// <summary>KedgrProcess against FakeKedgr, which a mode file can make misbehave.</summary>
public sealed partial class KedgrProcessTests : IDisposable
{
    private static readonly TimeSpan Watchdog = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan ChildExitWait = TimeSpan.FromSeconds(30);

    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("kedgr-aspire-process-");
    private Process? _descendant;

    // The FakeKedgr process a test found by the pid it printed: teardown kills it, so a regression cannot leak it.
    private Process? _kedgr;

    private string[] Arguments => ["deploy", "-e", "dev", "--manifest-dir", _directory.FullName];

    private string CallPath => Path.Combine(_directory.FullName, "fake-kedgr.json");

    private string ModePath => Path.Combine(_directory.FullName, "fake-kedgr-mode");

    // Every child has exited before the folder goes: the runner waits for FakeKedgr, and teardown kills and waits for
    // any FakeKedgr process a test found by its pid. That wait is bounded: on Linux .NET polls a pid that is not its
    // child, and a killed orphan that nobody reaps (a container whose PID 1 does not reap) stays a zombie and counts as
    // running.
    public void Dispose()
    {
        var kedgrGone = KillAndWait(_kedgr);
        var descendantGone = KillAndWait(_descendant);

        try
        {
            _directory.Delete(recursive: true);
        }
        catch (Exception exception) when (!(kedgrGone && descendantGone) && exception is IOException or UnauthorizedAccessException)
        {
            // A child was killed but not seen to exit, so it may still hold the folder. Leave it rather than fail a
            // test whose result is already decided.
        }
    }

    private static bool KillAndWait(Process? process)
    {
        if (process is null)
        {
            return true;
        }

        try
        {
            try
            {
                process.Kill();
            }
            catch (InvalidOperationException) when (process.HasExited)
            {
                // It ended on its own.
            }

            return process.WaitForExit(ChildExitWait);
        }
        finally
        {
            process.Dispose();
        }
    }

    [Fact]
    public async Task Cancelling_while_kedgr_runs_kills_it_before_the_run_ends()
    {
        File.WriteAllText(ModePath, "block");
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var blocking = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var run = KedgrProcess.RunAsync(DeployStepTests.FakeKedgrPath, Arguments, line =>
        {
            if (BlockingLine().Match(line) is { Success: true } match)
            {
                _kedgr = TryGetProcess(int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture));
                if (_kedgr is null)
                {
                    blocking.TrySetException(new InvalidOperationException("FakeKedgr exited while it should block."));
                }
                else
                {
                    blocking.TrySetResult();
                }
            }
        }, _ => { }, stop.Token);

        // A failure here cancels the run, which kills the child unless the kill is what broke.
        await CompletesWithinWatchdogAsync(blocking.Task, stop.CancelAsync);
        await blocking.Task;
        Assert.False(run.IsCompleted);
        await stop.CancelAsync();

        await CompletesWithinWatchdogAsync(run, KillKedgrAsync);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        Assert.True(_kedgr!.HasExited, "kedgr still runs after the cancelled run returned.");

        Task KillKedgrAsync()
        {
            _kedgr?.Kill();
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task Kedgr_finds_its_standard_input_at_its_end()
    {
        File.WriteAllText(ModePath, "stdin");
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var lines = new ConcurrentQueue<string>();

        var run = KedgrProcess.RunAsync(DeployStepTests.FakeKedgrPath, Arguments, line =>
        {
            lines.Enqueue(line);
            if (ReadingStdinLine().Match(line) is { Success: true } match)
            {
                _kedgr = TryGetProcess(int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture));
            }
        }, _ => { }, stop.Token);

        // A child that waits for input which never ends is released by cancelling the run, and by teardown's kill.
        await CompletesWithinWatchdogAsync(run, stop.CancelAsync);
        Assert.Equal(0, await run);
        Assert.Contains("fake kedgr: stdin held 0 bytes", lines);
    }

    [Fact]
    public async Task An_already_cancelled_token_never_starts_kedgr()
    {
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            KedgrProcess.RunAsync(DeployStepTests.FakeKedgrPath, Arguments, _ => { }, _ => { }, cancelled.Token));

        Assert.False(File.Exists(CallPath));
    }

    // Deterministic where the test above is not: a start that was attempted fails at once with "Could not start".
    [Fact]
    public async Task An_already_cancelled_token_wins_over_a_missing_cli()
    {
        var missing = Path.Combine(_directory.FullName, "missing", "kedgr");
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            KedgrProcess.RunAsync(missing, Arguments, _ => { }, _ => { }, cancelled.Token));
    }

    [Fact]
    public async Task A_sink_that_throws_does_not_stall_a_child_that_fills_the_pipe()
    {
        File.WriteAllText(ModePath, "flood");
        var failure = new InvalidOperationException("the sink failed");
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);

        var run = KedgrProcess.RunAsync(DeployStepTests.FakeKedgrPath, Arguments, _ => throw failure, _ => { }, stop.Token);

        await CompletesWithinWatchdogAsync(run, stop.CancelAsync);
        Assert.Same(failure, await Assert.ThrowsAsync<InvalidOperationException>(() => run));
    }

    [Fact]
    public async Task Cancelling_while_a_descendant_holds_stdout_ends_the_run_at_once()
    {
        File.WriteAllText(ModePath, "descendant");
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var launched = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        Process? launcher = null;

        var run = KedgrProcess.RunAsync(DeployStepTests.FakeKedgrPath, Arguments, line =>
        {
            if (DescendantLine().Match(line) is not { Success: true } match)
            {
                return;
            }

            try
            {
                _descendant = Process.GetProcessById(int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture));
                launcher = TryGetProcess(int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture));
                launched.TrySetResult(0);
            }
            catch (Exception exception)
            {
                launched.TrySetException(exception);
            }
        }, _ => { }, stop.Token);

        await launched.Task.WaitAsync(Watchdog, TestContext.Current.CancellationToken);
        if (launcher is not null)
        {
            using (launcher)
            {
                await launcher.WaitForExitAsync(TestContext.Current.CancellationToken).WaitAsync(Watchdog, TestContext.Current.CancellationToken);
            }
        }

        // The launcher has exited and the descendant still writes to its stdout: the runner is draining.
        Assert.False(run.IsCompleted);
        await stop.CancelAsync();

        await CompletesWithinWatchdogAsync(run, KillDescendantAsync);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);

        Task KillDescendantAsync()
        {
            _descendant?.Kill();
            return Task.CompletedTask;
        }
    }

    /// <summary>
    /// Fails the test when <paramref name="run"/> has not ended within the watchdog. Before failing, it releases what
    /// holds the run, then waits for the run to end, so no child outlives the test.
    /// </summary>
    private static async Task CompletesWithinWatchdogAsync(Task run, Func<Task> release)
    {
        if (await Task.WhenAny(run, Task.Delay(Watchdog, TestContext.Current.CancellationToken)) == run)
        {
            return;
        }

        await release();
        await Task.WhenAny(run, Task.Delay(Watchdog, TestContext.Current.CancellationToken));
        Assert.Fail("The run did not end within the two-minute watchdog.");
    }

    private static Process? TryGetProcess(int id)
    {
        try
        {
            return Process.GetProcessById(id);
        }
        catch (ArgumentException)
        {
            return null; // It has already exited.
        }
    }

    [GeneratedRegex(@"^fake kedgr: descendant (\d+) launcher (\d+)$")]
    private static partial Regex DescendantLine();

    [GeneratedRegex(@"^fake kedgr: blocking (\d+)$")]
    private static partial Regex BlockingLine();

    [GeneratedRegex(@"^fake kedgr: reading stdin (\d+)$")]
    private static partial Regex ReadingStdinLine();
}

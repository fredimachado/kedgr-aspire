using System.Diagnostics;

namespace Kedgr.Aspire.Hosting.Tests;

internal static class KedgrCli
{
    public const string Release = "v2.0.0";

    private static readonly Lazy<string> Version = new(() =>
    {
        var version = RunAsync("version").GetAwaiter().GetResult();
        Assert.StartsWith($"kedgr {Release} ", version, StringComparison.Ordinal);
        return version;
    });

    public static void AssertValid(string manifestDirectory, string environment = "dev")
    {
        _ = Version.Value;
        var output = RunAsync("config", "validate", "-e", environment, "--manifest-dir", Path.GetFullPath(manifestDirectory))
            .GetAwaiter().GetResult();
        Assert.Equal("manifest valid", output.TrimEnd('\r', '\n'));
    }

    private static async Task<string> RunAsync(params string[] arguments)
    {
        var root = Directory.CreateTempSubdirectory("kedgr-aspire-");
        try
        {
            var startInfo = new ProcessStartInfo("kedgr")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                WorkingDirectory = root.FullName
            };
            foreach (var argument in arguments)
            {
                startInfo.ArgumentList.Add(argument);
            }

            startInfo.Environment["KEDGR_CONFIG"] = Path.Combine(root.FullName, "no-config.json");
            startInfo.Environment["KEDGR_TOKEN_STORE"] = "none";
            startInfo.Environment.Remove("KEDGR_ENV");

            using var process = Process.Start(startInfo) ?? throw new InvalidOperationException("Could not start kedgr.");
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            using var watchdog = new CancellationTokenSource(TimeSpan.FromMinutes(2));

            try
            {
                await Task.WhenAll(process.WaitForExitAsync(), stdout, stderr).WaitAsync(watchdog.Token);
            }
            catch (OperationCanceledException) when (watchdog.IsCancellationRequested)
            {
                try
                {
                    if (!process.HasExited)
                    {
                        process.Kill(entireProcessTree: true);
                    }
                }
                catch (InvalidOperationException) when (process.HasExited)
                {
                    // The process exited between HasExited and Kill.
                }
                await process.WaitForExitAsync();
                Assert.Fail($"kedgr {string.Join(' ', arguments)} exceeded the two-minute watchdog.");
            }

            var output = await stdout;
            var error = await stderr;
            Assert.True(process.ExitCode == 0, $"kedgr exited with code {process.ExitCode}.\n{output}\n{error}");
            Assert.Empty(error);
            return output;
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }
}

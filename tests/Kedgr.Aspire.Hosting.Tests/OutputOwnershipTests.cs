using System.Diagnostics;
using System.Security.Cryptography;
using Aspire.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace Kedgr.Aspire.Hosting.Tests;

/// <summary>
/// A publish writes, replaces and removes only the files it generated: those whose first line is the marker.
/// </summary>
public sealed class OutputOwnershipTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("kedgr-aspire-");

    private string Output => Path.Combine(_root.FullName, "output");

    public void Dispose() => _root.Delete(recursive: true);

    // ---- Stale Compose files ----------------------------------------------------------------------------------

    [Fact]
    public async Task A_compose_file_of_a_removed_app_is_removed()
    {
        await PublishAsync(CacheAndDb);
        Assert.True(File.Exists(InCompose("cache.yml")));

        await PublishAsync(DbOnly);

        Assert.Equal(await ExpectedAsync(DbOnly), Snapshot(Output));
        KedgrCli.AssertValid(Output);
    }

    [Fact]
    public async Task A_hand_written_compose_file_is_kept()
    {
        await PublishAsync(CacheAndDb);
        File.WriteAllText(InCompose("notes.yml"), "services: {}\n");
        var before = Snapshot(Output)["compose/notes.yml"];

        await PublishAsync(DbOnly);

        Assert.Equal(before, Snapshot(Output)["compose/notes.yml"]);
    }

    [Fact]
    public async Task A_file_with_the_marker_on_line_2_is_kept()
    {
        await PublishAsync(CacheAndDb);
        File.WriteAllText(InCompose("old.yml"), "# Copied from an old publish.\n" + Marked("services: {}\n"));
        var before = Snapshot(Output)["compose/old.yml"];

        await PublishAsync(DbOnly);

        Assert.Equal(before, Snapshot(Output)["compose/old.yml"]);
    }

    [Fact]
    public async Task Files_outside_compose_yml_are_untouched()
    {
        await PublishAsync(CacheAndDb);
        string[] outside = ["kedgr.dev.yml", "notes.txt", "compose/sub/x.yml", "compose/x.yaml", "compose/old.YML"];
        foreach (var file in outside)
        {
            var path = Path.Combine(Output, file);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, Marked("services: {}\n"));
        }
        var before = Snapshot(Output).Where(entry => outside.Contains(entry.Key)).ToList();

        await PublishAsync(DbOnly);

        Assert.Equal(before, Snapshot(Output).Where(entry => outside.Contains(entry.Key)).ToList());
    }

    [Fact]
    public async Task A_current_apps_file_in_another_case_is_kept()
    {
        Directory.CreateDirectory(Path.Combine(Output, KedgrPublisher.ComposeDirectory));
        File.WriteAllText(InCompose("CACHE.yml"), Marked("services: {}\n"));

        await PublishAsync(CacheAndDb);

        // On a case-sensitive file system CACHE.yml and cache.yml are two files, and both stay.
        Assert.True(File.Exists(InCompose("CACHE.yml")));
        Assert.True(File.Exists(InCompose("cache.yml")));
    }

    [Fact]
    public async Task A_link_named_like_a_stale_file_is_kept()
    {
        await PublishAsync(CacheAndDb);
        var target = Path.Combine(_root.CreateSubdirectory("outside").FullName, "old.yml");
        File.WriteAllText(target, Marked("services: {}\n"));
        var link = InCompose("old.yml");
        CreateLink(() => File.CreateSymbolicLink(link, target));

        await PublishAsync(DbOnly);

        Assert.Equal(target, new FileInfo(link).LinkTarget);
        Assert.Equal(Marked("services: {}\n"), File.ReadAllText(target));
    }

    [Fact]
    public async Task A_fifo_named_like_a_stale_file_is_kept()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "The test makes a FIFO with mkfifo, which only the Linux run has.");
        await PublishAsync(CacheAndDb);
        var fifo = InCompose("old.yml");
        await MakeFifoAsync(fifo);

        await PublishWithWatchdogAsync(DbOnly, fifo);

        Assert.True(File.Exists(fifo));
        Assert.False(File.Exists(InCompose("cache.yml")));
    }

    // ---- Refusals -----------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_hand_written_manifest_is_not_overwritten()
    {
        await PublishAsync(CacheAndDb);
        var manifest = Path.Combine(Output, KedgrPublisher.ManifestFileName);
        File.WriteAllText(manifest, "project: mine\napps: {}\n");
        var before = Snapshot(Output);

        var failure = await Assert.ThrowsAsync<DistributedApplicationException>(() => PublishAsync(DbOnly));

        Assert.Equal(
            $"{manifest} exists and was not written by Kedgr.Aspire.Hosting: move it away or delete it, then publish again.",
            failure.Message);
        Assert.Equal(before, Snapshot(Output));
    }

    [Fact]
    public async Task A_hand_written_compose_file_of_a_current_app_is_not_overwritten()
    {
        await PublishAsync(CacheAndDb);
        File.WriteAllText(InCompose("db.yml"), "services:\n  db:\n    image: postgres:17-alpine\n");
        var before = Snapshot(Output);

        var failure = await Assert.ThrowsAsync<DistributedApplicationException>(() => PublishAsync(DbOnly));

        Assert.Equal(
            $"{InCompose("db.yml")} exists and was not written by Kedgr.Aspire.Hosting: move it away or delete it, then publish again.",
            failure.Message);
        Assert.Equal(before, Snapshot(Output));
    }

    [Fact]
    public async Task A_linked_compose_folder_is_refused()
    {
        var other = _root.CreateSubdirectory("other");
        File.WriteAllText(Path.Combine(other.FullName, "old.yml"), Marked("services: {}\n"));
        File.WriteAllText(Path.Combine(other.FullName, "cache.yml"), Marked("services: {}\n"));
        var otherBefore = Snapshot(other.FullName);
        Directory.CreateDirectory(Output);
        var compose = Path.Combine(Output, KedgrPublisher.ComposeDirectory);
        CreateLink(() => Directory.CreateSymbolicLink(compose, other.FullName));

        var failure = await Assert.ThrowsAsync<DistributedApplicationException>(() => PublishAsync(CacheAndDb));

        Assert.Equal(
            $"{compose} is a link: Kedgr.Aspire.Hosting writes and removes Compose files only in a real folder, not through a link.",
            failure.Message);
        Assert.Equal(otherBefore, Snapshot(other.FullName));
        Assert.False(File.Exists(Path.Combine(Output, KedgrPublisher.ManifestFileName)));
    }

    [Fact]
    public async Task A_folder_at_a_target_path_is_refused_before_any_write()
    {
        // bus.yml comes before cache.yml, so a refusal that came only at cache.yml's write would follow a write.
        var folder = Directory.CreateDirectory(InCompose("cache.yml"));
        File.WriteAllText(Path.Combine(folder.FullName, "keep.txt"), "kept\n");
        var before = Snapshot(Output);

        var failure = await Assert.ThrowsAsync<DistributedApplicationException>(() => PublishAsync(BusAndCache));

        Assert.Equal($"{folder.FullName} exists and is not a regular file: move it away, then publish again.", failure.Message);
        Assert.Equal(before, Snapshot(Output));
    }

    [Fact]
    public async Task A_file_at_the_compose_path_is_refused()
    {
        Directory.CreateDirectory(Output);
        var compose = Path.Combine(Output, KedgrPublisher.ComposeDirectory);
        File.WriteAllText(compose, "not a folder\n");
        var before = Snapshot(Output);

        var failure = await Assert.ThrowsAsync<DistributedApplicationException>(() => PublishAsync(CacheAndDb));

        Assert.Equal($"{compose} exists and is not a folder: move it away, then publish again.", failure.Message);
        Assert.Equal(before, Snapshot(Output));
    }

    [Fact]
    public async Task A_fifo_at_a_target_path_is_refused()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "The test makes a FIFO with mkfifo, which only the Linux run has.");
        Directory.CreateDirectory(Path.Combine(Output, KedgrPublisher.ComposeDirectory));
        var fifo = InCompose("cache.yml");
        await MakeFifoAsync(fifo);

        var failure = await Assert.ThrowsAsync<DistributedApplicationException>(() => PublishWithWatchdogAsync(CacheAndDb, fifo));

        Assert.Equal(
            $"{fifo} exists and was not written by Kedgr.Aspire.Hosting: move it away or delete it, then publish again.",
            failure.Message);
        Assert.True(File.Exists(fifo));
        Assert.False(File.Exists(Path.Combine(Output, KedgrPublisher.ManifestFileName)));
    }

    // ---- Writes ---------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_failed_write_leaves_the_previous_file_intact()
    {
        await PublishAsync(DbOnly);
        var manifest = Path.Combine(Output, KedgrPublisher.ManifestFileName);
        var before = File.ReadAllBytes(manifest);

        // Aspire reports a step failure that is not a DistributedApplicationException wrapped in one that names the step.
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => PublishAsync(CacheAndDb, new FailingOutputWriter()));

        Assert.Equal(FailingOutputWriter.Failure, Assert.IsType<IOException>(failure.InnerException).Message);
        Assert.Equal(before, File.ReadAllBytes(manifest));
        Assert.DoesNotContain(Snapshot(Output).Keys, file => file.EndsWith(".tmp", StringComparison.Ordinal));

        await PublishAsync(CacheAndDb);

        Assert.Equal(await ExpectedAsync(CacheAndDb), Snapshot(Output));
    }

    [Fact]
    public async Task No_temporary_file_is_left_after_a_publish()
    {
        await PublishAsync(CacheAndDb);

        Assert.Equal<string>(["compose/cache.yml", "compose/db.yml", "kedgr.yml"], Snapshot(Output).Keys);
    }

    [Fact]
    public async Task Publishing_twice_changes_nothing()
    {
        await PublishAsync(CacheAndDb);
        var first = Snapshot(Output);
        Assert.Equal<string>(["compose/cache.yml", "compose/db.yml", "kedgr.yml"], first.Keys);

        await PublishAsync(CacheAndDb);

        Assert.Equal(first, Snapshot(Output));
    }

    [Fact]
    public async Task A_replaced_file_keeps_its_mode()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Skip("Windows files have no Unix mode.");
            return; // Assert.Skip throws, but the platform analyzer needs the return to see the guard.
        }

        await PublishAsync(DbOnly);
        var manifest = Path.Combine(Output, KedgrPublisher.ManifestFileName);
        const UnixFileMode ownerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        File.SetUnixFileMode(manifest, ownerOnly);

        await PublishAsync(CacheAndDb);

        Assert.Equal(ownerOnly, File.GetUnixFileMode(manifest));
        Assert.Equal((await ExpectedAsync(CacheAndDb))[KedgrPublisher.ManifestFileName], Snapshot(Output)[KedgrPublisher.ManifestFileName]);
    }

    // ---- Fixture --------------------------------------------------------------------------------------------------

    private static void CacheAndDb(IDistributedApplicationBuilder builder)
    {
        builder.AddContainer("cache", "redis", "7-alpine");
        DbOnly(builder);
    }

    private static void DbOnly(IDistributedApplicationBuilder builder) =>
        builder.AddContainer("db", "postgres", "17-alpine").WithVolume("db-data", "/var/lib/postgresql/data");

    private static void BusAndCache(IDistributedApplicationBuilder builder)
    {
        builder.AddContainer("bus", "rabbitmq", "4-alpine");
        builder.AddContainer("cache", "redis", "7-alpine");
    }

    private static string Marked(string body) => KedgrPublisher.GeneratedMarker + "\n" + body;

    private string InCompose(string name) => Path.Combine(Output, KedgrPublisher.ComposeDirectory, name);

    private static void CreateLink(Action create)
    {
        try
        {
            create();
        }
        catch (Exception refused) when (refused is IOException or UnauthorizedAccessException)
        {
            Assert.Skip($"This OS refused to create a symbolic link: {refused.Message}");
        }
    }

    private static async Task MakeFifoAsync(string path)
    {
        var startInfo = new ProcessStartInfo("mkfifo") { UseShellExecute = false, RedirectStandardError = true };
        startInfo.ArgumentList.Add(path);
        using var process = Process.Start(startInfo) ?? throw new InvalidOperationException("Could not start mkfifo.");
        var stderr = process.StandardError.ReadToEndAsync();
        using var watchdog = new CancellationTokenSource(TimeSpan.FromMinutes(2));

        try
        {
            await Task.WhenAll(process.WaitForExitAsync(), stderr).WaitAsync(watchdog.Token);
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
            Assert.Fail("mkfifo exceeded the two-minute watchdog.");
        }

        Assert.True(process.ExitCode == 0, $"mkfifo exited with code {process.ExitCode}.\n{await stderr}");
    }

    /// <summary>
    /// Publishes, failing after two minutes instead of hanging the package: opening a FIFO for reading blocks until
    /// a writer opens it.
    /// </summary>
    private async Task PublishWithWatchdogAsync(Action<IDistributedApplicationBuilder> appModel, string fifo)
    {
        var publish = PublishAsync(appModel);
        try
        {
            await publish.WaitAsync(TimeSpan.FromMinutes(2), TestContext.Current.CancellationToken);
        }
        catch (TimeoutException)
        {
            // Opening the FIFO for writing releases a publish blocked opening it for reading. If the publish is stuck
            // anywhere else, this open blocks too, so it runs apart from the test.
            _ = Task.Run(() => new FileStream(fifo, FileMode.Open, FileAccess.Write).Dispose());
            await Task.WhenAny(publish, Task.Delay(TimeSpan.FromMinutes(2), TestContext.Current.CancellationToken));
            Assert.Fail($"The publish did not finish within two minutes: it blocked on {fifo}.");
        }
    }

    private Task PublishAsync(Action<IDistributedApplicationBuilder> appModel, IOutputFileWriter? writer = null) =>
        PublishAsync(Output, appModel, writer);

    private static async Task PublishAsync(
        string output,
        Action<IDistributedApplicationBuilder> appModel,
        IOutputFileWriter? writer = null)
    {
        using var model = TestAppModel.Create(outputDirectory: output);
        model.Builder.AddKedgrProject("shop");
        appModel(model.Builder);
        if (writer is not null)
        {
            model.Builder.Services.AddSingleton<IOutputFileWriter>(writer);
        }

        await model.RunAsync();
    }

    /// <summary>What publishing the app model into an empty folder writes.</summary>
    private async Task<SortedDictionary<string, string>> ExpectedAsync(Action<IDistributedApplicationBuilder> appModel)
    {
        var output = Path.Combine(_root.FullName, "expected-" + Guid.NewGuid().ToString("N"));
        await PublishAsync(output, appModel);
        return Snapshot(output);
    }

    /// <summary>Every file under root, by relative path, with the SHA-256 of its bytes. A link is recorded by its target, not followed.</summary>
    private static SortedDictionary<string, string> Snapshot(string root)
    {
        var files = new SortedDictionary<string, string>(StringComparer.Ordinal);
        Walk(new DirectoryInfo(root));
        return files;

        void Walk(DirectoryInfo directory)
        {
            foreach (var entry in directory.EnumerateFileSystemInfos())
            {
                var relative = Path.GetRelativePath(root, entry.FullName).Replace(Path.DirectorySeparatorChar, '/');
                if (entry.LinkTarget is { } target)
                {
                    files[relative] = "link to " + target;
                }
                else if (entry is DirectoryInfo subdirectory)
                {
                    Walk(subdirectory);
                }
                else
                {
                    files[relative] = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(entry.FullName)));
                }
            }
        }
    }
}

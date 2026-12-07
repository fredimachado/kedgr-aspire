using System.Security.Cryptography;
using Aspire.Hosting;

#pragma warning disable ASPIREPIPELINES005 // Tests opt into the experimental output diffing API.

namespace Kedgr.Aspire.Hosting.Tests;

/// <summary>
/// Aspire's publish-and-diff step fails when the committed output no longer matches the app model.
/// These tests pin that behavior with the Kedgr publisher (FileSystem mode: the temp folder is not a Git work tree).
/// </summary>
public sealed class DriftCheckTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("kedgr-aspire-");

    private string Output => Path.Combine(_root.FullName, "output");

    public void Dispose() => _root.Delete(recursive: true);

    [Fact]
    public async Task Publishing_the_same_model_twice_writes_the_same_bytes()
    {
        await PublishAsync(CacheAndDb);
        var first = Snapshot(Output);

        await PublishAsync(CacheAndDb);

        Assert.Equal(first, Snapshot(Output));
    }

    [Fact]
    public async Task The_drift_check_passes_when_the_output_matches_the_model()
    {
        await PublishAsync(CacheAndDb);

        await DiffAsync(CacheAndDb);
    }

    [Fact]
    public async Task The_drift_check_names_kedgr_yml_when_the_model_changed()
    {
        await PublishAsync(CacheAndDb);

        var failure = await Assert.ThrowsAsync<DistributedApplicationException>(() =>
            DiffAsync(builder =>
            {
                builder.AddContainer("cache", "redis", "7-alpine")
                    .WithEnvironment("EXTRA", "1");
                DbOnly(builder);
            }));

        // Captured from a real failing run of this test (FileSystem mode). Paths are listed in ordinal order.
        Assert.Equal(
            "Pipeline output changed:" + Environment.NewLine +
            "  Changed: " + Path.Combine("compose", "cache.yml") + Environment.NewLine +
            "  Changed: kedgr.yml",
            failure.Message);
    }

    [Fact]
    public async Task The_drift_check_names_a_removed_compose_file()
    {
        await PublishAsync(CacheAndDb);

        var failure = await Assert.ThrowsAsync<DistributedApplicationException>(() => DiffAsync(DbOnly));

        // Captured from a real failing run of this test (FileSystem mode, Windows path separators).
        Assert.Equal(
            "Pipeline output changed:" + Environment.NewLine +
            "  Removed: " + Path.Combine("compose", "cache.yml") + Environment.NewLine +
            "  Changed: kedgr.yml",
            failure.Message);
    }

    // ---- Fixture --------------------------------------------------------------------------------------------------

    private static void CacheAndDb(IDistributedApplicationBuilder builder)
    {
        builder.AddContainer("cache", "redis", "7-alpine");
        DbOnly(builder);
    }

    private static void DbOnly(IDistributedApplicationBuilder builder) =>
        builder.AddContainer("db", "postgres", "17-alpine");

    private Task PublishAsync(Action<IDistributedApplicationBuilder> appModel) =>
        RunAsync("publish", appModel, withOutputDiffing: false);

    private Task DiffAsync(Action<IDistributedApplicationBuilder> appModel) =>
        RunAsync("publish-and-diff", appModel, withOutputDiffing: true);

    private async Task RunAsync(string step, Action<IDistributedApplicationBuilder> appModel, bool withOutputDiffing)
    {
        using var model = TestAppModel.Create(step, Output);
        if (withOutputDiffing)
        {
            model.Builder.Configuration["Pipeline:OutputDiff:Mode"] = "FileSystem";
            model.Builder.WithOutputDiffing();
        }

        model.Builder.AddKedgrProject("shop");
        appModel(model.Builder);
        await model.RunAsync();
    }

    /// <summary>Every file under root, by relative path, with the SHA-256 of its bytes.</summary>
    private static SortedDictionary<string, string> Snapshot(string root)
    {
        var files = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var path in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(root, path).Replace(Path.DirectorySeparatorChar, '/');
            files[relative] = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
        }

        return files;
    }
}

#pragma warning restore ASPIREPIPELINES005

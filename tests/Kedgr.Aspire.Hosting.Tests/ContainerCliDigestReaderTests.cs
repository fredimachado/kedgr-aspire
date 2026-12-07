using System.Text.Json;
using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;

namespace Kedgr.Aspire.Hosting.Tests;

/// <summary>
/// The real digest reader against a fake docker: a copy of FakeKedgr in a folder of this test's own, which records
/// its arguments to fake-cli.json and prints fake-cli-stdout, or exits with the code in fake-cli-exit.
/// </summary>
public sealed class ContainerCliDigestReaderTests : IDisposable
{
    private const string Registry = "127.0.0.1:15098/gds/web";
    private const string Digest = "sha256:0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
    private const string LocalDigest = "sha256:abcdef0123456789abcdef0123456789abcdef0123456789abcdef0123456789";

    private readonly string _directory = Directory.CreateTempSubdirectory("kedgr-aspire-docker-").FullName;
    private readonly string _docker;

    public ContainerCliDigestReaderTests()
    {
        var name = Path.GetFileName(DeployStepTests.FakeKedgrPath);
        foreach (var file in new[] { name, "FakeKedgr.dll", "FakeKedgr.runtimeconfig.json", "FakeKedgr.deps.json" })
        {
            File.Copy(Path.Combine(AppContext.BaseDirectory, file), Path.Combine(_directory, file));
        }
        _docker = Path.Combine(_directory, name);
    }

    // Each read waits for the fake to exit, so nothing holds the folder.
    public void Dispose() => Directory.Delete(_directory, recursive: true);

    [Fact]
    public async Task The_reader_inspects_the_full_reference_with_its_tag()
    {
        File.WriteAllText(Path.Combine(_directory, "fake-cli-stdout"), $"[\"{Registry}@{Digest}\"]\n");

        await ReadAsync(new ImageReference(Registry, "aspire-deploy-1"));

        Assert.Equal(["image", "inspect", "--format", "{{json .RepoDigests}}", $"{Registry}:aspire-deploy-1"],
            JsonSerializer.Deserialize<string[]>(File.ReadAllText(Path.Combine(_directory, "fake-cli.json"))) ?? []);
    }

    // Docker Desktop lists the local name first when the image was built under it.
    [Fact]
    public async Task The_reader_returns_the_digest_of_the_pushed_repository()
    {
        File.WriteAllText(Path.Combine(_directory, "fake-cli-stdout"), $"[\"web@{LocalDigest}\",\"{Registry}@{Digest}\"]\n");

        var digest = await ReadAsync(new ImageReference(Registry, "latest"));

        Assert.Equal(Digest, digest.Value);
    }

    [Fact]
    public async Task A_failing_inspect_names_the_resource_and_the_exit_code()
    {
        File.WriteAllText(Path.Combine(_directory, "fake-cli-exit"), "3");
        File.WriteAllText(Path.Combine(_directory, "fake-cli-stdout"), $"[\"{Registry}@{Digest}\"]\n");

        var failure = await Assert.ThrowsAsync<DistributedApplicationException>(() => ReadAsync(new ImageReference(Registry, "latest")));

        Assert.Equal("Could not read the pushed digest of web: docker image inspect exited with code 3.", failure.Message);
    }

    private Task<ImageDigest> ReadAsync(ImageReference image)
    {
        var paths = new Dictionary<string, string> { ["docker"] = _docker };
        var reader = new ContainerCliDigestReader(new FakeContainerRuntime(), cli => paths[cli]);
        return reader.ReadAsync(new ContainerResource("web"), image, TestContext.Current.CancellationToken);
    }
}

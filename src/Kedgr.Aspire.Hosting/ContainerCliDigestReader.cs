using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Publishing;

namespace Kedgr.Aspire.Hosting;

/// <summary>Reads a pushed image's digest from the RepoDigests the container runtime recorded for it.</summary>
/// <remarks>
/// RepoDigests holds the digest of the local image, which is the pushed digest for an image Aspire built in this run.
/// For a pulled multi-platform image whose content is only partly local, docker push sends a new single-platform
/// manifest and RepoDigests keeps the old index digest: kedgr then fails to pull it, never deploying another image.
/// </remarks>
internal sealed class ContainerCliDigestReader : IImageDigestReader
{
    private readonly IContainerRuntimeResolver _runtimes;
    private readonly Func<string, string> _cliPath;

    /// <summary>Starts docker or podman from PATH.</summary>
    public ContainerCliDigestReader(IContainerRuntimeResolver runtimes)
        : this(runtimes, cli => cli)
    {
    }

    /// <summary>Starts the path <paramref name="cliPath"/> gives for the CLI name, so a test can run a fake CLI.</summary>
    internal ContainerCliDigestReader(IContainerRuntimeResolver runtimes, Func<string, string> cliPath)
    {
        _runtimes = runtimes;
        _cliPath = cliPath;
    }

    public async Task<ImageDigest> ReadAsync(IResource resource, ImageReference image, CancellationToken cancellationToken)
    {
        var runtime = await _runtimes.ResolveAsync(cancellationToken).ConfigureAwait(false);
        // The names Aspire's Docker and Podman runtimes report.
        var cli = runtime.Name switch
        {
            "Docker" => "docker",
            "Podman" => "podman",
            _ => throw new DistributedApplicationException(
                $"Kedgr reads the digest of a pushed image with docker or podman, and Aspire uses {runtime.Name}."),
        };

        var (code, stdout) = await KedgrProcess.RunForOutputAsync(_cliPath(cli),
            ["image", "inspect", "--format", "{{json .RepoDigests}}", image.Full],
            $"Could not read the pushed digest of {resource.Name}: could not start {cli}.", cancellationToken).ConfigureAwait(false);
        if (code != 0)
        {
            throw new DistributedApplicationException(
                $"Could not read the pushed digest of {resource.Name}: {cli} image inspect exited with code {code}.");
        }

        return KedgrDeploy.SelectRepoDigest(stdout, image.Repository, resource.Name);
    }
}

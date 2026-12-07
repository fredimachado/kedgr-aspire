using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Publishing;

namespace Kedgr.Aspire.Hosting.Tests;

/// <summary>
/// A container runtime that is running and refuses everything else, so a test that reaches Docker fails.
/// check-container-runtime resolves the runtime and asks whether it is running before any build step.
/// </summary>
internal sealed class FakeContainerRuntime(string name = "Docker") : IContainerRuntimeResolver, IContainerRuntime
{
    /// <summary>The members a test called that would have reached the container runtime.</summary>
    public ConcurrentQueue<string> Refused { get; } = new();

    public string Name => name;

    public Task<IContainerRuntime> ResolveAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IContainerRuntime>(this);

    public Task<bool> CheckIfRunningAsync(CancellationToken cancellationToken) => Task.FromResult(true);

    public Task BuildImageAsync(string contextPath, string dockerfilePath, ContainerImageBuildOptions? options,
        Dictionary<string, string?> buildArguments, Dictionary<string, BuildImageSecretValue> buildSecrets, string? stage,
        CancellationToken cancellationToken) => throw Refuse();

    public Task TagImageAsync(string localImageName, string targetImageName, CancellationToken cancellationToken) => throw Refuse();

    public Task RemoveImageAsync(string imageName, CancellationToken cancellationToken) => throw Refuse();

    public Task PushImageAsync(IResource resource, CancellationToken cancellationToken) => throw Refuse();

    public Task LoginToRegistryAsync(string registryServer, string username, string password, CancellationToken cancellationToken) =>
        throw Refuse();

    public Task ComposeUpAsync(ComposeOperationContext context, CancellationToken cancellationToken) => throw Refuse();

    public Task ComposeDownAsync(ComposeOperationContext context, CancellationToken cancellationToken) => throw Refuse();

    public Task<IReadOnlyList<ComposeServiceInfo>?> ComposeListServicesAsync(ComposeOperationContext context,
        CancellationToken cancellationToken) => throw Refuse();

    public Task<ContainerImageConfigInspectionResult> InspectImageConfigAsync(string imageName, CancellationToken cancellationToken) =>
        throw Refuse();

    public Task<ContainerImageManifestInspectionResult> InspectImageManifestAsync(string imageName, CancellationToken cancellationToken) =>
        throw Refuse();

    private NotSupportedException Refuse([CallerMemberName] string member = "")
    {
        Refused.Enqueue(member);
        return new NotSupportedException($"The test reached the container runtime: {member}.");
    }
}

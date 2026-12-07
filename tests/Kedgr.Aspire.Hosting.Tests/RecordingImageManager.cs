using System.Collections.Concurrent;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Publishing;

namespace Kedgr.Aspire.Hosting.Tests;

/// <summary>Records the builds and pushes Aspire asks for, and builds or pushes nothing.</summary>
internal sealed class RecordingImageManager : IResourceContainerImageManager
{
    public ConcurrentQueue<string> Builds { get; } = new();

    /// <summary>Each pushed resource with the remote image Aspire pushes it to.</summary>
    public ConcurrentQueue<(string Resource, string Image)> Pushes { get; } = new();

    public Task BuildImageAsync(IResource resource, CancellationToken cancellationToken = default)
    {
        Builds.Enqueue(resource.Name);
        return Task.CompletedTask;
    }

    public Task BuildImagesAsync(IEnumerable<IResource> resources, CancellationToken cancellationToken = default)
    {
        foreach (var resource in resources)
        {
            Builds.Enqueue(resource.Name);
        }
        return Task.CompletedTask;
    }

    public async Task PushImageAsync(IResource resource, CancellationToken cancellationToken)
    {
        // The same value Aspire's push step reports as the pushed reference (PipelineStepHelpers).
        IValueProvider reference = new ContainerImageReference(resource);
        var image = await reference.GetValueAsync(cancellationToken)
            ?? throw new InvalidOperationException($"Aspire gave {resource.Name} no remote image.");
        Pushes.Enqueue((resource.Name, image));
    }
}

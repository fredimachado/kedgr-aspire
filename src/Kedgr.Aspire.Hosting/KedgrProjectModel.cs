using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Pipelines;
using Microsoft.Extensions.DependencyInjection;

namespace Kedgr.Aspire.Hosting;

internal static class KedgrProjectModel
{
    /// <summary>The compute resources bound to this project or to no compute environment.</summary>
    public static IEnumerable<IResource> Members(this KedgrProjectResource project, DistributedApplicationModel model)
    {
        foreach (var resource in model.GetComputeResources())
        {
            var target = resource.GetComputeEnvironment();
            if (target is null || ReferenceEquals(target, project))
            {
                yield return resource;
            }
        }
    }

    /// <summary>The folder publish writes <c>kedgr.yml</c> to and deploy reads it from.</summary>
    public static string ManifestDirectory(this KedgrProjectResource project, PipelineStepContext context)
    {
        var output = context.Services.GetRequiredService<IPipelineOutputService>();
        return context.Model.Resources.OfType<IComputeEnvironmentResource>().Count() > 1
            ? output.GetOutputDirectory(project)
            : output.GetOutputDirectory();
    }

    /// <summary>The repository and tag Aspire pushes the resource's image to.</summary>
    public static async Task<ImageReference> RemoteImageAsync(
        IResource resource, DistributedApplicationExecutionContext executionContext, CancellationToken cancellationToken)
    {
        string? full;
        try
        {
            IValueProvider reference = new ContainerImageReference(resource);
            full = await reference.GetValueAsync(new ValueProviderContext { ExecutionContext = executionContext }, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (InvalidOperationException ex)
        {
            throw new DistributedApplicationException(
                $"Kedgr pulls the image of {resource.Name} from a registry, and the app model names none: add one with AddContainerRegistry.", ex);
        }

        if (string.IsNullOrEmpty(full) || !full.Contains('/', StringComparison.Ordinal))
        {
            throw new DistributedApplicationException(
                $"Kedgr pulls the image of {resource.Name} from a registry, and the app model names none: add one with AddContainerRegistry.");
        }

        var at = full.IndexOf('@', StringComparison.Ordinal);
        if (at >= 0)
        {
            full = full[..at];
        }

        var colon = full.LastIndexOf(':');
        return colon > full.LastIndexOf('/')
            ? new ImageReference(full[..colon], full[(colon + 1)..])
            : new ImageReference(full, null);
    }
}

/// <summary>A remote image reference without its digest.</summary>
/// <param name="Repository">The registry and image repository.</param>
/// <param name="Tag">The image tag, if present.</param>
internal sealed record ImageReference(string Repository, string? Tag)
{
    /// <summary>The repository with its tag when one is present.</summary>
    public string Full => Tag is null ? Repository : $"{Repository}:{Tag}";
}

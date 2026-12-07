using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Pipelines;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Kedgr.Aspire.Hosting;

/// <summary>Reads the digest a push gave an image.</summary>
internal interface IImageDigestReader
{
    Task<ImageDigest> ReadAsync(IResource resource, ImageReference image, CancellationToken cancellationToken);
}

/// <summary>
/// Runs <c>kedgr deploy</c> on the manifest the publish step wrote, with the pushed digest of each image app the
/// manifest still has.
/// </summary>
/// <remarks>
/// The step graph guarantees the order: publish has written the manifest and every image app's push has finished.
/// Every check that can refuse runs before the first digest is read, and every digest is read before kedgr runs.
/// </remarks>
internal sealed class KedgrDeployer(KedgrProjectResource project, PipelineStepContext context)
{
    public async Task DeployAsync()
    {
        var target = project.Deployment ?? throw new DistributedApplicationException(
            $"aspire deploy needs the Kedgr environment of project {project.Name}: call WithDeployment(\"<environment>\") on AddKedgrProject(\"{project.Name}\").");
        var published = project.PublishedManifest
            ?? throw new InvalidOperationException("The deploy step ran before the publish step of the same project.");
        var directory = project.ManifestDirectory(context);
        var overlay = KedgrDeploy.OverlayFileName(target.Environment);
        if (!File.Exists(Path.Combine(directory, overlay)))
        {
            throw new DistributedApplicationException(
                $"Kedgr deploys {directory} with its overlay {overlay}, and the folder has none. Run aspire deploy with -o set to the folder that holds kedgr.yml and its overlays.");
        }

        var built = new List<(string, IResource, ImageReference)>();
        foreach (var resource in project.Members(context.Model).Where(KedgrNaming.IsImageApp))
        {
            built.Add((KedgrNaming.AppName(resource), resource,
                await KedgrProjectModel.RemoteImageAsync(resource, context.ExecutionContext, context.CancellationToken)
                    .ConfigureAwait(false)));
        }
        var planned = KedgrDeploy.Reconcile(published, built);

        var reader = context.Services.GetRequiredService<IImageDigestReader>();
        var versions = new List<(string, ImageDigest)>();
        foreach (var version in planned)
        {
            versions.Add((version.App,
                await reader.ReadAsync(version.Resource, version.Image, context.CancellationToken).ConfigureAwait(false)));
        }

        var code = await KedgrProcess.RunAsync(target.CliPath, KedgrDeploy.Arguments(directory, target.Environment, versions),
            line => context.ReportingStep.Log(LogLevel.Information, line),
            line => context.ReportingStep.Log(LogLevel.Warning, line),
            context.CancellationToken).ConfigureAwait(false);
        if (code != 0)
        {
            throw new DistributedApplicationException($"kedgr deploy exited with code {code}.");
        }

        context.Summary.Add("Kedgr deploy", $"{project.Name} to {target.Environment}");
    }
}

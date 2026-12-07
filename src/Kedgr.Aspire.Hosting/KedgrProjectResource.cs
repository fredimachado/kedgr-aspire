using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Pipelines;

namespace Kedgr.Aspire.Hosting;

/// <summary>
/// A Kedgr project: the compute environment that publishes an Aspire app model as a Kedgr manifest.
/// </summary>
/// <remarks>
/// One Aspire compute environment maps to one Kedgr project, which is one manifest (<c>kedgr.yml</c>).
/// Kedgr's environments (prod, dev, ...) are overlays of that manifest, written by hand next to it.
/// The resource name is the Kedgr project name.
/// </remarks>
public sealed class KedgrProjectResource : Resource, IComputeEnvironmentResource
{
    internal const string DeployTag = "kedgr-deploy";

    /// <summary>
    /// Creates a Kedgr project with a publish step that writes its manifest, a deploy step that runs
    /// <c>kedgr deploy</c> on it, and a destroy step that runs <c>kedgr destroy</c> on its environment.
    /// </summary>
    /// <param name="name">The Kedgr project name: lowercase letters, digits, '-' and '_'.</param>
    public KedgrProjectResource(string name) : base(name)
    {
        Annotations.Add(new PipelineStepAnnotation(_ =>
        {
            var publish = new PipelineStep
            {
                Name = $"publish-{Name}",
                Description = $"Writes the Kedgr manifest of project {Name}.",
                Action = ctx => new KedgrPublisher(this, ctx).PublishAsync(),
            };
            publish.DependsOn(WellKnownPipelineSteps.ProcessParameters);
            publish.RequiredBy(WellKnownPipelineSteps.Publish);

            var deploy = new PipelineStep
            {
                Name = $"kedgr-deploy-{Name}",
                Description = $"Runs kedgr deploy for project {Name}.",
                Action = ctx => new KedgrDeployer(this, ctx).DeployAsync(),
                Tags = [DeployTag],
            };
            deploy.DependsOn(publish);
            deploy.DependsOn(WellKnownPipelineSteps.DeployPrereq);
            deploy.RequiredBy(WellKnownPipelineSteps.Deploy);

            // kedgr destroy needs only the project and environment names, so destroy neither publishes nor builds.
            var destroy = new PipelineStep
            {
                Name = $"kedgr-destroy-{Name}",
                Description = $"Runs kedgr destroy for project {Name}.",
                Action = ctx => new KedgrDestroyer(this, ctx).DestroyAsync(),
            };
            destroy.DependsOn(WellKnownPipelineSteps.DestroyPrereq);
            destroy.RequiredBy(WellKnownPipelineSteps.Destroy);
            return new[] { publish, deploy, destroy };
        }));

        Annotations.Add(new PipelineConfigurationAnnotation(context =>
        {
            foreach (var resource in this.Members(context.Model).Where(KedgrNaming.IsImageApp))
            {
                // deploy-prereq may set the remote tag of built images (DistributedApplicationPipeline.cs:116-134). The push
                // and the digest lookup must see the same reference, so builds wait for it, as Docker Compose's do.
                context.GetSteps(resource, WellKnownPipelineTags.BuildCompute).DependsOn(WellKnownPipelineSteps.DeployPrereq);
                context.GetSteps(this, DeployTag).DependsOn(context.GetSteps(resource, WellKnownPipelineTags.PushContainerImage));
            }
        }));
    }

    /// <summary>Registry credentials written to the manifest's <c>registries</c>, by registry host.</summary>
    internal SortedDictionary<string, KedgrRegistry> RegistryCredentials { get; } = new(StringComparer.Ordinal);

    /// <summary>Callbacks that change the generated manifest before it is written.</summary>
    internal List<Action<KedgrManifest>> ManifestCallbacks { get; } = [];

    // The manifest the publish step wrote in this pipeline run, after every callback. Written once by the publish step
    // (one writer); read by the deploy step, which depends on publish, so it runs after the write.
    internal KedgrManifest? PublishedManifest { get; set; }

    internal KedgrDeployTarget? Deployment { get; set; }

    /// <summary>Whether <c>aspire destroy</c> passes <c>--volumes</c> to <c>kedgr destroy</c>.</summary>
    internal bool DestroyVolumes { get; set; }

    /// <summary>Returns the host name Kedgr gives the endpoint's resource on the environment network.</summary>
    /// <param name="endpointReference">The endpoint whose resource supplies the host name.</param>
    public ReferenceExpression GetHostAddressExpression(EndpointReference endpointReference)
    {
        var host = KedgrNaming.HostName(endpointReference.Resource);
        return ReferenceExpression.Create($"{host}");
    }
}

using Aspire.Hosting.ApplicationModel;
using Kedgr.Aspire.Hosting;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Aspire.Hosting;

/// <summary>Adds Kedgr publishing to an Aspire AppHost.</summary>
public static class KedgrBuilderExtensions
{
    /// <summary>
    /// Adds a Kedgr project. <c>aspire publish</c> then writes <c>kedgr.yml</c> and the Compose files of its
    /// Compose apps to the output directory.
    /// </summary>
    /// <param name="builder">The distributed application builder.</param>
    /// <param name="name">The Kedgr project name, which prefixes service names and the default Compose project names. An app's <c>project_name</c> overrides its Compose project name. Use up to 63 lowercase letters, digits, underscores or hyphens, starting with a letter or digit.</param>
    public static IResourceBuilder<KedgrProjectResource> AddKedgrProject(
        this IDistributedApplicationBuilder builder,
        [ResourceName] string name)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrEmpty(name);

        var resource = new KedgrProjectResource(name);
        builder.Services.TryAddSingleton<IOutputFileWriter, FileOutputWriter>();
        builder.Services.TryAddSingleton<IImageDigestReader, ContainerCliDigestReader>();

        // In run mode the project is not a resource, so the dashboard does not show it.
        return builder.ExecutionContext.IsRunMode
            ? builder.CreateResourceBuilder(resource)
            : builder.AddResource(resource);
    }

    /// <summary>
    /// Writes a registry credential to the manifest, so the agent can pull private images from that registry.
    /// </summary>
    /// <param name="builder">The Kedgr project.</param>
    /// <param name="registryHost">The registry host, such as <c>ghcr.io</c>.</param>
    /// <param name="username">The registry user.</param>
    /// <param name="passwordSecret">The name of the Kedgr secret that holds the registry token.</param>
    public static IResourceBuilder<KedgrProjectResource> WithRegistryCredential(
        this IResourceBuilder<KedgrProjectResource> builder,
        string registryHost,
        string username,
        string passwordSecret)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Resource.RegistryCredentials[registryHost] =
            new KedgrRegistry { Username = username, PasswordSecret = passwordSecret };
        return builder;
    }

    /// <summary>
    /// Lets <c>aspire deploy</c> run <c>kedgr deploy</c>, and <c>aspire destroy</c> run <c>kedgr destroy</c>, for this
    /// project in the given Kedgr environment.
    /// </summary>
    /// <param name="builder">The Kedgr project.</param>
    /// <param name="environment">The Kedgr environment, such as <c>dev</c> or <c>prod</c>.</param>
    /// <param name="kedgrPath">The kedgr CLI to run: a file name on PATH or a full path.</param>
    public static IResourceBuilder<KedgrProjectResource> WithDeployment(
        this IResourceBuilder<KedgrProjectResource> builder, string environment, string kedgrPath = "kedgr")
    {
        ArgumentNullException.ThrowIfNull(builder);
        if (!KedgrNaming.IsEnvironmentName(environment))
        {
            throw new ArgumentException(
                $"'{environment}' is not a Kedgr environment name: lowercase letters, digits and '-', starting with a letter or digit, up to 63 characters.");
        }
        ArgumentException.ThrowIfNullOrEmpty(kedgrPath);

        builder.Resource.Deployment = new KedgrDeployTarget(environment, kedgrPath);
        return builder;
    }

    /// <summary>
    /// Makes <c>aspire destroy</c> delete the volumes of every app in the environment too (<c>kedgr destroy --volumes</c>).
    /// Without it, destroy keeps them, as Kedgr does.
    /// </summary>
    /// <param name="builder">The Kedgr project.</param>
    public static IResourceBuilder<KedgrProjectResource> WithDestroyVolumes(this IResourceBuilder<KedgrProjectResource> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Resource.DestroyVolumes = true;
        return builder;
    }

    /// <summary>Changes the generated manifest before it is written.</summary>
    public static IResourceBuilder<KedgrProjectResource> ConfigureManifest(
        this IResourceBuilder<KedgrProjectResource> builder,
        Action<KedgrManifest> configure)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(configure);
        builder.Resource.ManifestCallbacks.Add(configure);
        return builder;
    }

    /// <summary>Changes how a resource becomes a Kedgr app.</summary>
    /// <param name="builder">The resource.</param>
    /// <param name="role">The role name of an image app; default <c>web</c> with an HTTP endpoint, else <c>worker</c>.</param>
    /// <param name="configure">Changes the generated app.</param>
    public static IResourceBuilder<T> PublishAsKedgrApp<T>(
        this IResourceBuilder<T> builder,
        string? role = null,
        Action<KedgrApp>? configure = null)
        where T : IComputeResource
    {
        ArgumentNullException.ThrowIfNull(builder);

        var annotation = builder.Resource.Annotations.OfType<KedgrAppAnnotation>().LastOrDefault();
        if (annotation is null)
        {
            annotation = new KedgrAppAnnotation();
            builder.WithAnnotation(annotation);
        }

        annotation.Role = role ?? annotation.Role;
        if (configure is not null)
        {
            annotation.Callbacks.Add(configure);
        }

        return builder;
    }
}

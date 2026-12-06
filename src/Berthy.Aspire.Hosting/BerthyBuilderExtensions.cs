using Aspire.Hosting.ApplicationModel;
using Berthy.Aspire.Hosting;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Aspire.Hosting;

/// <summary>Adds Berthy publishing to an Aspire AppHost.</summary>
public static class BerthyBuilderExtensions
{
    /// <summary>
    /// Adds a Berthy project. <c>aspire publish</c> then writes <c>berthy.yml</c> and the Compose files of its
    /// Compose apps to the output directory.
    /// </summary>
    /// <param name="builder">The distributed application builder.</param>
    /// <param name="name">The Berthy project name, which prefixes service names and the default Compose project names. An app's <c>project_name</c> overrides its Compose project name. Use up to 63 lowercase letters, digits, underscores or hyphens, starting with a letter or digit.</param>
    public static IResourceBuilder<BerthyProjectResource> AddBerthyProject(
        this IDistributedApplicationBuilder builder,
        [ResourceName] string name)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrEmpty(name);

        var resource = new BerthyProjectResource(name);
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
    /// <param name="builder">The Berthy project.</param>
    /// <param name="registryHost">The registry host, such as <c>ghcr.io</c>.</param>
    /// <param name="username">The registry user.</param>
    /// <param name="passwordSecret">The name of the Berthy secret that holds the registry token.</param>
    public static IResourceBuilder<BerthyProjectResource> WithRegistryCredential(
        this IResourceBuilder<BerthyProjectResource> builder,
        string registryHost,
        string username,
        string passwordSecret)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Resource.RegistryCredentials[registryHost] =
            new BerthyRegistry { Username = username, PasswordSecret = passwordSecret };
        return builder;
    }

    /// <summary>
    /// Lets <c>aspire deploy</c> run <c>berthy deploy</c>, and <c>aspire destroy</c> run <c>berthy destroy</c>, for this
    /// project in the given Berthy environment.
    /// </summary>
    /// <param name="builder">The Berthy project.</param>
    /// <param name="environment">The Berthy environment, such as <c>dev</c> or <c>prod</c>.</param>
    /// <param name="berthyPath">The berthy CLI to run: a file name on PATH or a full path.</param>
    public static IResourceBuilder<BerthyProjectResource> WithDeployment(
        this IResourceBuilder<BerthyProjectResource> builder, string environment, string berthyPath = "berthy")
    {
        ArgumentNullException.ThrowIfNull(builder);
        if (!BerthyNaming.IsEnvironmentName(environment))
        {
            throw new ArgumentException(
                $"'{environment}' is not a Berthy environment name: lowercase letters, digits and '-', starting with a letter or digit, up to 63 characters.");
        }
        ArgumentException.ThrowIfNullOrEmpty(berthyPath);

        builder.Resource.Deployment = new BerthyDeployTarget(environment, berthyPath);
        return builder;
    }

    /// <summary>
    /// Makes <c>aspire destroy</c> delete the volumes of every app in the environment too (<c>berthy destroy --volumes</c>).
    /// Without it, destroy keeps them, as Berthy does.
    /// </summary>
    /// <param name="builder">The Berthy project.</param>
    public static IResourceBuilder<BerthyProjectResource> WithDestroyVolumes(this IResourceBuilder<BerthyProjectResource> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Resource.DestroyVolumes = true;
        return builder;
    }

    /// <summary>Changes the generated manifest before it is written.</summary>
    public static IResourceBuilder<BerthyProjectResource> ConfigureManifest(
        this IResourceBuilder<BerthyProjectResource> builder,
        Action<BerthyManifest> configure)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(configure);
        builder.Resource.ManifestCallbacks.Add(configure);
        return builder;
    }

    /// <summary>Changes how a resource becomes a Berthy app.</summary>
    /// <param name="builder">The resource.</param>
    /// <param name="role">The role name of an image app; default <c>web</c> with an HTTP endpoint, else <c>worker</c>.</param>
    /// <param name="configure">Changes the generated app.</param>
    public static IResourceBuilder<T> PublishAsBerthyApp<T>(
        this IResourceBuilder<T> builder,
        string? role = null,
        Action<BerthyApp>? configure = null)
        where T : IComputeResource
    {
        ArgumentNullException.ThrowIfNull(builder);

        var annotation = builder.Resource.Annotations.OfType<BerthyAppAnnotation>().LastOrDefault();
        if (annotation is null)
        {
            annotation = new BerthyAppAnnotation();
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

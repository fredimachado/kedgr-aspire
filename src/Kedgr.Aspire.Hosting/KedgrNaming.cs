using System.Text.RegularExpressions;
using Aspire.Hosting.ApplicationModel;

namespace Kedgr.Aspire.Hosting;

/// <summary>The one place that names apps, roles, hosts and secrets.</summary>
internal static partial class KedgrNaming
{
    /// <summary>The port .NET container images listen on when the endpoint names none.</summary>
    public const int DefaultContainerPort = 8080;

    public static string AppName(IResource resource) => resource.Name.ToLowerInvariant();

    /// <summary>Resources Aspire builds become image apps; resources Aspire pulls become Compose apps.</summary>
    public static bool IsImageApp(IResource resource) => resource.RequiresImageBuild();

    public static string RoleName(IResource resource)
    {
        var annotation = resource.Annotations.OfType<KedgrAppAnnotation>().LastOrDefault();
        if (annotation?.Role is { } role)
        {
            return role;
        }

        var hasHttp = resource.Annotations.OfType<EndpointAnnotation>()
            .Any(e => e.UriScheme is "http" or "https");
        return hasHttp ? "web" : "worker";
    }

    /// <summary>
    /// The name other containers reach the resource at on the environment's network: Kedgr gives an image role
    /// the alias <c>app-role</c>, and the generated Compose file gives its service the app's name.
    /// </summary>
    public static string HostName(IResource resource) =>
        IsImageApp(resource) ? $"{AppName(resource)}-{RoleName(resource)}" : AppName(resource);

    public static string SecretName(ParameterResource parameter) =>
        parameter.Name.ToUpperInvariant().Replace('-', '_');

    /// <summary>Checks the environment name against Kedgr's environment grammar.</summary>
    public static bool IsEnvironmentName(string value) => EnvironmentName().IsMatch(value.AsSpan());

    // Go's $ is absolute, so use \z to also reject a trailing newline in .NET.
    [GeneratedRegex(@"^[a-z0-9][a-z0-9-]{0,62}\z")]
    private static partial Regex EnvironmentName();
}

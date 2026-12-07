using System.Text.Json;
using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;

namespace Kedgr.Aspire.Hosting;

/// <summary>The Kedgr environment and CLI configured for deployment.</summary>
internal sealed record KedgrDeployTarget(string Environment, string CliPath);

/// <summary>A SHA-256 image digest in Docker's lowercase form.</summary>
internal readonly record struct ImageDigest
{
    private ImageDigest(string value) => Value = value;

    /// <summary>The digest including its <c>sha256:</c> prefix.</summary>
    public string Value { get; }

    /// <summary>Parses a SHA-256 digest with exactly 64 lowercase hexadecimal digits.</summary>
    public static bool TryParse(string? text, out ImageDigest digest)
    {
        const string prefix = "sha256:";
        if (text is not null && text.Length == prefix.Length + 64 &&
            text.StartsWith(prefix, StringComparison.Ordinal) &&
            text.AsSpan(prefix.Length).IndexOfAnyExcept("0123456789abcdef") < 0)
        {
            digest = new ImageDigest(text);
            return true;
        }

        digest = default;
        return false;
    }
}

/// <summary>An image app to pass to <c>kedgr deploy --version</c>.</summary>
internal sealed record PlannedVersion(string App, IResource Resource, ImageReference Image);

internal static class KedgrDeploy
{
    /// <summary>The overlay Kedgr looks for next to the base manifest.</summary>
    public static string OverlayFileName(string environment) => $"kedgr.{environment}.yml";

    /// <summary>The deploy command with image versions in ordinal app order.</summary>
    public static IReadOnlyList<string> Arguments(
        string manifestDirectory, string environment, IEnumerable<(string App, ImageDigest Digest)> versions)
    {
        List<string> arguments = ["deploy", "-e", environment, "--manifest-dir", manifestDirectory];
        foreach (var (app, digest) in versions.OrderBy(version => version.App, StringComparer.Ordinal))
        {
            arguments.Add("--version");
            arguments.Add($"{app}={digest.Value}");
        }
        return arguments;
    }

    /// <summary>Finds built images still present in the manifest and checks where Kedgr would pull them from.</summary>
    public static IReadOnlyList<PlannedVersion> Reconcile(
        KedgrManifest published, IEnumerable<(string App, IResource Resource, ImageReference Image)> built)
    {
        var versions = new List<PlannedVersion>();
        var pushedBy = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (app, resource, image) in built)
        {
            if (!published.Apps.TryGetValue(app, out var publishedApp) || publishedApp.Kind != KedgrAppKind.Image)
            {
                continue;
            }

            if (publishedApp.Image is not { } manifestImage ||
                !string.Equals(NormalizeRepository(manifestImage), NormalizeRepository(image.Repository), StringComparison.Ordinal))
            {
                throw new DistributedApplicationException(
                    $"The manifest gives app {app} the image {publishedApp.Image}, and Aspire pushed it to {image.Repository}: kedgr would deploy a digest from another repository. Change the image in the manifest callback, or the registry in the app model.");
            }

            // The reader inspects the one local tag, which belongs to whichever image was tagged last.
            var reference = $"{NormalizeRepository(image.Repository)}:{image.Tag ?? "latest"}";
            if (!pushedBy.TryAdd(reference, app))
            {
                throw new DistributedApplicationException(
                    $"Apps {pushedBy[reference]} and {app} both push {reference}: kedgr would deploy one digest for both images. Give each app its own repository or tag in the app model.");
            }

            versions.Add(new PlannedVersion(app, resource, image));
        }
        return versions;
    }

    /// <summary>Reads the sole digest Docker recorded for the requested repository.</summary>
    public static ImageDigest SelectRepoDigest(string json, string repository, string resourceName)
    {
        var invalidImageList = $"Could not read the pushed digest of {resourceName}: the image list of the container runtime is not valid.";
        string?[]? entries;
        try
        {
            entries = JsonSerializer.Deserialize<string?[]>(json);
        }
        catch (JsonException ex)
        {
            throw new DistributedApplicationException(invalidImageList, ex);
        }

        var dockerRepository = NormalizeRepository(repository);
        ImageDigest? selected = null;
        foreach (var entry in entries ?? [])
        {
            var separator = entry?.IndexOf('@') ?? -1;
            if (entry is null || separator <= 0 || !ImageDigest.TryParse(entry[(separator + 1)..], out var digest))
            {
                throw new DistributedApplicationException(invalidImageList);
            }

            if (!string.Equals(NormalizeRepository(entry[..separator]), dockerRepository, StringComparison.Ordinal))
            {
                continue;
            }

            if (selected is not null)
            {
                throw new DistributedApplicationException(
                    $"Could not read the pushed digest of {resourceName}: the image has more than one digest in {repository}.");
            }
            selected = digest;
        }

        return selected ?? throw new DistributedApplicationException(
            $"Could not read the pushed digest of {resourceName}: the image was not pushed to {repository}.");
    }

    // Match Docker's splitDockerDomain so both checks agree with Kedgr's image parser.
    private static string NormalizeRepository(string repository)
    {
        const string dockerHub = "docker.io";
        var separator = repository.IndexOf('/');
        if (separator >= 0)
        {
            var first = repository[..separator];
            if (first is dockerHub or "index.docker.io")
            {
                repository = repository[(separator + 1)..];
            }
            else if (first == "localhost" || first.AsSpan().ContainsAny('.', ':') ||
                !string.Equals(first, first.ToLowerInvariant(), StringComparison.Ordinal))
            {
                return repository;
            }
        }

        return repository.Contains('/') ? $"{dockerHub}/{repository}" : $"{dockerHub}/library/{repository}";
    }
}

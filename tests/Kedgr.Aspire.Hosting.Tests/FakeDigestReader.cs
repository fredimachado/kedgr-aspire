using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;

namespace Kedgr.Aspire.Hosting.Tests;

/// <summary>
/// Gives each resource a fixed digest, records the images it was asked for, and refuses a resource whose push the
/// image manager has not recorded yet: the deploy step may read a digest only after its push.
/// </summary>
internal sealed class FakeDigestReader(RecordingImageManager images, string? failFor = null) : IImageDigestReader
{
    public const string FailureMessage = "The fake digest reader could not read the digest.";

    public ConcurrentQueue<(string Resource, string Image)> Requests { get; } = new();

    public static string DigestOf(string resourceName) =>
        "sha256:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(resourceName)));

    public Task<ImageDigest> ReadAsync(IResource resource, ImageReference image, CancellationToken cancellationToken)
    {
        Requests.Enqueue((resource.Name, image.Full));
        if (!images.Pushes.Any(push => push.Resource == resource.Name))
        {
            throw new InvalidOperationException($"The digest of {resource.Name} was read before its push.");
        }

        if (resource.Name == failFor)
        {
            throw new DistributedApplicationException(FailureMessage);
        }

        return ImageDigest.TryParse(DigestOf(resource.Name), out var digest)
            ? Task.FromResult(digest)
            : throw new InvalidOperationException("The fake digest is not a valid digest.");
    }
}

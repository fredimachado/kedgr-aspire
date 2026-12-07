namespace Kedgr.Aspire.Hosting.Tests;

/// <summary>Writes half of <c>kedgr.yml</c> and then fails, as a full disk would. Writes every other file in full.</summary>
internal sealed class FailingOutputWriter : IOutputFileWriter
{
    public const string Failure = "There is not enough space on the disk.";

    public async Task WriteNewAsync(string path, string content, CancellationToken cancellationToken)
    {
        // The publisher writes "kedgr.yml" through a temporary sibling named ".kedgr.yml.<guid>.tmp".
        var name = Path.GetFileName(path);
        if (name != KedgrPublisher.ManifestFileName &&
            !name.StartsWith($".{KedgrPublisher.ManifestFileName}.", StringComparison.Ordinal))
        {
            await new FileOutputWriter().WriteNewAsync(path, content, cancellationToken);
            return;
        }

        await File.WriteAllTextAsync(path, content[..(content.Length / 2)], cancellationToken);
        throw new IOException(Failure);
    }
}

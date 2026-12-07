using System.Text;
using Aspire.Hosting;

namespace Kedgr.Aspire.Hosting;

/// <summary>The write itself, replaceable so a test can make it fail part-way.</summary>
internal interface IOutputFileWriter
{
    /// <summary>Writes content to path, a new temporary file, and flushes it to disk.</summary>
    Task WriteNewAsync(string path, string content, CancellationToken cancellationToken);
}

/// <summary>The files a publish owns: those whose first line is <see cref="KedgrPublisher.GeneratedMarker"/>.</summary>
internal static class GeneratedFiles
{
    /// <summary>Whether path is a regular file, not a link, whose first line is the marker.</summary>
    public static bool IsGenerated(string path)
    {
        var entry = Find(path);
        if (entry is null || IsLink(entry) || entry.Attributes.HasFlag(FileAttributes.Directory))
        {
            return false;
        }

        // Never open an entry too short to hold the marker line: a FIFO or a device reports length 0, and opening a
        // FIFO blocks until something writes to it.
        if (entry.Length < KedgrPublisher.GeneratedMarker.Length)
        {
            return false;
        }

        // ReadLine drops a trailing \r, so a file checked out with CRLF line endings is still recognised.
        using var reader = new StreamReader(path);
        return reader.ReadLine() == KedgrPublisher.GeneratedMarker;
    }

    /// <summary>
    /// Refuses, before anything is written, a <c>compose</c> path that is a link or not a folder, and a target path
    /// that is not a regular file or that a publish did not write.
    /// </summary>
    public static void Preflight(string outputDirectory, IEnumerable<string> targetPaths)
    {
        var composeDirectory = Path.Combine(outputDirectory, KedgrPublisher.ComposeDirectory);
        if (Find(composeDirectory) is { } compose)
        {
            if (IsLink(compose))
            {
                throw new DistributedApplicationException(
                    $"{composeDirectory} is a link: Kedgr.Aspire.Hosting writes and removes Compose files only in a real folder, not through a link.");
            }

            if (!compose.Attributes.HasFlag(FileAttributes.Directory))
            {
                throw new DistributedApplicationException(
                    $"{composeDirectory} exists and is not a folder: move it away, then publish again.");
            }
        }

        foreach (var path in targetPaths)
        {
            if (Find(path) is not { } target)
            {
                continue;
            }

            if (IsLink(target) || target.Attributes.HasFlag(FileAttributes.Directory))
            {
                throw new DistributedApplicationException(
                    $"{path} exists and is not a regular file: move it away, then publish again.");
            }

            if (!IsGenerated(path))
            {
                throw new DistributedApplicationException(
                    $"{path} exists and was not written by Kedgr.Aspire.Hosting: move it away or delete it, then publish again.");
            }
        }
    }

    /// <summary>
    /// What is at path itself, a file, folder or link, or null when nothing is. A link is described, not followed.
    /// </summary>
    private static FileInfo? Find(string path)
    {
        // FileSystemInfo.Attributes is -1 when nothing exists at the path, and it describes a link, not its target.
        var entry = new FileInfo(path);
        return (int)entry.Attributes == -1 ? null : entry;
    }

    // Any reparse point counts as a link, a junction included, whether or not LinkTarget reports a target for it.
    private static bool IsLink(FileSystemInfo entry) =>
        entry.LinkTarget is not null || entry.Attributes.HasFlag(FileAttributes.ReparsePoint);

    /// <summary>
    /// Writes content to a temporary sibling of path, then moves it over path, so a failed write leaves the previous
    /// file as it was.
    /// </summary>
    public static async Task ReplaceAsync(IOutputFileWriter writer, string path, string content, CancellationToken cancellationToken)
    {
        // Never ends in .yml, so the removal of stale Compose files never sees it.
        var temp = Path.Combine(Path.GetDirectoryName(path)!, $".{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");
        try
        {
            await writer.WriteNewAsync(temp, content, cancellationToken).ConfigureAwait(false);

            // The new file gets the umask's mode; keep the one the user gave the file it replaces (a 0600 kedgr.yml).
            if (!OperatingSystem.IsWindows() && File.Exists(path))
            {
                File.SetUnixFileMode(temp, File.GetUnixFileMode(path));
            }

            File.Move(temp, path, overwrite: true);
        }
        catch
        {
            try
            {
                File.Delete(temp);
            }
            catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException)
            {
                // The write's failure is the one to report. A temp file left behind is never read or removed by a publish.
            }

            throw;
        }
    }
}

internal sealed class FileOutputWriter : IOutputFileWriter
{
    // What File.WriteAllTextAsync writes: UTF-8 without a byte order mark.
    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false);

    public async Task WriteNewAsync(string path, string content, CancellationToken cancellationToken)
    {
        var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, bufferSize: 4096, useAsync: true);
        await using (stream.ConfigureAwait(false))
        {
            await stream.WriteAsync(Utf8.GetBytes(content), cancellationToken).ConfigureAwait(false);
            stream.Flush(flushToDisk: true);
        }
    }
}

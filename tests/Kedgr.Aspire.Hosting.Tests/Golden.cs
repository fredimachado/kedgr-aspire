using System.Runtime.CompilerServices;

namespace Kedgr.Aspire.Hosting.Tests;

internal static class Golden
{
    public static void AssertMatches(string name, string actualDirectory, [CallerFilePath] string sourceFile = "")
    {
        var expectedDirectory = Path.Combine(Path.GetDirectoryName(sourceFile)!, "Golden", name);
        var actualFiles = RelativeFiles(actualDirectory);

        if (Environment.GetEnvironmentVariable("KEDGR_ASPIRE_UPDATE_GOLDEN") == "1")
        {
            if (Directory.Exists(expectedDirectory))
            {
                Directory.Delete(expectedDirectory, recursive: true);
            }

            Directory.CreateDirectory(expectedDirectory);
            foreach (var file in actualFiles)
            {
                var destination = Path.Combine(expectedDirectory, file);
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                File.Copy(Path.Combine(actualDirectory, file), destination);
            }
            return;
        }

        Assert.True(Directory.Exists(expectedDirectory), $"Missing golden directory '{expectedDirectory}'.");
        Assert.Equal<string>(RelativeFiles(expectedDirectory), actualFiles);

        foreach (var file in actualFiles)
        {
            var expected = File.ReadAllBytes(Path.Combine(expectedDirectory, file));
            var actual = File.ReadAllBytes(Path.Combine(actualDirectory, file));
            Assert.True(expected.AsSpan().SequenceEqual(actual), $"Golden '{name}/{file}' differs from the published file.");
        }
    }

    private static string[] RelativeFiles(string directory) =>
        Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories)
            .Select(file => Path.GetRelativePath(directory, file).Replace(Path.DirectorySeparatorChar, '/'))
            .Order(StringComparer.Ordinal)
            .ToArray();
}

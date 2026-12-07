using Aspire.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit.Sdk;

namespace Kedgr.Aspire.Hosting.Tests;

public class HarnessTests
{
    [Fact]
    public void The_test_app_model_reads_Aspire_state_from_a_temp_home()
    {
        using var model = TestAppModel.Create();

        Assert.Equal(model.AspireHome, model.Builder.Configuration["ASPIRE_HOME"]);
        Assert.Equal(model.RootDirectory, Path.GetDirectoryName(model.AspireHome));
        Assert.Equal(Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())),
            Path.GetDirectoryName(model.RootDirectory));
    }

    [Fact]
    public async Task The_test_app_model_does_not_host_the_auxiliary_backchannel()
    {
        using var model = TestAppModel.Create();
        await using var app = model.Builder.Build();

        Assert.DoesNotContain(app.Services.GetServices<IHostedService>(),
            service => service.GetType().FullName == TestAppModel.AuxiliaryBackchannelServiceName);
    }

    [Fact]
    public async Task A_registry_added_with_AddContainerRegistry_reaches_image_apps()
    {
        using var model = TestAppModel.Create();
        model.Builder.AddContainerRegistry("registry", "registry.example.com", "acme");
        model.Builder.AddKedgrProject("p");
        model.Builder.AddDockerfile("api", model.NewContextDirectory("api"))
            .WithHttpEndpoint(targetPort: 8080);

        await model.RunAsync();

        var manifest = await File.ReadAllTextAsync(Path.Combine(model.OutputDirectory, "kedgr.yml"),
            TestContext.Current.CancellationToken);
        Assert.Contains("image: registry.example.com/acme/api", manifest);
    }

    [Fact]
    public void Golden_comparison_rejects_an_extra_file()
    {
        if (Environment.GetEnvironmentVariable("KEDGR_ASPIRE_UPDATE_GOLDEN") == "1")
        {
            Assert.Skip("Golden update mode replaces the expected files instead of comparing them.");
        }

        var root = Directory.CreateTempSubdirectory("kedgr-aspire-");
        try
        {
            var expected = Directory.CreateDirectory(Path.Combine(root.FullName, "Golden", "example"));
            var actual = root.CreateSubdirectory("actual");
            File.WriteAllText(Path.Combine(expected.FullName, "kedgr.yml"), "project: p\n");
            File.WriteAllText(Path.Combine(actual.FullName, "kedgr.yml"), "project: p\n");
            File.WriteAllText(Path.Combine(actual.FullName, "extra.txt"), "");

            var exception = Assert.Throws<EqualException>(() =>
                Golden.AssertMatches("example", actual.FullName, Path.Combine(root.FullName, "HarnessTests.cs")));
            Assert.Contains("extra.txt", exception.Message);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }
}

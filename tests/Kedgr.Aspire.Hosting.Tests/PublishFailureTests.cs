using Aspire.Hosting;

namespace Kedgr.Aspire.Hosting.Tests;

public class PublishFailureTests
{
    [Fact]
    public async Task Rejects_an_image_app_without_a_registry()
    {
        using var model = TestAppModel.Create();
        model.Builder.AddKedgrProject("p");
        model.Builder.AddDockerfile("api", model.NewContextDirectory("api"))
            .WithHttpEndpoint(targetPort: 8080);

        var failure = await Assert.ThrowsAsync<DistributedApplicationException>(model.RunAsync);
        Assert.Equal("Kedgr pulls the image of api from a registry, and the app model names none: add one with AddContainerRegistry.",
            failure.Message);
    }

    [Fact]
    public async Task Rejects_a_secret_in_an_argument()
    {
        using var model = TestAppModel.Create();
        model.Builder.AddContainerRegistry("registry", "registry.example.com", "acme");
        model.Builder.AddKedgrProject("p");
        model.Builder.Configuration["Parameters:token"] = "test-token";
        var token = model.Builder.AddParameter("token", secret: true);
        model.Builder.AddDockerfile("api", model.NewContextDirectory("api"))
            .WithArgs("--token", token.Resource);

        var failure = await Assert.ThrowsAsync<DistributedApplicationException>(model.RunAsync);
        Assert.Equal("api: an argument holds a secret, and Kedgr passes secrets only as environment variables.", failure.Message);
    }

    [Fact]
    public async Task Rejects_migrations_on_a_Compose_app()
    {
        using var model = TestAppModel.Create();
        model.Builder.AddContainerRegistry("registry", "registry.example.com", "acme");
        model.Builder.AddKedgrProject("shop")
            .ConfigureManifest(manifest => manifest.Apps["db"].Migrations = new()
            {
                Version = ["/app/bin/migrate", "version"],
                Apply = ["/app/bin/migrate", "up"],
            });
        model.Builder.AddDockerfile("api", model.NewContextDirectory("api"));
        model.Builder.AddContainer("db", "postgres", "17-alpine");

        var failure = await Assert.ThrowsAsync<DistributedApplicationException>(model.RunAsync);
        Assert.Equal("db: migrations belong to image apps, and this is a Compose app.", failure.Message);
        Assert.False(File.Exists(Path.Combine(model.OutputDirectory, "kedgr.yml")));
        Assert.False(Directory.Exists(Path.Combine(model.OutputDirectory, "compose")));
    }

    [Fact]
    public void Rejects_an_invalid_project_name()
    {
        using var model = TestAppModel.Create();
        var failure = Assert.Throws<ArgumentException>(() => model.Builder.AddKedgrProject("Bad_Project!"));
        Assert.Equal("Resource name 'Bad_Project!' is invalid. Name must contain only ASCII letters, digits, and hyphens. (Parameter 'name')",
            failure.Message);
    }
}

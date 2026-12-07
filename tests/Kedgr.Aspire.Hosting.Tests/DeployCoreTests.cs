using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;

namespace Kedgr.Aspire.Hosting.Tests;

public class DeployCoreTests
{
    private const string Repository = "ghcr.io/acme/web";
    private const string Digest = "sha256:0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
    private const string OtherDigest = "sha256:abcdef0123456789abcdef0123456789abcdef0123456789abcdef0123456789";
    private const string InvalidImageList =
        "Could not read the pushed digest of web: the image list of the container runtime is not valid.";
    private const string ImageNotPushed =
        "Could not read the pushed digest of web: the image was not pushed to ghcr.io/acme/web.";

    [Fact]
    public void Arguments_name_every_image_app_once_in_app_order()
    {
        Assert.True(ImageDigest.TryParse(Digest, out var web));
        Assert.True(ImageDigest.TryParse(OtherDigest, out var worker));

        var arguments = KedgrDeploy.Arguments("manifest directory", "prod-eu", [("worker", worker), ("web", web)]);

        Assert.Equal(
            ["deploy", "-e", "prod-eu", "--manifest-dir", "manifest directory", "--version", $"web={Digest}", "--version", $"worker={OtherDigest}"],
            arguments);
    }

    [Fact]
    public void An_empty_version_list_has_no_version_flag()
    {
        Assert.Equal(["deploy", "-e", "dev", "--manifest-dir", "manifest"],
            KedgrDeploy.Arguments("manifest", "dev", []));
    }

    [Fact]
    public void ImageDigest_parses_only_sha256_with_64_lowercase_hex()
    {
        Assert.True(ImageDigest.TryParse(Digest, out var digest));
        Assert.Equal(Digest, digest.Value);

        string?[] invalid = [null, "", Digest[..^1], Digest + "0", Digest[..^1] + "g",
            Digest[..^1] + "F", Digest + "\n", Digest.Replace("sha256:", "sha512:", StringComparison.Ordinal)];
        Assert.All(invalid, text => Assert.False(ImageDigest.TryParse(text, out _)));
    }

    [Theory]
    [InlineData("[\"" + Repository + "@" + Digest + "\"]", Repository, Digest, null)]
    [InlineData("[\"ghcr.io/acme/other@" + OtherDigest + "\",\"" + Repository + "@" + Digest + "\"]", Repository, Digest, null)]
    [InlineData("[\"ghcr.io/acme/other@" + OtherDigest + "\"]", Repository, null, ImageNotPushed)]
    [InlineData("[]", Repository, null, ImageNotPushed)]
    [InlineData("[\"" + Repository + "@" + Digest + "\",\"" + Repository + "@" + OtherDigest + "\"]", Repository, null,
        "Could not read the pushed digest of web: the image has more than one digest in ghcr.io/acme/web.")]
    [InlineData("[", Repository, null, InvalidImageList)]
    [InlineData("null", Repository, null, ImageNotPushed)]
    [InlineData("[\"" + Repository + "@sha256:bad\"]", Repository, null, InvalidImageList)]
    [InlineData("[\"acme/x@" + Digest + "\"]", "docker.io/acme/x", Digest, null)]
    [InlineData("[\"x@" + Digest + "\"]", "docker.io/library/x", Digest, null)]
    [InlineData("[\"localhost/web@" + Digest + "\"]", "docker.io/localhost/web", null,
        "Could not read the pushed digest of web: the image was not pushed to docker.io/localhost/web.")]
    [InlineData("[\"acme/web@" + Digest + "\"]", "index.docker.io/acme/web", Digest, null)]
    public void SelectRepoDigest_reads_the_digest_for_the_repository(
        string json, string repository, string? expectedDigest, string? expectedError)
    {
        if (expectedError is not null)
        {
            var failure = Assert.Throws<DistributedApplicationException>(() => KedgrDeploy.SelectRepoDigest(json, repository, "web"));
            Assert.Equal(expectedError, failure.Message);
            return;
        }

        Assert.Equal(expectedDigest, KedgrDeploy.SelectRepoDigest(json, repository, "web").Value);
    }

    [Fact]
    public void Reconcile_skips_an_app_the_manifest_no_longer_has()
    {
        var manifest = new KedgrManifest { Project = "shop" };
        var web = new ContainerResource("web");
        var worker = new ContainerResource("worker");
        var webImage = new ImageReference(Repository, "latest");
        var workerImage = new ImageReference("ghcr.io/acme/worker", "latest");
        manifest.Apps["web"] = new KedgrApp { Kind = KedgrAppKind.Image, Image = webImage.Repository };

        var versions = KedgrDeploy.Reconcile(manifest, [("web", web, webImage), ("worker", worker, workerImage)]);

        Assert.Equal(new PlannedVersion("web", web, webImage), Assert.Single(versions));
    }

    [Fact]
    public void Reconcile_skips_an_app_a_callback_made_a_compose_app()
    {
        var manifest = new KedgrManifest { Project = "shop" };
        manifest.Apps["web"] = new KedgrApp { Kind = KedgrAppKind.Compose, File = "compose/web.yml" };
        var web = new ContainerResource("web");

        Assert.Empty(KedgrDeploy.Reconcile(manifest, [("web", web, new ImageReference(Repository, "latest"))]));
    }

    [Fact]
    public void Reconcile_keeps_an_image_with_a_short_docker_hub_name()
    {
        var manifest = new KedgrManifest { Project = "shop" };
        manifest.Apps["web"] = new KedgrApp { Kind = KedgrAppKind.Image, Image = "acme/web" };
        var web = new ContainerResource("web");
        var image = new ImageReference("docker.io/acme/web", "latest");

        var versions = KedgrDeploy.Reconcile(manifest, [("web", web, image)]);

        Assert.Equal(new PlannedVersion("web", web, image), Assert.Single(versions));
    }

    [Theory]
    [InlineData("ghcr.io/other/web", Repository)]
    [InlineData("localhost/web", "docker.io/localhost/web")]
    [InlineData("docker.io/acme/web:1.0", "docker.io/acme/web")]
    public void Reconcile_refuses_an_image_the_manifest_changed(string manifestImage, string repository)
    {
        var manifest = new KedgrManifest { Project = "shop" };
        manifest.Apps["web"] = new KedgrApp { Kind = KedgrAppKind.Image, Image = manifestImage };
        var web = new ContainerResource("web");

        var failure = Assert.Throws<DistributedApplicationException>(() =>
            KedgrDeploy.Reconcile(manifest, [("web", web, new ImageReference(repository, "latest"))]));

        Assert.Equal(
            $"The manifest gives app web the image {manifestImage}, and Aspire pushed it to {repository}: kedgr would deploy a digest from another repository. Change the image in the manifest callback, or the registry in the app model.",
            failure.Message);
    }

    [Fact]
    public void Reconcile_refuses_two_apps_that_push_one_reference()
    {
        var manifest = new KedgrManifest { Project = "shop" };
        manifest.Apps["web"] = new KedgrApp { Kind = KedgrAppKind.Image, Image = "acme/web" };
        manifest.Apps["api"] = new KedgrApp { Kind = KedgrAppKind.Image, Image = "docker.io/acme/web" };

        var failure = Assert.Throws<DistributedApplicationException>(() => KedgrDeploy.Reconcile(manifest,
            [("web", new ContainerResource("web"), new ImageReference("acme/web", "latest")),
                ("api", new ContainerResource("api"), new ImageReference("docker.io/acme/web", "latest"))]));

        Assert.Equal(
            "Apps web and api both push docker.io/acme/web:latest: kedgr would deploy one digest for both images. Give each app its own repository or tag in the app model.",
            failure.Message);
    }

    [Fact]
    public void Reconcile_keeps_two_apps_on_one_repository_with_different_tags()
    {
        var manifest = new KedgrManifest { Project = "shop" };
        manifest.Apps["web"] = new KedgrApp { Kind = KedgrAppKind.Image, Image = Repository };
        manifest.Apps["api"] = new KedgrApp { Kind = KedgrAppKind.Image, Image = Repository };
        var web = new ContainerResource("web");
        var api = new ContainerResource("api");
        var webImage = new ImageReference(Repository, "web");
        var apiImage = new ImageReference(Repository, "api");

        var versions = KedgrDeploy.Reconcile(manifest, [("web", web, webImage), ("api", api, apiImage)]);

        Assert.Equal([new PlannedVersion("web", web, webImage), new PlannedVersion("api", api, apiImage)], versions);
    }

    [Fact]
    public async Task Publish_hands_its_final_manifest_to_the_project()
    {
        using var model = TestAppModel.Create();
        model.Builder.AddContainerRegistry("registry", "registry.example.com", "acme");
        var project = model.Builder.AddKedgrProject("shop");
        project.ConfigureManifest(manifest =>
        {
            Assert.Null(project.Resource.PublishedManifest);
            Assert.True(manifest.Apps.Remove("worker"));
        });
        model.Builder.AddDockerfile("api", model.NewContextDirectory("api"));
        model.Builder.AddDockerfile("worker", model.NewContextDirectory("worker"));

        Assert.Null(project.Resource.PublishedManifest);

        await model.RunAsync();

        Assert.Equal(["api"], Assert.IsType<KedgrManifest>(project.Resource.PublishedManifest).Apps.Keys);
    }

    [Fact]
    public async Task Remote_image_keeps_the_registry_repository_and_tag()
    {
        using var model = TestAppModel.Create();
        var registry = model.Builder.AddContainerRegistry("registry", "registry.example.com", "acme");
        var api = model.Builder.AddDockerfile("api", model.NewContextDirectory("api"))
            .WithContainerRegistry(registry);
        await using var app = model.Builder.Build();

        var image = await KedgrProjectModel.RemoteImageAsync(api.Resource, model.Builder.ExecutionContext,
            TestContext.Current.CancellationToken);

        Assert.Equal("registry.example.com/acme/api", image.Repository);
        Assert.Equal("latest", image.Tag);
        Assert.Equal("registry.example.com/acme/api:latest", image.Full);
    }

    [Fact]
    public async Task Remote_image_requires_a_registry()
    {
        using var model = TestAppModel.Create();
        var api = model.Builder.AddDockerfile("api", model.NewContextDirectory("api"));
        await using var app = model.Builder.Build();

        var failure = await Assert.ThrowsAsync<DistributedApplicationException>(() =>
            KedgrProjectModel.RemoteImageAsync(api.Resource, model.Builder.ExecutionContext, TestContext.Current.CancellationToken));

        Assert.Equal("Kedgr pulls the image of api from a registry, and the app model names none: add one with AddContainerRegistry.",
            failure.Message);
    }

    [Theory]
    [InlineData("Dev")]
    [InlineData("-dev")]
    [InlineData("dev_1")]
    [InlineData("")]
    [InlineData("0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef")]
    public void WithDeployment_refuses_a_name_Kedgr_refuses(string environment)
    {
        using var model = TestAppModel.Create();
        var project = model.Builder.AddKedgrProject("shop");

        var failure = Assert.Throws<ArgumentException>(() => project.WithDeployment(environment));

        Assert.Equal(
            $"'{environment}' is not a Kedgr environment name: lowercase letters, digits and '-', starting with a letter or digit, up to 63 characters.",
            failure.Message);
    }

    [Theory]
    [InlineData("dev")]
    [InlineData("prod-eu")]
    [InlineData("1")]
    public void WithDeployment_accepts_kedgr_names(string environment)
    {
        using var model = TestAppModel.Create();
        var project = model.Builder.AddKedgrProject("shop");

        Assert.Same(project, project.WithDeployment(environment));
        Assert.Equal(new KedgrDeployTarget(environment, "kedgr"), project.Resource.Deployment);
    }
}

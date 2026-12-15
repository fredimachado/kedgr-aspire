using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Microsoft.Extensions.Logging;

namespace Kedgr.Aspire.Hosting.Tests;

public class PublishGoldenTests
{
    [Fact]
    public async Task ImageAndComposeApps()
    {
        using var model = TestAppModel.Create();
        model.Builder.AddContainerRegistry("registry", "registry.example.com", "acme");
        model.Builder.AddKedgrProject("shop");

        model.Builder.Configuration["Parameters:db-password"] = "test-password";
        var password = model.Builder.AddParameter("db-password", secret: true);
        var signingKey = model.Builder.AddParameter("signing-key",
            new GenerateParameterDefault { MinLength = 32, Special = false }, secret: true);
        var db = model.Builder.AddContainer("db", "postgres", "17-alpine")
            .WithVolume("db-data", "/var/lib/postgresql/data")
            .WithEndpoint(targetPort: 5432, name: "tcp", scheme: "tcp")
            .WithEnvironment("POSTGRES_PASSWORD", password);

        var dbAddress = db.GetEndpoint("tcp").Property(EndpointProperty.HostAndPort);
        var api = model.Builder.AddDockerfile("api", model.NewContextDirectory("api"))
            .WithHttpEndpoint(targetPort: 8080)
            .WithHttpProbe(ProbeType.Readiness, "/health")
            .WithEnvironment("DATABASE_URL", ReferenceExpression.Create($"postgres://app:{password}@{dbAddress}/app"))
            .WithEnvironment("SIGNING_KEY", signingKey)
            .WithArgs("--urls", "http://+:8080")
            .WaitFor(db);
        model.Builder.AddDockerfile("worker", model.NewContextDirectory("worker"))
            .WithEnvironment("API_URL", api.GetEndpoint("http"))
            .WaitFor(api);

        await model.RunAsync();

        Golden.AssertMatches(nameof(ImageAndComposeApps), model.OutputDirectory);
        KedgrCli.AssertValid(model.OutputDirectory);
    }

    [Fact]
    public async Task LeftOutValues()
    {
        using var model = TestAppModel.Create();
        model.Builder.AddContainerRegistry("registry", "registry.example.com", "acme");
        model.Builder.AddKedgrProject("shop");
        var stepLog = RecordingActivityReporter.Install(model.Builder.Services);
        var context = model.NewContextDirectory("api");
        var api = model.Builder.AddDockerfile("api", context)
            .WithHttpEndpoint(targetPort: 8080)
            .WithHttpsEndpoint(targetPort: 8443)
            .WithBindMount(context, "/app/config")
            .WithEnvironment("my:var", "ignored")
            .WithEnvironment("NEWLINE\n", "ignored")
            .WithEnvironment("KEDGR_X", "ignored");
        api.WithEnvironment("HTTPS_URL", api.GetEndpoint("https"));

        await model.RunAsync();

        var warnings = stepLog.Where(entry => entry.Level == LogLevel.Warning).Select(entry => entry.Message).ToArray();
        Assert.Contains(
            "api: left out my:var: a Kedgr variable name starts with a letter or '_' and has only letters, digits, '_', '-' and '.'.",
            warnings);
        Assert.Contains(
            "api: left out NEWLINE\n: a Kedgr variable name starts with a letter or '_' and has only letters, digits, '_', '-' and '.'.",
            warnings);

        Golden.AssertMatches(nameof(LeftOutValues), model.OutputDirectory);
        KedgrCli.AssertValid(model.OutputDirectory);
    }

    [Fact]
    public async Task HyphenAndDotVariableNames()
    {
        using var model = TestAppModel.Create();
        model.Builder.AddContainerRegistry("registry", "registry.example.com", "acme");
        model.Builder.AddKedgrProject("shop");
        var stepLog = RecordingActivityReporter.Install(model.Builder.Services);

        var productApi = model.Builder.AddDockerfile("product-api", model.NewContextDirectory("product-api"))
            .WithHttpEndpoint(targetPort: 8080);
        var signingKey = model.Builder.AddParameter("signing-key",
            new GenerateParameterDefault { MinLength = 32, Special = false }, secret: true);
        model.Builder.AddDockerfile("web", model.NewContextDirectory("web"))
            .WithHttpEndpoint(targetPort: 8080)
            .WithReference(productApi.GetEndpoint("http"))
            .WithEnvironment("discovery.type", "single-node")
            .WithEnvironment("signing-key", signingKey)
            .WithEnvironment("db-url", ReferenceExpression.Create($"postgres://app:{signingKey}@db/app"));
        model.Builder.AddContainer("cache", "redis", "7-alpine")
            .WithReference(productApi.GetEndpoint("http"));

        await model.RunAsync();

        var manifest = File.ReadAllText(Path.Combine(model.OutputDirectory, "kedgr.yml"));
        Assert.Contains("services__product-api__http__0:", manifest, StringComparison.Ordinal);
        Assert.Contains("discovery.type:", manifest, StringComparison.Ordinal);
        Assert.Contains("- signing-key: SIGNING_KEY", manifest, StringComparison.Ordinal);

        var warnings = stepLog.Where(entry => entry.Level == LogLevel.Warning).Select(entry => entry.Message).ToArray();
        Assert.DoesNotContain(warnings, warning => warning.StartsWith("web:", StringComparison.Ordinal));
        Assert.Contains(
            "cache: left out services__product-api__http__0: a Compose app's variable name starts with a letter or '_' and has only letters, digits and '_', because its Compose file reads it as ${NAME}.",
            warnings);

        var compose = File.ReadAllText(Path.Combine(model.OutputDirectory, "compose", "cache.yml"));
        Assert.DoesNotContain("services__product-api", compose, StringComparison.Ordinal);

        Golden.AssertMatches(nameof(HyphenAndDotVariableNames), model.OutputDirectory);
        KedgrCli.AssertValid(model.OutputDirectory);
    }

    [Fact]
    public async Task Customized()
    {
        using var model = TestAppModel.Create();
        model.Builder.AddContainerRegistry("registry", "registry.example.com", "acme");
        model.Builder.AddKedgrProject("shop")
            .ConfigureManifest(manifest =>
            {
                manifest.MinVersion = null;
                manifest.Apps["worker"].Roles["jobs"].Health = new() { Uptime = "20s" };
                manifest.Apps["web"].Roles["web"].Health = new()
                {
                    Test = ["CMD", "wget", "-q", "-O", "/dev/null", "http://127.0.0.1/"],
                    Interval = "5s",
                    Timeout = "3s",
                    StartPeriod = "10s",
                    StartInterval = "1s",
                    Retries = 3,
                };
            })
            .WithRegistryCredential("registry.example.com", "acme", "REGISTRY_TOKEN");
        model.Builder.AddDockerfile("worker", model.NewContextDirectory("worker"))
            .PublishAsKedgrApp(role: "jobs", configure: app => app.Stateful = true);
        model.Builder.AddDockerfile("web", model.NewContextDirectory("web"))
            .WithHttpEndpoint(targetPort: 80);

        await model.RunAsync();

        Golden.AssertMatches(nameof(Customized), model.OutputDirectory);
        KedgrCli.AssertValid(model.OutputDirectory);
    }

    [Fact]
    public async Task Migrations()
    {
        using var model = TestAppModel.Create();
        model.Builder.AddContainerRegistry("registry", "registry.example.com", "acme");
        model.Builder.AddKedgrProject("shop")
            .ConfigureManifest(manifest => manifest.Apps["worker"].Migrations = new()
            {
                Version = ["/app/bin/migrate", "version"],
                Apply = ["/app/bin/migrate", "up"],
                Revert = [],
            });
        model.Builder.AddDockerfile("api", model.NewContextDirectory("api"))
            .WithHttpEndpoint(targetPort: 8080)
            .PublishAsKedgrApp(configure: app => app.Migrations = new()
            {
                Version = ["dotnet", "/app/Api.dll", "migrate", "version"],
                Apply = ["dotnet", "/app/Api.dll", "migrate"],
                Revert = ["dotnet", "/app/Api.dll", "migrate", "down-to", KedgrMigrations.Target],
                Timeout = "2m30s",
                Retries = 2,
            });
        model.Builder.AddDockerfile("worker", model.NewContextDirectory("worker"));

        await model.RunAsync();

        Golden.AssertMatches(nameof(Migrations), model.OutputDirectory);
        KedgrCli.AssertValid(model.OutputDirectory);
    }

    [Fact]
    public async Task Quoting()
    {
        using var model = TestAppModel.Create();
        model.Builder.AddContainerRegistry("registry", "registry.example.com", "acme");
        model.Builder.AddKedgrProject("shop");

        model.Builder.Configuration["Parameters:port"] = "8080";
        var port = model.Builder.AddParameter("port");
        var token = model.Builder.AddParameter("token", secret: true);

        model.Builder.AddDockerfile("api", model.NewContextDirectory("api"))
            .PublishAsKedgrApp(role: "1")
            .WithEnvironment("PORT", port)
            .WithEnvironment("FLAG", "true")
            .WithEnvironment("PRICE", "$5")
            .WithEnvironment("NOTE", "a: b")
            .WithEnvironment("HASH", "#x")
            .WithEnvironment("MIXED", ReferenceExpression.Create($"{token}$"));

        await model.RunAsync();

        Golden.AssertMatches(nameof(Quoting), model.OutputDirectory);
        KedgrCli.AssertValid(model.OutputDirectory);
    }

    [Fact]
    public async Task HttpHealthCheckReadiness()
    {
        using var model = TestAppModel.Create();
        model.Builder.AddContainerRegistry("registry", "registry.example.com", "acme");
        model.Builder.AddKedgrProject("shop");
        var stepLog = RecordingActivityReporter.Install(model.Builder.Services);

        // The default form: GET /health on the role's port, status 200, which Kedgr assumes.
        model.Builder.AddDockerfile("api", model.NewContextDirectory("api"))
            .WithHttpEndpoint(targetPort: 8080)
            .WithHttpHealthCheck("/health");
        // A status other than 200 is written; a path with an underscore still parses.
        model.Builder.AddDockerfile("admin", model.NewContextDirectory("admin"))
            .WithHttpEndpoint(targetPort: 8080)
            .WithHttpHealthCheck("/health_check", statusCode: 204);
        // Kedgr requests the role's port, so a check on another endpoint is left out.
        model.Builder.AddDockerfile("worker", model.NewContextDirectory("worker"))
            .WithHttpEndpoint(targetPort: 8080)
            .WithHttpEndpoint(targetPort: 9000, name: "mgmt")
            .WithHttpHealthCheck("/live", endpointName: "mgmt");
        // A readiness probe wins over a health check.
        model.Builder.AddDockerfile("web", model.NewContextDirectory("web"))
            .WithHttpEndpoint(targetPort: 8080)
            .WithHttpHealthCheck("/healthz")
            .WithHttpProbe(ProbeType.Readiness, "/ready");

        await model.RunAsync();

        var warnings = stepLog.Where(entry => entry.Level == LogLevel.Warning).Select(entry => entry.Message).ToArray();
        Assert.Contains(
            "worker: left out the health check on /live: it targets the endpoint mgmt, and Kedgr readiness requests the role's port 8080.",
            warnings);

        Golden.AssertMatches(nameof(HttpHealthCheckReadiness), model.OutputDirectory);
        KedgrCli.AssertValid(model.OutputDirectory);
    }
}

using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;

var builder = DistributedApplication.CreateBuilder(args);

#pragma warning disable ASPIRECOMPUTE003 // AddContainerRegistry is experimental in Aspire 17
builder.AddContainerRegistry("registry", "ghcr.io", "acme");
#pragma warning restore ASPIRECOMPUTE003
builder.AddKedgrProject("sample")
    .WithDeployment(builder.Configuration["Kedgr:Environment"] ?? "dev");

var dbPassword = builder.AddParameter("db-password", new GenerateParameterDefault { MinLength = 32, Special = false }, secret: true);
var db = builder.AddContainer("db", "postgres", "17-alpine")
    .WithEnvironment("POSTGRES_PASSWORD", dbPassword)
    .WithVolume("db-data", "/var/lib/postgresql/data")
    .WithEndpoint(targetPort: 5432, name: "tcp", scheme: "tcp");

builder.AddDockerfile("web", "web")
    .WithHttpEndpoint(targetPort: 80)
    .WithHttpProbe(ProbeType.Readiness, "/")
    .WithEnvironment("DATABASE_URL", ReferenceExpression.Create(
        $"postgres://postgres:{dbPassword}@{db.GetEndpoint("tcp").Property(EndpointProperty.HostAndPort)}/postgres"))
    .WaitFor(db);

builder.Build().Run();

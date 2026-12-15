# Kedgr.Aspire.Hosting

[![NuGet](https://badgen.net/nuget/v/Kedgr.Aspire.Hosting)](https://www.nuget.org/packages/Kedgr.Aspire.Hosting)

Publishes an Aspire app model as a Kedgr manifest and deploys it with the kedgr CLI.
`aspire publish` writes `kedgr.yml` and one Compose file per Compose app.
`aspire deploy` builds and pushes each image app, then runs `kedgr deploy` with each pushed digest.
`aspire destroy` runs `kedgr destroy` on the same environment.

## Install

```text
dotnet add package Kedgr.Aspire.Hosting
```

Needs Aspire 17 and Kedgr 2.0.0.

## Use

The sample AppHost (`samples/Kedgr.Aspire.Sample.AppHost`) wires the package like this:

```csharp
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
```

`WithDeployment` takes an optional second argument: the kedgr CLI path, a file name on PATH or a full path
(`WithDeployment(environment, kedgrPath)`). The default is `kedgr`.

For a private registry, chain `WithRegistryCredential` on the same `AddKedgrProject` call so the manifest names
the account and the Kedgr secret that holds the password (written as `registries.<host>.username` and
`password_secret`). The agent needs that secret to pull what Aspire pushed:

```csharp
builder.AddKedgrProject("sample")
    .WithDeployment(builder.Configuration["Kedgr:Environment"] ?? "dev")
    .WithRegistryCredential("ghcr.io", "acme", "GHCR_TOKEN");
```

Store the password with Kedgr, bound to that registry host:

```text
kedgr secret set GHCR_TOKEN --registry ghcr.io --project sample -e <env>
```

## Publish

`-o` is relative to the folder you run `aspire` from. Run from the AppHost's folder (or pass `--apphost` with the
AppHost `.csproj` and keep `-o` relative to that working folder). The Aspire CLI writes its own
`aspire.config.json` into the working folder.

```text
aspire publish -o .kedgr
```

That writes into `.kedgr` next to the AppHost. When the app model has more than one compute environment, the
manifest goes to a subfolder of that output named after the Kedgr project (`AddKedgrProject`'s name), for
example `.kedgr/sample`. Commit the generated files. Write `kedgr.<environment>.yml` overlays by hand next to
`kedgr.yml`.

Point Kedgr at that folder with `--manifest-dir`, or run Kedgr from inside it:

```text
kedgr config validate -e dev --manifest-dir .kedgr
```

## How the app model maps

Aspire owns the topology (what runs, how it connects). The overlays own everything that differs per environment.

| Aspire | Kedgr |
| --- | --- |
| `AddKedgrProject("x")` | `project: x`, one manifest |
| A resource Aspire builds (project, Dockerfile, `PublishAsStaticWebsite`) | `kind: image` app; `image` is the registry repository with no tag; one role, default `web` with an HTTP endpoint, else `worker` |
| A resource Aspire pulls (`AddMongoDB`, `AddRabbitMQ`, `AddContainer`) | `kind: compose` app with a generated `compose/<app>.yml`; `stateful: true` when it mounts a volume |
| Secret parameter | Kedgr secret, `UPPER_SNAKE` of the parameter name |
| Generated secret parameter (`GenerateParameterDefault`) | `secrets.<NAME>.generate: {format: alnum}`, so `kedgr setup` can create it |
| Non-secret parameter | its value, read at publish time, in `env.plain` |
| A value that is exactly one secret | `env.secret` entry (`VAR: SECRET` when the names differ) |
| A value built from secrets (connection strings) | `env.template` with `${SECRET}` |
| Endpoint reference | `scheme://host:port` on the environment network: `app-role` for an image role, the app name for a Compose service |
| `WaitFor` | `depends_on` |
| Named volume | role `volumes`, or a Compose volume; the AppHost-path hash Aspire puts in volume names is dropped so the name never changes |
| `WithHttpProbe(ProbeType.Readiness, path)` | role `readiness.path` |
| `WithHttpHealthCheck(path, statusCode)`, when no readiness probe is set | role `readiness.path`, and `readiness.status` when it is not 200; left out, with a warning, when it checks an endpoint other than the role's port |
| Command-line args, container entrypoint | role `command` / `entrypoint`, or the Compose service's |
| `PublishAsKedgrApp(configure: app => app.Migrations = …)` | `apps.<name>.migrations` |

`web` and `worker` are the default role names. `PublishAsKedgrApp(role: …)` sets the role name, which changes both
the manifest key under `roles` and the network alias `<app>-<role>`.

Left out with a warning: bind mounts and anonymous volumes (the package maps named volumes only), and names that
start with `KEDGR_`, which Kedgr reserves. So are variable names that fail Kedgr's rule for the app kind: an
image app's names must match `^[A-Za-z_][A-Za-z0-9_.-]*$`, and a Compose app's must match
`^[A-Za-z_][A-Za-z0-9_]*$`, because its Compose file reads each name as `${NAME}`.

Left out without a warning: a variable whose whole value is a reference to an https endpoint. Nothing on the
network serves TLS. An https endpoint inside a composed value (a `ReferenceExpression`) is still written as
`https://host:port`.

Never generated: `protected`, `replicas`, `resources`, `hostnames`, `ingress`, `backups`, `destinations`,
`alerts`, `probes`, `jobs`, `hooks`. Put those in the hand-written overlays. `ConfigureManifest` and
`PublishAsKedgrApp(configure: …)` can change only what the public model exposes, for example `Health`,
`Migrations`, `Readiness`, `Stateful`, `Volumes` and `Command`.

### Generated-file rules

Every file the publisher writes starts with this marker on line 1:

```text
# Generated from the Aspire app model by Kedgr.Aspire.Hosting. Do not edit: publish again instead.
```

- Files with that marker are the package's. A later publish may overwrite or remove them.
- A generated `compose/<app>.yml` for an app that is gone is removed.
- Hand-written files (no marker on line 1), overlays, other paths, subfolders, non-`.yml` names and links are never
  overwritten or removed.
- A linked `compose` folder is refused before any write.
- Each file is written to a temporary sibling, then moved into place, so a failed write leaves the previous file as it was.
- An interrupted publish can leave a hidden `.<file>.<id>.tmp` next to its target. No later publish reads or removes
  it. It is safe to delete.

### Health

Kedgr needs each image role to have either `health` in the manifest or a `HEALTHCHECK` in the image. Without one,
the deploy fails with `role preflight failed`.

The publisher writes no default `health`; it writes the one you set. Images that .NET projects build have no
`HEALTHCHECK`. Set health on the existing `AddKedgrProject` registration (do not call it a second time), for
example on the sample's `web` app and `web` role:

```csharp
builder.AddKedgrProject("sample")
    .WithDeployment(builder.Configuration["Kedgr:Environment"] ?? "dev")
    .ConfigureManifest(manifest =>
        manifest.Apps["web"].Roles["web"].Health = new() { Uptime = "20s" });
```

A .NET project app is set the same way, with that app's own name and role name in `Apps[…]` and `Roles[…]`. A
Dockerfile app can use a `HEALTHCHECK` instruction instead, as the sample's `web` does when you leave `Health`
unset. Set exactly one of `Test` and `Uptime`.

### Migrations

Migrations are for image apps only. Declare them through `PublishAsKedgrApp`:

```csharp
using Kedgr.Aspire.Hosting;

builder.AddDockerfile("api", "api")
    .PublishAsKedgrApp(configure: app => app.Migrations = new()
    {
        Version = ["/app/bin/migrate", "version"],
        Apply = ["/app/bin/migrate", "up"],
        Revert = ["/app/bin/migrate", "down-to", KedgrMigrations.Target],
        Timeout = "5m",
    });
```

Each command is a full command line. Kedgr replaces the image's entrypoint with the first item. The image must
contain all three commands shown above. `Revert` is optional; when set, Kedgr needs exactly one argument equal to
`KedgrMigrations.Target`. `Timeout` is a Go duration such as `5m`.

The package writes commands, timeout and retries as given, as it does health durations. Run
`kedgr config validate -e dev --manifest-dir .kedgr` to check them. Publish stops when migrations are declared on
a Compose app. It leaves every other migration check to Kedgr.

## Deploy

Run from the AppHost's folder, as with publish. `-o .kedgr` is the same output folder (or `.kedgr/<project>` when
there is more than one compute environment):

```text
aspire deploy -o .kedgr
```

The deploy step builds and pushes each image app, reads each pushed digest from the container runtime's
`RepoDigests` for the pushed tag (after Aspire's push), and runs:

```text
kedgr deploy -e <env> --manifest-dir .kedgr --version <app>=sha256:<64 hex> …
```

with one `--version` per image app the published manifest still has as an image app. Compose apps get none. Only
Docker has been verified for that digest read; Podman has not.

`kedgr deploy` runs migrations as a deploy step. When `apply` fails after its retries, the Aspire deploy step fails and its error message reports kedgr's exit code.

For an image Aspire built in the same run, that digest is the one just pushed. A pulled, partly local
multi-platform image can leave a digest the registry does not have: kedgr then fails to pull it, and never
deploys a wrong image.

Aspire's `deploy-prereq` step gives every built image the same remote tag, `aspire-deploy-<yyyyMMddHHmmss>`, for
that one deploy. It does this only for an image that has no push-options callback. Any
`ContainerImagePushOptionsCallbackAnnotation` (`WithRemoteImageTag`, `WithRemoteImageName`, or one of your own)
makes it skip the image. Such an image keeps the tag its callbacks set, or `latest` when none sets one. Kedgr
deploys by digest, so the tag only names the push. The builds also wait for `deploy-prereq` during
`aspire do push`, so the same tag rule applies there.

An image app that a manifest callback removed is still pushed but not deployed. A callback that changes an image
app's repository stops the deploy. Another spelling of the same repository, such as `acme/web` for
`docker.io/acme/web`, passes. Do not override `image` in overlays of apps Aspire builds: the package reconciles
against the base manifest only, and kedgr would then deploy the digest against the overlay's repository.

The overlay `kedgr.<env>.yml` must already exist in the output folder. A missing overlay stops the deploy before
kedgr runs. kedgr's own stdout and stderr stream into the Aspire step log. kedgr runs with the AppHost's
environment and finds its config and token as it does on the command line: the default per-user config, or
`KEDGR_CONFIG`; then the token from the variable the config entry's `token_env` names, or the OS credential
store. In CI, set `KEDGR_CONFIG` and that token variable. `aspire publish` never runs kedgr.

## Destroy

```text
aspire destroy
```

The destroy step `kedgr-destroy-<project>` runs kedgr twice, with the environment from `WithDeployment` and the
`AddKedgrProject` name as the project:

```text
kedgr destroy -e <env> --project <project> --confirm <project>/<env> --allow-recreate --dry-run
kedgr destroy -e <env> --project <project> --confirm <project>/<env> --allow-recreate
```

The dry run's plan goes to the step log. Then the step asks `Destroy Kedgr environment <project>/<env>?`, as
Aspire's other compute environments do, and runs the destroy only on yes. `aspire destroy --yes` skips the question.
Without `--yes`, a run that cannot ask (`--non-interactive`, which Aspire refuses without `--yes` anyway, or an AppHost
started with no CLI attached) stops before anything is removed. A failing dry run stops it too.

It removes what `kedgr destroy` removes: every app, managed ingress, helper and one-off containers, and images
that nothing else on the agent uses. It keeps secrets, the state database and history, and the Cloudflare tunnel.
Destroy needs neither publish nor a build: kedgr destroy reads no manifest, so the output folder plays no part.

- `--allow-recreate` is always passed. Kedgr requires it when a stateful app (such as the sample's `db`) is among
  the apps, and Aspire's question, or `--yes`, is the confirmation that stands in for it. Volumes are kept, so the
  stateful app's data survives.
- Volumes are kept by default, as in Kedgr. To delete them too, call `WithDestroyVolumes()`:

  ```csharp
  builder.AddKedgrProject("sample")
      .WithDeployment(builder.Configuration["Kedgr:Environment"] ?? "dev")
      .WithDestroyVolumes();
  ```

- The project is the `AddKedgrProject` name. A `ConfigureManifest` callback that changes `manifest.Project` would
  make deploy and destroy target different projects: do not rename the project there.
- kedgr needs an `admin` token for destroy; it finds its config and token as it does for deploy.

## Check the committed manifest in CI

Opt into Aspire's experimental output diffing so CI fails when the AppHost changed but nobody published again:

```csharp
#pragma warning disable ASPIREPIPELINES005 // output diffing is experimental in Aspire 17
builder.WithOutputDiffing();          // adds the step publish-and-diff
#pragma warning restore ASPIREPIPELINES005
```

```text
aspire do publish-and-diff -o .kedgr --non-interactive
```

The check regenerates into the folder, then compares the result against the folder as it was before the run, so CI
checks the committed copy. It needs the same parameters as publish. When a file it compares differs it exits
non-zero and lists the `Added:`, `Changed:` or `Removed:` paths, for example:

```text
Pipeline output changed:
  Changed: kedgr.yml
```

In a Git work tree it compares the tracked files and the untracked files Git does not ignore, using Git's
canonical hashes so CRLF checkouts do not show false drift. Every generated file must be committed, not ignored.

## Not in this release

- Deploying a subset of apps, or a dry run, through `aspire deploy`: use the kedgr CLI.
- Runtimes other than Docker and Podman for reading the digest: Aspire 17's push API returns no digest.
- Deleting the Cloudflare tunnel through `aspire destroy` (`kedgr destroy --tunnel`): use the kedgr CLI.
- A package-owned drift check: Aspire's experimental one is used instead.

## Kedgr limits

- Variable names: an image app keeps Aspire's service discovery variables
  (`services__productdetails-api__http__0`) and dotted names. A Compose app (a resource Aspire pulls) still cannot
  have them, so the package leaves them out of it. Aspire also writes the same endpoint as
  `PRODUCTDETAILS_API_HTTP`, which a Compose app does get.
- One-shot tasks: a container that runs and exits does not fit an image app's role, which must keep running. Put
  one-shots in Compose, or as Kedgr [migrations](#migrations) or hooks.
- Optional secrets: an `AsOptional()` secret parameter must still be set before Kedgr deploys.
- Deploying every app: a first deploy of several image apps needs one `--version app=…` per image app. Later
  deploys can omit an app to keep the version it already runs. `aspire deploy` fills the versions for you.

## Moving from Berthy.Aspire.Hosting

Kedgr was called Berthy up to v1.0.1, and this package was `Berthy.Aspire.Hosting` up to 0.1.2. Neither Kedgr nor
this package reads the old names. To move an AppHost:

1. Move your machine and the server to Kedgr 2.0.0 first. Its
   [release notes](https://github.com/fredimachado/kedgr/releases/tag/v2.0.0) say how.
2. Replace the package reference `Berthy.Aspire.Hosting` with `Kedgr.Aspire.Hosting`.
3. Rename the calls and types in the AppHost: `AddBerthyProject` is `AddKedgrProject`, `PublishAsBerthyApp` is
   `PublishAsKedgrApp`, and every type that started with `Berthy`, such as `BerthyManifest`, starts with `Kedgr`.
   If the AppHost reads `Berthy:Environment` from configuration, as the sample did, rename that key too.
4. In the output folder, delete the generated `berthy.yml` and `compose/*.yml`, and rename each overlay
   `berthy.<environment>.yml` to `kedgr.<environment>.yml`. Files the old package generated are not this
   package's: a publish stops instead of overwriting them.
5. Publish again. The package writes `kedgr.yml` and runs the `kedgr` CLI.

## Versioning

This package is `0.x` while the Aspire pipeline APIs it uses are experimental. `VersionPrefix` is `0.3.0` in the
csproj. CI packs `0.3.0-ci.<run>` and uploads the nupkg as an artifact.

To release, push a tag `v<version>`, for example `v0.2.0` or `v0.3.0-preview.1`. The Release workflow builds,
tests and packs that version, then pushes the package and its symbols to nuget.org through trusted publishing,
with no stored API key. The tag sets the package version; keep `VersionPrefix` ahead of the last release so CI
builds sort after it.

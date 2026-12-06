# Berthy.Aspire.Hosting

Publishes an Aspire app model as a Berthy manifest and deploys it with the berthy CLI.
`aspire publish` writes `berthy.yml` and one Compose file per Compose app.
`aspire deploy` builds and pushes each image app, then runs `berthy deploy` with each pushed digest.
`aspire destroy` runs `berthy destroy` on the same environment.

## Install

```text
dotnet add package Berthy.Aspire.Hosting
```

Needs Aspire 17 and Berthy 1.0.1.

## Use

The sample AppHost (`samples/Berthy.Aspire.Sample.AppHost`) wires the package like this:

```csharp
using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;

var builder = DistributedApplication.CreateBuilder(args);

#pragma warning disable ASPIRECOMPUTE003 // AddContainerRegistry is experimental in Aspire 17
builder.AddContainerRegistry("registry", "ghcr.io", "acme");
#pragma warning restore ASPIRECOMPUTE003
builder.AddBerthyProject("sample")
    .WithDeployment(builder.Configuration["Berthy:Environment"] ?? "dev");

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

`WithDeployment` takes an optional second argument: the berthy CLI path, a file name on PATH or a full path
(`WithDeployment(environment, berthyPath)`). The default is `berthy`.

For a private registry, chain `WithRegistryCredential` on the same `AddBerthyProject` call so the manifest names
the account and the Berthy secret that holds the password (written as `registries.<host>.username` and
`password_secret`). The agent needs that secret to pull what Aspire pushed:

```csharp
builder.AddBerthyProject("sample")
    .WithDeployment(builder.Configuration["Berthy:Environment"] ?? "dev")
    .WithRegistryCredential("ghcr.io", "acme", "GHCR_TOKEN");
```

Store the password with Berthy, bound to that registry host:

```text
berthy secret set GHCR_TOKEN --registry ghcr.io --project sample -e <env>
```

## Publish

`-o` is relative to the folder you run `aspire` from. Run from the AppHost's folder (or pass `--apphost` with the
AppHost `.csproj` and keep `-o` relative to that working folder). The Aspire CLI writes its own
`aspire.config.json` into the working folder.

```text
aspire publish -o .berthy
```

That writes into `.berthy` next to the AppHost. When the app model has more than one compute environment, the
manifest goes to a subfolder of that output named after the Berthy project (`AddBerthyProject`'s name), for
example `.berthy/sample`. Commit the generated files. Write `berthy.<environment>.yml` overlays by hand next to
`berthy.yml`.

Point Berthy at that folder with `--manifest-dir`, or run Berthy from inside it:

```text
berthy config validate -e dev --manifest-dir .berthy
```

## How the app model maps

Aspire owns the topology (what runs, how it connects). The overlays own everything that differs per environment.

| Aspire | Berthy |
| --- | --- |
| `AddBerthyProject("x")` | `project: x`, one manifest |
| A resource Aspire builds (project, Dockerfile, `PublishAsStaticWebsite`) | `kind: image` app; `image` is the registry repository with no tag; one role, default `web` with an HTTP endpoint, else `worker` |
| A resource Aspire pulls (`AddMongoDB`, `AddRabbitMQ`, `AddContainer`) | `kind: compose` app with a generated `compose/<app>.yml`; `stateful: true` when it mounts a volume |
| Secret parameter | Berthy secret, `UPPER_SNAKE` of the parameter name |
| Generated secret parameter (`GenerateParameterDefault`) | `secrets.<NAME>.generate: {format: alnum}`, so `berthy setup` can create it |
| Non-secret parameter | its value, read at publish time, in `env.plain` |
| A value that is exactly one secret | `env.secret` entry (`VAR: SECRET` when the names differ) |
| A value built from secrets (connection strings) | `env.template` with `${SECRET}` |
| Endpoint reference | `scheme://host:port` on the environment network: `app-role` for an image role, the app name for a Compose service |
| `WaitFor` | `depends_on` |
| Named volume | role `volumes`, or a Compose volume; the AppHost-path hash Aspire puts in volume names is dropped so the name never changes |
| `WithHttpProbe(ProbeType.Readiness, path)` | role `readiness.path` |
| `WithHttpHealthCheck(path, statusCode)`, when no readiness probe is set | role `readiness.path`, and `readiness.status` when it is not 200; left out, with a warning, when it checks an endpoint other than the role's port |
| Command-line args, container entrypoint | role `command` / `entrypoint`, or the Compose service's |

`web` and `worker` are the default role names. `PublishAsBerthyApp(role: …)` sets the role name, which changes both
the manifest key under `roles` and the network alias `<app>-<role>`.

Left out with a warning: bind mounts and anonymous volumes (the package maps named volumes only), and names that
start with `BERTHY_`, which Berthy reserves. So are variable names that fail Berthy's rule for the app kind: an
image app's names must match `^[A-Za-z_][A-Za-z0-9_.-]*$`, and a Compose app's must match
`^[A-Za-z_][A-Za-z0-9_]*$`, because its Compose file reads each name as `${NAME}`.

Left out without a warning: a variable whose whole value is a reference to an https endpoint. Nothing on the
network serves TLS. An https endpoint inside a composed value (a `ReferenceExpression`) is still written as
`https://host:port`.

Never generated: `protected`, `replicas`, `resources`, `hostnames`, `ingress`, `backups`, `destinations`,
`alerts`, `probes`, `jobs`, `migrations`, `hooks`. Put those in the hand-written overlays. `ConfigureManifest` and
`PublishAsBerthyApp(configure: …)` can change only what the public model exposes, for example `Health`,
`Readiness`, `Stateful`, `Volumes` and `Command`.

### Generated-file rules

Every file the publisher writes starts with this marker on line 1:

```text
# Generated from the Aspire app model by Berthy.Aspire.Hosting. Do not edit: publish again instead.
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

Berthy needs each image role to have either `health` in the manifest or a `HEALTHCHECK` in the image. Without one,
the deploy fails with `role preflight failed`.

The publisher writes no default `health`; it writes the one you set. Images that .NET projects build have no
`HEALTHCHECK`. Set health on the existing `AddBerthyProject` registration (do not call it a second time), for
example on the sample's `web` app and `web` role:

```csharp
builder.AddBerthyProject("sample")
    .WithDeployment(builder.Configuration["Berthy:Environment"] ?? "dev")
    .ConfigureManifest(manifest =>
        manifest.Apps["web"].Roles["web"].Health = new() { Uptime = "20s" });
```

A .NET project app is set the same way, with that app's own name and role name in `Apps[…]` and `Roles[…]`. A
Dockerfile app can use a `HEALTHCHECK` instruction instead, as the sample's `web` does when you leave `Health`
unset. `Uptime` needs berthy 0.9.0 or later. Set exactly one of `Test` and `Uptime`.

## Deploy

Run from the AppHost's folder, as with publish. `-o .berthy` is the same output folder (or `.berthy/<project>` when
there is more than one compute environment):

```text
aspire deploy -o .berthy
```

The deploy step builds and pushes each image app, reads each pushed digest from the container runtime's
`RepoDigests` for the pushed tag (after Aspire's push), and runs:

```text
berthy deploy -e <env> --manifest-dir .berthy --version <app>=sha256:<64 hex> …
```

with one `--version` per image app the published manifest still has as an image app. Compose apps get none. Only
Docker has been verified for that digest read; Podman has not.

For an image Aspire built in the same run, that digest is the one just pushed. A pulled, partly local
multi-platform image can leave a digest the registry does not have: berthy then fails to pull it, and never
deploys a wrong image.

Aspire's `deploy-prereq` step gives every built image the same remote tag, `aspire-deploy-<yyyyMMddHHmmss>`, for
that one deploy. It does this only for an image that has no push-options callback. Any
`ContainerImagePushOptionsCallbackAnnotation` (`WithRemoteImageTag`, `WithRemoteImageName`, or one of your own)
makes it skip the image. Such an image keeps the tag its callbacks set, or `latest` when none sets one. Berthy
deploys by digest, so the tag only names the push. The builds also wait for `deploy-prereq` during
`aspire do push`, so the same tag rule applies there.

An image app that a manifest callback removed is still pushed but not deployed. A callback that changes an image
app's repository stops the deploy. Another spelling of the same repository, such as `acme/web` for
`docker.io/acme/web`, passes. Do not override `image` in overlays of apps Aspire builds: the package reconciles
against the base manifest only, and berthy would then deploy the digest against the overlay's repository.

The overlay `berthy.<env>.yml` must already exist in the output folder. A missing overlay stops the deploy before
berthy runs. berthy's own stdout and stderr stream into the Aspire step log. berthy runs with the AppHost's
environment and finds its config and token as it does on the command line: the default per-user config, or
`BERTHY_CONFIG`; then the token from the variable the config entry's `token_env` names, or the OS credential
store. In CI, set `BERTHY_CONFIG` and that token variable. `aspire publish` never runs berthy.

## Destroy

```text
aspire destroy
```

The destroy step `berthy-destroy-<project>` runs berthy twice, with the environment from `WithDeployment` and the
`AddBerthyProject` name as the project:

```text
berthy destroy -e <env> --project <project> --confirm <project>/<env> --allow-recreate --dry-run
berthy destroy -e <env> --project <project> --confirm <project>/<env> --allow-recreate
```

The dry run's plan goes to the step log. Then the step asks `Destroy Berthy environment <project>/<env>?`, as
Aspire's other compute environments do, and runs the destroy only on yes. `aspire destroy --yes` skips the question.
Without `--yes`, a run that cannot ask (`--non-interactive`, which Aspire refuses without `--yes` anyway, or an AppHost
started with no CLI attached) stops before anything is removed. A failing dry run stops it too.

It removes what `berthy destroy` removes: every app, managed ingress, helper and one-off containers, and images
that nothing else on the agent uses. It keeps secrets, the state database and history, and the Cloudflare tunnel.
Destroy needs neither publish nor a build: berthy destroy reads no manifest, so the output folder plays no part.

- `--allow-recreate` is always passed. Berthy requires it when a stateful app (such as the sample's `db`) is among
  the apps, and Aspire's question, or `--yes`, is the confirmation that stands in for it. Volumes are kept, so the
  stateful app's data survives.
- Volumes are kept by default, as in Berthy. To delete them too, call `WithDestroyVolumes()`:

  ```csharp
  builder.AddBerthyProject("sample")
      .WithDeployment(builder.Configuration["Berthy:Environment"] ?? "dev")
      .WithDestroyVolumes();
  ```

- The project is the `AddBerthyProject` name. A `ConfigureManifest` callback that changes `manifest.Project` would
  make deploy and destroy target different projects: do not rename the project there.
- berthy needs an `admin` token for destroy; it finds its config and token as it does for deploy.

## Check the committed manifest in CI

Opt into Aspire's experimental output diffing so CI fails when the AppHost changed but nobody published again:

```csharp
#pragma warning disable ASPIREPIPELINES005 // output diffing is experimental in Aspire 17
builder.WithOutputDiffing();          // adds the step publish-and-diff
#pragma warning restore ASPIREPIPELINES005
```

```text
aspire do publish-and-diff -o .berthy --non-interactive
```

The check regenerates into the folder, then compares the result against the folder as it was before the run, so CI
checks the committed copy. It needs the same parameters as publish. When a file it compares differs it exits
non-zero and lists the `Added:`, `Changed:` or `Removed:` paths, for example:

```text
Pipeline output changed:
  Changed: berthy.yml
```

In a Git work tree it compares the tracked files and the untracked files Git does not ignore, using Git's
canonical hashes so CRLF checkouts do not show false drift. Every generated file must be committed, not ignored.

## Not in this release

- Deploying a subset of apps, or a dry run, through `aspire deploy`: use the berthy CLI.
- Runtimes other than Docker and Podman for reading the digest: Aspire 17's push API returns no digest.
- Deleting the Cloudflare tunnel through `aspire destroy` (`berthy destroy --tunnel`): use the berthy CLI.
- A package-owned drift check: Aspire's experimental one is used instead.

## Berthy limits

- Variable names: since Berthy 1.0.1 an image app keeps Aspire's service discovery variables
  (`services__productdetails-api__http__0`) and dotted names. A Compose app (a resource Aspire pulls) still cannot
  have them, so the package leaves them out of it. Aspire also writes the same endpoint as
  `PRODUCTDETAILS_API_HTTP`, which a Compose app does get.
- One-shot tasks: a container that runs and exits does not fit an image app's role, which must keep running. Put
  one-shots in Compose, or as Berthy migrations or hooks.
- Optional secrets: an `AsOptional()` secret parameter must still be set before Berthy deploys.
- Deploying every app: a first deploy of several image apps needs one `--version app=…` per image app. Later
  deploys can omit an app to keep the version it already runs. `aspire deploy` fills the versions for you.

## Versioning

This package is `0.x` while the Aspire pipeline APIs it uses are experimental. `VersionPrefix` is `0.1.0` in the
csproj. CI packs `0.1.0-ci.<run>` and uploads the nupkg as an artifact.

To release, push a tag `v<version>`, for example `v0.1.0` or `v0.2.0-preview.1`. The Release workflow builds,
tests and packs that version, then pushes the package and its symbols to nuget.org through trusted publishing,
with no stored API key. The tag sets the package version; keep `VersionPrefix` ahead of the last release so CI
builds sort after it.

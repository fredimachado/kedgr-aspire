namespace Kedgr.Aspire.Hosting;

// The part of the Kedgr manifest that the Aspire app model can say anything about. Everything else
// (protected, replicas, hostnames, ingress, backups, alerts, probes, jobs) is per environment and lives
// in the hand-written overlays, kedgr.<environment>.yml.

/// <summary>The generated base manifest, <c>kedgr.yml</c>.</summary>
public sealed class KedgrManifest
{
    /// <summary>The manifest's <c>project</c> name, which prefixes service names and the default Compose project names. An app's <c>project_name</c> overrides its Compose project name.</summary>
    public required string Project { get; set; }

    /// <summary>The oldest Kedgr release the manifest needs, such as <c>2.0.0</c>.</summary>
    public string? MinVersion { get; set; }

    /// <summary>Credentials under <c>registries</c>, keyed by registry host.</summary>
    public SortedDictionary<string, KedgrRegistry> Registries { get; } = new(StringComparer.Ordinal);

    /// <summary>Secrets Kedgr may generate, by name.</summary>
    public SortedDictionary<string, KedgrSecret> Secrets { get; } = new(StringComparer.Ordinal);

    /// <summary>Image and Compose apps under <c>apps</c>, keyed by app name.</summary>
    public SortedDictionary<string, KedgrApp> Apps { get; } = new(StringComparer.Ordinal);
}

/// <summary>Credentials Kedgr uses to pull private images from a registry.</summary>
public sealed class KedgrRegistry
{
    /// <summary>The registry account in <c>username</c>.</summary>
    public required string Username { get; set; }

    /// <summary>The Kedgr secret named in <c>password_secret</c>, which holds the registry token.</summary>
    public required string PasswordSecret { get; set; }
}

/// <summary>A secret generation rule under <c>secrets</c>.</summary>
public sealed class KedgrSecret
{
    /// <summary><c>hex</c>, <c>base64</c> or <c>alnum</c>.</summary>
    public required string Format { get; set; }

    /// <summary>The number of random bytes for <c>hex</c> and <c>base64</c> or characters for <c>alnum</c>. Writes <c>generate.bytes</c>.</summary>
    public int Bytes { get; set; } = 32;
}

/// <summary>The deployment type written to an app's <c>kind</c>.</summary>
public enum KedgrAppKind
{
    /// <summary>Kedgr deploys a versioned container image.</summary>
    Image,

    /// <summary>Kedgr deploys the services from a Compose file.</summary>
    Compose,
}

/// <summary>An image or Compose app in the Kedgr manifest.</summary>
public sealed class KedgrApp
{
    /// <summary>How Kedgr deploys this app, as specified by <c>kind</c>.</summary>
    public required KedgrAppKind Kind { get; set; }

    /// <summary>The image repository of an image app, with no tag or digest.</summary>
    public string? Image { get; set; }

    /// <summary>The Compose file of a Compose app, relative to the manifest directory.</summary>
    public string? File { get; set; }

    /// <summary>Marks a Compose app that holds persistent data as <c>stateful</c>.</summary>
    public bool Stateful { get; set; }

    /// <summary>Other Kedgr apps this app depends on, by name, under <c>depends_on</c>.</summary>
    public SortedSet<string> DependsOn { get; } = new(StringComparer.Ordinal);

    /// <summary>Environment variables Kedgr supplies to the app through <c>env</c>.</summary>
    public KedgrEnv Env { get; } = new();

    /// <summary>Container roles for an image app, keyed by name under <c>roles</c>.</summary>
    public SortedDictionary<string, KedgrRole> Roles { get; } = new(StringComparer.Ordinal);

    /// <summary>Database migrations of an image app, written to <c>migrations</c>; Kedgr runs them as a deploy step.</summary>
    public KedgrMigrations? Migrations { get; set; }
}

/// <summary>
/// The commands Kedgr runs in one-off containers of the app's image. Each is a full command line:
/// Kedgr replaces the image's entrypoint with the first item.
/// Commands, timeout and retries are written as given:
/// <c>kedgr config validate</c> and the agent check them.
/// </summary>
public sealed class KedgrMigrations
{
    /// <summary>The argument of <see cref="Revert"/> that Kedgr replaces with the schema state to return to.</summary>
    public const string Target = "{target}";

    /// <summary>Prints one line naming the current schema state, written to <c>migrations.version</c>.</summary>
    public required List<string> Version { get; set; }

    /// <summary>Brings the schema to the latest state the image knows, written to <c>migrations.apply</c>.</summary>
    public required List<string> Apply { get; set; }

    /// <summary>Brings the schema back to a state, written to <c>migrations.revert</c>; Kedgr needs exactly one argument that is <see cref="Target"/>. Null or empty writes no <c>revert</c>.</summary>
    public List<string>? Revert { get; set; }

    /// <summary>The time limit of each command as a Go duration such as <c>5m</c>, written to <c>migrations.timeout</c>. Null leaves Kedgr's default.</summary>
    public string? Timeout { get; set; }

    /// <summary>How many times a failed apply runs again, written to <c>migrations.retries</c>. Null leaves Kedgr's default.</summary>
    public int? Retries { get; set; }
}

/// <summary>The literal values, secret references and templates in an app's <c>env</c>.</summary>
public sealed class KedgrEnv
{
    /// <summary>Literal values under <c>env.plain</c>, keyed by variable name.</summary>
    public SortedDictionary<string, string> Plain { get; } = new(StringComparer.Ordinal);

    /// <summary>Variable to secret name.</summary>
    public SortedDictionary<string, string> Secret { get; } = new(StringComparer.Ordinal);

    /// <summary>Variable to template, with <c>${SECRET}</c> references.</summary>
    public SortedDictionary<string, string> Template { get; } = new(StringComparer.Ordinal);

    /// <summary>Variable names across the plain, secret and template entries.</summary>
    public IEnumerable<string> Names => Plain.Keys.Concat(Secret.Keys).Concat(Template.Keys);
}

/// <summary>A named container role in a Kedgr image app.</summary>
public sealed class KedgrRole
{
    /// <summary>The container port Kedgr uses for this role when <c>port</c> is set.</summary>
    public int? Port { get; set; }

    /// <summary>The container entrypoint override, written to <c>entrypoint</c>.</summary>
    public List<string>? Entrypoint { get; set; }

    /// <summary>The container command override, written to <c>command</c>.</summary>
    public List<string>? Command { get; set; }

    /// <summary>Container volume mounts Kedgr applies to this role through <c>volumes</c>.</summary>
    public List<string> Volumes { get; } = [];

    /// <summary>The HTTP readiness check Kedgr runs for the role when <c>readiness</c> is set.</summary>
    public KedgrReadiness? Readiness { get; set; }

    /// <summary>The health check Kedgr gives the role's containers through <c>health</c>; when null, the image's own HEALTHCHECK applies.</summary>
    public KedgrHealth? Health { get; set; }
}

/// <summary>
/// The health check for a Kedgr image role. Set exactly one of Test and Uptime; Kedgr refuses both or neither.
/// Durations are written as given, such as <c>20s</c>:
/// <c>kedgr config validate</c> and the agent check them.
/// </summary>
public sealed class KedgrHealth
{
    /// <summary>The command Docker runs in the container, written to <c>health.test</c>; it starts with <c>CMD</c> or <c>CMD-SHELL</c>, and exit code 0 means healthy.</summary>
    public List<string>? Test { get; set; }

    /// <summary>How long each Swarm task must stay running before Kedgr counts it as ready, written to <c>health.uptime</c>; Kedgr then disables Docker's check for the role.</summary>
    public string? Uptime { get; set; }

    /// <summary>The time between Docker command checks, written to <c>health.interval</c>.</summary>
    public string? Interval { get; set; }

    /// <summary>The longest one Docker command check may take, written to <c>health.timeout</c>.</summary>
    public string? Timeout { get; set; }

    /// <summary>The grace time after the container starts, written to <c>health.start_period</c>; Docker ignores failed checks during it.</summary>
    public string? StartPeriod { get; set; }

    /// <summary>The time between command checks during the start period, written to <c>health.start_interval</c>.</summary>
    public string? StartInterval { get; set; }

    /// <summary>The failed command checks in a row before Docker marks the container unhealthy, written to <c>health.retries</c>.</summary>
    public int? Retries { get; set; }
}

/// <summary>The HTTP readiness check for a Kedgr image role.</summary>
public sealed class KedgrReadiness
{
    /// <summary>The HTTP path Kedgr probes, written to <c>readiness.path</c>.</summary>
    public required string Path { get; set; }

    /// <summary>The status that counts as ready, written to <c>readiness.status</c>. Kedgr's default is 200.</summary>
    public int? Status { get; set; }
}

using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Pipelines;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Kedgr.Aspire.Hosting;

/// <summary>
/// Turns the app model into <c>kedgr.yml</c> and one Compose file per Compose app.
/// </summary>
/// <remarks>
/// Resources Aspire builds (projects, Dockerfiles) become image apps: CI pushes their images and Kedgr deploys a
/// version of each. Resources Aspire pulls (MongoDB, RabbitMQ, ...) become Compose apps, stateful when they hold a
/// volume. Every value lives in the manifest: a parameter marked secret becomes a Kedgr secret, a value built from
/// one (a connection string) becomes a template, and an endpoint becomes the name Kedgr gives it on the network.
/// </remarks>
internal sealed partial class KedgrPublisher(KedgrProjectResource project, PipelineStepContext context)
{
    public const string ManifestFileName = "kedgr.yml";

    // Line 1 of every file the publisher writes. Never change it: it is how a later publish recognises its own files.
    internal const string GeneratedMarker =
        "# Generated from the Aspire app model by Kedgr.Aspire.Hosting. Do not edit: publish again instead.";

    private const string Header =
        GeneratedMarker + "\n" +
        "# Settings that differ per environment (protected, replicas, hostnames, ingress, backups, alerts)\n" +
        "# belong in kedgr.<environment>.yml next to this file.\n";

    internal const string ComposeDirectory = "compose";

    // By name, as Aspire's own publishers do: an endpoint can point at another instance of the same resource.
    private readonly Dictionary<IResource, Planned> _planned = new(ByName.Instance);

    private sealed class ByName : IEqualityComparer<IResource>
    {
        public static readonly ByName Instance = new();

        public bool Equals(IResource? x, IResource? y) =>
            string.Equals(x?.Name, y?.Name, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode(IResource obj) => StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Name);
    }
    private readonly SortedDictionary<string, KedgrSecret> _generated = new(StringComparer.Ordinal);
    private readonly List<string> _warnings = [];
    private readonly PortAllocator _ports = new();

    // Built in full before anything is written, so the preflight can refuse before the first write.
    private readonly List<(string Path, string Content)> _composeWrites = [];

    // Names written this run. Ignoring case keeps a current app's file on a case-sensitive file system too.
    private readonly HashSet<string> _composeFiles = new(StringComparer.OrdinalIgnoreCase);

    private CancellationToken Ct => context.CancellationToken;

    private sealed record Planned(
        IResource Resource,
        string App,
        string Role,
        string Host,
        Dictionary<string, (string Scheme, int Port)> Endpoints);

    public async Task PublishAsync()
    {
        if (!context.ExecutionContext.IsPublishMode)
        {
            return;
        }

        var projectName = project.Name.ToLowerInvariant();
        RequireIdentifier(projectName, "project name");

        foreach (var resource in project.Members(context.Model))
        {
            Plan(resource);
        }

        var outputDirectory = project.ManifestDirectory(context);
        Directory.CreateDirectory(outputDirectory);

        var manifest = new KedgrManifest { Project = projectName, MinVersion = "2.0.0" };
        foreach (var planned in _planned.Values.OrderBy(p => p.App, StringComparer.Ordinal))
        {
            manifest.Apps[planned.App] = await BuildAppAsync(planned, outputDirectory).ConfigureAwait(false);
        }

        foreach (var (name, secret) in _generated)
        {
            manifest.Secrets[name] = secret;
        }

        foreach (var (host, credential) in project.RegistryCredentials)
        {
            manifest.Registries[host] = credential;
        }

        foreach (var configure in project.ManifestCallbacks)
        {
            configure(manifest);
        }

        RequireMigrationsOnImageApps(manifest);

        var path = Path.Combine(outputDirectory, ManifestFileName);
        var manifestContent = Header + Yaml.Write(ToYaml(manifest));

        GeneratedFiles.Preflight(outputDirectory, [.. _composeWrites.Select(write => write.Path), path]);
        if (_composeWrites.Count > 0)
        {
            Directory.CreateDirectory(Path.Combine(outputDirectory, ComposeDirectory));
        }

        foreach (var (composePath, content) in _composeWrites)
        {
            await WriteAsync(composePath, content).ConfigureAwait(false);
            _composeFiles.Add(Path.GetFileName(composePath));
        }

        await WriteAsync(path, manifestContent).ConfigureAwait(false);
        project.PublishedManifest = manifest;

        // After the writes, so a publish that stops part-way leaves only extra stale files, and the next one converges.
        RemoveStaleComposeFiles(outputDirectory);

        foreach (var warning in _warnings)
        {
            context.ReportingStep.Log(LogLevel.Warning, warning);
        }

        context.ReportingStep.Log(LogLevel.Information, $"Wrote {path} with {manifest.Apps.Count} apps.");
        context.Summary.Add("Kedgr manifest", path);
    }

    private void Plan(IResource resource)
    {
        var app = KedgrNaming.AppName(resource);
        RequireIdentifier(app, $"app name of {resource.Name}");
        var role = KedgrNaming.RoleName(resource);
        RequireIdentifier(role, $"role name of {resource.Name}");

        var endpoints = new Dictionary<string, (string, int)>(StringComparer.Ordinal);
        foreach (var resolved in resource.ResolveEndpoints(_ports))
        {
            endpoints[resolved.Endpoint.Name] =
                (resolved.Endpoint.UriScheme, resolved.TargetPort.Value ?? KedgrNaming.DefaultContainerPort);
        }

        _planned[resource] = new Planned(resource, app, role, KedgrNaming.HostName(resource), endpoints);
    }

    private async Task<KedgrApp> BuildAppAsync(Planned planned, string outputDirectory)
    {
        var resource = planned.Resource;
        var isImage = KedgrNaming.IsImageApp(resource);
        var app = new KedgrApp { Kind = isImage ? KedgrAppKind.Image : KedgrAppKind.Compose };

        await MapEnvironmentAsync(planned, app.Env, isImage).ConfigureAwait(false);

        foreach (var wait in resource.Annotations.OfType<WaitAnnotation>())
        {
            if (_planned.TryGetValue(wait.Resource, out var dependency) && dependency != planned)
            {
                app.DependsOn.Add(dependency.App);
            }
        }

        var args = await ArgumentsAsync(planned).ConfigureAwait(false);
        var entrypoint = resource is ContainerResource { Entrypoint: { } e } ? new List<string> { e } : null;
        var volumes = Volumes(planned);

        if (isImage)
        {
            var image = await KedgrProjectModel.RemoteImageAsync(resource, context.ExecutionContext, Ct).ConfigureAwait(false);
            app.Image = image.Repository;
            var port = PrimaryPort(planned);
            var role = new KedgrRole
            {
                Port = port,
                Entrypoint = entrypoint,
                Command = args.Count > 0 ? args : null,
                Readiness = Readiness(planned, port),
            };
            role.Volumes.AddRange(volumes.Select(v => $"{v.Name}:{v.Target}{(v.ReadOnly ? ":ro" : "")}"));
            app.Roles[planned.Role] = role;
        }
        else
        {
            app.File = $"{ComposeDirectory}/{planned.App}.yml";
            app.Stateful = volumes.Count > 0;
            var compose = ComposeFile(planned, app.Env.Names, entrypoint, args, volumes);
            _composeWrites.Add((Path.Combine(outputDirectory, ComposeDirectory, $"{planned.App}.yml"), Header + Yaml.Write(compose)));
        }

        foreach (var annotation in resource.Annotations.OfType<KedgrAppAnnotation>())
        {
            foreach (var configure in annotation.Callbacks)
            {
                configure(app);
            }
        }

        return app;
    }

    // ---- Environment and values ------------------------------------------------------------------------------

    private async Task MapEnvironmentAsync(Planned planned, KedgrEnv env, bool isImage)
    {
        var resource = planned.Resource;
        var variables = new Dictionary<string, object>(StringComparer.Ordinal);
        if (resource.TryGetAnnotationsOfType<EnvironmentCallbackAnnotation>(out var callbacks))
        {
            var callbackContext = new EnvironmentCallbackContext(context.ExecutionContext, resource, variables, Ct);
            foreach (var callback in callbacks)
            {
                await callback.Callback(callbackContext).ConfigureAwait(false);
            }
        }

        foreach (var (name, raw) in variables.OrderBy(v => v.Key, StringComparer.Ordinal))
        {
            // Nothing on the network serves TLS (a .NET container listens on plain HTTP), so a reference to an
            // https endpoint points nowhere.
            if (raw is EndpointReference { Scheme: "https" })
            {
                continue;
            }

            if (!(isImage ? ImageVarName() : EnvName()).IsMatch(name))
            {
                Warn(isImage
                    ? $"{planned.App}: left out {name}: a Kedgr variable name starts with a letter or '_' and has only letters, digits, '_', '-' and '.'."
                    : $"{planned.App}: left out {name}: a Compose app's variable name starts with a letter or '_' and has only letters, digits and '_', because its Compose file reads it as ${{NAME}}.");
                continue;
            }

            if (name.StartsWith("KEDGR_", StringComparison.Ordinal))
            {
                Warn($"{planned.App}: left out {name}: Kedgr reserves names that start with KEDGR_.");
                continue;
            }

            KedgrValue value;
            try
            {
                value = await MapAsync(raw, $"{planned.App}: {name}").ConfigureAwait(false);
            }
            catch (NotSupportedException ex)
            {
                Warn($"{planned.App}: left out {name}: {ex.Message}");
                continue;
            }

            if (!value.HasSecret)
            {
                env.Plain[name] = value.Text;
            }
            else if (value.WholeSecret is { } secret)
            {
                env.Secret[name] = secret;
            }
            else
            {
                env.Template[name] = value.Template;
            }
        }
    }

    private async Task<List<string>> ArgumentsAsync(Planned planned)
    {
        var raw = new List<object>();
        if (planned.Resource.TryGetAnnotationsOfType<CommandLineArgsCallbackAnnotation>(out var callbacks))
        {
            var callbackContext = new CommandLineArgsCallbackContext(raw, planned.Resource, Ct)
            {
                ExecutionContext = context.ExecutionContext,
            };
            foreach (var callback in callbacks)
            {
                await callback.Callback(callbackContext).ConfigureAwait(false);
            }
        }

        var args = new List<string>();
        foreach (var arg in raw)
        {
            var value = await MapAsync(arg, $"{planned.App}: argument").ConfigureAwait(false);
            if (value.HasSecret)
            {
                throw new DistributedApplicationException(
                    $"{planned.App}: an argument holds a secret, and Kedgr passes secrets only as environment variables.");
            }

            args.Add(value.Text);
        }

        return args;
    }

    private async Task<KedgrValue> MapAsync(object? value, string where)
    {
        switch (value)
        {
            case null:
                return KedgrValue.Literal("");
            case string s:
                return KedgrValue.Literal(s);
            case ParameterResource parameter:
                return await ParameterAsync(parameter, where).ConfigureAwait(false);
            case EndpointReference endpoint:
                return KedgrValue.Literal(EndpointProperty(endpoint, global::Aspire.Hosting.ApplicationModel.EndpointProperty.Url));
            case EndpointReferenceExpression expression:
                return KedgrValue.Literal(EndpointProperty(expression.Endpoint, expression.Property));
            case ConnectionStringReference reference:
                return await MapAsync(reference.ConnectionStringExpression, where).ConfigureAwait(false);
            case IResourceWithConnectionString withConnectionString:
                return await MapAsync(withConnectionString.ConnectionStringExpression, where).ConfigureAwait(false);
            case ReferenceExpression expression:
                return await ExpressionAsync(expression, where).ConfigureAwait(false);
            case ContainerPortReference:
                return KedgrValue.Literal(KedgrNaming.DefaultContainerPort.ToString(CultureInfo.InvariantCulture));
            case bool b:
                return KedgrValue.Literal(b ? "true" : "false");
            case IFormattable formattable:
                return KedgrValue.Literal(formattable.ToString(null, CultureInfo.InvariantCulture));
            default:
                throw new NotSupportedException($"Kedgr cannot hold a value of type {value.GetType().Name}.");
        }
    }

    private async Task<KedgrValue> ParameterAsync(ParameterResource parameter, string where)
    {
        if (!parameter.Secret)
        {
            var text = await parameter.GetValueAsync(Ct).ConfigureAwait(false)
                ?? throw new NotSupportedException($"parameter {parameter.Name} has no value to write into the manifest.");
            return KedgrValue.Literal(text);
        }

        var name = KedgrNaming.SecretName(parameter);
        if (!EnvName().IsMatch(name))
        {
            throw new NotSupportedException($"parameter {parameter.Name} gives the secret name {name}, which Kedgr refuses.");
        }

        if (!parameter.Required)
        {
            Warn($"The parameter {parameter.Name} is optional in Aspire, but Kedgr deploys an app only when every secret it reads is set: set {name} in each environment.");
        }

        if (parameter.Default is GenerateParameterDefault generate)
        {
            // alnum needs no URL encoding, so a generated password is safe inside a connection string template.
            _generated[name] = new KedgrSecret { Format = "alnum", Bytes = Math.Clamp(Math.Max(generate.MinLength, 32), 16, 256) };
        }

        return KedgrValue.Secret(name);
    }

    private async Task<KedgrValue> ExpressionAsync(ReferenceExpression expression, string where)
    {
        if (expression.IsConditional)
        {
            var condition = await expression.Condition!.GetValueAsync(Ct).ConfigureAwait(false);
            var branch = string.Equals(condition, expression.MatchValue, StringComparison.OrdinalIgnoreCase)
                ? expression.WhenTrue!
                : expression.WhenFalse!;
            return await MapAsync(branch, where).ConfigureAwait(false);
        }

        var parts = new List<KedgrValue>();
        var literal = new StringBuilder();
        var format = expression.Format;
        for (var i = 0; i < format.Length; i++)
        {
            var c = format[i];
            if (c == '{' && i + 1 < format.Length && format[i + 1] == '{')
            {
                literal.Append('{');
                i++;
            }
            else if (c == '}' && i + 1 < format.Length && format[i + 1] == '}')
            {
                literal.Append('}');
                i++;
            }
            else if (c == '{')
            {
                var close = format.IndexOf('}', i);
                var token = format[(i + 1)..close];
                var colon = token.IndexOf(':', StringComparison.Ordinal);
                var index = int.Parse(colon < 0 ? token : token[..colon], CultureInfo.InvariantCulture);
                parts.Add(KedgrValue.Literal(literal.ToString()));
                literal.Clear();

                var value = await MapAsync(expression.ValueProviders[index], where).ConfigureAwait(false);
                var stringFormat = expression.StringFormats[index];
                if (stringFormat == "uri")
                {
                    if (value.HasSecret)
                    {
                        // A generated alnum value needs no encoding; a value someone sets might.
                        foreach (var secret in value.SecretNames.Where(s => !_generated.ContainsKey(s)))
                        {
                            Warn($"Kedgr puts the secret {secret} into a URL without encoding it: give it a value with no reserved characters such as @, / or :.");
                        }
                    }
                    else
                    {
                        value = KedgrValue.Literal(Uri.EscapeDataString(value.Text));
                    }
                }
                else if (stringFormat is not null)
                {
                    throw new NotSupportedException($"the format '{stringFormat}' has no Kedgr equivalent.");
                }

                parts.Add(value);
                i = close;
            }
            else
            {
                literal.Append(c);
            }
        }

        parts.Add(KedgrValue.Literal(literal.ToString()));
        return KedgrValue.Concat(parts);
    }

    private string EndpointProperty(EndpointReference endpoint, EndpointProperty property)
    {
        if (!_planned.TryGetValue(endpoint.Resource, out var target) ||
            !target.Endpoints.TryGetValue(endpoint.EndpointName, out var e))
        {
            throw new NotSupportedException(
                $"the endpoint {endpoint.EndpointName} of {endpoint.Resource.Name} is not part of the Kedgr project.");
        }

        var port = e.Port.ToString(CultureInfo.InvariantCulture);
        return property switch
        {
            global::Aspire.Hosting.ApplicationModel.EndpointProperty.Url => $"{e.Scheme}://{target.Host}:{port}",
            global::Aspire.Hosting.ApplicationModel.EndpointProperty.Host or
            global::Aspire.Hosting.ApplicationModel.EndpointProperty.IPV4Host => target.Host,
            global::Aspire.Hosting.ApplicationModel.EndpointProperty.Port or
            global::Aspire.Hosting.ApplicationModel.EndpointProperty.TargetPort => port,
            global::Aspire.Hosting.ApplicationModel.EndpointProperty.HostAndPort => $"{target.Host}:{port}",
            global::Aspire.Hosting.ApplicationModel.EndpointProperty.Scheme => e.Scheme,
            global::Aspire.Hosting.ApplicationModel.EndpointProperty.TlsEnabled => endpoint.TlsEnabled ? "True" : "False",
            _ => throw new NotSupportedException(
                $"the endpoint property {property} needs a browser-facing address, which only an environment overlay knows."),
        };
    }

    // ---- Images, ports, volumes, probes ------------------------------------------------------------------------

    private static int? PrimaryPort(Planned planned)
    {
        if (planned.Endpoints.TryGetValue("http", out var http))
        {
            return http.Port;
        }

        var first = planned.Endpoints.Values.Where(e => e.Scheme is "http" or "https").Select(e => (int?)e.Port).FirstOrDefault();
        return first ?? planned.Endpoints.Values.Select(e => (int?)e.Port).FirstOrDefault();
    }

    // A readiness probe (WithHttpProbe) wins. Otherwise an HTTP health check (WithHttpHealthCheck) becomes readiness,
    // so Kedgr waits for the same check Aspire's WaitFor does.
    private KedgrReadiness? Readiness(Planned planned, int? port)
    {
        var probe = planned.Resource.Annotations.OfType<EndpointProbeAnnotation>()
            .FirstOrDefault(p => p.Type == ProbeType.Readiness);
        if (probe is not null)
        {
            return new KedgrReadiness { Path = probe.Path };
        }

        foreach (var check in planned.Resource.Annotations.OfType<HealthCheckAnnotation>())
        {
            if (HttpHealthCheck(planned, check.Key) is not var (endpoint, path, status))
            {
                continue;
            }

            if (planned.Endpoints[endpoint].Port != port)
            {
                Warn($"{planned.App}: left out the health check on {path}: it targets the endpoint {endpoint}, and Kedgr readiness requests the role's port {port}.");
                continue;
            }

            return new KedgrReadiness { Path = path, Status = status == 200 ? null : status };
        }

        return null;
    }

    // Aspire keeps no public record of an HTTP health check's endpoint, path or status: only the key
    // WithHttpHealthCheck gives it, "<resource>_<endpoint>_<path>_<status>_check". A key of another shape (a health
    // check added with WithHealthCheck) matches no endpoint of the resource and is skipped.
    private static (string Endpoint, string Path, int Status)? HttpHealthCheck(Planned planned, string key)
    {
        foreach (var endpoint in planned.Endpoints.Keys.OrderByDescending(e => e.Length))
        {
            var prefix = $"{planned.Resource.Name}_{endpoint}_";
            if (!key.StartsWith(prefix, StringComparison.Ordinal))
            {
                continue;
            }

            var match = HttpHealthCheckRest().Match(key[prefix.Length..]);
            if (match.Success)
            {
                return (endpoint, match.Groups["path"].Value, int.Parse(match.Groups["status"].Value, CultureInfo.InvariantCulture));
            }
        }

        return null;
    }

    private sealed record VolumeMount(string Name, string Target, bool ReadOnly);

    private List<VolumeMount> Volumes(Planned planned)
    {
        var volumes = new List<VolumeMount>();
        if (!planned.Resource.TryGetContainerMounts(out var mounts))
        {
            return volumes;
        }

        foreach (var mount in mounts)
        {
            if (mount.Type == ContainerMountType.BindMount || mount.Source is null)
            {
                Warn($"{planned.App}: left out the mount at {mount.Target}: Kedgr mounts named volumes only, never a host path.");
                continue;
            }

            volumes.Add(new VolumeMount(VolumeName(mount.Source), mount.Target, mount.IsReadOnly));
        }

        return volumes;
    }

    /// <summary>
    /// Aspire names a data volume <c>{app}-{hash of the AppHost path}-{resource}-{suffix}</c>, which changes with the
    /// checkout's path. A volume that holds data must keep its name, so the hash is dropped.
    /// </summary>
    private static string VolumeName(string source)
    {
        var match = GeneratedVolumeName().Match(source);
        return match.Success ? match.Groups["rest"].Value : source;
    }

    // ---- Compose ------------------------------------------------------------------------------------------------

    private static YMap ComposeFile(
        Planned planned,
        IEnumerable<string> variables,
        List<string>? entrypoint,
        List<string> args,
        List<VolumeMount> volumes)
    {
        var resource = planned.Resource;
        if (!resource.TryGetContainerImageName(out var image) || image is null)
        {
            throw new DistributedApplicationException($"{resource.Name} has no image to put in its Compose file.");
        }

        var environment = new YMap();
        foreach (var name in variables.Order(StringComparer.Ordinal))
        {
            environment.Add(name, new YScalar($"${{{name}}}", forceQuote: true));
        }

        var service = new YMap()
            .Add("image", Dollars(image))
            .Add("restart", "unless-stopped")
            .Add("entrypoint", entrypoint is null ? null : Yaml.Strings(entrypoint.Select(Dollars)))
            .Add("command", args.Count == 0 ? null : Yaml.Strings(args.Select(Dollars)))
            .Add("environment", environment.IsEmpty ? null : environment)
            .Add("volumes", volumes.Count == 0
                ? null
                : Yaml.Strings(volumes.Select(v => $"{v.Name}:{v.Target}{(v.ReadOnly ? ":ro" : "")}"), flow: false))
            .Add("networks", new YMap().Add("kedgr", new YMap().Add("aliases", Yaml.Strings([planned.Host]))));

        var root = new YMap().Add("services", new YMap().Add(planned.App, service));
        if (volumes.Count > 0)
        {
            var declared = new YMap();
            foreach (var name in volumes.Select(v => v.Name).Distinct(StringComparer.Ordinal))
            {
                declared.Add(name, new YMap());
            }

            root.Add("volumes", declared);
        }

        root.Add("networks", new YMap().Add("kedgr", new YMap()
            .AddTrue("external", true)
            .Add("name", new YScalar("${KEDGR_NETWORK}", forceQuote: true))));
        return root;

        // Compose reads $ in its file as interpolation.
        static string Dollars(string value) => value.Replace("$", "$$", StringComparison.Ordinal);
    }

    // ---- The manifest's YAML ----------------------------------------------------------------------------------

    private static YMap ToYaml(KedgrManifest manifest)
    {
        var root = new YMap()
            .Add("project", manifest.Project)
            .Add("min_version", manifest.MinVersion is null ? null : new YScalar(manifest.MinVersion, forceQuote: true));

        if (manifest.Registries.Count > 0)
        {
            var registries = new YMap();
            foreach (var (host, credential) in manifest.Registries)
            {
                registries.Add(host, new YMap().Add("username", credential.Username).Add("password_secret", credential.PasswordSecret));
            }

            root.Add("registries", registries);
        }

        if (manifest.Secrets.Count > 0)
        {
            var secrets = new YMap();
            foreach (var (name, secret) in manifest.Secrets)
            {
                secrets.Add(name, new YMap().Add("generate", new YMap().Add("format", secret.Format).Add("bytes", secret.Bytes)));
            }

            root.Add("secrets", secrets);
        }

        var apps = new YMap();
        foreach (var (name, app) in manifest.Apps)
        {
            apps.Add(name, AppYaml(app));
        }

        return root.Add("apps", apps);
    }

    // Kedgr's own key order for a role's health check (internal/manifest/keys.go).
    private static YMap HealthYaml(KedgrHealth health) => new YMap()
        .Add("test", health.Test is null ? null : Yaml.Strings(health.Test))
        .Add("uptime", health.Uptime)
        .Add("interval", health.Interval)
        .Add("timeout", health.Timeout)
        .Add("start_period", health.StartPeriod)
        .Add("start_interval", health.StartInterval)
        .Add("retries", health.Retries);

    // Kedgr's own key order for migrations (internal/manifest/keys.go).
    private static YMap MigrationsYaml(KedgrMigrations migrations) => new YMap()
        .Add("version", Yaml.Strings(migrations.Version))
        .Add("apply", Yaml.Strings(migrations.Apply))
        .Add("revert", migrations.Revert is { Count: > 0 } revert ? Yaml.Strings(revert) : null)
        .Add("timeout", migrations.Timeout)
        .Add("retries", migrations.Retries);

    private static YMap AppYaml(KedgrApp app)
    {
        var map = new YMap()
            .Add("kind", app.Kind == KedgrAppKind.Image ? "image" : "compose")
            .Add("image", app.Image)
            .Add("file", app.File)
            .AddTrue("stateful", app.Stateful)
            .Add("depends_on", app.DependsOn.Count == 0 ? null : Yaml.Strings(app.DependsOn));

        if (app.Roles.Count > 0)
        {
            var roles = new YMap();
            foreach (var (name, role) in app.Roles)
            {
                var r = new YMap()
                    .Add("port", role.Port)
                    .Add("entrypoint", role.Entrypoint is null ? null : Yaml.Strings(role.Entrypoint))
                    .Add("command", role.Command is null ? null : Yaml.Strings(role.Command))
                    .Add("volumes", role.Volumes.Count == 0 ? null : Yaml.Strings(role.Volumes, flow: false))
                    .Add("readiness", role.Readiness is null ? null : new YMap()
                        .Add("path", new YScalar(role.Readiness.Path, forceQuote: true))
                        .Add("status", role.Readiness.Status))
                    .Add("health", role.Health is null ? null : HealthYaml(role.Health));
                roles.Add(name, r.IsEmpty ? new YMap() : r);
            }

            map.Add("roles", roles);
        }

        var env = new YMap();
        if (app.Env.Plain.Count > 0)
        {
            var plain = new YMap();
            foreach (var (name, value) in app.Env.Plain)
            {
                plain.Add(name, new YScalar(value, forceQuote: true));
            }

            env.Add("plain", plain);
        }

        if (app.Env.Secret.Count > 0)
        {
            env.Add("secret", new YSeq(app.Env.Secret.Select(kv => kv.Key == kv.Value
                ? (YNode)new YScalar(kv.Key)
                : new YMap().Add(kv.Key, kv.Value))));
        }

        if (app.Env.Template.Count > 0)
        {
            var template = new YMap();
            foreach (var (name, value) in app.Env.Template)
            {
                template.Add(name, new YScalar(value, forceQuote: true));
            }

            env.Add("template", template);
        }

        return map
            .Add("env", env.IsEmpty ? null : env)
            .Add("migrations", app.Migrations is null ? null : MigrationsYaml(app.Migrations));
    }

    // ---- Helpers ----------------------------------------------------------------------------------------------

    /// <summary>
    /// Removes the generated Compose files at the top level of <c>compose/</c> that no app wrote this run. A file
    /// without the marker on line 1, a link, and anything not named exactly <c>*.yml</c> stay.
    /// </summary>
    private void RemoveStaleComposeFiles(string outputDirectory)
    {
        // A real folder, if it exists: Preflight refused a link or a file at this path.
        var composeDirectory = new DirectoryInfo(Path.Combine(outputDirectory, ComposeDirectory));
        if (!composeDirectory.Exists)
        {
            return;
        }

        // The extension is checked here, not with a "*.yml" search pattern: the .NET docs say a three-letter extension
        // pattern also matches longer extensions on Windows, and Win32 matches 8.3 short names such as "XD5CC~1.YML".
        foreach (var file in composeDirectory.EnumerateFiles())
        {
            if (!string.Equals(file.Extension, ".yml", StringComparison.Ordinal) ||
                _composeFiles.Contains(file.Name) ||
                !GeneratedFiles.IsGenerated(file.FullName))
            {
                continue;
            }

            try
            {
                file.Delete();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new DistributedApplicationException($"Could not remove {file.FullName}: {ex.Message}", ex);
            }

            context.ReportingStep.Log(LogLevel.Information,
                $"Removed {ComposeDirectory}/{file.Name}: no app of the app model writes it any more.");
        }
    }

    private Task WriteAsync(string path, string content) =>
        GeneratedFiles.ReplaceAsync(context.Services.GetRequiredService<IOutputFileWriter>(), path, content, Ct);

    private void Warn(string message)
    {
        if (!_warnings.Contains(message))
        {
            _warnings.Add(message);
        }
    }

    // Kedgr documents migrations for image apps only (internal/manifest/keys.go) and config validate
    // accepts them on a Compose app. Every other migrations rule is left to Kedgr.
    private static void RequireMigrationsOnImageApps(KedgrManifest manifest)
    {
        foreach (var (name, app) in manifest.Apps)
        {
            if (app.Migrations is not null && app.Kind != KedgrAppKind.Image)
            {
                throw new DistributedApplicationException($"{name}: migrations belong to image apps, and this is a Compose app.");
            }
        }
    }

    private static void RequireIdentifier(string value, string what)
    {
        if (!Identifier().IsMatch(value))
        {
            throw new DistributedApplicationException(
                $"The {what} '{value}' is not a Kedgr name: lowercase letters, digits, '-' and '_', up to 63 characters.");
        }
    }

    [GeneratedRegex(@"^[a-z0-9][a-z0-9_-]{0,62}$")]
    private static partial Regex Identifier();

    // Kedgr's envName (internal/manifest/manifest.go): Compose app variables and secret names.
    // Go's $ is absolute, so use \z to also reject a trailing newline in .NET.
    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_]*\z")]
    private static partial Regex EnvName();

    // Kedgr's imageVarName, which also admits the hyphens in Aspire's service discovery names.
    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_.-]*\z")]
    private static partial Regex ImageVarName();

    [GeneratedRegex(@"^(?<path>/.*)_(?<status>[1-5][0-9]{2})_check\z", RegexOptions.Singleline)]
    private static partial Regex HttpHealthCheckRest();

    [GeneratedRegex(@"^.+-[0-9a-f]{10}-(?<rest>.+)$")]
    private static partial Regex GeneratedVolumeName();
}

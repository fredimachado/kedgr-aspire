using System.Reflection;
using System.Text.Json;
using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Pipelines;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Kedgr.Aspire.Hosting.Tests;

/// <summary>
/// <c>aspire destroy</c> runs the destroy step through the real pipeline, with a copy of FakeKedgr in a folder of this
/// test's own in place of the kedgr CLI: kedgr destroy takes no --manifest-dir, so the fake records there.
/// </summary>
public sealed class DestroyStepTests : IDisposable
{
    private readonly string _kedgrDirectory = Directory.CreateTempSubdirectory("kedgr-aspire-destroy-").FullName;
    private readonly string _kedgr;
    private readonly List<TestAppModel> _models = [];

    public DestroyStepTests()
    {
        var name = Path.GetFileName(DeployStepTests.FakeKedgrPath);
        foreach (var file in new[] { name, "FakeKedgr.dll", "FakeKedgr.runtimeconfig.json", "FakeKedgr.deps.json" })
        {
            File.Copy(Path.Combine(AppContext.BaseDirectory, file), Path.Combine(_kedgrDirectory, file));
        }
        _kedgr = Path.Combine(_kedgrDirectory, name);
    }

    // Every run waits for kedgr to exit, so nothing holds either folder.
    public void Dispose()
    {
        foreach (var model in _models)
        {
            model.Dispose();
        }
        Directory.Delete(_kedgrDirectory, recursive: true);
    }

    private static readonly string[] DryRun =
        ["destroy", "-e", "dev", "--project", "shop", "--confirm", "shop/dev", "--allow-recreate", "--dry-run"];

    private static readonly string[] Destroy =
        ["destroy", "-e", "dev", "--project", "shop", "--confirm", "shop/dev", "--allow-recreate"];

    // ---- Arguments ----------------------------------------------------------------------------------------------

    [Fact]
    public void Arguments_confirm_the_project_and_environment_and_allow_stateful_apps()
    {
        Assert.Equal(
            ["destroy", "-e", "prod-eu", "--project", "shop", "--confirm", "shop/prod-eu", "--allow-recreate"],
            KedgrDestroy.Arguments("shop", "prod-eu", volumes: false, dryRun: false));
    }

    [Fact]
    public void Arguments_add_volumes_and_dry_run_when_asked()
    {
        Assert.Equal(
            ["destroy", "-e", "dev", "--project", "shop", "--confirm", "shop/dev", "--allow-recreate", "--volumes", "--dry-run"],
            KedgrDestroy.Arguments("shop", "dev", volumes: true, dryRun: true));
    }

    // ---- The kedgr calls ---------------------------------------------------------------------------------------

    [Fact]
    public async Task Destroy_with_yes_runs_the_dry_run_then_the_destroy()
    {
        var model = Shop(yes: true);

        await model.RunAsync();

        Assert.Equal([DryRun, Destroy], Calls());
        Assert.False(File.Exists(Path.Combine(model.OutputDirectory, "kedgr.yml")));
    }

    [Fact]
    public async Task WithDestroyVolumes_passes_volumes_to_both_calls()
    {
        var model = Shop(yes: true, configureProject: project => project.WithDestroyVolumes());

        await model.RunAsync();

        Assert.All(Calls(), call => Assert.Contains("--volumes", call));
    }

    [Fact]
    public async Task A_confirmed_prompt_destroys()
    {
        var interaction = new FakeInteractionService(answer: true);
        var model = Shop(interaction: interaction);

        await model.RunAsync();

        Assert.Equal([DryRun, Destroy], Calls());
        var (title, message) = Assert.Single(interaction.Prompts);
        Assert.Equal("Destroy Kedgr environment", title);
        Assert.Equal(
            "Destroy Kedgr environment shop/dev? kedgr removes every app in it, stateful ones included, as the plan in the step log shows. Its volumes are kept. Secrets and history are kept.",
            message);
    }

    [Fact]
    public async Task A_declined_prompt_stops_after_the_dry_run()
    {
        var model = Shop(interaction: new FakeInteractionService(answer: false));

        var failure = await Assert.ThrowsAsync<DistributedApplicationException>(model.RunAsync);

        Assert.Equal("Kedgr environment shop/dev was not destroyed: the confirmation was declined.", failure.Message);
        Assert.Equal([DryRun], Calls());
    }

    [Fact]
    public async Task Without_yes_or_a_prompt_the_destroy_is_refused()
    {
        var model = Shop(interaction: new FakeInteractionService(answer: true, available: false));

        var failure = await Assert.ThrowsAsync<DistributedApplicationException>(model.RunAsync);

        Assert.Equal(
            "aspire destroy asks before it destroys Kedgr environment shop/dev, and nothing can answer here: pass --yes to destroy it without asking.",
            failure.Message);
        Assert.Equal([DryRun], Calls());
    }

    [Fact]
    public async Task A_failing_dry_run_stops_before_the_destroy()
    {
        var model = Shop(yes: true);
        File.WriteAllText(Path.Combine(_kedgrDirectory, "fake-destroy-dry-run-exit"), "2");

        var failure = await Assert.ThrowsAsync<DistributedApplicationException>(model.RunAsync);

        Assert.Equal("kedgr destroy --dry-run exited with code 2; nothing was removed.", failure.Message);
        Assert.Equal([DryRun], Calls());
    }

    [Fact]
    public async Task A_failing_destroy_fails_the_step()
    {
        var model = Shop(yes: true);
        File.WriteAllText(Path.Combine(_kedgrDirectory, "fake-destroy-exit"), "1");

        var failure = await Assert.ThrowsAsync<DistributedApplicationException>(model.RunAsync);

        Assert.Equal("kedgr destroy exited with code 1.", failure.Message);
    }

    [Fact]
    public async Task Destroy_without_WithDeployment_fails_and_names_the_call()
    {
        var model = Shop(yes: true, withDeployment: false);

        var failure = await Assert.ThrowsAsync<DistributedApplicationException>(model.RunAsync);

        Assert.Equal(
            "aspire destroy needs the Kedgr environment of project shop: call WithDeployment(\"<environment>\") on AddKedgrProject(\"shop\").",
            failure.Message);
        Assert.Empty(Calls());
    }

    [Fact]
    public async Task The_plan_reaches_the_step_log()
    {
        var model = Shop(yes: true);
        var stepLog = RecordingActivityReporter.Install(model.Builder.Services);

        await model.RunAsync();

        var markers = stepLog.Where(entry => entry.Step == "kedgr-destroy-shop" && entry.Message.StartsWith("fake kedgr:", StringComparison.Ordinal))
            .Select(entry => (entry.Level, entry.Message))
            .ToArray();
        Assert.Contains((LogLevel.Information, "fake kedgr: destroy plan"), markers);
        Assert.Contains((LogLevel.Information, "fake kedgr: destroyed"), markers);
        Assert.Contains((LogLevel.Warning, "fake kedgr: destroy stderr marker"), markers);
    }

    [Fact]
    public async Task The_destroy_step_is_required_by_destroy_and_does_not_publish()
    {
        var model = Shop(yes: true);
        IReadOnlyList<PipelineStep> graph = [];
        model.Builder.Pipeline.AddPipelineConfiguration(context =>
        {
            graph = context.Steps.ToArray();
            return Task.CompletedTask;
        });

        await model.RunAsync();

        var destroy = graph.Single(step => step.Name == "kedgr-destroy-shop");
        Assert.Equal([WellKnownPipelineSteps.DestroyPrereq], destroy.DependsOnSteps);
        Assert.Contains("kedgr-destroy-shop", graph.Single(step => step.Name == WellKnownPipelineSteps.Destroy).DependsOnSteps);
    }

    // ---- Fixture ------------------------------------------------------------------------------------------------

    private TestAppModel Shop(
        bool yes = false,
        FakeInteractionService? interaction = null,
        bool withDeployment = true,
        Action<IResourceBuilder<KedgrProjectResource>>? configureProject = null)
    {
        var model = TestAppModel.Create("destroy");
        _models.Add(model);
        var builder = model.Builder;
        if (yes)
        {
            builder.Configuration["Pipeline:SkipConfirmation"] = "true";
        }
        if (interaction is not null)
        {
            builder.Services.AddSingleton(interaction.Create());
        }

        var project = builder.AddKedgrProject("shop");
        if (withDeployment)
        {
            project.WithDeployment("dev", _kedgr);
        }
        configureProject?.Invoke(project);
        builder.AddContainer("db", "postgres", "17-alpine").WithVolume("db-data", "/var/lib/postgresql/data");
        return model;
    }

    private string[][] Calls()
    {
        var path = Path.Combine(_kedgrDirectory, "fake-destroy.jsonl");
        return File.Exists(path)
            ? File.ReadAllLines(path).Select(line => JsonSerializer.Deserialize<string[]>(line) ?? []).ToArray()
            : [];
    }

    /// <summary>
    /// Answers the confirmation prompt; every other member throws. A proxy, because IInteractionService has members
    /// whose types Aspire marks experimental.
    /// </summary>
    private sealed class FakeInteractionService(bool answer, bool available = true)
    {
        public List<(string Title, string Message)> Prompts { get; } = [];

        private bool Answer => answer;

        private bool Available => available;

        public IInteractionService Create()
        {
            var proxy = DispatchProxy.Create<IInteractionService, Proxy>();
            ((Proxy)(object)proxy).Fake = this;
            return proxy;
        }

        public class Proxy : DispatchProxy
        {
            internal FakeInteractionService Fake { get; set; } = null!;

            protected override object? Invoke(MethodInfo? method, object?[]? args)
            {
                switch (method?.Name)
                {
                    case "get_IsAvailable":
                        return Fake.Available;
                    case nameof(IInteractionService.PromptConfirmationAsync):
                        Fake.Prompts.Add(((string)args![0]!, (string)args[1]!));
                        return Task.FromResult(InteractionResult.Ok(Fake.Answer));
                    default:
                        throw new NotSupportedException(method?.Name);
                }
            }
        }
    }
}

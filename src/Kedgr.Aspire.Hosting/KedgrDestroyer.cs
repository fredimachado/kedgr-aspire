using Aspire.Hosting;
using Aspire.Hosting.Pipelines;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Kedgr.Aspire.Hosting;

internal static class KedgrDestroy
{
    /// <summary>
    /// The destroy command. <c>--allow-recreate</c> is always passed: Aspire's confirmation, or <c>--yes</c>, stands in
    /// for it. kedgr destroy reads no manifest and refuses <c>--manifest-dir</c>.
    /// </summary>
    public static IReadOnlyList<string> Arguments(string project, string environment, bool volumes, bool dryRun)
    {
        List<string> arguments = ["destroy", "-e", environment, "--project", project, "--confirm", $"{project}/{environment}", "--allow-recreate"];
        if (volumes)
        {
            arguments.Add("--volumes");
        }
        if (dryRun)
        {
            arguments.Add("--dry-run");
        }
        return arguments;
    }
}

/// <summary>
/// Runs <c>kedgr destroy --dry-run</c> and logs its plan, asks for confirmation unless <c>aspire destroy --yes</c>,
/// then runs <c>kedgr destroy</c>.
/// </summary>
internal sealed class KedgrDestroyer(KedgrProjectResource project, PipelineStepContext context)
{
    public async Task DestroyAsync()
    {
        var target = project.Deployment ?? throw new DistributedApplicationException(
            $"aspire destroy needs the Kedgr environment of project {project.Name}: call WithDeployment(\"<environment>\") on AddKedgrProject(\"{project.Name}\").");
        var scope = $"{project.Name}/{target.Environment}";

        await RunAsync(target, dryRun: true).ConfigureAwait(false);

        if (!context.Services.GetRequiredService<IOptions<PipelineOptions>>().Value.SkipConfirmation)
        {
            var interaction = context.Services.GetRequiredService<IInteractionService>();
            if (!interaction.IsAvailable)
            {
                throw new DistributedApplicationException(
                    $"aspire destroy asks before it destroys Kedgr environment {scope}, and nothing can answer here: pass --yes to destroy it without asking.");
            }

            var volumes = project.DestroyVolumes ? "Its volumes are deleted too." : "Its volumes are kept.";
            var answer = await interaction.PromptConfirmationAsync(
                "Destroy Kedgr environment",
                $"Destroy Kedgr environment {scope}? kedgr removes every app in it, stateful ones included, as the plan in the step log shows. {volumes} Secrets and history are kept.",
                cancellationToken: context.CancellationToken).ConfigureAwait(false);
            if (answer.Canceled || !answer.Data)
            {
                throw new DistributedApplicationException($"Kedgr environment {scope} was not destroyed: the confirmation was declined.");
            }
        }

        await RunAsync(target, dryRun: false).ConfigureAwait(false);
        context.Summary.Add("Kedgr destroy", scope);
    }

    private async Task RunAsync(KedgrDeployTarget target, bool dryRun)
    {
        var code = await KedgrProcess.RunAsync(target.CliPath,
            KedgrDestroy.Arguments(project.Name, target.Environment, project.DestroyVolumes, dryRun),
            line => context.ReportingStep.Log(LogLevel.Information, line),
            line => context.ReportingStep.Log(LogLevel.Warning, line),
            context.CancellationToken).ConfigureAwait(false);
        if (code != 0)
        {
            throw new DistributedApplicationException(
                dryRun ? $"kedgr destroy --dry-run exited with code {code}; nothing was removed." : $"kedgr destroy exited with code {code}.");
        }
    }
}

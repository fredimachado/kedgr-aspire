using System.Collections.Concurrent;
using Aspire.Hosting.Pipelines;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Kedgr.Aspire.Hosting.Tests;

/// <summary>
/// Wraps Aspire's pipeline activity reporter and records every line a step logs through its reporting step: the
/// step log <c>aspire deploy</c> shows. A step's <c>ReportingStep.Log</c> reaches no <see cref="ILogger"/>.
/// </summary>
internal sealed class RecordingActivityReporter(IPipelineActivityReporter inner, ConcurrentQueue<StepLogEntry> logs)
    : IPipelineActivityReporter
{
    /// <summary>Wraps the registered reporter; returns the log the wrapper records into.</summary>
    public static ConcurrentQueue<StepLogEntry> Install(IServiceCollection services)
    {
        var descriptor = services.Single(service => service.ServiceType == typeof(IPipelineActivityReporter));
        services.Remove(descriptor);
        var logs = new ConcurrentQueue<StepLogEntry>();
        services.AddSingleton<IPipelineActivityReporter>(provider => new RecordingActivityReporter(
            (IPipelineActivityReporter)(descriptor.ImplementationInstance
                ?? descriptor.ImplementationFactory?.Invoke(provider)
                ?? ActivatorUtilities.CreateInstance(provider, descriptor.ImplementationType!)),
            logs));
        return logs;
    }

    public async Task<IReportingStep> CreateStepAsync(string title, CancellationToken cancellationToken = default) =>
        new Step(await inner.CreateStepAsync(title, cancellationToken).ConfigureAwait(false), title, logs);

    public async Task<IReportingStep> CreateStepAsync(string title, string? parentStepId, int hierarchyLevel, CancellationToken cancellationToken = default) =>
        new Step(await inner.CreateStepAsync(title, parentStepId, hierarchyLevel, cancellationToken).ConfigureAwait(false), title, logs);

    public Task CompletePublishAsync(PublishCompletionOptions? options = null, CancellationToken cancellationToken = default) =>
        inner.CompletePublishAsync(options, cancellationToken);

    [Obsolete("Aspire marks this overload obsolete; the wrapper still forwards it.")]
    public Task CompletePublishAsync(string? completionMessage = null, CompletionState? completionState = null, CancellationToken cancellationToken = default) =>
#pragma warning disable CS0618 // Forwarding the obsolete overload Aspire may still call.
        inner.CompletePublishAsync(completionMessage, completionState, cancellationToken);
#pragma warning restore CS0618

    private sealed class Step(IReportingStep inner, string title, ConcurrentQueue<StepLogEntry> logs) : IReportingStep
    {
        public Task<IReportingTask> CreateTaskAsync(string statusText, CancellationToken cancellationToken = default) =>
            inner.CreateTaskAsync(statusText, cancellationToken);

        public Task<IReportingTask> CreateTaskAsync(MarkdownString statusText, CancellationToken cancellationToken = default) =>
            inner.CreateTaskAsync(statusText, cancellationToken);

        public Task CompleteAsync(string completionText, CompletionState completionState = CompletionState.Completed, CancellationToken cancellationToken = default) =>
            inner.CompleteAsync(completionText, completionState, cancellationToken);

        public Task CompleteAsync(MarkdownString completionText, CompletionState completionState = CompletionState.Completed, CancellationToken cancellationToken = default) =>
            inner.CompleteAsync(completionText, completionState, cancellationToken);

        [Obsolete("Aspire marks this overload obsolete; the wrapper still forwards it.")]
        public void Log(LogLevel logLevel, string message, bool enableMarkdown)
        {
            logs.Enqueue(new(title, logLevel, message));
#pragma warning disable CS0618 // Forwarding the obsolete overload Aspire may still call.
            inner.Log(logLevel, message, enableMarkdown);
#pragma warning restore CS0618
        }

        public void Log(LogLevel logLevel, string message)
        {
            logs.Enqueue(new(title, logLevel, message));
            inner.Log(logLevel, message);
        }

        public void Log(LogLevel logLevel, MarkdownString message)
        {
            logs.Enqueue(new(title, logLevel, message.Value));
            inner.Log(logLevel, message);
        }

        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }
}

/// <summary>One line a pipeline step logged, with the step's title.</summary>
internal sealed record StepLogEntry(string Step, LogLevel Level, string Message);

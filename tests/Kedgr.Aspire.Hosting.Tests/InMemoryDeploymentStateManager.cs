using Aspire.Hosting.Pipelines;

namespace Kedgr.Aspire.Hosting.Tests;

internal sealed class InMemoryDeploymentStateManager : IDeploymentStateManager
{
    private readonly Dictionary<string, DeploymentStateSection> _sections = new(StringComparer.Ordinal);

    public string? StateFilePath => null;

    public Task<DeploymentStateSection> AcquireSectionAsync(string sectionName, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_sections)
        {
            var stored = _sections.GetValueOrDefault(sectionName);
            return Task.FromResult(new DeploymentStateSection(sectionName, stored?.Data.DeepClone().AsObject(), stored?.Version ?? 0));
        }
    }

    public Task ClearAllStateAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_sections)
        {
            _sections.Clear();
        }
        return Task.CompletedTask;
    }

    public Task DeleteSectionAsync(DeploymentStateSection section, CancellationToken cancellationToken = default)
        => UpdateSection(section, delete: true, cancellationToken);

    public Task SaveSectionAsync(DeploymentStateSection section, CancellationToken cancellationToken = default)
        => UpdateSection(section, delete: false, cancellationToken);

    private Task UpdateSection(DeploymentStateSection section, bool delete, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_sections)
        {
            var stored = _sections.GetValueOrDefault(section.SectionName);
            if ((stored?.Version ?? 0) != section.Version)
            {
                throw new InvalidOperationException($"Deployment state section '{section.SectionName}' changed after it was acquired.");
            }

            var snapshot = new DeploymentStateSection(section.SectionName,
                delete ? null : section.Data.DeepClone().AsObject(), section.Version + 1);
            _sections[section.SectionName] = snapshot;
            section.Version = snapshot.Version;
        }
        return Task.CompletedTask;
    }
}

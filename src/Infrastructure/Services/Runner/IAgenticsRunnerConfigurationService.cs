namespace PKS.Infrastructure.Services.Runner;

using PKS.Infrastructure.Services.Models;

/// <summary>
/// Service for managing agentics runner configuration stored in ~/.pks-cli/agentics-runners.json
/// </summary>
public interface IAgenticsRunnerConfigurationService
{
    /// <summary>
    /// Loads the agentics runner configuration from disk, returning defaults if no file exists
    /// </summary>
    Task<AgenticsRunnerConfiguration> LoadAsync();

    /// <summary>
    /// Saves the agentics runner configuration to disk
    /// </summary>
    Task SaveAsync(AgenticsRunnerConfiguration configuration);

    /// <summary>
    /// Adds a new runner registration and persists it
    /// </summary>
    Task<AgenticsRunnerRegistration> AddRegistrationAsync(AgenticsRunnerRegistration registration);

    /// <summary>
    /// Lists all current registrations
    /// </summary>
    Task<List<AgenticsRunnerRegistration>> ListRegistrationsAsync();

    /// <summary>
    /// Gets a single registration by ID, or null if not found
    /// </summary>
    Task<AgenticsRunnerRegistration?> GetRegistrationAsync(string registrationId);

    /// <summary>
    /// Saves how the runner's threads reach GitHub (<see cref="ThreadGitHubAccess"/>). The only way to
    /// change it: <see cref="AddRegistrationAsync"/> keeps what is saved, because a running runner
    /// writes back a registration it read before the choice was made.
    /// </summary>
    async Task SetThreadGitHubAccessAsync(string owner, string project, string choice)
    {
        var configuration = await LoadAsync();
        foreach (var registration in configuration.Registrations.Where(r =>
                     string.Equals(r.Owner, owner, StringComparison.OrdinalIgnoreCase) &&
                     string.Equals(r.Project, project, StringComparison.OrdinalIgnoreCase)))
            registration.ThreadGitHubAccess = choice;
        await SaveAsync(configuration);
    }
}

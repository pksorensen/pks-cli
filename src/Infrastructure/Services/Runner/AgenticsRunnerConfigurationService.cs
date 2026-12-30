using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using PKS.Infrastructure.Services.Models;

namespace PKS.Infrastructure.Services.Runner;

/// <summary>
/// Manages agentics runner configuration persisted as JSON at ~/.pks-cli/agentics-runners.json.
/// Thread-safe via SemaphoreSlim.
/// </summary>
public class AgenticsRunnerConfigurationService : IAgenticsRunnerConfigurationService
{
    private readonly string _configFilePath;
    private readonly ILogger<AgenticsRunnerConfigurationService> _logger;
    private readonly SemaphoreSlim _lock = new(1, 1);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        // Reading only: a config pre-seeded by another tool (the embedded ALP controller writes
        // {Id, Name, Token, Owner, Project, Server}) must bind too. Writing stays camelCase.
        PropertyNameCaseInsensitive = true
    };

    /// <summary>
    /// Creates a new AgenticsRunnerConfigurationService with the default config path (~/.pks-cli/agentics-runners.json)
    /// </summary>
    public AgenticsRunnerConfigurationService(ILogger<AgenticsRunnerConfigurationService> logger)
        : this(logger, Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".pks-cli",
            "agentics-runners.json"))
    {
    }

    /// <summary>
    /// Creates a new AgenticsRunnerConfigurationService with a custom config file path (useful for testing)
    /// </summary>
    public AgenticsRunnerConfigurationService(ILogger<AgenticsRunnerConfigurationService> logger, string configFilePath)
    {
        _logger = logger;
        _configFilePath = configFilePath;
    }

    public async Task<AgenticsRunnerConfiguration> LoadAsync()
    {
        await _lock.WaitAsync();
        try
        {
            if (!File.Exists(_configFilePath))
            {
                _logger.LogDebug("Configuration file not found at {Path}, returning defaults", _configFilePath);
                return new AgenticsRunnerConfiguration();
            }

            var json = await File.ReadAllTextAsync(_configFilePath);
            var config = JsonSerializer.Deserialize<AgenticsRunnerConfiguration>(json, JsonOptions);

            _logger.LogDebug("Loaded configuration with {Count} registrations from {Path}",
                config?.Registrations.Count ?? 0, _configFilePath);

            return config ?? new AgenticsRunnerConfiguration();
        }
        catch (JsonException ex)
        {
            // Corrupt/unparseable JSON used to silently return a fresh default here -- which loses
            // every saved registration (tokens, owner/project, profile) with no trace. Preserve the
            // bad file instead of overwriting it on the next SaveAsync, and say so loudly, per
            // docs/remote-runner-targets-plan.md Phase 3.
            var backupPath = $"{_configFilePath}.bak-{DateTime.UtcNow:yyyyMMddHHmmss}";
            try
            {
                File.Move(_configFilePath, backupPath, overwrite: true);
                _logger.LogWarning(ex,
                    "Failed to deserialize configuration from {Path} -- moved the corrupt file to {BackupPath} and returning defaults (all registrations lost; re-register or restore from the backup)",
                    _configFilePath, backupPath);
            }
            catch (Exception moveEx)
            {
                _logger.LogWarning(moveEx,
                    "Failed to deserialize configuration from {Path}, AND failed to move it to a backup ({BackupPath}) -- returning defaults; the corrupt file is still at its original path",
                    _configFilePath, backupPath);
            }
            return new AgenticsRunnerConfiguration();
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task SaveAsync(AgenticsRunnerConfiguration configuration)
    {
        await _lock.WaitAsync();
        try
        {
            var directory = Path.GetDirectoryName(_configFilePath);
            if (!string.IsNullOrEmpty(directory) && !Directory.Exists(directory))
            {
                Directory.CreateDirectory(directory);
                _logger.LogDebug("Created configuration directory {Directory}", directory);
            }

            configuration.LastModified = DateTime.UtcNow;
            var json = JsonSerializer.Serialize(configuration, JsonOptions);
            await File.WriteAllTextAsync(_configFilePath, json);

            _logger.LogDebug("Saved configuration with {Count} registrations to {Path}",
                configuration.Registrations.Count, _configFilePath);
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task<AgenticsRunnerRegistration> AddRegistrationAsync(AgenticsRunnerRegistration registration)
    {
        var config = await LoadAsync();

        // Upsert by owner+project so repeated 'start --project' calls don't accumulate duplicates
        var idx = config.Registrations.FindIndex(r =>
            string.Equals(r.Owner, registration.Owner, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(r.Project, registration.Project, StringComparison.OrdinalIgnoreCase));

        if (idx >= 0)
        {
            registration.ThreadGitHubAccess = config.Registrations[idx].ThreadGitHubAccess;
            config.Registrations[idx] = registration;
            _logger.LogInformation("Updated agentics runner registration {Id} for {Owner}/{Project}",
                registration.Id, registration.Owner, registration.Project);
        }
        else
        {
            config.Registrations.Add(registration);
            _logger.LogInformation("Added agentics runner registration {Id} for {Owner}/{Project}",
                registration.Id, registration.Owner, registration.Project);
        }

        await SaveAsync(config);
        return registration;
    }

    public async Task<List<AgenticsRunnerRegistration>> ListRegistrationsAsync()
    {
        var config = await LoadAsync();
        return config.Registrations;
    }

    public async Task<AgenticsRunnerRegistration?> GetRegistrationAsync(string registrationId)
    {
        var config = await LoadAsync();
        return config.Registrations.FirstOrDefault(r => r.Id == registrationId);
    }
}

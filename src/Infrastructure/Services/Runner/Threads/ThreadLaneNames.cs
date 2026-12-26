using System.Text.RegularExpressions;

namespace PKS.Infrastructure.Services.Runner.Threads;

/// <summary>
/// The names that end up in file paths, URLs and process arguments. Everything here arrives from
/// the platform or from vibecast, so it is checked before it is used for any of them.
/// </summary>
public static partial class ThreadLaneNames
{
    public const string JobType = "thread_wake";
    public const string ThreadCapability = "thread:v1";
    public const string HostCapabilityPrefix = "thread-host:";
    public const string AgentCapabilityPrefix = "agent:";

    public static bool IsThreadId(string? value) => value is not null && ThreadIdPattern().IsMatch(value);

    public static bool IsSlug(string? value) => value is not null && SlugPattern().IsMatch(value);

    /// <summary>Folder paths never leave the machine, and a probe's reason is free text.</summary>
    public static string? HidePaths(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var hidden = PathPattern().Replace(text, "[path]");
        return hidden.Length <= 200 ? hidden : hidden[..200];
    }

    [GeneratedRegex(@"\Athr_[a-z0-9]{20}\z")]
    private static partial Regex ThreadIdPattern();

    /// <summary>The platform's own rule for host ids and workspace keys. It drops others without a word.</summary>
    [GeneratedRegex(@"\A[A-Za-z0-9][A-Za-z0-9._-]{0,63}\z")]
    private static partial Regex SlugPattern();

    [GeneratedRegex(@"~?/[^\s/]+/\S*|~/\S*")]
    private static partial Regex PathPattern();
}

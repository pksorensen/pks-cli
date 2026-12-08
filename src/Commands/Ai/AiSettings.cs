using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Nodes;
using PKS.Infrastructure.Services.Ai;
using PKS.Infrastructure.Services.Oidc;
using Spectre.Console;
using Spectre.Console.Cli;

namespace PKS.Commands.Ai;

/// <summary>Global options of the <c>pks ai</c> branch.</summary>
public class AiSettings : CommandSettings
{
    [CommandOption("--url <PLATFORM>")]
    [Description("Platform URL (origin only). Defaults to the platform you signed in to last.")]
    public string? Url { get; set; }

    [CommandOption("--json")]
    [Description("Print one machine-readable JSON document on stdout")]
    public bool Json { get; set; }

    [CommandOption("--non-interactive")]
    [Description("Never prompt and never start a device sign-in")]
    public bool NonInteractive { get; set; }
}

/// <summary>
/// Shared plumbing for <c>pks ai</c>: maps <see cref="AiCliException"/> to its exit codes,
/// keeps stdout clean for <c>--json</c>, and opens an <see cref="AiSession"/>.
///
/// <para>
/// Plain lines go through <see cref="Console.Out"/> rather than Spectre markup: the contract fixes
/// the human output line by line, and Spectre would wrap a long URL at the terminal width, which
/// breaks copy-paste of the verification link and any JSON document.
/// </para>
/// </summary>
public abstract class AiCommand<TSettings>(IAnsiConsole console, IOidcDiscovery oidc, IDeviceCodeLogin device)
    : AsyncCommand<TSettings> where TSettings : AiSettings
{
    private static readonly JsonSerializerOptions Pretty = new() { WriteIndented = true };

    /// <summary>One client for the command's lifetime. No short timeout: L3 is never called here,
    /// and a cold platform answers its first request slowly.</summary>
    /// <para>No redirects (§6.1): discovery is refused on a 3xx, and L2/L3 never rely on one.</para>
    protected static readonly HttpClient Http = new(new SocketsHttpHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(60) };

    protected IAnsiConsole Console { get; } = console;
    protected IOidcDiscovery Oidc { get; } = oidc;
    protected IDeviceCodeLogin Device { get; } = device;
    protected AiTokenCache Cache { get; } = new();

    public sealed override async Task<int> ExecuteAsync(CommandContext context, TSettings settings)
    {
        try
        {
            return await RunAsync(settings);
        }
        catch (AiCliException ex)
        {
            System.Console.Error.WriteLine(ex.Message);
            if (ex.Hint is not null) System.Console.Error.WriteLine(ex.Hint);
            return ex.ExitCode;
        }
    }

    protected abstract Task<int> RunAsync(TSettings settings);

    protected async Task<AiSession> OpenSessionAsync(TSettings settings)
    {
        var id = AiSession.ResolvePlatformId(settings.Url, Cache);
        var session = await AiSession.OpenAsync(id, Cache, Http, Oidc, Device);
        if (session.Login is null) throw session.NotSignedIn();
        return session;
    }

    protected static void Line(string text = "") => System.Console.Out.WriteLine(text);

    protected static void PrintJson(JsonNode? node) => System.Console.Out.WriteLine(node?.ToJsonString(Pretty) ?? "null");

    /// <summary>Two-column "Label    value" lines. A label as wide as the column still gets one space.</summary>
    protected static void Row(string label, string value, int width = 9) => Line(RowText(label, value, width));

    internal static string RowText(string label, string value, int width = 9)
        => label.PadRight(Math.Max(width, label.Length + 1)) + value;

    /// <summary>
    /// A plain, space-padded table on stdout. Not Spectre: it would wrap at the terminal width and it
    /// writes to the injected console rather than stdout.
    /// </summary>
    internal static IEnumerable<string> TableLines(IReadOnlyList<string> headers, IEnumerable<string[]> rows, ISet<int>? rightAligned = null)
    {
        var all = rows.ToList();
        var widths = headers.Select((h, i) => Math.Max(h.Length, all.Count == 0 ? 0 : all.Max(r => i < r.Length ? r[i].Length : 0))).ToArray();
        string Fmt(IReadOnlyList<string> cells) => string.Join("  ", cells.Select((c, i) =>
            rightAligned?.Contains(i) == true ? c.PadLeft(widths[i]) : c.PadRight(widths[i]))).TrimEnd();
        yield return Fmt(headers);
        foreach (var r in all) yield return Fmt(r);
    }

    protected static string? Str(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
}

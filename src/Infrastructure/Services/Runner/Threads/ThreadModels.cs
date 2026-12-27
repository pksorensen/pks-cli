using System.Runtime.Versioning;
using System.Text.Json;

namespace PKS.Infrastructure.Services.Runner.Threads;

/// <summary>
/// Which models an agent can be asked to use. The list is vibecast's and goes to the platform as it
/// is, which checks every entry itself. Null means unknown; an empty list means that none can be used.
/// </summary>
[SupportedOSPlatform("linux")]
internal static class ThreadModels
{
    /// <summary>Well above what the platform keeps, which is 40 models of an agent. Only so that a list
    /// that has run wild cannot make every report huge.</summary>
    internal const int MaxChars = 500_000;

    internal const string ResourceName = "vibecast-choices.json";

    /// <summary>What <c>vibecast agents choices --json</c> prints in the version threads are run with, by
    /// agent. It ships with the runner, because that vibecast is only installed in the containers of
    /// threads. Made by scripts/pin-vibecast.sh, together with the pin.</summary>
    internal static readonly IReadOnlyDictionary<string, JsonElement> Pinned = ReadPinned(Resource(), ThreadContainerWorkers.VibecastVersion);

    /// <summary>Never throws: an agent is worth reporting without its models.</summary>
    internal static JsonElement? Read(JsonElement agent) =>
        ThreadLanePlatform.Get(agent, "models") is { ValueKind: JsonValueKind.Array } models && models.GetRawText().Length <= MaxChars
            ? models.Clone() // it outlives the document it was read from
            : null;

    /// <summary>The list of another version is no list.</summary>
    internal static IReadOnlyDictionary<string, JsonElement> ReadPinned(string? json, string version)
    {
        var found = new Dictionary<string, JsonElement>();
        try
        {
            using var document = JsonDocument.Parse(json ?? "");
            if (ThreadLanePlatform.Text(document.RootElement, "vibecast") != version) return found;
            foreach (var agent in ThreadWorkers.Items(document.RootElement, "agents"))
                if (ThreadLanePlatform.Text(agent, "kind") is { } kind && Read(agent) is { } models)
                    found[kind] = models;
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException)
        {
            found.Clear();
        }
        return found;
    }

    /// <summary>The pinned list wins over what a container says: an older one may still have the vibecast
    /// before this, while the next wake gets the pinned one.</summary>
    internal static List<HostAgent> Complete(IEnumerable<HostAgent> agents, IReadOnlyDictionary<string, JsonElement> pinned) =>
        agents.Select(a => pinned.TryGetValue(a.Kind, out var models) ? a with { Models = models } : a).ToList();

    internal static string? Resource()
    {
        using var stream = typeof(ThreadModels).Assembly.GetManifestResourceStream(ResourceName);
        if (stream is null) return null;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}

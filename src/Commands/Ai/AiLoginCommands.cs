using System.ComponentModel;
using System.Text.Json.Nodes;
using PKS.Infrastructure.Services.Ai;
using PKS.Infrastructure.Services.Oidc;
using Spectre.Console;
using Spectre.Console.Cli;

namespace PKS.Commands.Ai;

/// <summary>
/// <c>pks ai login &lt;url&gt;</c>: discovery checks, then an RFC 8628 device flow with PKCE
/// against the identity source the platform names. Always scope <c>develop</c>: spec §7.5 forbids
/// keeping admin tokens on a developer machine.
/// </summary>
[Description("Sign in to an AI platform (ai-platform/1) with the device flow")]
public sealed class AiLoginCommand(IAnsiConsole console, IOidcDiscovery oidc, IDeviceCodeLogin device)
    : AiCommand<AiLoginCommand.Settings>(console, oidc, device)
{
    public sealed class Settings : AiSettings
    {
        [CommandArgument(0, "[URL]")]
        [Description("The platform URL, e.g. http://localhost:7300")]
        public string? PlatformUrl { get; set; }
    }

    protected override async Task<int> RunAsync(Settings settings)
    {
        var url = settings.PlatformUrl ?? settings.Url;
        if (string.IsNullOrWhiteSpace(url))
            throw new AiCliException(AiExit.Usage, "Which platform? Usage: pks ai login <url>");
        var platformId = AiPlatformUrl.RequirePlatformId(url);

        var discovery = await new AiDiscovery(Http).FetchAsync(platformId);
        AiSession.CheckPins(Cache.Read(platformId), discovery);

        // Decided before anything else, including "already signed in": a device flow nobody can
        // see is a flow nobody approves (spec §7.1).
        if (!IsInteractive(settings))
            throw new AiCliException(AiExit.NotSignedIn,
                "Sign-in needs a person at a terminal, and this one is not interactive.",
                $"Run in a terminal: {discovery.LoginHint}");

        var session = new AiSession(platformId, discovery, Cache, Http, Oidc, Device);
        var endpoints = await session.EndpointsAsync();
        if (!endpoints.SupportsDeviceGrant)
            throw new AiCliException(AiExit.NotSignedIn,
                $"The identity source {discovery.Issuer} offers no device grant, so pks cannot sign in here.");

        if (!settings.Json) Row("Platform", $"{discovery.Name} ({platformId})", 10);

        var codeFile = Environment.GetEnvironmentVariable("PKS_AI_USER_CODE_FILE");
        var result = await Device.LoginAsync(new DeviceLoginRequest(
            endpoints,
            discovery.ClientId,
            discovery.DevelopScope,
            discovery.Resource,
            prompt =>
            {
                // The person needs these even in --json mode, so they go to stderr there.
                var write = settings.Json ? (Action<string>)System.Console.Error.WriteLine : Line;
                write("Open".PadRight(10) + prompt.BestUri);
                write("Code".PadRight(10) + prompt.UserCode);
                if (!string.IsNullOrEmpty(codeFile))
                {
                    try { File.WriteAllText(codeFile, prompt.UserCode + "\n"); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        System.Console.Error.WriteLine($"Could not write PKS_AI_USER_CODE_FILE: {ex.Message}");
                    }
                }
            }));

        if (!result.Ok)
            throw new AiCliException(
                result.Error is "access_denied" or "expired_token" ? AiExit.NotSignedIn : AiExit.Error,
                result.Error switch
                {
                    "access_denied" => "Sign-in was denied.",
                    "expired_token" => "The code expired before it was approved.",
                    _ => $"Sign-in failed: {result.Error}",
                });

        var claims = AiJwt.Payload(result.AccessToken) ?? new JsonObject();
        var subject = Str(claims["sub"]);
        var username = Str(claims["preferred_username"]) ?? Str(claims["upn"]) ?? Str(claims["email"]) ?? subject;
        var name = Str(claims["name"]) ?? username;
        var scope = Str(claims["scope"]) ?? discovery.DevelopScope;
        var now = DateTimeOffset.UtcNow;

        Cache.Update(platformId, doc =>
        {
            // Keys belong to a person. Someone else signing in on this machine starts clean.
            var previous = Str((doc["login"] as JsonObject)?["subject"]);
            if (previous is not null && previous != subject) doc.Remove("keys");

            doc["pinned"] = new JsonObject
            {
                ["issuer"] = discovery.Issuer,
                ["audience"] = discovery.Audience,
                ["clientId"] = discovery.ClientId,
            };
            doc["login"] = new JsonObject
            {
                ["subject"] = subject,
                ["username"] = username,
                ["name"] = name,
                ["scope"] = scope,
                ["accessToken"] = result.AccessToken,
                ["accessTokenExpiresAt"] = AiSession.Iso(DateTimeOffset.FromUnixTimeSeconds(result.ExpiresAtUnix)),
                ["refreshToken"] = result.RefreshToken,
                ["obtainedAt"] = AiSession.Iso(now),
            };
            doc["keys"] ??= new JsonObject();
        });
        Cache.SetCurrent(platformId);

        var scopeNames = string.Join(' ', scope.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(discovery.ScopeName));
        if (settings.Json)
        {
            PrintJson(new JsonObject
            {
                ["platformId"] = platformId,
                ["username"] = username,
                ["name"] = name,
                ["scope"] = scope,
            });
        }
        else
        {
            Line($"Signed in as {name} <{username}> ({scopeNames})");
        }

        return AiExit.Ok;
    }

    /// <summary>stdin and stdout are terminals, <c>CI</c> is not set, and the flag is not given.</summary>
    public static bool IsInteractive(AiSettings settings)
        => !settings.NonInteractive
           && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("CI"))
           && !System.Console.IsInputRedirected
           && !System.Console.IsOutputRedirected;
}

/// <summary><c>pks ai logout</c>: deletes this platform's cache file. Keys are not revoked.</summary>
[Description("Forget the sign-in and cached keys for a platform")]
public sealed class AiLogoutCommand(IAnsiConsole console, IOidcDiscovery oidc, IDeviceCodeLogin device)
    : AiCommand<AiSettings>(console, oidc, device)
{
    protected override Task<int> RunAsync(AiSettings settings)
    {
        var platformId = AiSession.ResolvePlatformId(settings.Url, Cache);
        var deleted = Cache.Delete(platformId);
        // What `pks ai codex config` added for this platform goes too, and a replaced default comes back.
        var removed = AiCodexDefaults.Undo(Cache, platformId);
        if (settings.Json)
            PrintJson(new JsonObject
            {
                ["platformId"] = platformId,
                ["signedOut"] = deleted,
                ["codexProfilesRemoved"] = new JsonArray(removed.Select(r => (JsonNode)r).ToArray()),
            });
        else
        {
            Line(deleted ? $"Signed out of {platformId}" : $"Not signed in to {platformId}");
            if (removed.Count > 0) Line($"Removed from Codex: {string.Join(", ", removed)}");
        }
        return Task.FromResult(AiExit.Ok);
    }
}

/// <summary><c>pks ai whoami</c>: <c>GET /me</c>, refreshing the token silently.</summary>
[Description("Show who you are signed in as, and your projects")]
public sealed class AiWhoamiCommand(IAnsiConsole console, IOidcDiscovery oidc, IDeviceCodeLogin device)
    : AiCommand<AiSettings>(console, oidc, device)
{
    protected override async Task<int> RunAsync(AiSettings settings)
    {
        var session = await OpenSessionAsync(settings);
        var me = (await session.GetAsync("/me")).Body as JsonObject
                 ?? throw new AiCliException(AiExit.Error, "GET /me answered without a body.");

        if (settings.Json)
        {
            PrintJson(me);
            return AiExit.Ok;
        }

        var scopes = me["scopes"] is JsonArray a ? string.Join(' ', a.Select(n => n?.ToString())) : "";
        Line($"{Str(me["name"])} <{Str(me["username"])}>  {scopes}");
        if (me["projects"] is JsonArray projects)
            foreach (var p in projects.OfType<JsonObject>())
                Line($"{Str(p["id"])}  {Str(p["displayName"])}  {Str(p["membership"])}");
        return AiExit.Ok;
    }
}

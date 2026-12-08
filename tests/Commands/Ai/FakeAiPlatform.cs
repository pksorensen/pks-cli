using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace PKS.CLI.Tests.Commands.Ai;

/// <summary>
/// A tiny ai-platform/1 platform on a loopback port, enough of spec §6–§8 and §14.2 to drive
/// <c>pks ai</c> end to end in-process. It is not the emulator.
/// </summary>
internal sealed class FakeAiPlatform : IAsyncDisposable
{
    private readonly WebApplication _app;
    private readonly ConcurrentDictionary<string, JsonObject> _projects = new();
    private readonly ConcurrentDictionary<string, JsonObject> _grants = new();
    private readonly ConcurrentDictionary<string, JsonObject> _creds = new();
    private int _tokenSerial;

    public string Url { get; }
    public int Mints;
    public int Refreshes;
    public string Username { get; set; } = "mikkel.lund@tangkraft.test";

    /// <summary>Endpoints listed under <c>extensions.agentics</c>; empty = a plain ai-platform/1 platform.</summary>
    public List<string> Extensions { get; } = [];

    /// <summary><c>extensions["agentics.profile"]</c> on <c>/me</c>, when set.</summary>
    public JsonObject? Profile { get; set; }

    /// <summary>Whether <c>/x/agentics/mcp</c> answers initialize.</summary>
    public bool McpAnswers { get; set; } = true;

    public string? LastUsageQuery;
    public int ModelsFull;
    public int Models304;
    public readonly ConcurrentBag<string> MemberPuts = new();
    public JsonObject? Pipeline { get; set; }

    private FakeAiPlatform(WebApplication app, string url)
    {
        _app = app;
        Url = url;
    }

    public static async Task<FakeAiPlatform> StartAsync()
    {
        var port = FreePort();
        var url = $"http://localhost:{port}";
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls($"http://127.0.0.1:{port}");
        builder.Logging.ClearProviders();
        var app = builder.Build();
        var fake = new FakeAiPlatform(app, url);
        fake.Map(app);
        await app.StartAsync();
        return fake;
    }

    /// <summary>An access token the fake accepts, shaped like the emulator's at+jwt (unsigned here).</summary>
    public string MintAccessToken()
    {
        var payload = new JsonObject
        {
            ["iss"] = Url + "/idp",
            ["sub"] = "0d6f1c2e-9b3a-4e71-8c55-2a1f0b7e4d93",
            ["aud"] = Url,
            ["scope"] = "ai.develop",
            ["name"] = "Mikkel Lund",
            ["preferred_username"] = Username,
            ["jti"] = Interlocked.Increment(ref _tokenSerial).ToString(),
        };
        static string B64(string s) => Convert.ToBase64String(Encoding.UTF8.GetBytes(s)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var token = $"{B64("{\"alg\":\"RS256\",\"typ\":\"at+jwt\"}")}.{B64(payload.ToJsonString())}.c2ln";
        _validTokens[token] = true;
        return token;
    }

    private readonly ConcurrentDictionary<string, bool> _validTokens = new();

    public void RevokeCredential(string id)
    {
        if (_creds.TryGetValue(id, out var c)) c["state"] = "revoked";
    }

    private void Map(WebApplication app)
    {
        app.MapGet("/.well-known/ai-platform", () => Results.Json(Discovery()));
        app.MapGet("/idp/.well-known/openid-configuration", () => Results.Json(new JsonObject
        {
            ["issuer"] = Url + "/idp",
            ["token_endpoint"] = Url + "/idp/token",
            ["device_authorization_endpoint"] = Url + "/idp/device/code",
            ["authorization_endpoint"] = Url + "/idp/authorize",
        }));
        app.MapPost("/idp/token", async (HttpRequest req) =>
        {
            var form = await req.ReadFormAsync();
            if (form["grant_type"] != "refresh_token" || form["refresh_token"] != "aipr_test" || form["resource"] != Url)
                return Results.Json(new JsonObject { ["error"] = "invalid_grant" }, statusCode: 400);
            Interlocked.Increment(ref Refreshes);
            return Results.Json(new JsonObject
            {
                ["access_token"] = MintAccessToken(),
                ["token_type"] = "Bearer",
                ["expires_in"] = 3600,
                ["refresh_token"] = "aipr_test",
            });
        });

        var api = app.MapGroup("/api/v1");
        api.AddEndpointFilter(async (invocation, next) =>
        {
            var auth = invocation.HttpContext.Request.Headers.Authorization.ToString();
            var token = auth.StartsWith("Bearer ") ? auth[7..] : "";
            if (!_validTokens.ContainsKey(token))
                return Problem(401, "invalid_credential", "No bearer token.");
            return await next(invocation);
        });

        api.MapGet("/models", (HttpRequest req) =>
        {
            const string etag = "\"c-0123456789ab\"";
            if (req.Headers.IfNoneMatch.ToString().Contains(etag))
            {
                Interlocked.Increment(ref Models304);
                return Results.StatusCode(304);
            }
            Interlocked.Increment(ref ModelsFull);
            req.HttpContext.Response.Headers.ETag = etag;
            return Results.Json(new JsonObject
            {
                ["etag"] = etag,
                ["models"] = new JsonArray(new JsonObject
                {
                    ["id"] = "code-eu",
                    ["family"] = "gpt-5",
                    ["kinds"] = new JsonArray("chat"),
                    ["protocols"] = new JsonArray("openai.chat", "openai.responses"),
                    ["geography"] = new JsonArray("SE"),
                    ["attestation"] = "declared",
                    ["pins"] = new JsonArray(),
                    ["deprecatedAfter"] = null,
                }),
            });
        });
        api.MapGet("/me", () => Results.Json(new JsonObject
        {
            ["extensions"] = Profile is null ? null : new JsonObject { ["agentics.profile"] = Profile.DeepClone() },
            ["subject"] = "0d6f1c2e-9b3a-4e71-8c55-2a1f0b7e4d93",
            ["issuer"] = Url + "/idp",
            ["name"] = "Mikkel Lund",
            ["username"] = Username,
            ["kind"] = "person",
            ["scopes"] = new JsonArray("develop"),
            ["projects"] = new JsonArray(_projects.Values.Select(p => (JsonNode)new JsonObject
            {
                ["id"] = p["id"]!.GetValue<string>(),
                ["displayName"] = p["displayName"]!.GetValue<string>(),
                ["membership"] = "owner",
            }).ToArray()),
        }));
        api.MapGet("/projects", () => Results.Json(new JsonObject
        {
            ["projects"] = new JsonArray(_projects.Values.Select(p => (JsonNode)new JsonObject
            {
                ["id"] = p["id"]!.GetValue<string>(),
                ["displayName"] = p["displayName"]!.GetValue<string>(),
                ["tier"] = p["tier"]!.GetValue<string>(),
                ["extensions"] = p["extensions"]?.DeepClone(),
            }).ToArray()),
        }));
        api.MapPost("/projects", async (HttpRequest req) =>
        {
            var body = (await JsonNode.ParseAsync(req.Body))!.AsObject();
            var id = body["id"]!.GetValue<string>();
            var p = new JsonObject
            {
                ["id"] = id,
                ["displayName"] = body["displayName"]!.GetValue<string>(),
                ["tier"] = body["tier"]?.GetValue<string>() ?? "experiment",
                ["policy"] = new JsonObject
                {
                    ["limits"] = new JsonObject { ["tokensPerMinute"] = 200000, ["tokensPerMonth"] = 5000000 },
                    ["dataBoundary"] = new JsonArray("EU"),
                    ["attestationFloor"] = "declared",
                },
                ["roleMapping"] = new JsonObject(),
                ["members"] = new JsonArray(new JsonObject { ["username"] = Username, ["membership"] = "owner" }),
                ["apps"] = new JsonArray(),
            };
            if ((body["extensions"] as JsonObject)?["agentics.project"] is JsonObject ap)
            {
                var attrs = ap.DeepClone().AsObject();
                attrs.Remove("members");
                attrs["owner"] = Username;
                p["extensions"] = new JsonObject { ["agentics.project"] = attrs };
                foreach (var m in (ap["members"] as JsonArray ?? []))
                    p["members"]!.AsArray().Add(new JsonObject { ["username"] = m!.GetValue<string>(), ["membership"] = "member" });
            }
            if (Extensions.Contains("projects/{p}/git"))
            {
                var ext = p["extensions"] as JsonObject ?? new JsonObject { ["agentics.project"] = new JsonObject { ["owner"] = Username } };
                p["extensions"] = ext;
                ext["agentics.project"]!["repo"] = new JsonObject { ["remote"] = $"{Url}/x/agentics/git/{id}.git" };
            }
            if (!_projects.TryAdd(id, p)) return Problem(409, "conflict", $"Project '{id}' exists.");
            return Results.Json(p, statusCode: 201);
        });
        api.MapGet("/projects/{p}", (string p) =>
            _projects.TryGetValue(p, out var proj) ? Results.Json(proj) : Problem(404, "not_found", "No such project."));
        api.MapPut("/projects/{p}/apps/{a}", (string p, string a) =>
        {
            if (!_projects.TryGetValue(p, out var proj)) return Problem(404, "not_found", "No such project.");
            var apps = proj["apps"]!.AsArray();
            var isNew = apps.All(x => x!.GetValue<string>() != a);
            if (isNew) apps.Add(a);
            return Results.Json(new JsonObject { ["id"] = a, ["owner"] = Username }, statusCode: isNew ? 201 : 200);
        });
        api.MapPut("/projects/{p}/apps/{a}/stages/{s}", async (string p, string a, string s, HttpRequest req) =>
        {
            if (s != "dev") return Problem(404, "unknown_stage", "Only dev.");
            var body = (await JsonNode.ParseAsync(req.Body))!.AsObject();
            var roles = new JsonObject();
            var reasons = new JsonArray();
            foreach (var r in body["roles"]!.AsArray())
            {
                var name = r!["name"]!.GetValue<string>();
                if (name == "embed")
                    reasons.Add(new JsonObject { ["code"] = "protocol.unavailable", ["message"] = "role 'embed': no platform model speaks openai.embeddings" });
                else
                    roles[name] = new JsonObject
                    {
                        ["model"] = name + "-eu",
                        ["geography"] = new JsonArray("SE"),
                        ["attestation"] = "declared",
                        ["protocols"] = new JsonArray("openai.chat", "openai.responses"),
                    };
            }
            var grant = new JsonObject
            {
                ["project"] = p,
                ["app"] = a,
                ["stage"] = s,
                ["status"] = reasons.Count > 0 ? "denied" : "active",
                ["approvalUrl"] = null,
                ["reasons"] = reasons,
                ["roles"] = reasons.Count > 0 ? new JsonObject() : roles,
                ["limits"] = new JsonObject { ["tokensPerMinute"] = 200000, ["tokensPerMonth"] = 5000000 },
                ["credentialKinds"] = new JsonArray("key"),
                ["pendingRevision"] = null,
                ["suspended"] = false,
                ["inference"] = new JsonObject { ["openai"] = Url + "/openai/v1", ["anthropic"] = Url + "/anthropic" },
            };
            _grants[$"{p}/{a}/{s}"] = grant;
            return Results.Json(grant);
        });
        api.MapGet("/projects/{p}/apps/{a}/stages/{s}", (string p, string a, string s) =>
            _grants.TryGetValue($"{p}/{a}/{s}", out var g) ? Results.Json(g) : Problem(404, "not_found", "No registration."));
        api.MapPost("/projects/{p}/apps/{a}/stages/{s}/credentials", (string p, string a, string s) =>
        {
            if (!_grants.ContainsKey($"{p}/{a}/{s}")) return Problem(404, "not_found", "No registration.");
            var n = Interlocked.Increment(ref Mints);
            var id = $"cred_{n:D26}";
            var now = DateTimeOffset.UtcNow;
            var cred = new JsonObject
            {
                ["id"] = id,
                ["key"] = $"aip_fakeKeyNumber{n:D4}abcdWXYZ",
                ["holder"] = "developer",
                ["developer"] = Username,
                ["state"] = "live",
                ["createdAt"] = now.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'"),
                ["expiresAt"] = now.AddHours(12).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'"),
            };
            _creds[id] = cred;
            return Results.Json(cred, statusCode: 201);
        });
        api.MapGet("/projects/{p}/apps/{a}/stages/{s}/credentials/{id}", (string id) =>
        {
            if (!_creds.TryGetValue(id, out var c)) return Problem(404, "not_found", "No such credential.");
            var copy = c.DeepClone().AsObject();
            copy.Remove("key");
            return Results.Json(copy);
        });
        var x = app.MapGroup("/x/agentics");
        x.AddEndpointFilter(async (invocation, next) =>
        {
            var path = invocation.HttpContext.Request.Path.Value ?? "";
            if (path.EndsWith("/mcp", StringComparison.Ordinal)) return await next(invocation);
            var auth = invocation.HttpContext.Request.Headers.Authorization.ToString();
            var token = auth.StartsWith("Bearer ") ? auth[7..] : "";
            if (!_validTokens.ContainsKey(token)) return Problem(401, "invalid_credential", "No bearer token.");
            return await next(invocation);
        });
        x.MapGet("/usage", (HttpRequest req) =>
        {
            if (!Extensions.Contains("usage")) return Results.NotFound();
            LastUsageQuery = req.QueryString.Value;
            var groupBy = req.Query["groupBy"].ToString().Split(',', StringSplitOptions.RemoveEmptyEntries);
            JsonObject Row(string project, string dev, string dept, string model, long tin, long tout, long reqs)
            {
                var r = new JsonObject();
                foreach (var g in groupBy)
                    r[g] = g switch { "project" => project, "developer" => dev, "department" => dept, "platformModel" => model, _ => null };
                r["requests"] = reqs;
                r["inputTokens"] = tin;
                r["outputTokens"] = tout;
                r["cachedInputTokens"] = 0;
                return r;
            }
            var rows = new JsonArray(
                Row("home", Username, "service", "code-eu", 600, 300, 3),
                Row("radar", "anne.berg@tangkraft.test", "it", "code-eu", 200, 100, 1));
            return Results.Json(new JsonObject
            {
                ["from"] = "2026-11-09T00:00:00Z",
                ["to"] = "2026-12-09T00:00:00Z",
                ["groupBy"] = new JsonArray(groupBy.Select(g => (JsonNode)g).ToArray()),
                ["rows"] = rows,
                ["totals"] = new JsonObject { ["requests"] = 4, ["inputTokens"] = 800, ["outputTokens"] = 400, ["cachedInputTokens"] = 0, ["totalTokens"] = 1200 },
                ["notAttributed"] = new JsonObject { ["requests"] = 1, ["totalTokens"] = 800, ["byModel"] = new JsonObject { ["code-eu"] = 800 } },
                ["fictional"] = true,
                ["next"] = null,
            });
        });
        x.MapGet("/directory", () => Results.Json(new JsonObject
        {
            ["departments"] = new JsonArray(
                new JsonObject { ["key"] = "service", ["name"] = "Service & Aftermarket", ["projectCount"] = 1 },
                new JsonObject { ["key"] = "it", ["name"] = "IT", ["projectCount"] = 1 }),
            ["people"] = new JsonArray(),
        }));
        x.MapGet("/projects/{p}/pipeline", (string p) =>
            Pipeline is null ? Problem(404, "not_found", "No pipeline.") : Results.Json(Pipeline));
        x.MapPut("/projects/{p}/members/{u}", (string p, string u) =>
        {
            MemberPuts.Add($"{p}/{u}");
            return Results.Json(new JsonObject { ["username"] = u, ["membership"] = "member" }, statusCode: 201);
        });
        x.MapPost("/mcp", (HttpRequest req) =>
        {
            if (!McpAnswers) return Results.StatusCode(502);
            if (!req.Headers["api-key"].ToString().StartsWith("aip_", StringComparison.Ordinal)) return Results.StatusCode(401);
            return Results.Json(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = 1, ["result"] = new JsonObject { ["protocolVersion"] = "2025-06-18" } });
        });

        api.MapGet("/usage", (HttpRequest req) => Results.Json(new JsonObject
        {
            ["from"] = "2026-12-01T00:00:00Z",
            ["to"] = "2026-12-08T10:05:00Z",
            ["groupBy"] = new JsonArray("app", "platformModel"),
            ["rows"] = new JsonArray(new JsonObject
            {
                ["app"] = "codex",
                ["platformModel"] = "code-eu",
                ["requests"] = 3,
                ["inputTokens"] = 900,
                ["outputTokens"] = 600,
                ["cachedInputTokens"] = 0,
            }),
            ["next"] = null,
        }));
    }

    private JsonObject Discovery() => new()
    {
        ["contract"] = "ai-platform/1",
        ["conformance"] = "platform",
        ["platform"] = new JsonObject { ["id"] = Url, ["name"] = "Tangkraft AI", ["operator"] = "Tangkraft IT", ["instance"] = "twin" },
        ["auth"] = new JsonObject
        {
            ["issuer"] = Url + "/idp",
            ["brokered"] = false,
            ["clientId"] = "aip-cli",
            ["audience"] = Url,
            ["resource"] = Url,
            ["scopes"] = new JsonObject { ["develop"] = "ai.develop", ["deploy"] = "ai.deploy", ["admin"] = "ai.admin" },
            ["cli"] = new JsonObject { ["name"] = "pks ai", ["login"] = $"pks ai login {Url}" },
        },
        ["controlPlane"] = new JsonObject { ["url"] = Url + "/api/v1", ["auth"] = "bearer", ["selfServiceProjects"] = true },
        ["inference"] = new JsonObject
        {
            ["openai"] = new JsonObject { ["baseUrl"] = Url + "/openai/v1" },
            ["anthropic"] = new JsonObject { ["baseUrl"] = Url + "/anthropic" },
            ["mcp"] = null,
        },
        ["dataBoundary"] = new JsonObject { ["max"] = new JsonArray("EU"), ["dataPlane"] = new JsonArray("SE") },
        ["extensions"] = Extensions.Count == 0 ? null : new JsonObject
        {
            ["agentics"] = new JsonObject
            {
                ["prefix"] = "/x/agentics",
                ["demo"] = true,
                ["endpoints"] = new JsonArray(Extensions.Select(e => (JsonNode)e).ToArray()),
                ["mcp"] = new JsonObject
                {
                    ["url"] = Url + "/x/agentics/mcp",
                    ["serverName"] = "home",
                    ["transport"] = "streamable-http",
                    ["auth"] = "key",
                    ["apps"] = true,
                },
            },
        },
    };

    private IResult Problem(int status, string code, string detail) => Results.Json(new JsonObject
    {
        ["type"] = $"https://aip.example/ns/problem/{code}",
        ["title"] = code,
        ["status"] = status,
        ["detail"] = detail,
        ["code"] = code,
        ["login"] = $"pks ai login {Url}",
    }, statusCode: status, contentType: "application/problem+json");

    private static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
    }
}

using FluentAssertions;
using PKS.Infrastructure.Services;
using PKS.Infrastructure.Services.Models;
using System.Net;
using Xunit;

namespace PKS.CLI.Tests.Services.GitHub;

/// <summary>
/// GET requests revalidate with the ETag of the previous response. GitHub does not count a
/// 304 Not Modified against the primary rate limit, and the runner daemon polls every
/// registered repository on a fixed interval, so this is what keeps forty repositories
/// inside one user's 5,000 requests an hour.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Speed", "Fast")]
public class GitHubApiClientConditionalGetTests
{
    private sealed record Runs(int TotalCount);

    [Fact]
    public async Task GetAsync_SendsIfNoneMatchFromPreviousResponse()
    {
        var seen = new List<string?>();
        using var http = Http(request =>
        {
            seen.Add(request.Headers.TryGetValues("If-None-Match", out var v) ? v.Single() : null);
            return Ok("{\"total_count\":3}", "W/\"abc\"");
        });
        using var client = Client(http);

        await client.GetAsync<Runs>("repos/o/r/actions/runs?status=queued");
        await client.GetAsync<Runs>("repos/o/r/actions/runs?status=queued");

        seen.Should().Equal(null, "W/\"abc\"");
    }

    [Fact]
    public async Task GetAsync_On304_ReturnsTheCachedBody()
    {
        var calls = 0;
        using var http = Http(_ => ++calls == 1
            ? Ok("{\"total_count\":3}", "\"v1\"")
            : new HttpResponseMessage(HttpStatusCode.NotModified));
        using var client = Client(http);

        var first = await client.GetAsync<Runs>("repos/o/r/actions/runs");
        var second = await client.GetAsync<Runs>("repos/o/r/actions/runs");

        first!.TotalCount.Should().Be(3);
        second.Should().NotBeNull();
        second!.TotalCount.Should().Be(3);
    }

    [Fact]
    public async Task GetAsync_NewBodyReplacesTheCachedOne()
    {
        var calls = 0;
        using var http = Http(_ => ++calls switch
        {
            1 => Ok("{\"total_count\":1}", "\"v1\""),
            2 => Ok("{\"total_count\":2}", "\"v2\""),
            _ => new HttpResponseMessage(HttpStatusCode.NotModified),
        });
        using var client = Client(http);

        await client.GetAsync<Runs>("e");
        await client.GetAsync<Runs>("e");
        var third = await client.GetAsync<Runs>("e");

        third!.TotalCount.Should().Be(2);
    }

    [Fact]
    public async Task GetAsync_CachesPerEndpoint()
    {
        var seen = new List<(string Path, string? Etag)>();
        using var http = Http(request =>
        {
            var path = request.RequestUri!.PathAndQuery;
            seen.Add((path, request.Headers.TryGetValues("If-None-Match", out var v) ? v.Single() : null));
            return Ok("{\"total_count\":1}", path.Contains("a") ? "\"ea\"" : "\"eb\"");
        });
        using var client = Client(http);

        await client.GetAsync<Runs>("repos/a");
        await client.GetAsync<Runs>("repos/b");
        await client.GetAsync<Runs>("repos/a");

        seen[2].Etag.Should().Be("\"ea\"");
        seen[1].Etag.Should().BeNull();
    }

    [Fact]
    public async Task GetAsync_WithoutEtag_DoesNotSendIfNoneMatch()
    {
        var seen = new List<string?>();
        using var http = Http(request =>
        {
            seen.Add(request.Headers.TryGetValues("If-None-Match", out var v) ? v.Single() : null);
            return Ok("{\"total_count\":1}", etag: null);
        });
        using var client = Client(http);

        await client.GetAsync<Runs>("e");
        await client.GetAsync<Runs>("e");

        seen.Should().AllSatisfy(e => e.Should().BeNull());
    }

    [Fact]
    public async Task GetAsync_TokenChange_DropsTheCache()
    {
        // An ETag is computed per credential; a cached body read with one token must not be
        // served to a caller that has since switched to another.
        var seen = new List<string?>();
        using var http = Http(request =>
        {
            seen.Add(request.Headers.TryGetValues("If-None-Match", out var v) ? v.Single() : null);
            return Ok("{\"total_count\":1}", "\"v1\"");
        });
        using var client = Client(http);

        client.SetAuthenticationToken("ghp_one");
        await client.GetAsync<Runs>("e");
        client.SetAuthenticationToken("ghp_two");
        await client.GetAsync<Runs>("e");

        seen.Should().Equal(null, null);
    }

    [Fact]
    public async Task GetAsync_SameTokenReapplied_KeepsTheCache()
    {
        // GitHubActionsService re-applies the stored token before every call.
        var seen = new List<string?>();
        using var http = Http(request =>
        {
            seen.Add(request.Headers.TryGetValues("If-None-Match", out var v) ? v.Single() : null);
            return Ok("{\"total_count\":1}", "\"v1\"");
        });
        using var client = Client(http);

        client.SetAuthenticationToken("ghp_one");
        await client.GetAsync<Runs>("e");
        client.SetAuthenticationToken("ghp_one");
        await client.GetAsync<Runs>("e");

        seen.Should().Equal(null, "\"v1\"");
    }

    private static HttpResponseMessage Ok(string body, string? etag)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) };
        if (etag != null) response.Headers.TryAddWithoutValidation("ETag", etag);
        return response;
    }

    private static HttpClient Http(Func<HttpRequestMessage, HttpResponseMessage> respond) =>
        new(new StubHandler(respond));

    private static GitHubApiClient Client(HttpClient http) => new(
        http,
        new GitHubAuthConfig { ApiBaseUrl = "https://api.github.test/" },
        new GitHubRetryPolicy { MaxRetries = 0, HandleRateLimiting = false });

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> response) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(response(request));
    }
}

using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace PKS.Infrastructure.Services.Brain.Wrapped;

public sealed record WrappedUploadResult(string Audience, int ThumbsMissing, int ThumbsSent, IReadOnlyList<string> Failures);

/// Contract §5: PUT the bundle, then the thumbnails the server says it lacks.
/// Nothing here touches the published flag — that is the owner's switch on the site.
public sealed class WrappedUploader(HttpClient http)
{
    /// Where a thumbnail for `id` is looked for. Private: `private/thumbs/` (a folder
    /// put together by hand) and then `thumbs/` (what the generator writes). Public:
    /// only `public/thumbs/` — a private picture is never sent as a public one.
    public static IReadOnlyList<string> ThumbDirs(string outDir, string audience) => audience switch
    {
        "private" => [Path.Combine(outDir, "private", "thumbs"), Path.Combine(outDir, "thumbs")],
        "public" => [Path.Combine(outDir, "public", "thumbs")],
        _ => throw new ArgumentException($"Unknown audience '{audience}'"),
    };

    /// The local thumbnail for `id`, or null.
    public static string? ThumbFile(string outDir, string audience, string id) =>
        ThumbDirs(outDir, audience).Select(d => Path.Combine(d, id + ".webp")).FirstOrDefault(File.Exists);

    /// `reauthenticate` is asked for a fresh token after a 401 (access tokens live
    /// minutes, a full year is hundreds of thumbnails); null or the same value
    /// means the 401 stands.
    public async Task<WrappedUploadResult> UploadAsync(
        string apiBase, string token, int year, string audience, string outDir, CancellationToken ct = default,
        Func<CancellationToken, Task<string?>>? reauthenticate = null)
    {
        var json = await File.ReadAllTextAsync(Path.Combine(outDir, audience, "wrapped.json"), ct);
        return await UploadJsonAsync(apiBase, token, year, audience, json, id => ThumbFile(outDir, audience, id), ct, reauthenticate);
    }

    /// The bundle text as given, then each thumbnail the server lists as missing,
    /// read from wherever `thumbFor` says it is (null: there is none).
    public async Task<WrappedUploadResult> UploadJsonAsync(
        string apiBase, string token, int year, string audience, string json, Func<string, string?> thumbFor,
        CancellationToken ct = default, Func<CancellationToken, Task<string?>>? reauthenticate = null)
    {
        async Task<HttpResponseMessage> Send(Func<HttpRequestMessage> make)
        {
            var req = make();
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            var resp = await http.SendAsync(req, ct);
            if (resp.StatusCode != System.Net.HttpStatusCode.Unauthorized || reauthenticate is null) return resp;
            var fresh = await reauthenticate(ct);
            if (string.IsNullOrEmpty(fresh) || fresh == token) return resp;
            resp.Dispose();
            token = fresh;
            var retry = make();
            retry.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            return await http.SendAsync(retry, ct);
        }

        var url = $"{apiBase.TrimEnd('/')}/wrapped/{year}/{audience}";
        using var resp = await Send(() => new HttpRequestMessage(HttpMethod.Put, url)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        });
        var body = await resp.Content.ReadAsStringAsync(ct);
        if (resp.StatusCode == System.Net.HttpStatusCode.Forbidden && audience == "public")
            throw new InvalidOperationException(
                "The public bundle was not replaced: this year is published, and changing what visitors see needs a signed-in "
              + "login, not an upload token. Unpublish it on the site and upload again, or upload without --token/PKS_BRAIN_TOKEN.");
        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException($"PUT {audience} bundle: {(int)resp.StatusCode} {Short(body)}");

        var missing = new List<string>();
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("missingThumbs", out var mt) && mt.ValueKind == JsonValueKind.Array)
                missing.AddRange(mt.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!));
        }
        catch (JsonException) { }

        var failures = new List<string>();
        var sent = 0;
        foreach (var id in missing)
        {
            // Ids come from the server; only plain hex/uuid-shaped names are used as file names.
            // The private ids are the brain's own: uuids, opencode `ses_…`, Codex `rollout-…`.
            if (!System.Text.RegularExpressions.Regex.IsMatch(id, "^[A-Za-z0-9_-]{1,80}$")) { failures.Add($"{id}: unusable id"); continue; }
            var file = thumbFor(id);
            if (file is null || !File.Exists(file)) { failures.Add($"{id}: no local thumbnail"); continue; }
            var bytes = await File.ReadAllBytesAsync(file, ct);
            using var tresp = await Send(() =>
            {
                var treq = new HttpRequestMessage(HttpMethod.Put, $"{url}/thumbs/{id}") { Content = new ByteArrayContent(bytes) };
                treq.Content.Headers.ContentType = new MediaTypeHeaderValue("image/webp");
                return treq;
            });
            if (tresp.IsSuccessStatusCode) sent++;
            else failures.Add($"{id}: {(int)tresp.StatusCode} {Short(await tresp.Content.ReadAsStringAsync(ct))}");
        }

        return new WrappedUploadResult(audience, missing.Count, sent, failures);
    }

    /// Takes the stored public bundle down: deletes it (which also unpublishes the
    /// year), or — on a server without that route — unpublishes it. Used when the
    /// public build was stopped, so an older public bundle can neither stay live
    /// nor be republished. Returns what happened, for the console.
    public async Task<string> TakeDownPublicAsync(string apiBase, string token, int year, CancellationToken ct = default)
    {
        var url = $"{apiBase.TrimEnd('/')}/wrapped/{year}";
        using var del = new HttpRequestMessage(HttpMethod.Delete, $"{url}/public");
        del.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var dresp = await http.SendAsync(del, ct);
        if (dresp.IsSuccessStatusCode)
        {
            var body = await dresp.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(body);
            return doc.RootElement.TryGetProperty("deleted", out var d) && d.ValueKind == JsonValueKind.True
                ? "removed the public version stored on the site (the year is no longer published)"
                : "no public version was stored on the site";
        }

        if (dresp.StatusCode is not (System.Net.HttpStatusCode.NotFound or System.Net.HttpStatusCode.MethodNotAllowed))
            throw new InvalidOperationException($"DELETE public bundle: {(int)dresp.StatusCode} {Short(await dresp.Content.ReadAsStringAsync(ct))}");

        // An older server: unpublishing is what it offers, and any credential may.
        using var put = new HttpRequestMessage(HttpMethod.Put, $"{url}/state")
        {
            Content = new StringContent("{\"public\":false}", Encoding.UTF8, "application/json"),
        };
        put.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var presp = await http.SendAsync(put, ct);
        if (!presp.IsSuccessStatusCode)
            throw new InvalidOperationException($"Unpublish: {(int)presp.StatusCode} {Short(await presp.Content.ReadAsStringAsync(ct))}");
        return "unpublished the year on the site (this server cannot delete the stored public version; delete the year there before publishing again)";
    }

    private static string Short(string s) => s.Length > 200 ? s[..200] : s;
}

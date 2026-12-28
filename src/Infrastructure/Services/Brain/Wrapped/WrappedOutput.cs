using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;

namespace PKS.Infrastructure.Services.Brain.Wrapped;

/// The viewer files (viewer.js / viewer.css).
///
/// The canonical source is agentic-live-www `src/apps/www-site/public/wrapped/v1/`.
/// Order of preference:
///   1. a fresh copy from `{server}/wrapped/v1/` (the contract's "refresh when it can");
///   2. the copy embedded in this assembly: the csproj embeds
///      `Infrastructure/Resources/Wrapped/viewer.{js,css}` under the logical names
///      `wrapped/v1/viewer.js` and `wrapped/v1/viewer.css`. Refresh that copy by hand
///      when the viewer changes;
///   3. a minimal placeholder viewer, so the folder always opens.
public sealed class WrappedViewerAssets(HttpClient http)
{
    public const string EmbeddedJs = "wrapped/v1/viewer.js";
    public const string EmbeddedCss = "wrapped/v1/viewer.css";

    public sealed record Assets(string Js, string Css, string Origin);

    public async Task<Assets> GetAsync(string? server, CancellationToken ct = default)
    {
        if (!string.IsNullOrWhiteSpace(server))
        {
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromSeconds(15));
                var b = server.TrimEnd('/');
                var js = await FetchAsync($"{b}/wrapped/v1/viewer.js", "javascript", cts.Token);
                var css = js is null ? null : await FetchAsync($"{b}/wrapped/v1/viewer.css", "css", cts.Token);
                // A login page or a 404 page served as 200 must not replace the viewer.
                if (js is not null && css is not null
                    && js.Contains("window.WRAPPED", StringComparison.Ordinal) && js.Contains("wrapped-root", StringComparison.Ordinal)
                    && css.Contains("#wrapped-root", StringComparison.Ordinal))
                    return new Assets(js, css, $"{b}/wrapped/v1/");
            }
            catch (HttpRequestException) { }
            catch (TaskCanceledException) when (!ct.IsCancellationRequested) { }
        }

        var ejs = ReadEmbedded(EmbeddedJs);
        var ecss = ReadEmbedded(EmbeddedCss);
        if (ejs is not null && ecss is not null) return new Assets(ejs, ecss, "embedded copy");

        return new Assets(PlaceholderJs, PlaceholderCss, "placeholder (no viewer available)");
    }

    private async Task<string?> FetchAsync(string url, string mediaHint, CancellationToken ct)
    {
        using var res = await http.GetAsync(url, ct);
        if (!res.IsSuccessStatusCode) return null;
        var type = res.Content.Headers.ContentType?.MediaType ?? "";
        if (!type.Contains(mediaHint, StringComparison.OrdinalIgnoreCase)) return null;
        return await res.Content.ReadAsStringAsync(ct);
    }

    private static string? ReadEmbedded(string name)
    {
        using var s = Assembly.GetExecutingAssembly().GetManifestResourceStream(name);
        if (s is null) return null;
        using var r = new StreamReader(s, Encoding.UTF8);
        return r.ReadToEnd();
    }

    /// Lists the sessions, escaped. Only used when neither the server nor the
    /// embedded copy could supply the real viewer.
    public const string PlaceholderJs = """
(function () {
  'use strict';
  var W = window.WRAPPED || { sessions: [], topics: [] };
  var esc = function (v) { return String(v == null ? '' : v).replace(/[&<>"']/g, function (c) { return { '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]; }); };
  var root = document.getElementById('wrapped-root') || document.body.appendChild(document.createElement('div'));
  var thumbs = typeof window.WRAPPED_THUMBS === 'string' ? window.WRAPPED_THUMBS : 'thumbs/';
  var topics = {}; (W.topics || []).forEach(function (t) { topics[t.id] = t.name; });
  var html = '<h1>' + esc(W.year) + ' Wrapped</h1><p>' + esc((W.stats || {}).sessions) + ' sessioner, ' + esc((W.stats || {}).prompts) + ' prompts. (Midlertidig visning: den rigtige viewer kunne ikke hentes.)</p><ol>';
  (W.sessions || []).forEach(function (s) {
    html += '<li>' + (s.th ? '<img alt="" width="160" src="' + esc(thumbs + s.id + '.webp') + '">' : '') + '<b>' + esc(s.t) + '</b> <i>' + esc(topics[s.k]) + '</i><br>' + esc(s.s) + '</li>';
  });
  root.innerHTML = html + '</ol>';
})();
""";

    public const string PlaceholderCss = "body{font-family:system-ui,sans-serif;max-width:860px;margin:2rem auto;padding:0 1rem}li{margin:1rem 0}img{display:block;border-radius:6px}";
}

/// Writes the folder described in contract §3.
public static class WrappedOutput
{
    /// `<audience>/wrapped.js`: the bundle plus the two settings the viewer reads,
    /// like the platform's `…/bundle` route. They live in this file, not in an inline
    /// script, so the page works under `script-src 'self'`.
    public static string WrapJs(string json, string audience, string thumbs) =>
        "window.WRAPPED = " + json + ";\n"
        + "window.WRAPPED_THUMBS = " + JsonSerializer.Serialize(thumbs) + ";\n"
        + "window.WRAPPED_MODE = " + JsonSerializer.Serialize(audience) + ";\n";

    /// Thumbnail folder relative to the HTML page at the root of the output folder.
    public static string ThumbsFor(string audience) => audience == "public" ? "public/thumbs/" : "thumbs/";

    public static string Page(string title, string audience) => $$"""
<!doctype html>
<html lang="da">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1">
<meta http-equiv="Content-Security-Policy" content="default-src 'none'; script-src 'self'; style-src 'self'; img-src 'self'; form-action 'none'; base-uri 'none'">
<title>{{WebUtility.HtmlEncode(title)}}</title>
<link rel="stylesheet" href="viewer/viewer.css">
</head>
<body>
<div id="wrapped-root"></div>
<script src="{{audience}}/wrapped.js"></script>
<script src="viewer/viewer.js"></script>
</body>
</html>
""";

    public static void WriteViewer(string outDir, WrappedViewerAssets.Assets assets)
    {
        var dir = Path.Combine(outDir, "viewer");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "viewer.js"), assets.Js);
        File.WriteAllText(Path.Combine(dir, "viewer.css"), assets.Css);
    }

    public static string WriteBundle<T>(string outDir, string audience, T bundle)
    {
        var dir = Path.Combine(outDir, audience);
        Directory.CreateDirectory(dir);
        var json = JsonSerializer.Serialize(bundle, WrappedJson.Options);
        if (Encoding.UTF8.GetByteCount(json) > WrappedJson.MaxBundleBytes)
            throw new InvalidOperationException($"The {audience} bundle is larger than 8 MB.");
        File.WriteAllText(Path.Combine(dir, "wrapped.json"), json);
        File.WriteAllText(Path.Combine(dir, "wrapped.js"), WrapJs(json, audience, ThumbsFor(audience)));
        return json;
    }

    public static void WritePages(string outDir, int year, bool withPublic)
    {
        File.WriteAllText(Path.Combine(outDir, "index.html"), Page($"{year} Wrapped", "private"));
        var pub = Path.Combine(outDir, "public.html");
        if (withPublic) File.WriteAllText(pub, Page($"{year} Wrapped — offentlig", "public"));
        else if (File.Exists(pub)) File.Delete(pub);
    }

    /// Removes everything public from an earlier run. Called before the public
    /// build and again if it aborts, so an old bundle cannot be uploaded by mistake.
    public static void ClearPublic(string outDir)
    {
        var dir = Path.Combine(outDir, "public");
        if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        var page = Path.Combine(outDir, "public.html");
        if (File.Exists(page)) File.Delete(page);
    }

    public static void WriteReview(string outDir, int year, IReadOnlyList<WrappedReviewEntry> review, string? abortReason)
    {
        static string E(string? s) => WebUtility.HtmlEncode(s ?? "");
        var sb = new StringBuilder();
        sb.Append($$$"""
<!doctype html>
<html lang="da"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1">
<title>{{{year}}} Wrapped — maskering</title>
<style>
body{font-family:system-ui,sans-serif;margin:2rem auto;max-width:1100px;padding:0 1rem;color:#1d1d1f;background:#fafafa}
@media (prefers-color-scheme:dark){body{color:#eee;background:#121214}td,th{border-color:#333}}
table{border-collapse:collapse;width:100%;table-layout:fixed}td,th{border-bottom:1px solid #ddd;padding:.6rem;vertical-align:top;text-align:left;overflow-wrap:anywhere}
th:first-child,td:first-child{width:22%}
.dropped{color:#b42318}.masked{color:#b54708}.why{font-size:.85em;opacity:.75}.abort{padding:1rem;border:2px solid #b42318}
</style></head><body>
<h1>{{{year}}} Wrapped — hvad den offentlige udgave ændrer</h1>
<p>Kun til dig. Hver session der er maskeret eller fjernet i den offentlige udgave, med før og efter.</p>
""");
        if (abortReason is not null)
            sb.Append($"<p class=\"abort\"><b>Den offentlige udgave blev ikke bygget:</b> {E(abortReason)}</p>");
        sb.Append($"<p>{review.Count(r => r.Outcome == "masked")} maskeret, {review.Count(r => r.Outcome == "dropped")} fjernet.</p>");
        sb.Append("<table><thead><tr><th></th><th>Før</th><th>Efter</th></tr></thead><tbody>");
        foreach (var r in review.OrderBy(r => r.Outcome).ThenBy(r => r.BeforeTitle, StringComparer.Ordinal))
        {
            sb.Append($"<tr><td class=\"{E(r.Outcome)}\">{(r.Outcome == "dropped" ? "fjernet" : "maskeret")}<div class=\"why\">{E(r.Why)}</div></td>");
            sb.Append($"<td><b>{E(r.BeforeTitle)}</b><br>{E(r.BeforeSummary)}</td>");
            sb.Append(r.Outcome == "dropped" && r.AfterTitle.Length == 0
                ? "<td>—</td></tr>"
                : $"<td><b>{E(r.AfterTitle)}</b><br>{E(r.AfterSummary)}</td></tr>");
        }

        sb.Append("</tbody></table></body></html>\n");
        File.WriteAllText(Path.Combine(outDir, "review.html"), sb.ToString());
    }
}

using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PKS.Infrastructure.Services.Brain.Wrapped;

public sealed record WrappedRunOptions
{
    public required DateOnly From { get; init; }
    public required DateOnly To { get; init; }
    public required string OutDir { get; init; }
    public required WrappedNames Names { get; init; }
    public required string Salt { get; init; }
    public bool Images { get; init; } = true;
    public int Concurrency { get; init; } = 8;
    public int? Limit { get; init; }
    public string? ViewerServer { get; init; }
    public required string Generator { get; init; }
    public required string Home { get; init; }

    /// Called once with the number of images to make and the estimated price;
    /// false means "build without the new images".
    public required Func<int, decimal, Task<bool>> ConfirmImages { get; init; }
}

public sealed record WrappedRunResult(
    int Selected,
    int Sessions,
    int NewSummaries,
    int SummaryFailures,
    int PrivateThumbs,
    int PublicSessions,
    int PublicThumbs,
    int Masked,
    int Dropped,
    int ImagesMade,
    int ImageFailures,
    string? PublicAbort,
    string ViewerOrigin,
    long InputTokens,
    long OutputTokens);

/// select → summarise → embed → cluster → label → private bundle → mask →
/// public bundle → thumbnails → folder. Every paid step is cached in `.work/`.
public sealed class WrappedPipeline(
    IWrappedModelClient model,
    WrappedSelector selector,
    WrappedViewerAssets viewer,
    WrappedTextCleaner cleaner,
    WrappedWebpConverter webp)
{
    /// Estimate only: gpt-image-2, quality "low", 1024×768. Check the Foundry
    /// price sheet before trusting it for a large run.
    public const decimal EstimatedImagePriceUsd = 0.01m;

    private const string SummaryVersion = "s1";
    private const string MaskVersion = "m1";

    private long _in, _out;

    public async Task<WrappedRunResult> RunAsync(WrappedRunOptions o, IProgress<string> log, CancellationToken ct = default)
    {
        Directory.CreateDirectory(o.OutDir);
        var cache = new WrappedWorkCache(Path.Combine(o.OutDir, ".work"));
        var foreign = o.Names.CompileForeign();

        log.Report("Reading the brain …");
        var all = await selector.SelectAsync(o.From, o.To, ct);
        var selected = o.Limit is > 0 ? all.Take(o.Limit.Value).ToList() : all;
        log.Report($"{all.Count} session(s) with {WrappedSelector.MinPrompts}+ typed prompts"
            + (selected.Count < all.Count ? $"; using the newest {selected.Count} (--limit)" : ""));

        // 1. Summaries
        var summaries = new ConcurrentDictionary<string, WrappedSummary>(StringComparer.Ordinal);
        var newSums = 0; var sumFails = 0;
        var todo = new List<WrappedCandidate>();
        foreach (var c in selected)
        {
            var key = SummaryKey(c);
            if (cache.Get<WrappedSummary>("summaries", c.Id, key) is { } hit) summaries[c.Id] = hit;
            else todo.Add(c);
        }

        if (todo.Count > 0) log.Report($"Summarising {todo.Count} new session(s) with {FoundryWrappedModelClient.SummaryModel} …");
        await ForEachAsync(todo, o.Concurrency, async c =>
        {
            try
            {
                var s = await SummariseAsync(c, o.Home, ct);
                cache.Put("summaries", c.Id, SummaryKey(c), s);
                summaries[c.Id] = s;
                Interlocked.Increment(ref newSums);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Interlocked.Increment(ref sumFails);
                log.Report($"  summary failed for {c.Id[..Math.Min(8, c.Id.Length)]}: {First(ex.Message)}");
            }
        }, ct);

        var sessions = selected.Where(c => summaries.ContainsKey(c.Id)).ToList();
        if (sessions.Count == 0) throw new InvalidOperationException("No session could be summarised.");

        // 2. Embeddings
        log.Report("Embedding …");
        var texts = sessions.Select(c => EmbeddingText(c, summaries[c.Id], o.Home)).ToList();
        var vectors = new float[sessions.Count][];
        var missing = new List<int>();
        for (var i = 0; i < sessions.Count; i++)
        {
            var e = cache.Get<float[]>("embeddings", sessions[i].Id, WrappedPrompts.Hash(texts[i]));
            if (e is not null) vectors[i] = e; else missing.Add(i);
        }

        foreach (var batch in missing.Chunk(64))
        {
            var got = await model.EmbedAsync(batch.Select(i => texts[i]).ToList(), ct);
            for (var j = 0; j < batch.Length; j++)
            {
                vectors[batch[j]] = got[j];
                cache.Put("embeddings", sessions[batch[j]].Id, WrappedPrompts.Hash(texts[batch[j]]), got[j]);
            }
        }

        // 3. Clusters
        var fileDocs = sessions.Select(c =>
        {
            var toks = WrappedClustering.PathTokens(c.Edited, 3, o.Home);
            toks.AddRange(WrappedClustering.PathTokens(c.Read, 1, o.Home));
            var cwd = WrappedClustering.NormPath(c.Cwd + "/x", o.Home);
            var cut = cwd?.LastIndexOf('/') ?? -1;
            toks.Add("P:" + (cut > 0 ? cwd![..cut] : "."));
            return toks;
        }).ToList();
        var clusters = WrappedClustering.Cluster(vectors, WrappedClustering.TfIdf(fileDocs), sessions.Select(c => c.Id).ToList());
        log.Report($"{clusters.Topics} topic(s) in {clusters.Areas} area(s)");

        // 4. Labels
        var labels = await LabelAsync(sessions, summaries, clusters, cache, o.Home, ct);

        var bundle = WrappedBundleBuilder.BuildPrivate(sessions, summaries, clusters, labels, o.From, o.To,
            o.Generator, o.Home, DateTimeOffset.UtcNow, cleaner);

        // 5. Masking
        log.Report("Masking the public version …");
        var masks = new ConcurrentDictionary<string, WrappedMask>(StringComparer.Ordinal);
        var fp = o.Names.Fingerprint();
        await ForEachAsync(bundle.Sessions, o.Concurrency, async s =>
        {
            var topic = bundle.Topics[s.K].Name;
            var key = WrappedPrompts.Hash(MaskVersion, fp, s.T, s.S, string.Join(",", s.G), topic, s.Motif);
            var cached = cache.Get<WrappedMask>("masks", s.Id, key);
            if (cached is not null) { masks[s.Id] = cached; return; }
            try
            {
                var m = await MaskAsync(s, topic, o.Names, foreign, ct);
                cache.Put("masks", s.Id, key, m);
                masks[s.Id] = m;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // No entry: the builder drops the session.
                log.Report($"  masking failed for {s.Id[..Math.Min(8, s.Id.Length)]}: {First(ex.Message)}");
            }
        }, ct);
        var maskedLabels = await MaskLabelsAsync(bundle, o.Names, fp, cache, log, ct);

        WrappedOutput.ClearPublic(o.OutDir);
        WrappedPublicResult? pub = null;
        string? abort = null;
        try
        {
            pub = WrappedBundleBuilder.BuildPublic(bundle, masks, maskedLabels, foreign, o.Salt, o.Generator, DateTimeOffset.UtcNow);
        }
        catch (WrappedLeakException ex)
        {
            abort = ex.Message;
        }

        // 6. Thumbnails
        var thumbs = Path.Combine(o.OutDir, "thumbs");
        var pubThumbs = Path.Combine(o.OutDir, "public", "thumbs");
        Directory.CreateDirectory(thumbs);
        var jobs = ThumbJobs(bundle, pub?.Decisions, thumbs, pubThumbs);
        var paid = jobs.Where(j => !File.Exists(ImageCachePath(cache, j.Prompt))).Select(j => j.Prompt).Distinct().Count();

        var made = 0; var imgFails = 0;
        var generate = o.Images && paid > 0;
        if (generate && !webp.Available)
        {
            log.Report(WrappedWebpConverter.MissingHint);
            generate = false;
        }

        if (generate)
            generate = await o.ConfirmImages(paid, paid * EstimatedImagePriceUsd);
        if (pub is not null) Directory.CreateDirectory(pubThumbs);

        // One generation per distinct prompt; every target that wants it gets a copy.
        var scratch = cache.Dir("tmp");
        await ForEachAsync(jobs.GroupBy(j => j.Prompt).ToList(), Math.Min(o.Concurrency, 4), async g =>
        {
            var cached = ImageCachePath(cache, g.Key);
            if (!File.Exists(cached))
            {
                if (!generate) return;
                try
                {
                    var jpeg = await model.ImageAsync(g.Key, ct);
                    var bytes = await webp.ConvertAsync(jpeg, scratch, ct);
                    if (bytes.Length > WrappedJson.MaxThumbBytes) throw new InvalidOperationException($"thumbnail is {bytes.Length / 1024} KB");
                    var tmp = cached + ".tmp";
                    await File.WriteAllBytesAsync(tmp, bytes, ct);
                    File.Move(tmp, cached, overwrite: true);
                    Interlocked.Increment(ref made);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    Interlocked.Increment(ref imgFails);
                    log.Report($"  image failed: {First(ex.Message)}");
                    return;
                }
            }

            foreach (var j in g) File.Copy(cached, j.Target, overwrite: true);
        }, ct);

        foreach (var s in bundle.Sessions) (s.Th, s.Thh) = WrappedJson.Thumb(Path.Combine(thumbs, s.Id + ".webp"));

        if (pub is not null)
        {
            foreach (var s in pub.Bundle.Sessions) (s.Th, s.Thh) = WrappedJson.Thumb(Path.Combine(pubThumbs, s.Id + ".webp"));
            try
            {
                WrappedBundleBuilder.AssertClean(pub.Bundle, foreign);
            }
            catch (WrappedLeakException ex)
            {
                abort = ex.Message;
                pub = null;
            }
        }

        // 7. Folder
        var assets = await viewer.GetAsync(o.ViewerServer, ct);
        WrappedOutput.WriteViewer(o.OutDir, assets);
        WrappedOutput.WriteBundle(o.OutDir, "private", bundle);
        if (pub is not null) WrappedOutput.WriteBundle(o.OutDir, "public", pub.Bundle);
        else WrappedOutput.ClearPublic(o.OutDir);
        WrappedOutput.WritePages(o.OutDir, bundle.Year, pub is not null);
        WrappedOutput.WriteReview(o.OutDir, bundle.Year, pub?.Review ?? [], abort);

        return new WrappedRunResult(
            all.Count, bundle.Sessions.Count, newSums, sumFails,
            bundle.Sessions.Count(s => s.Th),
            pub?.Bundle.Sessions.Count ?? 0,
            pub?.Bundle.Sessions.Count(s => s.Th) ?? 0,
            pub?.Decisions.Count(d => d.Outcome == WrappedPublicOutcome.Masked) ?? 0,
            pub?.Decisions.Count(d => d.Outcome == WrappedPublicOutcome.Dropped) ?? 0,
            made, imgFails, abort, assets.Origin, _in, _out);
    }

    private static string SummaryKey(WrappedCandidate c) =>
        WrappedPrompts.Hash(SummaryVersion, c.Prompts.Count.ToString(), c.Last.ToUnixTimeMilliseconds().ToString());

    /// The thumbnails to fill, each as (image prompt, target file).
    ///
    /// Every picture is filled from the image cache, which is keyed by the prompt,
    /// so a target always holds the picture of its CURRENT motif. A private picture
    /// whose session has since moved on (new summary, new motif) is redrawn; until
    /// it is, it stays private: a kept session's public picture comes from its
    /// current motif's cache entry, never from `thumbs/<id>.webp`, whose motif no
    /// masking check has looked at. Masked sessions only get the masked motif's.
    public static List<(string Prompt, string Target)> ThumbJobs(
        WrappedPrivateBundle bundle, IReadOnlyList<WrappedPublicDecision>? decisions, string thumbs, string pubThumbs)
    {
        var jobs = bundle.Sessions.Where(s => s.Motif.Length > 0)
            .Select(s => (Prompt: ImagePrompt(s.Motif), Target: Path.Combine(thumbs, s.Id + ".webp"))).ToList();
        // MaskedMotif is the private motif for a kept session (empty when it names
        // someone), the masked one for a masked session, empty for a dropped one.
        if (decisions is not null)
            jobs.AddRange(decisions
                .Where(d => d.Outcome != WrappedPublicOutcome.Dropped && d.MaskedMotif.Length > 0)
                .Select(d => (Prompt: ImagePrompt(d.MaskedMotif), Target: Path.Combine(pubThumbs, d.PublicId + ".webp"))));
        return jobs;
    }

    public static string ImagePrompt(string motif) => WrappedPrompts.ImageStyle.Replace("{m}", motif.Trim());

    private static string ImageCachePath(WrappedWorkCache cache, string prompt) =>
        cache.BlobPath("images", WrappedPrompts.Hash(FoundryWrappedModelClient.ImageModel, FoundryWrappedModelClient.ImageSize, prompt), ".webp");

    private async Task<WrappedSummary> SummariseAsync(WrappedCandidate c, string home, CancellationToken ct) =>
        ParseSummary(await CallAsync(SummaryPrompt(c, home, cleaner), 500, ct), cleaner);

    /// The summary prompt for one session (shared with `pks brain sessions`).
    /// Prompts and the last reply are model input only.
    public static string SummaryPrompt(WrappedCandidate c, string home, WrappedTextCleaner cleaner)
    {
        var ps = c.Prompts.Select(p => p.Trim() is var t && t.Length > 700 ? t[..700] : t).ToList();
        var head = ps.Take(14).ToList();
        var tail = ps.Skip(14).ToList();
        if (tail.Count > 10) tail = ["…", .. tail.TakeLast(10)];
        var joined = cleaner.Clean(string.Join("\n---\n", head.Concat(tail)));
        if (joined.Length > 9000) joined = joined[..9000];
        var files = string.Join(", ", c.Edited.Take(25).Select(f => WrappedTextCleaner.RelPath(f.Path, home)));
        return WrappedPrompts.Fill(WrappedPrompts.Summary, new Dictionary<string, string>
        {
            ["tags"] = WrappedPrompts.Tags,
            ["cwd"] = cleaner.Clean(WrappedTextCleaner.RelPath(c.Cwd, home)),
            ["files"] = cleaner.Clean(files.Length > 0 ? files : "(ingen)"),
            ["prompts"] = joined,
            ["last"] = cleaner.Clean(WrappedSelector.LastReply(c.Source)) is { Length: > 0 } l ? l : "(ukendt)",
        });
    }

    public static WrappedSummary ParseSummary(string reply, WrappedTextCleaner cleaner)
    {
        using var doc = WrappedPrompts.ParseObject(reply);
        var r = doc.RootElement;
        return new WrappedSummary
        {
            Title = cleaner.Clean(Get(r, "title")),
            Summary = cleaner.Clean(Get(r, "summary")),
            Topic = cleaner.Clean(Get(r, "topic")),
            Motif = cleaner.Clean(Get(r, "motif")),
            Tags = Tags(r).Select(t => cleaner.Clean(t).ToLowerInvariant().Trim()).Where(t => t.Length > 0).Take(5).ToList(),
        };
    }

    public static string EmbeddingText(WrappedCandidate c, WrappedSummary m, string home)
    {
        var dirs = c.Edited.Take(30).Select(f => WrappedClustering.NormPath(f.Path, home)).Where(p => p is not null)
            .Select(p => string.Join('/', p!.Split('/').Take(4))).Distinct().Order(StringComparer.Ordinal).Take(10);
        return $"{m.Topic}. {m.Title}. {m.Summary} Mærker: {string.Join(", ", m.Tags)}. Mapper: {string.Join(", ", dirs)}";
    }

    private Task<WrappedLabels> LabelAsync(List<WrappedCandidate> sessions, IReadOnlyDictionary<string, WrappedSummary> sums,
        WrappedClustering.Result cl, WrappedWorkCache cache, string home, CancellationToken ct) =>
        LabelAsync(CallAsync, cleaner, sessions, sums, cl, cache, home, ct);

    /// One model call that names every topic and area (shared with `pks brain sessions`).
    public static async Task<WrappedLabels> LabelAsync(Func<string, int, CancellationToken, Task<string>> call,
        WrappedTextCleaner cleaner, List<WrappedCandidate> sessions, IReadOnlyDictionary<string, WrappedSummary> sums,
        WrappedClustering.Result cl, WrappedWorkCache cache, string home, CancellationToken ct)
    {
        var spec = new List<string>();
        for (var k = 0; k < cl.Topics; k++)
        {
            var idx = Enumerable.Range(0, sessions.Count).Where(i => cl.TopicOf[i] == k).ToList();
            var paths = idx.SelectMany(i => sessions[i].Edited.Select(f => WrappedClustering.NormPath(f.Path, home)))
                .Where(p => p is not null).Select(p => string.Join('/', p!.Split('/').Take(4)))
                .GroupBy(p => p).OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal).Take(6).Select(g => g.Key);
            var subjects = idx.Select(i => sums[sessions[i].Id].Topic).GroupBy(t => t).OrderByDescending(g => g.Count())
                .ThenBy(g => g.Key, StringComparer.Ordinal).Take(6).Select(g => g.Key);
            var titles = idx.Take(14).Select(i => sums[sessions[i].Id].Title);
            spec.Add($"EMNE {k} ({idx.Count} sessioner, område {cl.AreaOfTopic[k]})\nfiler: {string.Join(", ", paths)}\n"
                   + $"emner: {string.Join("; ", subjects)}\ntitler: {string.Join("; ", titles)}");
        }

        var prompt = WrappedPrompts.Fill(WrappedPrompts.Labels, new Dictionary<string, string>
        {
            ["nareas"] = cl.Areas.ToString(),
            ["spec"] = cleaner.Clean(string.Join("\n\n", spec)),
        });
        var key = WrappedPrompts.Hash(prompt);
        var cached = cache.Get<Dictionary<string, JsonElement>>("labels", "labels", key);
        JsonElement root;
        if (cached is not null)
        {
            root = JsonSerializer.SerializeToElement(cached);
        }
        else
        {
            try
            {
                var reply = await call(prompt, 8000, ct);
                using var doc = WrappedPrompts.ParseObject(reply);
                root = doc.RootElement.Clone();
                cache.Put("labels", "labels", key, JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(root.GetRawText()));
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException or HttpRequestException)
            {
                // Fall back to the most common per-session topic: worse names, same structure.
                return new WrappedLabels(
                    Enumerable.Range(0, cl.Topics).ToDictionary(k => k, k => (
                        Enumerable.Range(0, sessions.Count).Where(i => cl.TopicOf[i] == k).Select(i => sums[sessions[i].Id].Topic)
                            .GroupBy(t => t).OrderByDescending(g => g.Count()).First().Key, "")),
                    new Dictionary<int, string>());
            }
        }

        var topics = new Dictionary<int, (string, string)>();
        if (root.TryGetProperty("topics", out var t) && t.ValueKind == JsonValueKind.Object)
            foreach (var p in t.EnumerateObject())
                if (int.TryParse(p.Name, out var k) && p.Value.ValueKind == JsonValueKind.Object)
                    topics[k] = (Get(p.Value, "name"), Get(p.Value, "about"));
        var areas = new Dictionary<int, string>();
        if (root.TryGetProperty("areas", out var a) && a.ValueKind == JsonValueKind.Object)
            foreach (var p in a.EnumerateObject())
                if (int.TryParse(p.Name, out var k) && p.Value.ValueKind == JsonValueKind.String)
                    areas[k] = p.Value.GetString() ?? "";
        return new WrappedLabels(topics, areas);
    }

    private async Task<WrappedMask> MaskAsync(WrappedPrivateSession s, string topic, WrappedNames names,
        IReadOnlyList<(string Name, Regex Pattern)> foreign, CancellationToken ct)
    {
        var src = string.Join(" ", s.T, s.S, string.Join(" ", s.G), topic, s.Motif);
        var found = foreign.Where(f => f.Pattern.IsMatch(src)).Select(f => f.Name).Distinct().ToList();
        var prompt = WrappedPrompts.Fill(WrappedPrompts.Mask, new Dictionary<string, string>
        {
            ["foreign"] = foreign.Count > 0 ? string.Join(", ", foreign.Select(f => f.Name)) : "(ingen kendte)",
            ["own"] = names.Own.Count > 0 ? string.Join(", ", names.Own) : "(ingen angivet)",
            ["topic"] = topic,
            ["title"] = s.T,
            ["summary"] = s.S,
            ["tags"] = string.Join(", ", s.G),
            ["motif"] = s.Motif,
            ["found"] = found.Count > 0 ? string.Join(", ", found) : "ingen",
        });
        var reply = await CallAsync(prompt, 700, ct);
        using var doc = WrappedPrompts.ParseObject(reply);
        var r = doc.RootElement;
        return new WrappedMask
        {
            Action = Get(r, "action"),
            Title = cleaner.Clean(Get(r, "title")),
            Summary = cleaner.Clean(Get(r, "summary")),
            Tags = Tags(r).Select(cleaner.Clean).ToList(),
            Motif = cleaner.Clean(Get(r, "motif")),
            Why = Get(r, "why"),
        };
    }

    private async Task<WrappedMaskedLabels?> MaskLabelsAsync(WrappedPrivateBundle bundle, WrappedNames names, string fp,
        WrappedWorkCache cache, IProgress<string> log, CancellationToken ct)
    {
        var areas = bundle.Areas.Select(a => a.Name).ToList();
        var topics = bundle.Topics.Select(t => t.Name).ToList();
        var about = bundle.Topics.Select(t => t.About).ToList();
        var key = WrappedPrompts.Hash(MaskVersion, fp, JsonSerializer.Serialize(new { areas, topics, about }));
        if (cache.Get<WrappedMaskedLabels>("masks", "_labels", key) is { } hit) return hit;
        try
        {
            var prompt = WrappedPrompts.Fill(WrappedPrompts.MaskLabels, new Dictionary<string, string>
            {
                ["foreign"] = string.Join(", ", names.Foreign.Select(f => f.Name)),
                ["own"] = string.Join(", ", names.Own),
                ["areas"] = JsonSerializer.Serialize(areas, WrappedJson.Options),
                ["topics"] = JsonSerializer.Serialize(topics, WrappedJson.Options),
                ["about"] = JsonSerializer.Serialize(about, WrappedJson.Options),
            });
            var reply = await CallAsync(prompt, 6000, ct);
            using var doc = WrappedPrompts.ParseObject(reply);
            List<string> Arr(string n) => doc.RootElement.TryGetProperty(n, out var a) && a.ValueKind == JsonValueKind.Array
                ? a.EnumerateArray().Select(x => cleaner.Clean(x.ValueKind == JsonValueKind.String ? x.GetString() : "")).ToList() : [];
            var result = new WrappedMaskedLabels(Arr("areas"), Arr("topics"), Arr("about"));
            if (result.Areas.Count != areas.Count || result.Topics.Count != topics.Count)
            {
                log.Report("  topic-name masking returned the wrong number of names; using neutral names");
                return null;
            }

            cache.Put("masks", "_labels", key, result);
            return result;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.Report($"  topic-name masking failed ({First(ex.Message)}); using neutral names");
            return null;
        }
    }

    private async Task<string> CallAsync(string prompt, int maxTokens, CancellationToken ct)
    {
        var r = await model.CompleteAsync(prompt, maxTokens, ct);
        Interlocked.Add(ref _in, r.InputTokens);
        Interlocked.Add(ref _out, r.OutputTokens);
        return r.Text;
    }

    private static string Get(JsonElement el, string name) =>
        el.TryGetProperty(name, out var v) ? (v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : v.ToString()) : "";

    private static IEnumerable<string> Tags(JsonElement el) =>
        el.TryGetProperty("tags", out var t) && t.ValueKind == JsonValueKind.Array
            ? t.EnumerateArray().Select(x => x.ValueKind == JsonValueKind.String ? x.GetString() ?? "" : x.ToString())
            : [];

    private static string First(string s)
    {
        var flat = System.Text.RegularExpressions.Regex.Replace(s, @"\s+", " ").Trim();
        return flat.Length > 240 ? flat[..240] : flat;
    }

    private static Task ForEachAsync<T>(IEnumerable<T> items, int concurrency, Func<T, Task> body, CancellationToken ct) =>
        Parallel.ForEachAsync(items, new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, concurrency), CancellationToken = ct },
            async (x, _) => await body(x));
}

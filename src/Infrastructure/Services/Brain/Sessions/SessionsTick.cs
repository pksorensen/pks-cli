using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;
using PKS.Infrastructure.Services.Brain.Asf;
using PKS.Infrastructure.Services.Brain.Wrapped;

namespace PKS.Infrastructure.Services.Brain.Sessions;

public sealed record SessionsTickOptions
{
    public required SessionsStore Store { get; init; }
    public required string Machine { get; init; }
    public required string Label { get; init; }
    public required string Home { get; init; }
    public DateTimeOffset Now { get; init; } = DateTimeOffset.UtcNow;
    public int SinceDays { get; init; } = 365;
    public int MaxModelCalls { get; init; } = 40;
    public bool Images { get; init; }
    public int MaxImages { get; init; } = 10;
    public bool Recluster { get; init; }

    /// Only the newest N transcripts (by mtime) are looked at. A testing aid.
    public int? Limit { get; init; }

    /// Build and write `<store>/dry-run/`, upload nothing, leave `bundle.json` alone.
    public bool DryRun { get; init; }

    /// Upload target; null with DryRun.
    public string? ApiBase { get; init; }
    public SessionsClient.TokenSource? Token { get; init; }

    /// Test seam for `/proc`.
    public string? ProcRoot { get; init; }
    public int Concurrency { get; init; } = 4;
}

public sealed class SessionsTickResult
{
    public int Discovered { get; set; }
    public int Read { get; set; }
    public int Kept { get; set; }
    public int Open { get; set; }
    public int ModelCalls { get; set; }
    public int Summarised { get; set; }
    public int PendingSummaries { get; set; }
    public int ImagesMade { get; set; }
    public bool ModelReady { get; set; }
    public string? ModelProblem { get; set; }
    public bool Reclustered { get; set; }
    public bool SlicePut { get; set; }
    public bool SliceUnchanged { get; set; }
    public int ThumbsSent { get; set; }
    public bool LivePut { get; set; }
    public string? DryRunDir { get; set; }
    public SessionsSlice Slice { get; set; } = new();
    public SessionsLive Live { get; set; } = new();
    public List<string> Problems { get; } = [];
}

/// Topic names and centroids between full re-clusterings (contract §9.4.7).
public sealed class SessionsTopicState
{
    [JsonPropertyName("at")] public long At { get; set; }
    [JsonPropertyName("topics")] public List<SessionsTopic> Topics { get; set; } = [];
    [JsonPropertyName("areas")] public List<string> Areas { get; set; } = [];
    [JsonPropertyName("assign")] public Dictionary<string, int> Assign { get; set; } = new(StringComparer.Ordinal);
}

public sealed class SessionsTopic
{
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("area")] public int Area { get; set; }
    [JsonPropertyName("centroid")] public float[] Centroid { get; set; } = [];
}

/// Local-only inputs derived from a transcript, cached on (mtime, bytes) so an
/// unchanged session is never re-read. File paths feed the clustering only.
public sealed class SessionsInputs
{
    [JsonPropertyName("edited")] public List<SessionsFileCount> Edited { get; set; } = [];
    [JsonPropertyName("read")] public List<SessionsFileCount> Read { get; set; } = [];
    [JsonPropertyName("claudeTitle")] public string ClaudeTitle { get; set; } = "";
}

public sealed class SessionsFileCount
{
    [JsonPropertyName("p")] public string P { get; set; } = "";
    [JsonPropertyName("n")] public int N { get; set; }
}

/// One tick of `pks brain sessions` (contract §9.4): discover → cursor diff →
/// live state → summaries → embeddings → topics → related → thumbnails → push.
/// Never runs `brain ingest`, never reads the firehoses, and uploads nothing
/// but <see cref="SessionsRecord"/>s.
public sealed class SessionsTick(
    IEnumerable<IAgentSessionSource> sources,
    IWrappedModelClient model,
    ISecretMasker masker,
    WrappedWebpConverter? webp,
    SessionsClient? client)
{
    public const string SummaryVersion = "s1";
    public static readonly TimeSpan ReclusterEvery = TimeSpan.FromHours(24);

    private int _calls;

    public async Task<SessionsTickResult> RunAsync(SessionsTickOptions o, IProgress<string>? log = null, CancellationToken ct = default)
    {
        var res = new SessionsTickResult();
        var store = o.Store;
        var work = store.Work;
        var nowMs = o.Now.ToUnixTimeMilliseconds();
        var sinceMs = o.Now.AddDays(-Math.Max(1, o.SinceDays)).ToUnixTimeMilliseconds();
        var cleaner = new WrappedTextCleaner(masker, []);

        // 1. Discover.
        var found = new List<(IAgentSessionSource Source, DiscoveredAgentSession Session)>();
        foreach (var src in sources)
        {
            if (!src.IsAvailable) continue;
            try
            {
                foreach (var s in src.Discover()) found.Add((src, s));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                res.Problems.Add($"{src.Kind}: {ex.Message}");
            }
        }

        var discovered = AgentSessionDedupe.OnePerSession(found, out _)
            .Where(d => !SessionLiveState.IsAgentId(d.Session.NativeSessionId))
            .Where(d => !SessionLiveState.AutoSlug.IsMatch(d.Session.ProjectSlug))
            .Where(d => new DateTimeOffset(DateTime.SpecifyKind(d.Session.LastModifiedUtc, DateTimeKind.Utc)).ToUnixTimeMilliseconds() >= sinceMs)
            .OrderByDescending(d => d.Session.LastModifiedUtc).ThenBy(d => d.Session.CursorKey, StringComparer.Ordinal)
            .ToList();
        if (o.Limit is > 0) discovered = discovered.Take(o.Limit.Value).ToList();
        res.Discovered = discovered.Count;

        // 2. Live state.
        var live = new SessionLiveState(o.Home);
        var open = live.OpenSessions(o.ProcRoot);
        var tabs = live.TabNames();

        // 3. Cursor diff.
        var cursor = store.LoadCursor();
        var newCursor = new Dictionary<string, SessionsCursorRow>(StringComparer.Ordinal);
        var promptsRead = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var facts = new List<(DiscoveredAgentSession D, IAgentSessionSource Src, SessionsCursorRow Row, SessionsInputs In)>();
        foreach (var (src, d) in discovered)
        {
            ct.ThrowIfCancellationRequested();
            var mtime = new DateTimeOffset(DateTime.SpecifyKind(d.LastModifiedUtc, DateTimeKind.Utc)).ToUnixTimeMilliseconds();
            var inputsKey = $"{mtime}:{d.Bytes}";
            SessionsInputs? inputs = null;
            if (cursor.TryGetValue(d.CursorKey, out var row) && row.Path == d.SourcePath && row.Mtime == mtime && row.Bytes == d.Bytes)
            {
                inputs = work.Get<SessionsInputs>("inputs", d.CursorKey, inputsKey);
            }

            if (inputs is null || row is null)
            {
                (row, inputs, var texts) = await ReadAsync(src, d, mtime, ct);
                res.Read++;
                work.Put("inputs", d.CursorKey, inputsKey, inputs);
                promptsRead[d.CursorKey] = texts;
            }

            newCursor[d.CursorKey] = row;
            var isOpen = d.SourceKind == AsfSource.Claude && open.Contains(d.NativeSessionId);
            if ((row.Prompts >= SessionLiveState.MinPrompts || isOpen) && Math.Max(row.Last, isOpen ? nowMs : 0) >= sinceMs)
                facts.Add((d, src, row, inputs));
        }

        // Only a read cache, so it is kept even when the upload fails: nothing is read twice.
        store.SaveCursor(newCursor);
        res.Kept = facts.Count;
        var openIds = facts.Where(f => f.D.SourceKind == AsfSource.Claude && open.Contains(f.D.NativeSessionId))
            .Select(f => f.D.NativeSessionId).ToHashSet(StringComparer.Ordinal);
        res.Open = openIds.Count;

        // 4. Summaries — only on a cache miss, newest first, within the budget.
        var ready = o.MaxModelCalls > 0;
        if (ready)
        {
            res.ModelProblem = await model.CheckReadyAsync(ct);
            ready = res.ModelProblem is null;
        }

        res.ModelReady = ready;
        var summaries = new ConcurrentDictionary<string, WrappedSummary>(StringComparer.Ordinal);
        var todo = new List<(DiscoveredAgentSession D, IAgentSessionSource Src, SessionsCursorRow Row, SessionsInputs In)>();
        foreach (var f in facts)
        {
            var key = SummaryKey(f.Row);
            if (work.Get<WrappedSummary>("summaries", f.D.CursorKey, key) is { } hit) summaries[f.D.CursorKey] = hit;
            else
            {
                todo.Add(f);
                // Until the new summary exists, the previous one stands in.
                if (work.Get<WrappedSummary>("summaries-latest", f.D.CursorKey, "latest") is { } prev) summaries[f.D.CursorKey] = prev;
            }
        }

        var budget = ready ? todo.Take(Math.Max(0, o.MaxModelCalls)).ToList() : [];
        res.PendingSummaries = todo.Count - budget.Count;
        if (budget.Count > 0) log?.Report($"Summarising {budget.Count} session(s) with {FoundryWrappedModelClient.SummaryModel} …");
        var summarised = 0;
        await Parallel.ForEachAsync(budget, new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, o.Concurrency), CancellationToken = ct },
            async (f, token) =>
            {
                try
                {
                    if (!promptsRead.TryGetValue(f.D.CursorKey, out var texts))
                        (_, _, texts) = await ReadAsync(f.Src, f.D, f.Row.Mtime, ct);
                    var cand = Candidate(f.D, f.Row, f.In, texts);
                    Interlocked.Increment(ref _calls);
                    var reply = await model.CompleteAsync(WrappedPipeline.SummaryPrompt(cand, o.Home, cleaner), 500, ct);
                    var s = WrappedPipeline.ParseSummary(reply.Text, cleaner);
                    work.Put("summaries", f.D.CursorKey, SummaryKey(f.Row), s);
                    work.Put("summaries-latest", f.D.CursorKey, "latest", s);
                    summaries[f.D.CursorKey] = s;
                    Interlocked.Increment(ref summarised);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    lock (res.Problems) res.Problems.Add($"summary {f.D.NativeSessionId[..Math.Min(8, f.D.NativeSessionId.Length)]}: {First(ex.Message)}");
                }
            });
        res.Summarised = summarised;
        promptsRead.Clear();

        // 5. Embeddings for every summarised session, cached on their input text.
        var withSum = facts.Where(f => summaries.ContainsKey(f.D.CursorKey)).ToList();
        var texts2 = withSum.Select(f => WrappedPipeline.EmbeddingText(Candidate(f.D, f.Row, f.In, []), summaries[f.D.CursorKey], o.Home)).ToList();
        var vectors = new float[withSum.Count][];
        var missing = new List<int>();
        for (var i = 0; i < withSum.Count; i++)
        {
            if (work.Get<float[]>("embeddings", withSum[i].D.CursorKey, WrappedPrompts.Hash(texts2[i])) is { } e) vectors[i] = e;
            else missing.Add(i);
        }

        if (ready && missing.Count > 0)
        {
            // Batched, 64 texts a call; at most four calls a tick, the rest next tick.
            foreach (var batch in missing.Chunk(64).Take(4))
            {
                try
                {
                    Interlocked.Increment(ref _calls);
                    var got = await model.EmbedAsync(batch.Select(i => texts2[i]).ToList(), ct);
                    for (var j = 0; j < batch.Length; j++)
                    {
                        vectors[batch[j]] = got[j];
                        work.Put("embeddings", withSum[batch[j]].D.CursorKey, WrappedPrompts.Hash(texts2[batch[j]]), got[j]);
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    res.Problems.Add($"embeddings: {First(ex.Message)}");
                    break;
                }
            }
        }

        var vecIdx = Enumerable.Range(0, withSum.Count).Where(i => vectors[i] is not null).ToList();
        var vecSessions = vecIdx.Select(i => withSum[i]).ToList();
        var vecs = vecIdx.Select(i => vectors[i]).ToList();
        var fileRows = WrappedClustering.TfIdf(vecSessions.Select(f => FileTokens(f.In, f.Row.Cwd, o.Home)).ToList());

        // 6. Topics and areas: a full clustering at most once a day, nearest centroid between.
        var topicState = work.Get<SessionsTopicState>("topics", "state", "v1");
        var due = o.Recluster || topicState is null || nowMs - topicState.At > (long)ReclusterEvery.TotalMilliseconds;
        if (due && ready && vecSessions.Count >= 2)
        {
            try
            {
                var ids = vecSessions.Select(f => f.D.CursorKey).ToList();
                var cl = WrappedClustering.Cluster(vecs, fileRows, ids);
                var cands = vecSessions.Select(f => Candidate(f.D, f.Row, f.In, [])).ToList();
                var sums = new Dictionary<string, WrappedSummary>(StringComparer.Ordinal);
                foreach (var f in vecSessions) sums.TryAdd(f.D.NativeSessionId, summaries[f.D.CursorKey]);
                var labels = await WrappedPipeline.LabelAsync(async (p, max, c) =>
                {
                    Interlocked.Increment(ref _calls);
                    return (await model.CompleteAsync(p, max, c)).Text;
                }, cleaner, cands, sums, cl, work, o.Home, ct);
                topicState = BuildTopicState(cl, labels, ids, vecs, nowMs);
                work.Put("topics", "state", "v1", topicState);
                res.Reclustered = true;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                res.Problems.Add($"topics: {First(ex.Message)}");
            }
        }

        // 7. Related: blended similarity, recomputed only when its inputs changed.
        var related = Related(vecSessions.Select(f => f.D.CursorKey).ToList(), vecs, fileRows, work);

        // 8. Thumbnails.
        var thumbs = new Dictionary<string, (string Thh, string Path)>(StringComparer.Ordinal);
        var canDraw = o.Images && ready && webp is { Available: true };
        if (o.Images && webp is { Available: false }) res.Problems.Add(WrappedWebpConverter.MissingHint);
        foreach (var f in facts.OrderByDescending(f => f.Row.Last))
        {
            // A picture already drawn elsewhere (e.g. by Wrapped) for this session, dropped into
            // <state>/seed/thumbs/<session id>.webp, is used as is — no model call.
            var seeded = store.SeedThumbPath(f.D.NativeSessionId);
            if (seeded is not null)
            {
                thumbs[f.D.NativeSessionId] = (WrappedJson.ThumbHash(File.ReadAllBytes(seeded)), seeded);
                continue;
            }

            if (!summaries.TryGetValue(f.D.CursorKey, out var s) || s.Motif.Length == 0) continue;
            var prompt = WrappedPipeline.ImagePrompt(s.Motif);
            var path = work.BlobPath("images", WrappedPrompts.Hash(FoundryWrappedModelClient.ImageModel, FoundryWrappedModelClient.ImageSize, prompt), ".webp");
            if (!File.Exists(path) && canDraw && res.ImagesMade < o.MaxImages)
            {
                try
                {
                    Interlocked.Increment(ref _calls);
                    var jpeg = await model.ImageAsync(prompt, ct);
                    var bytes = await webp!.ConvertAsync(jpeg, work.Dir("tmp"), ct);
                    if (bytes.Length > SessionsJson.MaxThumbBytes) throw new InvalidOperationException($"thumbnail is {bytes.Length / 1024} KB");
                    await File.WriteAllBytesAsync(path + ".tmp", bytes, ct);
                    File.Move(path + ".tmp", path, overwrite: true);
                    res.ImagesMade++;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    res.Problems.Add($"image: {First(ex.Message)}");
                }
            }

            if (File.Exists(path)) thumbs[f.D.NativeSessionId] = (WrappedJson.ThumbHash(File.ReadAllBytes(path)), path);
        }

        // 9. Records and slice.
        var records = new List<SessionsRecord>();
        var vecOf = vecSessions.Select((f, i) => (f.D.CursorKey, i)).ToDictionary(x => x.CursorKey, x => x.i, StringComparer.Ordinal);
        foreach (var f in facts)
        {
            summaries.TryGetValue(f.D.CursorKey, out var s);
            var (topic, area) = TopicOf(f.D.CursorKey, s, topicState, vecOf.TryGetValue(f.D.CursorKey, out var vi) ? vecs[vi] : null);
            var rel = related.GetValueOrDefault(f.D.CursorKey, [])
                .Select(k => k.Split(':', 2)).Where(p => p.Length == 2 && p[0] == f.D.SourceKind).Select(p => p[1]);
            var fx = new SessionsFacts
            {
                Id = f.D.NativeSessionId,
                Tool = f.D.SourceKind,
                Cwd = f.Row.Cwd,
                Project = f.Row.Project,
                // Fallback titles are raw local text (Claude's aiTitle comes from the opening
                // prompt): mask them like the model's summaries before they become fields.
                Tab = cleaner.Clean(tabs.GetValueOrDefault(f.D.NativeSessionId, "")),
                First = f.Row.First > 0 ? f.Row.First : f.Row.Mtime,
                Last = Math.Max(f.Row.Last, f.Row.First > 0 ? f.Row.First : f.Row.Mtime),
                Prompts = f.Row.Prompts,
                Resumable = f.D.Origin is null && SessionsRecords.IsAbsolute(f.Row.Cwd),
                ClaudeTitle = cleaner.Clean(f.In.ClaudeTitle),
            };
            var r = SessionsRecords.Build(fx, s?.Title, s?.Summary, s?.Tags, topic, area, rel,
                thumbs.TryGetValue(f.D.NativeSessionId, out var th) ? th.Thh : null);
            if (r is not null) records.Add(r);
        }

        var previous = store.LoadBundle();
        var slice = SessionsRecords.Slice(o.Label, nowMs, records);
        while (slice.Sessions.Count > 0 && JsonSerializer.SerializeToUtf8Bytes(slice, SessionsJson.Options).Length > SessionsJson.MaxSliceBytes)
            slice.Sessions.RemoveAt(slice.Sessions.Count - 1);
        var unchanged = previous is not null && SessionsJson.ContentHash(previous) == SessionsJson.ContentHash(slice);
        if (unchanged) slice.BuiltAt = previous!.BuiltAt;
        res.Slice = slice;
        res.SliceUnchanged = unchanged;

        // Open now, not when the tick began: the live push has kept sending in between.
        SessionsLive LiveNow()
        {
            var openNow = live.OpenSessions(o.ProcRoot);
            var held = store.LoadServerState()?.Live.Last ?? [];
            foreach (var f in facts.Where(f => f.D.SourceKind == AsfSource.Claude && openNow.Contains(f.D.NativeSessionId)))
                held[f.D.NativeSessionId] = Math.Max(held.GetValueOrDefault(f.D.NativeSessionId), SessionLiveState.Mtime(f.D.SourcePath));
            var body = BuildLive(slice, openNow, previous, held);
            res.Live = body;
            res.Open = body.Open.Count;
            return body;
        }

        res.ModelCalls = _calls;

        if (o.DryRun)
        {
            var dir = Path.Combine(store.Root, "dry-run");
            Directory.CreateDirectory(dir);
            await File.WriteAllTextAsync(Path.Combine(dir, "slice.json"), JsonSerializer.Serialize(slice, SessionsJson.Indented), ct);
            await File.WriteAllTextAsync(Path.Combine(dir, "live.json"), JsonSerializer.Serialize(LiveNow(), SessionsJson.Indented), ct);
            res.DryRunDir = dir;
            return res;
        }

        // 10. Push.
        if (client is null || o.ApiBase is null || o.Token is null) throw new InvalidOperationException("No upload target.");
        var up = client;
        var apiBase = o.ApiBase;
        var token = o.Token;
        IReadOnlyList<(string Id, string Thh)> missingThumbs = [];
        async Task PutSliceAsync()
        {
            store.ClearDiffBase(); // from here on the server may hold this slice
            missingThumbs = (await up.PutSliceAsync(apiBase, o.Machine, JsonSerializer.Serialize(slice, SessionsJson.Options), token, ct)).MissingThumbs;
            res.SlicePut = true;
        }

        Task<bool> PutLiveAsync() =>
            up.PutLiveAsync(apiBase, o.Machine, JsonSerializer.Serialize(LiveNow(), SessionsJson.Options), token, ct);

        if (!unchanged) await PutSliceAsync();

        // The live push waits only for this part.
        using (await store.UploadLockAsync(ct))
        {
            res.LivePut = await PutLiveAsync();
            if (!res.LivePut)
            {
                // 404 no_slice: the server lost the slice although bundle.json says it has it.
                // Re-send it now and retry live once; if that still fails, drop the diff base.
                store.ClearBundle();
                if (unchanged)
                {
                    await PutSliceAsync();
                    res.LivePut = await PutLiveAsync();
                }
            }

            if (res.LivePut)
            {
                store.SaveServerState(new SessionsServerState
                {
                    Slice = slice.Sessions.ToDictionary(s => s.Id, s => s.Last, StringComparer.Ordinal),
                    Live = res.Live,
                });
            }
        }

        if (!res.SlicePut) return res;

        // bundle.json is the diff base for the next tick, so it is written only once the
        // server holds the whole slice: every picture it asked for delivered. Otherwise
        // the next tick sees a difference and PUTs the slice again, which is the only
        // way the server reports missingThumbs.
        var allThumbs = true;
        foreach (var (id, thh) in missingThumbs)
        {
            if (!thumbs.TryGetValue(id, out var t) || t.Thh != thh || !File.Exists(t.Path)) continue;
            try
            {
                await up.PutThumbAsync(apiBase, o.Machine, id, await File.ReadAllBytesAsync(t.Path, ct), token, ct);
                res.ThumbsSent++;
            }
            catch (Exception ex) when (ex is SessionsServerException or HttpRequestException
                                       || (ex is TaskCanceledException && !ct.IsCancellationRequested))
            {
                allThumbs = false;
                res.Problems.Add($"thumb {id}: {First(ex.Message)}");
            }
        }

        if (allThumbs && res.LivePut) store.SaveBundle(slice);
        return res;
    }

    public static string SummaryKey(SessionsCursorRow row) =>
        WrappedPrompts.Hash(SummaryVersion, row.Prompts.ToString(System.Globalization.CultureInfo.InvariantCulture),
            row.Last.ToString(System.Globalization.CultureInfo.InvariantCulture));

    /// Open ids, and `last` for open sessions, for any whose `last` moved since the slice the
    /// server holds, and for any later than the slice says in <paramref name="held"/> (what the
    /// live push sends too, so the two never move it back and forth). Capped well under 64 KB.
    public static SessionsLive BuildLive(SessionsSlice slice, IReadOnlySet<string> openIds, SessionsSlice? previous,
        IReadOnlyDictionary<string, long>? held = null)
    {
        var prevLast = previous?.Sessions.ToDictionary(s => s.Id, s => s.Last, StringComparer.Ordinal)
            ?? new Dictionary<string, long>(StringComparer.Ordinal);
        var live = new SessionsLive();
        foreach (var s in slice.Sessions.OrderByDescending(s => openIds.Contains(s.Id)))
        {
            var last = Math.Max(s.Last, held?.GetValueOrDefault(s.Id) ?? 0);
            if (openIds.Contains(s.Id)) live.Open.Add(s.Id);
            if ((openIds.Contains(s.Id) || last > s.Last || !prevLast.TryGetValue(s.Id, out var pl) || pl != s.Last) && live.Last.Count < 600)
                live.Last[s.Id] = last;
        }

        return live;
    }

    private async Task<(SessionsCursorRow Row, SessionsInputs In, List<string> Texts)> ReadAsync(
        IAgentSessionSource src, DiscoveredAgentSession d, long mtime, CancellationToken ct)
    {
        var texts = new List<string>();
        long first = 0, last = 0;
        string cwd = "";
        var edited = new Dictionary<string, int>(StringComparer.Ordinal);
        var read = new Dictionary<string, int>(StringComparer.Ordinal);
        try
        {
            // The source does not mask (that would scan every tool output of a
            // 200 MB transcript); only what is kept — prompts and file paths — is
            // masked here, before it can reach a model or the local cache.
            await foreach (var e in src.ReadAsync(d, PassThroughMasker.Instance, ct))
            {
                if (e.Sidechain == true) continue;
                if (e.Kind == AsfKind.SessionStart && cwd.Length == 0 && e.Cwd is { Length: > 0 } c) cwd = c;
                else if (e.Kind == AsfKind.Prompt && SessionLiveState.IsTyped(e.Text))
                {
                    texts.Add(masker.Mask(e.Text) ?? "");
                    var ms = e.Ts.ToUnixTimeMilliseconds();
                    if (first == 0 || ms < first) first = ms;
                    if (ms > last) last = ms;
                }
                else if (e.Kind == AsfKind.FileOp && masker.Mask(e.Path) is { Length: > 0 } p)
                {
                    var target = e.Op == "read" ? read : edited;
                    target[p] = target.GetValueOrDefault(p) + 1;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or InvalidOperationException or UnauthorizedAccessException)
        {
            // A torn or vanished transcript: keep what was read.
        }

        if (cwd.Length == 0) cwd = d.ProjectRoot ?? "";
        var row = new SessionsCursorRow
        {
            Path = d.SourcePath,
            Mtime = mtime,
            Bytes = d.Bytes,
            Prompts = texts.Count,
            First = first,
            Last = last,
            Cwd = cwd,
            Project = ProjectOf(cwd),
        };
        var inputs = new SessionsInputs
        {
            Edited = Top(edited),
            Read = Top(read),
            ClaudeTitle = d.SourceKind == AsfSource.Claude ? SessionLiveState.ClaudeTitle(d.BackingFile) : "",
        };
        return (row, inputs, texts);
    }

    private static List<SessionsFileCount> Top(Dictionary<string, int> counts) =>
        counts.OrderByDescending(c => c.Value).ThenBy(c => c.Key, StringComparer.Ordinal).Take(60)
            .Select(c => new SessionsFileCount { P = c.Key, N = c.Value }).ToList();

    private static WrappedCandidate Candidate(DiscoveredAgentSession d, SessionsCursorRow row, SessionsInputs inputs, List<string> prompts) => new()
    {
        Id = d.NativeSessionId,
        Cwd = row.Cwd,
        Source = d.BackingFile ?? "",
        First = DateTimeOffset.FromUnixTimeMilliseconds(Math.Max(0, row.First)),
        Last = DateTimeOffset.FromUnixTimeMilliseconds(Math.Max(0, row.Last)),
        Prompts = prompts,
        Edited = inputs.Edited.Select(f => (f.P, f.N)).ToList(),
        Read = inputs.Read.Select(f => (f.P, f.N)).ToList(),
    };

    private static List<string> FileTokens(SessionsInputs inputs, string cwdPath, string home)
    {
        var toks = WrappedClustering.PathTokens(inputs.Edited.Select(f => (f.P, f.N)), 3, home);
        toks.AddRange(WrappedClustering.PathTokens(inputs.Read.Select(f => (f.P, f.N)), 1, home));
        var cwd = WrappedClustering.NormPath(cwdPath + "/x", home);
        var cut = cwd?.LastIndexOf('/') ?? -1;
        toks.Add("P:" + (cut > 0 ? cwd![..cut] : "."));
        return toks;
    }

    /// Git top-level basename, else the last segment of `cwd`.
    public static string ProjectOf(string cwd)
    {
        if (string.IsNullOrEmpty(cwd)) return "";
        try
        {
            for (var dir = new DirectoryInfo(cwd); dir is not null; dir = dir.Parent)
            {
                if (!dir.Exists) break;
                if (Directory.Exists(Path.Combine(dir.FullName, ".git")) || File.Exists(Path.Combine(dir.FullName, ".git")))
                    return dir.Name;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or System.Security.SecurityException) { }

        var trimmed = cwd.TrimEnd('/', '\\');
        var cut = Math.Max(trimmed.LastIndexOf('/'), trimmed.LastIndexOf('\\'));
        return cut >= 0 ? trimmed[(cut + 1)..] : trimmed;
    }

    public static SessionsTopicState BuildTopicState(WrappedClustering.Result cl, WrappedLabels labels, IReadOnlyList<string> ids,
        IReadOnlyList<float[]> vecs, long now)
    {
        var state = new SessionsTopicState { At = now };
        for (var a = 0; a < cl.Areas; a++)
            state.Areas.Add(labels.Areas.TryGetValue(a, out var an) && an.Length > 0 ? an : $"Område {a + 1}");
        for (var k = 0; k < cl.Topics; k++)
        {
            var members = Enumerable.Range(0, ids.Count).Where(i => cl.TopicOf[i] == k).ToList();
            var dim = vecs[members[0]].Length;
            var c = new float[dim];
            foreach (var i in members)
                for (var x = 0; x < dim && x < vecs[i].Length; x++) c[x] += vecs[i][x] / members.Count;
            state.Topics.Add(new SessionsTopic
            {
                Name = labels.Topics.TryGetValue(k, out var t) && t.Item1.Length > 0 ? t.Item1 : $"Emne {k + 1}",
                Area = cl.AreaOfTopic[k],
                Centroid = c,
            });
            foreach (var i in members) state.Assign[ids[i]] = k;
        }

        return state;
    }

    /// The topic a session belongs to: its assignment from the last full
    /// clustering, else the nearest centroid, else its own summary topic.
    public static (string Topic, string Area) TopicOf(string key, WrappedSummary? s, SessionsTopicState? state, float[]? vec)
    {
        if (state is { Topics.Count: > 0 })
        {
            var k = state.Assign.TryGetValue(key, out var a) && a < state.Topics.Count ? a : -1;
            if (k < 0 && vec is not null)
            {
                var best = double.MinValue;
                for (var i = 0; i < state.Topics.Count; i++)
                {
                    var c = Cos(vec, state.Topics[i].Centroid);
                    if (c > best) { best = c; k = i; }
                }
            }

            if (k >= 0)
            {
                var t = state.Topics[k];
                return (t.Name, t.Area < state.Areas.Count ? state.Areas[t.Area] : "");
            }
        }

        return (s?.Topic ?? "", "");
    }

    private static double Cos(float[] a, float[] b)
    {
        double dot = 0, na = 0, nb = 0;
        for (var i = 0; i < a.Length && i < b.Length; i++) { dot += a[i] * b[i]; na += a[i] * a[i]; nb += b[i] * b[i]; }
        return na > 0 && nb > 0 ? dot / Math.Sqrt(na * nb) : 0;
    }

    /// Top 6 by blended similarity above 0.35, keyed by cursor key. Cached on a
    /// hash of exactly what goes in, so a quiet tick costs a file read.
    public static Dictionary<string, List<string>> Related(IReadOnlyList<string> keys, IReadOnlyList<float[]> vecs,
        IReadOnlyList<Dictionary<string, double>> files, WrappedWorkCache? work)
    {
        var parts = new List<string>(keys.Count * 2);
        for (var i = 0; i < keys.Count; i++)
        {
            parts.Add(keys[i]);
            parts.Add(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                System.Runtime.InteropServices.MemoryMarshal.AsBytes(vecs[i].AsSpan())))[..16]
                + string.Join(",", files[i].OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => kv.Key + "=" + kv.Value.ToString("R", System.Globalization.CultureInfo.InvariantCulture))));
        }

        var key = WrappedPrompts.Hash([.. parts]);
        if (work?.Get<Dictionary<string, List<string>>>("related", "related", key) is { } hit) return hit;
        var result = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        if (keys.Count > 1)
        {
            var s = WrappedClustering.Similarity(vecs, files);
            for (var i = 0; i < keys.Count; i++)
                result[keys[i]] = Enumerable.Range(0, keys.Count).Where(j => j != i && s[i, j] > WrappedClustering.RelatedThreshold)
                    .OrderByDescending(j => s[i, j]).ThenBy(j => keys[j], StringComparer.Ordinal)
                    .Take(6).Select(j => keys[j]).ToList();
        }

        work?.Put("related", "related", key, result);
        return result;
    }

    private static string First(string s)
    {
        var flat = System.Text.RegularExpressions.Regex.Replace(s, @"\s+", " ").Trim();
        return flat.Length > 200 ? flat[..200] : flat;
    }
}

/// The read pass needs no masking (see ReadAsync); masking every tool output of
/// a 200 MB transcript is most of what a read costs.
internal sealed class PassThroughMasker : ISecretMasker
{
    public static readonly PassThroughMasker Instance = new();
    public string? Mask(string? text) => text;
    public MaskOutcome MaskWithCount(string? text) => new(text, 0);
    public System.Text.Json.Nodes.JsonNode? MaskJson(System.Text.Json.Nodes.JsonNode? node) => node;
    public (System.Text.Json.Nodes.JsonNode? Node, int Hits) MaskJsonWithCount(System.Text.Json.Nodes.JsonNode? node) => (node, 0);
}

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace PKS.Infrastructure.Services.Brain.Wrapped;

public sealed record WrappedLabels(
    IReadOnlyDictionary<int, (string Name, string About)> Topics,
    IReadOnlyDictionary<int, string> Areas);

/// Masked topic/area names, index-aligned with the private bundle's lists.
public sealed record WrappedMaskedLabels(
    IReadOnlyList<string> Areas,
    IReadOnlyList<string> Topics,
    IReadOnlyList<string> About);

public enum WrappedPublicOutcome { Kept, Masked, Dropped }

public sealed record WrappedPublicDecision(
    string PrivateId,
    string PublicId,
    WrappedPublicOutcome Outcome,
    string Reason,
    /// The motif the public picture may be drawn from; empty means no picture.
    string MaskedMotif);

public sealed record WrappedPublicResult(
    WrappedPublicBundle Bundle,
    IReadOnlyList<WrappedPublicDecision> Decisions,
    IReadOnlyList<WrappedReviewEntry> Review);

/// The public build found a foreign name after every per-session drop. Nothing
/// public may be written when this is thrown.
public sealed class WrappedLeakException(string message) : Exception(message);

public static class WrappedBundleBuilder
{
    public const string ResumeScheme = "vscode://agentics.pks-notch-sessions/resume";

    /// The public id: the first 12 hex characters of sha256(salt + id).
    public static string PublicId(string salt, string id)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(salt + id));
        return Convert.ToHexString(bytes)[..12].ToLowerInvariant();
    }

    public static long Ms(DateTimeOffset t) => t.ToUnixTimeMilliseconds();

    public static string ResumeLink(string id, bool open, string cwd, string title)
    {
        var u = $"{ResumeScheme}?session={Uri.EscapeDataString(id)}";
        if (!open && cwd.Length > 0)
            u += $"&cwd={Uri.EscapeDataString(cwd)}&name={Uri.EscapeDataString(title.Length > 40 ? title[..40] : title)}";
        return "https://vscode.dev/redirect?url=" + Uri.EscapeDataString(u);
    }

    /// Builds the private bundle. Areas are ordered largest first and topics by
    /// (area, size), as the prototype's build.py did, so ids read top-down.
    public static WrappedPrivateBundle BuildPrivate(
        IReadOnlyList<WrappedCandidate> sessions,
        IReadOnlyDictionary<string, WrappedSummary> summaries,
        WrappedClustering.Result clusters,
        WrappedLabels labels,
        DateOnly from, DateOnly to, string generator, string home, DateTimeOffset now,
        WrappedTextCleaner? cleaner = null)
    {
        cleaner ??= WrappedTextCleaner.None;
        var topicN = new int[clusters.Topics];
        foreach (var t in clusters.TopicOf) topicN[t]++;
        var areaN = new int[clusters.Areas];
        for (var k = 0; k < clusters.Topics; k++) areaN[clusters.AreaOfTopic[k]] += topicN[k];

        var areaOrder = Enumerable.Range(0, clusters.Areas).Where(a => areaN[a] > 0)
            .OrderByDescending(a => areaN[a]).ThenBy(a => a).ToList();
        var areaRemap = areaOrder.Select((a, i) => (a, i)).ToDictionary(x => x.a, x => x.i);
        var topicOrder = Enumerable.Range(0, clusters.Topics).Where(k => topicN[k] > 0)
            .OrderBy(k => areaRemap[clusters.AreaOfTopic[k]]).ThenByDescending(k => topicN[k]).ThenBy(k => k).ToList();
        var topicRemap = topicOrder.Select((k, i) => (k, i)).ToDictionary(x => x.k, x => x.i);

        var bundle = new WrappedPrivateBundle
        {
            Audience = "private",
            Year = from.Year,
            From = from.ToString("yyyy-MM-dd"),
            To = to.ToString("yyyy-MM-dd"),
            GeneratedAt = now.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ"),
            Generator = generator,
            Areas = areaOrder.Select((a, i) => new WrappedArea
            {
                Id = i,
                Name = WrappedJson.Cap(cleaner.Clean(labels.Areas.GetValueOrDefault(a) is { Length: > 0 } n ? n : $"Område {i + 1}"), 60),
            }).ToList(),
            Topics = topicOrder.Select((k, i) =>
            {
                var l = labels.Topics.GetValueOrDefault(k);
                return new WrappedTopic
                {
                    Id = i,
                    Name = WrappedJson.Cap(cleaner.Clean(l.Name is { Length: > 0 } ? l.Name : $"Emne {i + 1}"), 60),
                    About = WrappedJson.Cap(cleaner.Clean(l.About), 200),
                    Area = areaRemap[clusters.AreaOfTopic[k]],
                    N = topicN[k],
                };
            }).ToList(),
        };

        for (var i = 0; i < sessions.Count; i++)
        {
            var c = sessions[i];
            if (!summaries.TryGetValue(c.Id, out var m)) continue;
            var title = WrappedJson.Cap(m.Title, WrappedJson.MaxTitle);
            var row = new WrappedPrivateSession
            {
                Id = c.Id,
                T = title,
                S = WrappedJson.Cap(m.Summary, WrappedJson.MaxSummary),
                G = m.Tags.Select(t => WrappedJson.Cap(t, 30)).Where(t => t.Length > 0).Take(WrappedJson.MaxTags).ToList(),
                K = topicRemap[clusters.TopicOf[i]],
                F = Ms(c.First),
                L = Ms(c.Last),
                N = c.Prompts.Count,
                Rel = clusters.Related[i].ToList(),
                Motif = m.Motif,
                Days = c.Days,
            };
            if (c.Open) row.O = true;
            if (c.Cwd.Length > 0)
            {
                row.R = ResumeLink(c.Id, c.Open, c.Cwd, title);
                row.Cwd = WrappedTextCleaner.RelPath(c.Cwd, home) is var rp && rp.StartsWith('~') ? rp : c.Cwd.Replace(home, "~");
            }
            else if (c.Open)
            {
                row.R = ResumeLink(c.Id, true, "", title);
            }

            if (c.Tab.Length > 0) row.Tab = WrappedJson.Cap(cleaner.Clean(c.Tab), 80);
            bundle.Sessions.Add(row);
        }

        var present = bundle.Sessions.Select(s => s.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var s in bundle.Sessions) s.Rel = s.Rel.Where(present.Contains).Take(WrappedJson.MaxRelated).ToList();
        bundle.Sessions.Sort((a, b) => b.L.CompareTo(a.L));
        bundle.Stats = Stats(bundle.Sessions.Select(s => (s.Id, s.N, s.L, s.Days)).ToList(), bundle.Topics.Count);
        bundle.Stats.Open = bundle.Sessions.Count(s => s.O == true);
        return bundle;
    }

    public static WrappedStats Stats(IReadOnlyList<(string Id, int N, long L, IReadOnlyList<DateOnly> Days)> rows, int topics)
    {
        var months = rows.GroupBy(r => DateTimeOffset.FromUnixTimeMilliseconds(r.L).UtcDateTime.ToString("yyyy-MM"))
            .Select(g => (Month: g.Key, Prompts: g.Sum(r => r.N))).OrderByDescending(m => m.Prompts).ThenBy(m => m.Month).ToList();
        var longest = rows.OrderByDescending(r => r.N).ThenBy(r => r.Id, StringComparer.Ordinal).FirstOrDefault();
        return new WrappedStats
        {
            Sessions = rows.Count,
            Prompts = rows.Sum(r => r.N),
            ActiveDays = rows.SelectMany(r => r.Days).Distinct().Count(),
            Topics = topics,
            BusiestMonth = months.Count > 0 ? months[0].Month : null,
            LongestSession = rows.Count > 0 ? longest.Id : null,
        };
    }

    /// Does any foreign pattern match? Scans both the plain strings and their
    /// JSON serialisation, so neither an escape nor a join can hide a name.
    public static string? FirstHit(IReadOnlyList<(string Name, Regex Pattern)> foreign, params string?[] texts)
    {
        foreach (var t in texts)
        {
            if (string.IsNullOrEmpty(t)) continue;
            var serialized = JsonSerializer.Serialize(t, WrappedJson.Options);
            foreach (var (name, rx) in foreign)
            {
                try
                {
                    if (rx.IsMatch(t) || rx.IsMatch(serialized)) return name;
                }
                catch (RegexMatchTimeoutException)
                {
                    // A pattern that cannot decide cannot clear the text either.
                    return name;
                }
            }
        }

        return null;
    }

    /// Builds the public bundle from an allow-list of fields, then fails closed.
    /// `masks` holds the masking model's verdict per private id; a missing entry
    /// means the call failed, and the session is dropped.
    public static WrappedPublicResult BuildPublic(
        WrappedPrivateBundle source,
        IReadOnlyDictionary<string, WrappedMask> masks,
        WrappedMaskedLabels? maskedLabels,
        IReadOnlyList<(string Name, Regex Pattern)> foreign,
        string salt,
        string generator,
        DateTimeOffset now)
    {
        var decisions = new List<WrappedPublicDecision>();
        var review = new List<WrappedReviewEntry>();
        var survivors = new List<(WrappedPrivateSession Src, WrappedPublicSession Pub)>();

        foreach (var s in source.Sessions)
        {
            var pid = PublicId(salt, s.Id);
            void Drop(string why, string afterT = "", string afterS = "")
            {
                decisions.Add(new(s.Id, pid, WrappedPublicOutcome.Dropped, why, ""));
                review.Add(new(s.Id, pid, "dropped", s.T, s.S, afterT, afterS, why));
            }

            if (!masks.TryGetValue(s.Id, out var m) || m is null) { Drop("masking failed"); continue; }
            var action = (m.Action ?? "").Trim().ToLowerInvariant();
            if (action == "hide") { Drop("private: " + m.Why); continue; }
            if (action is not ("keep" or "mask")) { Drop($"unknown masking action '{m.Action}'"); continue; }

            string t, sum; List<string> tags;
            var outcome = WrappedPublicOutcome.Masked;
            // "Kept" means the model changed nothing it was shown — tags and motif
            // included. Otherwise a name it removed only from a tag or the motif
            // would be published from the private row, and the picture drawn from
            // the private motif reused.
            if (action == "keep" && Same(m.Title, s.T) && Same(m.Summary, s.S)
                && SameTags(m.Tags, s.G) && Same(m.Motif, s.Motif))
            {
                outcome = WrappedPublicOutcome.Kept;
                t = s.T; sum = s.S; tags = s.G.ToList();
            }
            else
            {
                // A "keep" whose text came back changed is treated as a mask: the
                // model's version is the one that was looked at.
                t = m.Title; sum = m.Summary; tags = m.Tags ?? [];
            }

            var pub = new WrappedPublicSession
            {
                Id = pid,
                T = WrappedJson.Cap(t, WrappedJson.MaxTitle),
                S = WrappedJson.Cap(sum, WrappedJson.MaxSummary),
                G = tags.Select(x => WrappedJson.Cap((x ?? "").ToLowerInvariant(), 30)).Where(x => x.Length > 0).Take(WrappedJson.MaxTags).ToList(),
                K = s.K,
                F = s.F,
                L = s.L,
                N = s.N,
                Th = false,
            };
            if (pub.T.Length == 0) { Drop("masking returned no title"); continue; }

            var hit = FirstHit(foreign, pub.T, pub.S, string.Join("\n", pub.G), ScanView(JsonSerializer.Serialize(pub, WrappedJson.Options)).Text);
            if (hit is not null) { Drop($"still names {hit} after masking", pub.T, pub.S); continue; }

            // The motif decides the picture: a kept session's private thumbnail is
            // reused only when its motif is clean, a masked one is drawn anew.
            var motif = outcome == WrappedPublicOutcome.Masked ? (m.Motif ?? "").Trim() : s.Motif;
            if (FirstHit(foreign, motif) is not null) motif = "";
            decisions.Add(new(s.Id, pid, outcome, outcome == WrappedPublicOutcome.Kept ? "" : m.Why, motif));
            if (outcome == WrappedPublicOutcome.Masked)
                review.Add(new(s.Id, pid, "masked", s.T, s.S, pub.T, pub.S, m.Why));
            survivors.Add((s, pub));
        }

        // Topics and areas: masked names when we have them, a neutral label when
        // the masking failed or the name still matches.
        var topicName = new Dictionary<int, (string Name, string About)>();
        foreach (var topic in source.Topics)
        {
            var name = maskedLabels is not null && topic.Id < maskedLabels.Topics.Count ? maskedLabels.Topics[topic.Id] : "";
            var about = maskedLabels is not null && topic.Id < maskedLabels.About.Count ? maskedLabels.About[topic.Id] : "";
            if (string.IsNullOrWhiteSpace(name) || FirstHit(foreign, name) is not null) name = $"Emne {topic.Id + 1}";
            if (FirstHit(foreign, about) is not null) about = "";
            topicName[topic.Id] = (WrappedJson.Cap(name, 60), WrappedJson.Cap(about, 200));
        }

        var areaName = new Dictionary<int, string>();
        foreach (var area in source.Areas)
        {
            var name = maskedLabels is not null && area.Id < maskedLabels.Areas.Count ? maskedLabels.Areas[area.Id] : "";
            if (string.IsNullOrWhiteSpace(name) || FirstHit(foreign, name) is not null) name = $"Område {area.Id + 1}";
            areaName[area.Id] = WrappedJson.Cap(name, 60);
        }

        // Only topics with a visible session survive; ids are re-packed.
        var topicCounts = survivors.GroupBy(x => x.Pub.K).ToDictionary(g => g.Key, g => g.Count());
        var keptTopics = source.Topics.Where(t => topicCounts.ContainsKey(t.Id)).ToList();
        var keptAreas = source.Areas.Where(a => keptTopics.Any(t => t.Area == a.Id)).ToList();
        var areaRemap = keptAreas.Select((a, i) => (a.Id, i)).ToDictionary(x => x.Id, x => x.i);
        var topicRemap = keptTopics.Select((t, i) => (t.Id, i)).ToDictionary(x => x.Id, x => x.i);

        var bundle = new WrappedPublicBundle
        {
            Audience = "public",
            Year = source.Year,
            From = source.From,
            To = source.To,
            GeneratedAt = now.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ"),
            Generator = generator,
            Areas = keptAreas.Select(a => new WrappedArea { Id = areaRemap[a.Id], Name = areaName[a.Id] }).ToList(),
            Topics = keptTopics.Select(t => new WrappedTopic
            {
                Id = topicRemap[t.Id],
                Name = topicName[t.Id].Name,
                About = topicName[t.Id].About,
                Area = areaRemap[t.Area],
                N = topicCounts[t.Id],
            }).ToList(),
        };

        var pubOf = survivors.ToDictionary(x => x.Src.Id, x => x.Pub.Id, StringComparer.Ordinal);
        foreach (var (src, pub) in survivors)
        {
            pub.K = topicRemap[pub.K];
            pub.Rel = src.Rel.Where(pubOf.ContainsKey).Select(r => pubOf[r]).Take(WrappedJson.MaxRelated).ToList();
            bundle.Sessions.Add(pub);
        }

        bundle.Stats = Stats(survivors.Select(x => (x.Pub.Id, x.Pub.N, x.Pub.L, x.Src.Days)).ToList(), bundle.Topics.Count);
        bundle.Stats.Open = null;

        AssertClean(bundle, foreign);
        return new WrappedPublicResult(bundle, decisions, review);
    }

    /// The last gate: the whole serialised bundle, as it will be written and
    /// uploaded. A hit here means a field no per-session check covered, and the
    /// public build stops rather than guess which part to cut.
    public static string AssertClean(WrappedPublicBundle bundle, IReadOnlyList<(string Name, Regex Pattern)> foreign)
    {
        var json = JsonSerializer.Serialize(bundle, WrappedJson.Options);
        AssertCleanJson(json, foreign);
        return json;
    }

    /// <see cref="AssertClean"/> over bundle text as it is, for a bundle read from
    /// disk: every field in the file is scanned, including any the types do not know.
    public static void AssertCleanJson(string json, IReadOnlyList<(string Name, Regex Pattern)> foreign)
    {
        var (text, leaves) = ScanView(json);
        var hit = FirstHit(foreign, text) ?? FirstHit(foreign, leaves.ToArray());
        if (hit is not null) throw new WrappedLeakException($"The public bundle still names '{hit}'. Nothing public was written.");
    }

    private static readonly Regex PublicIdShape = new("^[0-9a-f]{12}$", RegexOptions.CultureInvariant);
    private static readonly Regex ThumbHashShape = new("^[0-9a-f]{16}$", RegexOptions.CultureInvariant);

    /// What the fail-closed scan reads: the JSON with the values that are opaque by
    /// construction blanked — a session's `id`, its `rel` entries and `thh`,
    /// `stats.longestSession`, and every number. Those are hashes and counts, and a
    /// pattern that is not word-bounded (`cafe`, `bad`, `ace`) would otherwise match
    /// the hex in them. A value is blanked only when it has the opaque shape (12 or
    /// 16 lowercase hex): an id that holds anything else is still read. All other
    /// text — titles, summaries, tags, topic and area names, stats strings, the
    /// property names and any field the types do not know — is scanned as written.
    /// Takes a whole bundle or a single session object.
    public static (string Text, IReadOnlyList<string> Leaves) ScanView(string json)
    {
        var root = JsonNode.Parse(json);
        if (root is JsonObject obj)
        {
            if (obj["sessions"] is JsonArray sessions)
                foreach (var s in sessions) BlankSession(s as JsonObject);
            else if (obj.ContainsKey("t") || obj.ContainsKey("s"))
                BlankSession(obj);
            if (obj["stats"] is JsonObject stats) BlankIf(stats, "longestSession", PublicIdShape);
        }

        root = ZeroNumbers(root);
        var leaves = new List<string>();
        if (root is not null) Collect(JsonDocument.Parse(root.ToJsonString(WrappedJson.Options)).RootElement, leaves);
        return (root?.ToJsonString(WrappedJson.Options) ?? "", leaves);
    }

    private static void BlankSession(JsonObject? s)
    {
        if (s is null) return;
        BlankIf(s, "id", PublicIdShape);
        BlankIf(s, "thh", ThumbHashShape);
        if (s["rel"] is JsonArray rel)
            for (var i = 0; i < rel.Count; i++)
                if (IsString(rel[i], out var v) && PublicIdShape.IsMatch(v)) rel[i] = "";
    }

    private static void BlankIf(JsonObject o, string key, Regex shape)
    {
        if (IsString(o[key], out var v) && shape.IsMatch(v)) o[key] = "";
    }

    private static bool IsString(JsonNode? n, out string value)
    {
        value = "";
        if (n is not JsonValue jv || jv.GetValueKind() != JsonValueKind.String) return false;
        value = jv.GetValue<string>();
        return true;
    }

    private static JsonNode? ZeroNumbers(JsonNode? n)
    {
        if (IsNumber(n)) return JsonValue.Create(0);
        switch (n)
        {
            case JsonObject o:
                foreach (var key in o.Select(p => p.Key).ToList())
                    if (IsNumber(o[key])) o[key] = 0; else ZeroNumbers(o[key]);
                break;
            case JsonArray a:
                for (var i = 0; i < a.Count; i++)
                    if (IsNumber(a[i])) a[i] = 0; else ZeroNumbers(a[i]);
                break;
        }

        return n;
    }

    private static bool IsNumber(JsonNode? n) => n is JsonValue v && v.GetValueKind() == JsonValueKind.Number;

    private static void Collect(JsonElement el, List<string> into)
    {
        switch (el.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var p in el.EnumerateObject()) { into.Add(p.Name); Collect(p.Value, into); }
                break;
            case JsonValueKind.Array:
                foreach (var x in el.EnumerateArray()) Collect(x, into);
                break;
            case JsonValueKind.String:
                into.Add(el.GetString() ?? "");
                break;
        }
    }

    private static bool SameTags(IEnumerable<string?>? a, IEnumerable<string?> b)
    {
        static HashSet<string> Norm(IEnumerable<string?>? xs) => (xs ?? [])
            .Select(x => Regex.Replace((x ?? "").Trim(), @"\s+", " ").ToLowerInvariant())
            .Where(x => x.Length > 0).ToHashSet(StringComparer.Ordinal);
        return Norm(a).SetEquals(Norm(b));
    }

    private static bool Same(string? a, string? b) =>
        Regex.Replace((a ?? "").Trim(), @"\s+", " ") == Regex.Replace((b ?? "").Trim(), @"\s+", " ");
}

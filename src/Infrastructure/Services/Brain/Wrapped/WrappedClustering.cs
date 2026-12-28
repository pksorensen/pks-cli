using System.Text.RegularExpressions;

namespace PKS.Infrastructure.Services.Brain.Wrapped;

/// Topics, areas and neighbours — the prototype's cluster.py without sklearn.
///
/// Each session is two unit vectors: its text embedding (E) and a TF-IDF vector
/// of the file paths it touched (F). The prototype concatenated them with weights
/// 0.6 and 0.4 and normalised the row; the cosine of two such rows is computed
/// here directly from cosE and cosF, which avoids materialising the SVD. Topics
/// are Ward clusters on the squared distance 2 − 2·cos; areas are Ward clusters
/// of the topic centroids.
public static class WrappedClustering
{
    public const double WText = 0.6;
    public const double RelatedThreshold = 0.35;

    private static readonly Regex Noise = new(
        @"^(/tmp/|/proc/|/dev/)|scratchpad|/\.claude/projects/.*/memory/|/\.claude/plans/|MEMORY\.md$|node_modules/",
        RegexOptions.Compiled);

    private static readonly HashSet<string> Hub = new(StringComparer.Ordinal)
    { "CLAUDE.md", "AGENTS.md", "README.md", "package.json", "package-lock.json", ".gitignore", "settings.json" };

    public sealed record Result(int[] TopicOf, int[] AreaOfTopic, int Topics, int Areas, List<string>[] Related);

    public static int TopicCount(int n) => Math.Clamp((int)Math.Round(n / 11.0), 1, Math.Min(60, Math.Max(1, n)));

    public static int AreaCount(int topics) => Math.Clamp((int)Math.Round(topics / 5.0), 1, Math.Min(12, topics));

    public static string? NormPath(string p, string home)
    {
        if (string.IsNullOrEmpty(p) || Noise.IsMatch(p)) return null;
        p = WrappedTextCleaner.RelPath(p, home);
        p = Regex.Replace(p, @"^(\.worktrees|data/tmp)/[^/]+/", "");
        p = Regex.Replace(p, @"/\.worktrees/[^/]+/", "/");
        return p;
    }

    public static List<string> PathTokens(IEnumerable<(string Path, int Count)> files, int weight, string home)
    {
        var toks = new List<string>();
        foreach (var (fp, n) in files)
        {
            var p = NormPath(fp, home);
            if (p is null) continue;
            var parts = p.Split('/');
            var reps = Math.Max(1, Math.Min(3, n)) * weight;
            for (var d = 2; d < Math.Min(parts.Length, 5); d++)
                for (var r = 0; r < reps; r++) toks.Add("P:" + string.Join('/', parts[..d]));
            if (!Hub.Contains(parts[^1]))
                for (var r = 0; r < reps; r++) toks.Add("F:" + p);
        }

        return toks;
    }

    /// Sparse TF-IDF rows, L2-normalised, with the prototype's df bounds
    /// (min_df = 2, max_df = 25 %). Rows may be empty.
    public static List<Dictionary<string, double>> TfIdf(IReadOnlyList<List<string>> docs)
    {
        var n = docs.Count;
        var df = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var d in docs)
            foreach (var t in d.Distinct()) df[t] = df.GetValueOrDefault(t) + 1;
        var maxDf = 0.25 * n;
        var rows = new List<Dictionary<string, double>>(n);
        foreach (var d in docs)
        {
            var row = new Dictionary<string, double>(StringComparer.Ordinal);
            foreach (var g in d.GroupBy(t => t))
            {
                var f = df[g.Key];
                if (f < 2 || f > maxDf) continue;
                row[g.Key] = (1 + Math.Log(g.Count())) * (Math.Log((1.0 + n) / (1.0 + f)) + 1);
            }

            var norm = Math.Sqrt(row.Values.Sum(v => v * v));
            if (norm > 0) foreach (var k in row.Keys.ToList()) row[k] /= norm;
            rows.Add(row);
        }

        return rows;
    }

    public static double[,] Similarity(IReadOnlyList<float[]> emb, IReadOnlyList<Dictionary<string, double>> files)
    {
        var n = emb.Count;
        var unit = emb.Select(e =>
        {
            var norm = Math.Sqrt(e.Sum(x => (double)x * x));
            return norm > 0 ? e.Select(x => (double)x / norm).ToArray() : e.Select(x => (double)x).ToArray();
        }).ToArray();
        double a2 = WText * WText, b2 = (1 - WText) * (1 - WText);
        var hasF = files.Select(f => f.Count > 0).ToArray();
        var rowNorm = hasF.Select(h => Math.Sqrt(a2 + (h ? b2 : 0))).ToArray();
        var s = new double[n, n];
        for (var i = 0; i < n; i++)
        {
            s[i, i] = 1;
            for (var j = i + 1; j < n; j++)
            {
                double ce = 0;
                var ui = unit[i]; var uj = unit[j];
                for (var d = 0; d < ui.Length && d < uj.Length; d++) ce += ui[d] * uj[d];
                double cf = 0;
                if (hasF[i] && hasF[j])
                {
                    var (small, big) = files[i].Count <= files[j].Count ? (files[i], files[j]) : (files[j], files[i]);
                    foreach (var (k, v) in small) if (big.TryGetValue(k, out var w)) cf += v * w;
                }

                s[i, j] = s[j, i] = (a2 * ce + b2 * cf) / (rowNorm[i] * rowNorm[j]);
            }
        }

        return s;
    }

    public static Result Cluster(IReadOnlyList<float[]> emb, IReadOnlyList<Dictionary<string, double>> files,
        IReadOnlyList<string> ids, int? topics = null, int? areas = null)
    {
        var n = emb.Count;
        if (n == 0) return new Result([], [], 0, 0, []);
        var s = Similarity(emb, files);
        var nt = Math.Min(topics ?? TopicCount(n), n);
        var topicOf = Ward(s, nt);
        nt = topicOf.Max() + 1;

        // Topic centroid Gram matrix: the mean pairwise similarity between members.
        var members = Enumerable.Range(0, nt).Select(k => Enumerable.Range(0, n).Where(i => topicOf[i] == k).ToArray()).ToArray();
        var g = new double[nt, nt];
        for (var k = 0; k < nt; k++)
            for (var l = k; l < nt; l++)
            {
                double sum = 0;
                foreach (var i in members[k]) foreach (var j in members[l]) sum += s[i, j];
                g[k, l] = g[l, k] = sum / (members[k].Length * (double)members[l].Length);
            }

        var cos = new double[nt, nt];
        for (var k = 0; k < nt; k++)
            for (var l = 0; l < nt; l++)
                cos[k, l] = g[k, l] / Math.Sqrt(Math.Max(g[k, k], 1e-12) * Math.Max(g[l, l], 1e-12));
        var na = Math.Min(areas ?? AreaCount(nt), nt);
        var areaOf = Ward(cos, na);

        var related = new List<string>[n];
        for (var i = 0; i < n; i++)
        {
            related[i] = Enumerable.Range(0, n).Where(j => j != i && s[i, j] > RelatedThreshold)
                .OrderByDescending(j => s[i, j]).ThenBy(j => ids[j], StringComparer.Ordinal)
                .Take(WrappedJson.MaxRelated).Select(j => ids[j]).ToList();
        }

        return new Result(topicOf, areaOf, nt, areaOf.Max() + 1, related);
    }

    /// Ward clustering into `k` groups via the nearest-neighbour chain, on the
    /// squared distance 2 − 2·sim. Returns a dense 0..k-1 label per item, labelled
    /// in order of first appearance so the result is deterministic.
    public static int[] Ward(double[,] sim, int k)
    {
        var n = sim.GetLength(0);
        if (n == 0) return [];
        k = Math.Clamp(k, 1, n);
        var d = new double[n, n];
        for (var i = 0; i < n; i++)
            for (var j = 0; j < n; j++)
                d[i, j] = i == j ? 0 : Math.Max(0, 2 - 2 * sim[i, j]);
        var size = Enumerable.Repeat(1, n).ToArray();
        var active = Enumerable.Repeat(true, n).ToArray();
        var merges = new List<(int A, int B, double H)>();
        var chain = new List<int>();
        var remaining = n;
        while (remaining > 1)
        {
            if (chain.Count == 0) chain.Add(Array.IndexOf(active, true));
            var a = chain[^1];
            var prev = chain.Count > 1 ? chain[^2] : -1;
            var best = prev;
            var bestD = prev >= 0 ? d[a, prev] : double.MaxValue;
            for (var j = 0; j < n; j++)
            {
                if (!active[j] || j == a) continue;
                if (d[a, j] < bestD) { bestD = d[a, j]; best = j; }
            }

            if (best == prev && prev >= 0)
            {
                chain.RemoveAt(chain.Count - 1);
                chain.RemoveAt(chain.Count - 1);
                var (x, y) = a < prev ? (a, prev) : (prev, a);
                merges.Add((x, y, bestD));
                for (var j = 0; j < n; j++)
                {
                    if (!active[j] || j == x || j == y) continue;
                    var nj = size[j];
                    var v = ((size[x] + nj) * d[x, j] + (size[y] + nj) * d[y, j] - nj * d[x, y]) / (size[x] + size[y] + nj);
                    d[x, j] = d[j, x] = v;
                }

                size[x] += size[y];
                active[y] = false;
                remaining--;
            }
            else
            {
                chain.Add(best);
            }
        }

        var parent = Enumerable.Range(0, n).ToArray();
        int Find(int i) { while (parent[i] != i) i = parent[i] = parent[parent[i]]; return i; }
        foreach (var (a, b, _) in merges.OrderBy(m => m.H).Take(n - k))
            parent[Find(b)] = Find(a);
        var label = new Dictionary<int, int>();
        var result = new int[n];
        for (var i = 0; i < n; i++)
        {
            var r = Find(i);
            if (!label.TryGetValue(r, out var l)) label[r] = l = label.Count;
            result[i] = l;
        }

        return result;
    }
}

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using PKS.Infrastructure.Services.Brain.Asf;

namespace PKS.Infrastructure.Services.Brain.Wrapped;

/// Prompt texts and the small text helpers around them. The prompts are the
/// prototype's (session-overview/timeline), with every user-specific name taken
/// out: names now come only from wrapped.json at run time.
public static class WrappedPrompts
{
    public const string Tags =
        "infra, release, ci, runner, cli, web, ios-app, mcp, agent, design, docs, research, blog, marketing, kunde, "
      + "hardware, gpu, video, voice, email, auth, data, test, refactor, drift, hosting, aspire, claude, codex, brain";

    public const string Summary = """
Du får brugerens egne prompts fra én Claude Code-session (i rækkefølge), mappen den kørte i, filerne den ændrede og evt. Claudes sidste svar.
Skriv på dansk, kort og konkret, som en note til brugeren selv. Ingen personnavne på kunder ud over firmanavne, ingen hemmeligheder, ingen URL'er.

Svar KUN med JSON:
{"title": "<højst 55 tegn: hvad sessionen handlede om>",
  "summary": "<2-3 sætninger: hvad der blev arbejdet på og hvor det endte>",
  "tags": ["<3-5 korte mærker, små bogstaver; brug helst disse: {tags}>"],
  "topic": "<2-4 ord: det overordnede emne/produkt, fx 'pks-cli runnere'>",
  "motif": "<engelsk, én linje: et konkret billedmotiv der illustrerer arbejdet, uden tekst, logoer eller personer>"}

Mappe: {cwd}
Ændrede filer: {files}

Prompts:
{prompts}

Claudes sidste svar:
{last}
""";

    public const string Labels = """
Her er klynger af Claude Code-sessioner, fundet ud fra fælles filer og indhold. Klyngerne er samlet i {nareas} områder.
Giv hvert emne et kort dansk navn (2-4 ord, gerne produktnavnet, fx "pks-cli runnere")
og en linje om hvad det dækker. Giv også hvert område et navn (1-3 ord). Navne skal være forskellige. Ingen personnavne.

Svar KUN med JSON: {"topics": {"<k>": {"name": "...", "about": "..."}}, "areas": {"<area>": "..."}}

{spec}
""";

    public const string Mask = """
Du gør én post fra en tidslinje over en udviklers Claude Code-sessioner klar til at blive vist offentligt.
Posten må ikke afsløre, hvem udviklerens kunder er, eller hvad kundeprojekterne konkret indeholder.

Fjern disse kunders navne og alt der peger på dem (også produkt-, person- og stednavne i deres projekter):
{foreign}

Udviklerens EGNE navne må gerne stå: {own}.
Fremmede firmaer, foreninger, personer og steder, der ikke er nævnt nogen af stederne, behandles som kunder og fjernes.

Regler:
- Erstat med neutrale betegnelser som "en kunde", "et kundeprojekt", "en forening", "en virksomhed", "en webshop",
  "en mobilapp til en kunde". Opfind ikke detaljer, og lad ikke beskrivelsen blive så præcis, at kunden kan gættes.
- Behold teknik, værktøjer og udviklerens egne navne: de er ikke kunder.
- Ingen personnavne, mailadresser, domæner, IP-adresser, beløb eller hemmeligheder.
- action = "hide" hvis sessionen handler om udviklerens private økonomi, skat, regnskab, familie eller helbred;
  "mask" hvis du har ændret noget; ellers "keep" (og så skal teksten være uændret).
- Skriv dansk, samme længde og tone som originalen.
- motif: billedmotivet på engelsk, uden de fjernede navne og uden noget der peger på kunden.

Svar KUN med JSON:
{"action": "keep|mask|hide", "title": "<højst 55 tegn>", "summary": "<2-3 sætninger>", "tags": ["<3-5 mærker>"],
  "motif": "<engelsk, én linje>", "why": "<kort: hvad du fjernede, eller hvorfor den skjules>"}

Emne: {topic}
Titel: {title}
Resumé: {summary}
Mærker: {tags}
Billedmotiv: {motif}
Navne fundet automatisk i posten: {found}
""";

    public const string MaskLabels = """
Her er emne- og områdenavne fra en tidslinje over en udviklers sessioner. Gør dem klar til offentlig visning:
fjern kundenavne og alt der peger på dem ({foreign}); udviklerens egne navne ({own}) må stå; erstat med neutrale betegnelser, fx "Kundeapp: elbilsopladning" eller
"Kundeprojekt: 3D-studie". Navne på private ting (regnskab, skat) bliver til "Privat". Behold resten uændret.
"about" er en linje om hvert emne; gør den klar efter samme regler.
Svar KUN med JSON: {"areas": [...samme rækkefølge...], "topics": [...samme rækkefølge...], "about": [...samme rækkefølge som topics...]}

areas: {areas}
topics: {topics}
about: {about}
""";

    public const string ImageStyle =
        "Small editorial illustration for a dashboard card, 4:3. Subject: {m} Style: clean modern 3D clay-like "
      + "render, soft studio light from the top left, deep charcoal background (#121214) with a subtle vignette, the "
      + "subject in muted greys and warm off-white with exactly one bright warm orange (#f87f2e) accent element. "
      + "Centered, generous margin, no text, no letters, no numbers, no logos, no people.";

    /// `{name}` placeholders; braces that are not a known key stay as they are,
    /// which is why this is not string.Format.
    public static string Fill(string template, IReadOnlyDictionary<string, string> values)
    {
        var sb = new StringBuilder(template);
        foreach (var (k, v) in values) sb.Replace("{" + k + "}", v);
        return sb.ToString();
    }

    /// The first {...} object in a model reply.
    public static JsonDocument ParseObject(string reply)
    {
        var start = reply.IndexOf('{');
        var end = reply.LastIndexOf('}');
        if (start < 0 || end <= start) throw new JsonException("No JSON object in the reply");
        return JsonDocument.Parse(reply[start..(end + 1)]);
    }

    public static string Hash(params string[] parts)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\u0001", parts)));
        return Convert.ToHexString(bytes)[..20].ToLowerInvariant();
    }
}

/// Text hygiene applied to everything that goes to or comes back from a model:
/// secrets masked, user-configured replacements applied.
public sealed class WrappedTextCleaner(ISecretMasker? masker, IReadOnlyList<(Regex Pattern, string With)> replace)
{
    public static readonly WrappedTextCleaner None = new(null, []);

    public string Clean(string? text)
    {
        var s = text ?? "";
        foreach (var (rx, with) in replace) s = rx.Replace(s, with);
        return masker?.Mask(s) ?? s;
    }

    /// Home directory → `~`, and a `/workspaces/<repo>/` prefix dropped, so paths
    /// read the way the user thinks of them.
    public static string RelPath(string path, string home)
    {
        if (string.IsNullOrEmpty(path)) return "";
        if (home.Length > 1 && path.StartsWith(home, StringComparison.Ordinal)) path = "~" + path[home.Length..];
        return Regex.Replace(path, @"^/workspaces/[^/]+/", "");
    }
}

/// `.work/` — one JSON file per cached result, keyed on what went into it, so a
/// re-run pays only for sessions (or names) that changed.
public sealed class WrappedWorkCache(string root)
{
    public string Root { get; } = root;

    public string Dir(string kind)
    {
        var d = Path.Combine(Root, kind);
        Directory.CreateDirectory(d);
        return d;
    }

    public T? Get<T>(string kind, string id, string key) where T : class
    {
        var file = Path.Combine(Root, kind, Safe(id) + ".json");
        if (!File.Exists(file)) return null;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(file));
            if (!doc.RootElement.TryGetProperty("key", out var k) || k.GetString() != key) return null;
            return doc.RootElement.GetProperty("value").Deserialize<T>(WrappedJson.Options);
        }
        catch (JsonException) { return null; }
        catch (KeyNotFoundException) { return null; }
    }

    public void Put<T>(string kind, string id, string key, T value)
    {
        var file = Path.Combine(Dir(kind), Safe(id) + ".json");
        var tmp = file + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(new { key, value }, WrappedJson.Options));
        File.Move(tmp, file, overwrite: true);
    }

    public string BlobPath(string kind, string name, string ext) => Path.Combine(Dir(kind), Safe(name) + ext);

    private static string Safe(string id) => Regex.Replace(id, @"[^A-Za-z0-9_.-]", "_");
}

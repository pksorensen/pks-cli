using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using PKS.Infrastructure.Services.Brain.Wrapped;
using Xunit;

namespace PKS.CLI.Tests.Services.Brain;

/// `pks brain wrapped`: the public bundle is the part that can hurt someone, so
/// most of this is about what may and may not reach it.
public class BrainWrappedTests
{
    private const string Salt = "test-salt-0123456789abcdef";
    private static readonly DateTimeOffset Now = new(2026, 12, 27, 12, 0, 0, TimeSpan.Zero);

    private static WrappedPrivateSession Row(string id, string title, string summary, int k = 0, string[]? tags = null,
        long l = 1767312000000, int n = 5, string[]? rel = null) => new()
        {
            Id = id,
            T = title,
            S = summary,
            G = (tags ?? ["web"]).ToList(),
            K = k,
            F = l - 3_600_000,
            L = l,
            N = n,
            Th = true,
            Rel = (rel ?? []).ToList(),
            O = true,
            R = "https://vscode.dev/redirect?url=vscode%3A%2F%2Fx",
            Cwd = "~/work/havnen-app",
            Tab = "Havnen tab",
            Motif = "a small harbour crane",
            Days = [new DateOnly(2026, 1, 2)],
        };

    private static WrappedPrivateBundle Private(params WrappedPrivateSession[] rows) => new()
    {
        Audience = "private",
        Year = 2026,
        From = "2026-01-01",
        To = "2026-12-31",
        GeneratedAt = "2026-12-27T12:00:00Z",
        Generator = "pks-cli test",
        Areas = [new WrappedArea { Id = 0, Name = "Kunder" }, new WrappedArea { Id = 1, Name = "Værktøj" }],
        Topics =
        [
            new WrappedTopic { Id = 0, Name = "Tangkraft webshop", About = "Webshop til Tangkraft", Area = 0, N = 2 },
            new WrappedTopic { Id = 1, Name = "pks-cli runnere", About = "Runnere", Area = 1, N = 1 },
        ],
        Sessions = rows.ToList(),
        Stats = new WrappedStats { Sessions = rows.Length, Open = rows.Length },
    };

    private static IReadOnlyList<(string Name, Regex Pattern)> Foreign(params (string Name, string Pattern)[] names) =>
        new WrappedNames { Foreign = names.Select(n => new WrappedForeignName { Name = n.Name, Pattern = n.Pattern }).ToList() }
            .CompileForeign();

    private static WrappedMask Keep(WrappedPrivateSession s) =>
        new() { Action = "keep", Title = s.T, Summary = s.S, Tags = s.G.ToList(), Motif = s.Motif };

    private static WrappedMaskedLabels Labels(string topic0 = "Kundeprojekt: webshop") =>
        new(["Kunder", "Værktøj"], [topic0, "pks-cli runnere"], ["En webshop til en kunde", "Runnere"]);

    // ---------------------------------------------------------------- allow-list

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Speed", "Fast")]
    public void PublicBundle_CarriesNoPrivateOnlyField()
    {
        var a = Row("11111111-aaaa-4bbb-8ccc-000000000001", "Runner-opsætning", "Satte en runner op.", k: 1);
        var result = WrappedBundleBuilder.BuildPublic(Private(a), new Dictionary<string, WrappedMask> { [a.Id] = Keep(a) },
            Labels(), Foreign(("Mikkel Lund", "mikkel ?lund")), Salt, "pks-cli test", Now);

        var json = JsonSerializer.Serialize(result.Bundle, WrappedJson.Options);
        using var doc = JsonDocument.Parse(json);
        var session = doc.RootElement.GetProperty("sessions")[0];
        session.EnumerateObject().Select(p => p.Name).Should()
            .BeEquivalentTo(["id", "t", "s", "g", "k", "f", "l", "n", "th", "rel"]);
        doc.RootElement.GetProperty("stats").TryGetProperty("open", out _).Should().BeFalse();
        doc.RootElement.GetProperty("audience").GetString().Should().Be("public");

        // The values of private-only fields appear nowhere either, nor the real id.
        json.Should().NotContain(a.Id).And.NotContain("vscode").And.NotContain("havnen-app").And.NotContain("Havnen tab");
        json.Should().NotContain("harbour crane", "the motif is a private build input, never bundle data");
    }

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Speed", "Fast")]
    public void PublicSession_Type_HasNoPrivateOnlyProperties()
    {
        var names = typeof(WrappedPublicSession).GetProperties().Select(p => p.Name).ToList();
        names.Should().NotContain(["O", "R", "Cwd", "Tab", "Motif", "Days"]);
    }

    // ---------------------------------------------------------------- fail closed

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Speed", "Fast")]
    public void ForeignNameInMaskedSummary_DropsTheSession()
    {
        var a = Row("11111111-aaaa-4bbb-8ccc-000000000001", "Webshop", "Ny kurv til en kunde.", k: 0);
        var b = Row("11111111-aaaa-4bbb-8ccc-000000000002", "Runner", "Satte en runner op.", k: 1);
        var leaky = new WrappedMask
        {
            Action = "mask",
            Title = "Webshop til en kunde",
            Summary = "Ny kurv til Tangkraft og deres lager.",
            Tags = ["web"],
            Motif = "a shopping basket",
        };

        var result = WrappedBundleBuilder.BuildPublic(Private(a, b),
            new Dictionary<string, WrappedMask> { [a.Id] = leaky, [b.Id] = Keep(b) },
            Labels(), Foreign(("Tangkraft", "tang ?kraft")), Salt, "pks-cli test", Now);

        result.Bundle.Sessions.Should().ContainSingle().Which.Id.Should().Be(WrappedBundleBuilder.PublicId(Salt, b.Id));
        result.Decisions.Single(d => d.PrivateId == a.Id).Outcome.Should().Be(WrappedPublicOutcome.Dropped);
        result.Review.Single(r => r.Id == a.Id).Outcome.Should().Be("dropped");
        // Topic 0 lost its only session, so it is gone; the survivor's topic is re-numbered.
        result.Bundle.Topics.Should().ContainSingle().Which.Name.Should().Be("pks-cli runnere");
        result.Bundle.Sessions[0].K.Should().Be(0);
        JsonSerializer.Serialize(result.Bundle, WrappedJson.Options).Should().NotContainEquivalentOf("tangkraft");
    }

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Speed", "Fast")]
    public void ForeignNameWithNonAsciiLetter_IsCaught()
    {
        // The default JSON encoder writes ø as \u00F8; the check must still see it.
        var a = Row("11111111-aaaa-4bbb-8ccc-000000000001", "Møde", "Notat om Havnens Bådlaug.", k: 1);
        var result = WrappedBundleBuilder.BuildPublic(Private(a), new Dictionary<string, WrappedMask> { [a.Id] = Keep(a) },
            Labels(), Foreign(("Havnens Bådlaug", "bådlaug")), Salt, "pks-cli test", Now);

        result.Bundle.Sessions.Should().BeEmpty();
    }

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Speed", "Fast")]
    public void MissingOrUnknownMask_DropsTheSession_AndHideDrops()
    {
        var a = Row("11111111-aaaa-4bbb-8ccc-000000000001", "A", "a", k: 1);
        var b = Row("11111111-aaaa-4bbb-8ccc-000000000002", "B", "b", k: 1);
        var c = Row("11111111-aaaa-4bbb-8ccc-000000000003", "Skat", "Årsopgørelse.", k: 1);
        var masks = new Dictionary<string, WrappedMask>
        {
            // a: no entry — the masking call failed
            [b.Id] = new() { Action = "maybe", Title = "B", Summary = "b" },
            [c.Id] = new() { Action = "hide", Why = "privat økonomi" },
        };

        var result = WrappedBundleBuilder.BuildPublic(Private(a, b, c), masks, Labels(), Foreign(), Salt, "t", Now);

        result.Bundle.Sessions.Should().BeEmpty();
        result.Decisions.Should().OnlyContain(d => d.Outcome == WrappedPublicOutcome.Dropped);
        result.Bundle.Topics.Should().BeEmpty();
        result.Bundle.Areas.Should().BeEmpty();
    }

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Speed", "Fast")]
    public void ForeignTopicName_IsRenamedNeutral_AndFailedLabelMaskingFallsBack()
    {
        var a = Row("11111111-aaaa-4bbb-8ccc-000000000001", "Webshop", "Kurv til en kunde.", k: 0);
        var masks = new Dictionary<string, WrappedMask> { [a.Id] = Keep(a) };
        var foreign = Foreign(("Tangkraft", "tangkraft"));

        var leakyLabel = WrappedBundleBuilder.BuildPublic(Private(a), masks, Labels("Tangkraft webshop"), foreign, Salt, "t", Now);
        leakyLabel.Bundle.Topics.Single().Name.Should().Be("Emne 1");

        var noLabels = WrappedBundleBuilder.BuildPublic(Private(a), masks, null, foreign, Salt, "t", Now);
        noLabels.Bundle.Topics.Single().Name.Should().Be("Emne 1");
        noLabels.Bundle.Topics.Single().About.Should().NotContainEquivalentOf("tangkraft");
        noLabels.Bundle.Areas.Single().Name.Should().Be("Område 1");
    }

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Speed", "Fast")]
    public void KeepWithChangedText_IsTreatedAsMasked()
    {
        var a = Row("11111111-aaaa-4bbb-8ccc-000000000001", "Runner", "Satte en runner op.", k: 1);
        var mask = new WrappedMask { Action = "keep", Title = "Runner", Summary = "Satte en maskine op.", Tags = ["ci"], Motif = "a server rack" };

        var result = WrappedBundleBuilder.BuildPublic(Private(a), new Dictionary<string, WrappedMask> { [a.Id] = mask },
            Labels(), Foreign(), Salt, "t", Now);

        result.Decisions.Single().Outcome.Should().Be(WrappedPublicOutcome.Masked);
        result.Decisions.Single().MaskedMotif.Should().Be("a server rack");
        result.Bundle.Sessions.Single().S.Should().Be("Satte en maskine op.");
    }

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Speed", "Fast")]
    public void KeepWithChangedTags_IsTreatedAsMasked_AndPublishesTheModelsTags()
    {
        var a = Row("11111111-aaaa-4bbb-8ccc-000000000001", "Runner", "Satte en runner op.", k: 1, tags: ["ci", "mikkel-lund"]);
        var mask = Keep(a) with { Tags = ["ci", "en-person"] };

        var result = WrappedBundleBuilder.BuildPublic(Private(a), new Dictionary<string, WrappedMask> { [a.Id] = mask },
            Labels(), Foreign(), Salt, "t", Now);

        result.Decisions.Single().Outcome.Should().Be(WrappedPublicOutcome.Masked);
        result.Bundle.Sessions.Single().G.Should().Equal("ci", "en-person");
    }

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Speed", "Fast")]
    public void KeepWithChangedMotif_IsTreatedAsMasked_AndDrawsFromTheModelsMotif()
    {
        var a = Row("11111111-aaaa-4bbb-8ccc-000000000001", "Runner", "Satte en runner op.", k: 1);
        a.Motif = "Mikkel Lund at a harbour crane";
        var mask = Keep(a) with { Motif = "a harbour crane at dusk" };

        var result = WrappedBundleBuilder.BuildPublic(Private(a), new Dictionary<string, WrappedMask> { [a.Id] = mask },
            Labels(), Foreign(), Salt, "t", Now);

        result.Decisions.Single().Outcome.Should().Be(WrappedPublicOutcome.Masked);
        result.Decisions.Single().MaskedMotif.Should().Be("a harbour crane at dusk");
    }

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Speed", "Fast")]
    public void KeepWithTheSameTagsInAnotherCase_IsStillKept()
    {
        var a = Row("11111111-aaaa-4bbb-8ccc-000000000001", "Runner", "Satte en runner op.", k: 1, tags: ["ci", "web"]);
        var mask = Keep(a) with { Tags = ["Web", " ci "] };

        var result = WrappedBundleBuilder.BuildPublic(Private(a), new Dictionary<string, WrappedMask> { [a.Id] = mask },
            Labels(), Foreign(), Salt, "t", Now);

        result.Decisions.Single().Outcome.Should().Be(WrappedPublicOutcome.Kept);
    }

    // ---------------------------------------------------------------- thumbnails

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Speed", "Fast")]
    public void ThumbJobs_FillAKeptPublicPictureFromTheCurrentMotif_NeverFromThePrivateFile()
    {
        var kept = Row("11111111-aaaa-4bbb-8ccc-000000000001", "Runner", "Satte en runner op.", k: 1);
        kept.Motif = "a server rack at night";
        var masked = Row("11111111-aaaa-4bbb-8ccc-000000000002", "Webshop", "Til en kunde.", k: 0);
        masked.Motif = "the Tangkraft storefront";
        var dropped = Row("11111111-aaaa-4bbb-8ccc-000000000003", "Skat", "Privat.", k: 0);
        var decisions = new List<WrappedPublicDecision>
        {
            new(kept.Id, "aaaaaaaaaaaa", WrappedPublicOutcome.Kept, "", kept.Motif),
            new(masked.Id, "bbbbbbbbbbbb", WrappedPublicOutcome.Masked, "kunde", "a small shop front"),
            new(dropped.Id, "cccccccccccc", WrappedPublicOutcome.Dropped, "privat", ""),
        };

        var jobs = WrappedPipeline.ThumbJobs(Private(kept, masked, dropped), decisions, "/o/thumbs", "/o/public/thumbs");

        // Every private session with a motif is (re)filled from its current motif.
        jobs.Should().Contain((WrappedPipeline.ImagePrompt("a server rack at night"), Path.Combine("/o/thumbs", kept.Id + ".webp")));
        jobs.Should().Contain((WrappedPipeline.ImagePrompt("the Tangkraft storefront"), Path.Combine("/o/thumbs", masked.Id + ".webp")));
        // Public: the kept one from the same current motif, the masked one from the masked motif, nothing for the dropped one.
        jobs.Where(j => j.Target.StartsWith("/o/public/thumbs", StringComparison.Ordinal)).Should().BeEquivalentTo(new[]
        {
            (WrappedPipeline.ImagePrompt("a server rack at night"), Path.Combine("/o/public/thumbs", "aaaaaaaaaaaa.webp")),
            (WrappedPipeline.ImagePrompt("a small shop front"), Path.Combine("/o/public/thumbs", "bbbbbbbbbbbb.webp")),
        });
        jobs.Should().NotContain(j => j.Prompt.Contains("Tangkraft") && j.Target.Contains("public"));
    }

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Speed", "Fast")]
    public void Thumb_GivesThAndTheContentHash()
    {
        var dir = Path.Combine(Path.GetTempPath(), "wrapped-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var file = Path.Combine(dir, "x.webp");
            WrappedJson.Thumb(file).Should().Be((false, (string?)null));
            byte[] bytes = [.. "RIFF"u8.ToArray(), 0, 0, 0, 0, .. "WEBP"u8.ToArray()];
            File.WriteAllBytes(file, bytes);
            var expected = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes))[..16].ToLowerInvariant();
            WrappedJson.Thumb(file).Should().Be((true, expected));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Speed", "Fast")]
    public void AssertClean_Throws_WhenAnyFieldStillMatches()
    {
        var bundle = new WrappedPublicBundle { Audience = "public", Generator = "made for Mikkel Lund" };
        var act = () => WrappedBundleBuilder.AssertClean(bundle, Foreign(("Mikkel Lund", "mikkel ?lund")));
        act.Should().Throw<WrappedLeakException>();
    }

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Speed", "Fast")]
    public void InvalidForeignPattern_StopsTheRun()
    {
        var names = new WrappedNames { Foreign = [new WrappedForeignName { Name = "Havnen", Pattern = "havnen(" }] };
        names.Invoking(n => n.CompileForeign()).Should().Throw<WrappedNamesException>();
    }

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Speed", "Fast")]
    public void EmptyPattern_FallsBackToTheEscapedName()
    {
        var names = new WrappedNames { Foreign = [new WrappedForeignName { Name = "Tang.kraft" }] };
        var rx = names.CompileForeign().Single().Pattern;
        rx.IsMatch("hos TANG.KRAFT i dag").Should().BeTrue();
        rx.IsMatch("tangXkraft").Should().BeFalse();
    }

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Speed", "Fast")]
    public void SlugWithoutPattern_MatchesTheNameAsWrittenInProse()
    {
        var names = new WrappedNames { Foreign = [new WrappedForeignName { Name = "havnen-app" }] };
        var rx = names.CompileForeign().Single().Pattern;
        rx.IsMatch("Ny side til Havnen App").Should().BeTrue();
        rx.IsMatch("havnen_app og havnenapp").Should().BeTrue();
        rx.IsMatch("havnen").Should().BeFalse();
    }

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Speed", "Fast")]
    public void KeptSessionWithForeignMotif_GetsNoPublicPicture()
    {
        var a = Row("11111111-aaaa-4bbb-8ccc-000000000001", "Runner", "Satte en runner op.", k: 1);
        a.Motif = "a harbour crane with the Tangkraft logo";
        var result = WrappedBundleBuilder.BuildPublic(Private(a), new Dictionary<string, WrappedMask> { [a.Id] = Keep(a) },
            Labels(), Foreign(("Tangkraft", "tangkraft")), Salt, "t", Now);

        result.Decisions.Single().Outcome.Should().Be(WrappedPublicOutcome.Kept);
        result.Decisions.Single().MaskedMotif.Should().BeEmpty("the private picture was drawn from a motif naming a customer");
    }

    // ---------------------------------------------------------------- ids

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Speed", "Fast")]
    public void PublicId_Is12HexOfSaltedSha256()
    {
        const string id = "11111111-aaaa-4bbb-8ccc-000000000001";
        var expected = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(Salt + id)))[..12].ToLowerInvariant();

        WrappedBundleBuilder.PublicId(Salt, id).Should().Be(expected).And.MatchRegex("^[0-9a-f]{12}$");
        WrappedBundleBuilder.PublicId(Salt, id).Should().Be(WrappedBundleBuilder.PublicId(Salt, id));
        WrappedBundleBuilder.PublicId("other-salt", id).Should().NotBe(expected);
    }

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Speed", "Fast")]
    public void PublicRelated_AndLongestSession_UseSurvivingPublicIds()
    {
        var a = Row("11111111-aaaa-4bbb-8ccc-000000000001", "A", "a", k: 1, n: 3);
        var b = Row("11111111-aaaa-4bbb-8ccc-000000000002", "B", "b", k: 1, n: 9);
        var c = Row("11111111-aaaa-4bbb-8ccc-000000000003", "C", "c", k: 1, n: 50);
        a.Rel = [b.Id, c.Id];
        var masks = new Dictionary<string, WrappedMask>
        {
            [a.Id] = Keep(a),
            [b.Id] = Keep(b),
            [c.Id] = new() { Action = "hide" },
        };

        var result = WrappedBundleBuilder.BuildPublic(Private(a, b, c), masks, Labels(), Foreign(), Salt, "t", Now);

        var pa = result.Bundle.Sessions.Single(s => s.Id == WrappedBundleBuilder.PublicId(Salt, a.Id));
        pa.Rel.Should().Equal(WrappedBundleBuilder.PublicId(Salt, b.Id));
        result.Bundle.Stats.LongestSession.Should().Be(WrappedBundleBuilder.PublicId(Salt, b.Id));
        result.Bundle.Stats.Sessions.Should().Be(2);
        result.Bundle.Stats.Prompts.Should().Be(12);
    }

    // ---------------------------------------------------------------- bundle shape

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Speed", "Fast")]
    public void PrivateBundle_HasTheContractShape()
    {
        var t0 = new DateTimeOffset(2026, 3, 1, 9, 0, 0, TimeSpan.Zero);
        WrappedCandidate Cand(string id, int prompts, bool open, int dayOffset) => new()
        {
            Id = id,
            Cwd = "/home/tester/work/havnen",
            First = t0.AddDays(dayOffset),
            Last = t0.AddDays(dayOffset).AddHours(2),
            Prompts = Enumerable.Range(0, prompts).Select(i => $"prompt {i}").ToList(),
            Days = [DateOnly.FromDateTime(t0.AddDays(dayOffset).UtcDateTime)],
            Open = open,
        };
        var sessions = new List<WrappedCandidate>
        {
            Cand("11111111-aaaa-4bbb-8ccc-000000000001", 3, true, 0),
            Cand("11111111-aaaa-4bbb-8ccc-000000000002", 7, false, 40),
        };
        var summaries = sessions.ToDictionary(s => s.Id, s => new WrappedSummary
        {
            Title = new string('x', 120),
            Summary = "Kort.",
            Tags = ["a", "b", "c", "d", "e", "f"],
            Topic = "t",
            Motif = "m",
        });
        var clusters = new WrappedClustering.Result([0, 0], [0], 1, 1, [[sessions[1].Id], [sessions[0].Id, "not-in-bundle"]]);
        var labels = new WrappedLabels(new Dictionary<int, (string, string)> { [0] = ("Havnen-app", "En app") },
            new Dictionary<int, string> { [0] = "Apps" });

        var bundle = WrappedBundleBuilder.BuildPrivate(sessions, summaries, clusters, labels,
            new DateOnly(2026, 1, 1), new DateOnly(2026, 12, 31), "pks-cli test", "/home/tester", Now);

        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(bundle, WrappedJson.Options));
        var root = doc.RootElement;
        root.EnumerateObject().Select(p => p.Name).Should().Equal(
            "v", "audience", "year", "from", "to", "generatedAt", "generator", "stats", "areas", "topics", "sessions");
        root.GetProperty("v").GetInt32().Should().Be(1);
        root.GetProperty("audience").GetString().Should().Be("private");
        root.GetProperty("year").GetInt32().Should().Be(2026);
        root.GetProperty("stats").GetProperty("open").GetInt32().Should().Be(1);
        root.GetProperty("stats").GetProperty("activeDays").GetInt32().Should().Be(2);
        root.GetProperty("stats").GetProperty("busiestMonth").GetString().Should().Be("2026-04");
        root.GetProperty("stats").GetProperty("longestSession").GetString().Should().Be(sessions[1].Id);
        root.GetProperty("topics")[0].GetProperty("n").GetInt32().Should().Be(2);

        var newest = root.GetProperty("sessions")[0];
        newest.GetProperty("id").GetString().Should().Be(sessions[1].Id, "sessions are newest first");
        newest.GetProperty("t").GetString()!.Length.Should().BeLessThanOrEqualTo(WrappedJson.MaxTitle);
        newest.GetProperty("g").GetArrayLength().Should().Be(5);
        newest.GetProperty("f").GetInt64().Should().Be(t0.AddDays(40).ToUnixTimeMilliseconds());
        newest.GetProperty("n").GetInt32().Should().Be(7);
        newest.GetProperty("cwd").GetString().Should().Be("~/work/havnen");
        newest.GetProperty("r").GetString().Should().StartWith("https://vscode.dev/redirect?url=");
        newest.TryGetProperty("o", out _).Should().BeFalse("only open sessions carry o");

        var older = root.GetProperty("sessions")[1];
        older.GetProperty("o").GetBoolean().Should().BeTrue();
        older.GetProperty("rel").EnumerateArray().Select(x => x.GetString()).Should().Equal(sessions[1].Id);
    }

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Speed", "Fast")]
    public void WrappedJs_IsTheBundleBehindAWindowAssignment()
    {
        var js = WrappedOutput.WrapJs("{\"v\":1}", "public", WrappedOutput.ThumbsFor("public"));
        js.Should().Be("window.WRAPPED = {\"v\":1};\nwindow.WRAPPED_THUMBS = \"public/thumbs/\";\nwindow.WRAPPED_MODE = \"public\";\n");
        WrappedOutput.ThumbsFor("private").Should().Be("thumbs/");

        var page = WrappedOutput.Page("2026 Wrapped", "public");
        page.Should().Contain("id=\"wrapped-root\"").And.Contain("script-src 'self'");
        // Contract §3 order: css, <audience>/wrapped.js, then the viewer; no inline script.
        var css = page.IndexOf("href=\"viewer/viewer.css\"", StringComparison.Ordinal);
        var data = page.IndexOf("src=\"public/wrapped.js\"", StringComparison.Ordinal);
        var viewer = page.IndexOf("src=\"viewer/viewer.js\"", StringComparison.Ordinal);
        css.Should().BeGreaterThan(0);
        data.Should().BeGreaterThan(css);
        viewer.Should().BeGreaterThan(data);
        page.Should().NotContain("<script>");
    }

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Speed", "Fast")]
    public async Task ViewerAssets_UnreachableServer_FallsBackToTheEmbeddedViewer()
    {
        using var http = new HttpClient(new StubHandler(_ => new HttpResponseMessage(System.Net.HttpStatusCode.NotFound)));
        var assets = await new WrappedViewerAssets(http).GetAsync("https://wrapped.invalid");
        assets.Origin.Should().Be("embedded copy");
        assets.Js.Should().Contain("window.WRAPPED_MODE").And.Contain("wrapped-root");
        assets.Css.Should().Contain("#wrapped-root");
    }

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Speed", "Fast")]
    public async Task ViewerAssets_HtmlServedAs200_IsNotTakenForTheViewer()
    {
        using var http = new HttpClient(new StubHandler(_ => new HttpResponseMessage(System.Net.HttpStatusCode.OK)
        {
            Content = new StringContent("<html>window.WRAPPED wrapped-root #wrapped-root</html>", System.Text.Encoding.UTF8, "text/html"),
        }));
        var assets = await new WrappedViewerAssets(http).GetAsync("https://wrapped.invalid");
        assets.Origin.Should().Be("embedded copy");
    }

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Speed", "Fast")]
    public async Task ViewerAssets_ServerViewer_IsPreferredWhenItLooksRight()
    {
        using var http = new HttpClient(new StubHandler(req => new HttpResponseMessage(System.Net.HttpStatusCode.OK)
        {
            Content = req.RequestUri!.AbsolutePath.EndsWith(".js", StringComparison.Ordinal)
                ? new StringContent("/* fresh */ window.WRAPPED; getElementById('wrapped-root')", System.Text.Encoding.UTF8, "text/javascript")
                : new StringContent("#wrapped-root{color:red}", System.Text.Encoding.UTF8, "text/css"),
        }));
        var assets = await new WrappedViewerAssets(http).GetAsync("https://wrapped.invalid/");
        assets.Origin.Should().Be("https://wrapped.invalid/wrapped/v1/");
        assets.Js.Should().StartWith("/* fresh */");
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(respond(request));
    }

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Speed", "Fast")]
    public void PrivateBundle_WithSeveralTopics_PointsEachSessionAtItsOwnTopicName()
    {
        var t0 = new DateTimeOffset(2026, 5, 1, 9, 0, 0, TimeSpan.Zero);
        // Cluster topic of each session: 2,2,2,0,1 — topic 2 is the biggest, in area 1.
        int[] topicOf = [2, 2, 2, 0, 1];
        var sessions = topicOf.Select((t, i) => new WrappedCandidate
        {
            Id = $"11111111-aaaa-4bbb-8ccc-00000000000{i}",
            First = t0.AddDays(i),
            Last = t0.AddDays(i).AddHours(1),
            Prompts = ["a", "b", "c"],
            Days = [DateOnly.FromDateTime(t0.AddDays(i).UtcDateTime)],
        }).ToList();
        var summaries = sessions.ToDictionary(s => s.Id, s => new WrappedSummary { Title = "x", Summary = "y" });
        var clusters = new WrappedClustering.Result(topicOf, [0, 0, 1], 3, 2, sessions.Select(_ => new List<string>()).ToArray());
        var labels = new WrappedLabels(
            new Dictionary<int, (string, string)> { [0] = ("Mikkels lager", ""), [1] = ("Havnen", ""), [2] = ("Tangkraft-kurven", "") },
            new Dictionary<int, string> { [0] = "Område nul", [1] = "Område et" });

        var bundle = WrappedBundleBuilder.BuildPrivate(sessions, summaries, clusters, labels,
            new DateOnly(2026, 1, 1), new DateOnly(2026, 12, 31), "t", "/home/tester", Now);

        bundle.Areas.Select(a => a.Name).Should().Equal("Område et", "Område nul");
        bundle.Topics[0].Name.Should().Be("Tangkraft-kurven", "the biggest area comes first, its biggest topic first");
        bundle.Topics.Select(t => t.Id).Should().Equal(0, 1, 2);
        for (var i = 0; i < sessions.Count; i++)
        {
            var row = bundle.Sessions.Single(s => s.Id == sessions[i].Id);
            var expected = labels.Topics[topicOf[i]].Name;
            bundle.Topics[row.K].Name.Should().Be(expected);
            bundle.Areas[bundle.Topics[row.K].Area].Name.Should().Be(labels.Areas[clusters.AreaOfTopic[topicOf[i]]]);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Speed", "Medium")]
    public void Cluster_HandlesAFullYear_InReasonableTime()
    {
        var rng = new Random(7);
        var emb = Enumerable.Range(0, 660).Select(_ => Enumerable.Range(0, 3072).Select(_ => (float)rng.NextDouble() - 0.5f).ToArray()).ToList();
        var docs = Enumerable.Range(0, 660).Select(i => new List<string> { $"P:repo/{i % 40}", $"F:repo/{i % 40}/{i % 7}.cs" }).ToList();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var r = WrappedClustering.Cluster(emb, WrappedClustering.TfIdf(docs), emb.Select((_, i) => i.ToString()).ToList());
        sw.Stop();

        r.Topics.Should().Be(60);
        r.Areas.Should().Be(12);
        r.TopicOf.Distinct().Count().Should().Be(60);
        sw.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(30));
    }

    // ---------------------------------------------------------------- clustering

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Speed", "Fast")]
    public void Ward_SeparatesTwoObviousGroups_AndHandlesTinyInput()
    {
        float[] V(params float[] x) => x;
        var emb = new List<float[]> { V(1, 0, 0), V(0.95f, 0.05f, 0), V(0, 1, 0), V(0, 0.98f, 0.02f) };
        var files = WrappedClustering.TfIdf(emb.Select(_ => new List<string>()).ToList());
        var r = WrappedClustering.Cluster(emb, files, ["a", "b", "c", "d"], topics: 2, areas: 1);

        r.TopicOf[0].Should().Be(r.TopicOf[1]);
        r.TopicOf[2].Should().Be(r.TopicOf[3]);
        r.TopicOf[0].Should().NotBe(r.TopicOf[2]);
        r.Related[0].Should().StartWith("b");

        var one = WrappedClustering.Cluster([V(1, 0)], WrappedClustering.TfIdf([[]]), ["x"]);
        one.Topics.Should().Be(1);
        one.Areas.Should().Be(1);
    }

    // ---------------------------------------------------------------- upload

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Speed", "Fast")]
    public async Task Upload_PutsTheBundle_ThenOnlyTheMissingThumbsFromTheAudienceFolder()
    {
        var dir = Path.Combine(Path.GetTempPath(), "wrapped-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(Path.Combine(dir, "public", "thumbs"));
            Directory.CreateDirectory(Path.Combine(dir, "thumbs"));
            File.WriteAllText(Path.Combine(dir, "public", "wrapped.json"), "{\"v\":1}");
            byte[] webp = [.. "RIFF"u8.ToArray(), 0, 0, 0, 0, .. "WEBP"u8.ToArray()];
            File.WriteAllBytes(Path.Combine(dir, "public", "thumbs", "abcdef012345.webp"), webp);
            File.WriteAllBytes(Path.Combine(dir, "thumbs", "999999999999.webp"), webp);

            var handler = new RecordingHandler("{\"stored\":true,\"missingThumbs\":[\"abcdef012345\",\"999999999999\"]}");
            var uploader = new WrappedUploader(new HttpClient(handler));
            var r = await uploader.UploadAsync("https://example.test/api/brain/v1", "tok", 2026, "public", dir);

            handler.Requests.Select(x => $"{x.Method} {x.Uri}").Should().Equal(
                "PUT https://example.test/api/brain/v1/wrapped/2026/public",
                "PUT https://example.test/api/brain/v1/wrapped/2026/public/thumbs/abcdef012345");
            handler.Requests.Should().OnlyContain(x => x.Auth == "Bearer tok");
            r.ThumbsSent.Should().Be(1);
            r.Failures.Should().ContainSingle().Which.Should().Contain("999999999999", "a private thumbnail is never sent as a public one");
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Speed", "Fast")]
    public async Task Upload_RenewsTheTokenOnce_After401()
    {
        var dir = Path.Combine(Path.GetTempPath(), "wrapped-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(Path.Combine(dir, "private"));
            File.WriteAllText(Path.Combine(dir, "private", "wrapped.json"), "{\"v\":1}");
            var handler = new RecordingHandler("{\"stored\":true,\"missingThumbs\":[]}", rejectToken: "old");
            var renewals = 0;
            var r = await new WrappedUploader(new HttpClient(handler)).UploadAsync(
                "https://example.test/api/brain/v1", "old", 2026, "private", dir,
                reauthenticate: _ => { renewals++; return Task.FromResult<string?>("new"); });

            renewals.Should().Be(1);
            handler.Requests.Select(x => x.Auth).Should().Equal("Bearer old", "Bearer new");
            r.Failures.Should().BeEmpty();
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Speed", "Fast")]
    public async Task Upload_SendsThumbnailsForOpencodeAndCodexIds()
    {
        var dir = Path.Combine(Path.GetTempPath(), "wrapped-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(Path.Combine(dir, "thumbs"));
            Directory.CreateDirectory(Path.Combine(dir, "private"));
            File.WriteAllText(Path.Combine(dir, "private", "wrapped.json"), "{\"v\":1}");
            byte[] webp = [.. "RIFF"u8.ToArray(), 0, 0, 0, 0, .. "WEBP"u8.ToArray()];
            const string opencode = "ses_0417a01c6ffen5vfIi8BZgz5Gj";
            const string codex = "rollout-2026-06-05T20-16-53-019e996e-74f1-7553-a699-da1b09fb2e82";
            File.WriteAllBytes(Path.Combine(dir, "thumbs", opencode + ".webp"), webp);
            File.WriteAllBytes(Path.Combine(dir, "thumbs", codex + ".webp"), webp);

            var handler = new RecordingHandler($"{{\"stored\":true,\"missingThumbs\":[\"{opencode}\",\"{codex}\",\"../etc\"]}}");
            var r = await new WrappedUploader(new HttpClient(handler)).UploadAsync("https://example.test/api/brain/v1", "tok", 2026, "private", dir);

            r.ThumbsSent.Should().Be(2);
            r.Failures.Should().ContainSingle().Which.Should().Contain("unusable id");
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Speed", "Fast")]
    public async Task TakeDownPublic_DeletesThePublicBundle()
    {
        var handler = new RecordingHandler("{\"deleted\":true,\"public\":false,\"publishedAt\":null}");
        var what = await new WrappedUploader(new HttpClient(handler)).TakeDownPublicAsync("https://example.test/api/brain/v1", "tok", 2026);

        handler.Requests.Select(x => $"{x.Method} {x.Uri}").Should().Equal("DELETE https://example.test/api/brain/v1/wrapped/2026/public");
        what.Should().Contain("removed");
    }

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Speed", "Fast")]
    public async Task TakeDownPublic_FallsBackToUnpublishing_OnAnOlderServer()
    {
        var handler = new RecordingHandler("{\"public\":false,\"publishedAt\":null}", statusFor: r => r.Method == HttpMethod.Delete ? HttpStatusCode.MethodNotAllowed : HttpStatusCode.OK);
        var what = await new WrappedUploader(new HttpClient(handler)).TakeDownPublicAsync("https://example.test/api/brain/v1", "tok", 2026);

        handler.Requests.Select(x => $"{x.Method} {x.Uri}").Should().Equal(
            "DELETE https://example.test/api/brain/v1/wrapped/2026/public",
            "PUT https://example.test/api/brain/v1/wrapped/2026/state");
        what.Should().Contain("unpublished");
    }

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Speed", "Fast")]
    public async Task Upload_ExplainsA403OnAPublishedYear()
    {
        var dir = Path.Combine(Path.GetTempPath(), "wrapped-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(Path.Combine(dir, "public"));
            File.WriteAllText(Path.Combine(dir, "public", "wrapped.json"), "{\"v\":1}");
            var handler = new RecordingHandler("{\"error\":\"level_exceeded\"}", statusFor: _ => HttpStatusCode.Forbidden);
            var act = () => new WrappedUploader(new HttpClient(handler)).UploadAsync("https://example.test/api/brain/v1", "bkt_x", 2026, "public", dir);
            (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain("published");
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    // ---------------------------------------------------------------- scan: opaque values

    private static WrappedPublicBundle PublicBundle(string id, string summary, string thh = "0123456789abcdef", string[]? rel = null, string topic = "Webshop")
    {
        var sessions = new List<WrappedPublicSession>
        {
            new() { Id = id, T = "Ny forside", S = summary, G = ["web"], K = 0, F = 1767225600000, L = 1767312000000, N = 5, Th = true, Thh = thh, Rel = (rel ?? []).ToList() },
        };
        foreach (var r in rel ?? [])
            sessions.Add(new() { Id = r, T = "Runnere", S = "Opsætning af runnere.", G = ["ci"], K = 0, F = 1767225600000, L = 1767312000000, N = 3 });
        return new WrappedPublicBundle
        {
            Audience = "public",
            Year = 2026,
            From = "2026-01-01",
            To = "2026-12-31",
            GeneratedAt = "2026-12-27T12:00:00Z",
            Generator = "pks-cli test",
            Areas = [new WrappedArea { Id = 0, Name = "Kunder" }],
            Topics = [new WrappedTopic { Id = 0, Name = topic, About = "", Area = 0, N = sessions.Count }],
            Sessions = sessions,
            Stats = new WrappedStats { Sessions = sessions.Count, LongestSession = id },
        };
    }

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Speed", "Fast")]
    public void AssertClean_IgnoresAForeignNameInsideHexIdsRelThhAndLongestSession()
    {
        var bundle = PublicBundle("00cafe000000", "En ny forside til en kunde.", thh: "cafe0000cafe0000", rel: ["cafe00000000"]);
        var act = () => WrappedBundleBuilder.AssertClean(bundle, Foreign(("Cafe", "cafe")));
        act.Should().NotThrow();
    }

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Speed", "Fast")]
    public void AssertClean_StillTripsOnTheNameInASummary()
    {
        var bundle = PublicBundle("00cafe000000", "En ny forside til Cafe Havnen.", thh: "cafe0000cafe0000");
        var act = () => WrappedBundleBuilder.AssertClean(bundle, Foreign(("Cafe", "cafe")));
        act.Should().Throw<WrappedLeakException>().Which.Message.Should().Contain("Cafe");
    }

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Speed", "Fast")]
    public void AssertClean_StillTripsOnTopicNamesAndTags()
    {
        var foreign = Foreign(("Cafe", "cafe"));
        var topic = PublicBundle("000000000000", "En ny forside.", topic: "Cafe Havnen");
        ((Action)(() => WrappedBundleBuilder.AssertClean(topic, foreign))).Should().Throw<WrappedLeakException>();

        var tag = PublicBundle("000000000000", "En ny forside.");
        tag.Sessions[0].G = ["cafe"];
        ((Action)(() => WrappedBundleBuilder.AssertClean(tag, foreign))).Should().Throw<WrappedLeakException>();
    }

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Speed", "Fast")]
    public void ScanView_ReadsAnIdThatIsNotOpaque()
    {
        // Only the hex shapes are blanked: an id holding words is text, and is read.
        var json = "{\"v\":1,\"sessions\":[{\"id\":\"tangkraft-cafe\",\"t\":\"x\",\"thh\":\"not-a-hash-cafe\",\"rel\":[\"cafe\"]}],\"stats\":{\"longestSession\":\"cafe\"}}";
        var (text, leaves) = WrappedBundleBuilder.ScanView(json);
        text.Should().Contain("tangkraft-cafe").And.Contain("not-a-hash-cafe");
        leaves.Count(l => l == "cafe").Should().Be(2);
        var act = () => WrappedBundleBuilder.AssertCleanJson(json, Foreign(("Cafe", "cafe")));
        act.Should().Throw<WrappedLeakException>();
    }

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Speed", "Fast")]
    public void BuildPublic_KeepsASessionWhosePublicIdHappensToSpellTheName()
    {
        var privateId = Enumerable.Range(0, 1_000_000).Select(i => $"session-{i:D8}")
            .First(id => WrappedBundleBuilder.PublicId(Salt, id).Contains("cafe"));
        var s = Row(privateId, "Runnere på boksen", "Opsætning af runnere.", k: 1, tags: ["ci"]);
        s.Motif = "a row of servers";
        var result = WrappedBundleBuilder.BuildPublic(Private(s), new Dictionary<string, WrappedMask> { [privateId] = Keep(s) },
            Labels(), Foreign(("Cafe", "cafe")), Salt, "pks-cli test", Now);

        result.Bundle.Sessions.Should().ContainSingle().Which.Id.Should().Contain("cafe");
        result.Decisions.Single().Outcome.Should().Be(WrappedPublicOutcome.Kept);
    }

    // ---------------------------------------------------------------- upload-only (existing folder)

    private static string WriteFolderBundle<T>(string dir, string audience, T bundle)
    {
        Directory.CreateDirectory(Path.Combine(dir, audience));
        var json = JsonSerializer.Serialize(bundle, WrappedJson.Options);
        File.WriteAllText(Path.Combine(dir, audience, "wrapped.json"), json);
        return json;
    }

    private static WrappedPrivateBundle ClientPrivate()
    {
        var b = Private(Row("11111111-aaaa-bbbb-cccc-000000000001", "Webshop til Tangkraft", "Kurv og betaling."));
        b.Topics[0].N = 1;
        return b;
    }

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Speed", "Fast")]
    public void Folder_FindsThumbnailsInPrivateThumbs_AndInTheGeneratorsLayout()
    {
        var dir = Path.Combine(Path.GetTempPath(), "wrapped-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            WriteFolderBundle(dir, "private", ClientPrivate());
            byte[] webp = [.. "RIFF"u8.ToArray(), 0, 0, 0, 0, .. "WEBP"u8.ToArray()];
            Directory.CreateDirectory(Path.Combine(dir, "private", "thumbs"));
            File.WriteAllBytes(Path.Combine(dir, "private", "thumbs", "11111111-aaaa-bbbb-cccc-000000000001.webp"), webp);

            var b = WrappedFolder.Inspect(dir, null, null).Should().ContainSingle().Subject;
            b.Refused.Should().BeNull();
            b.Year.Should().Be(2026);
            b.ThumbsFound.Should().Be(1);

            Directory.Delete(Path.Combine(dir, "private", "thumbs"), recursive: true);
            Directory.CreateDirectory(Path.Combine(dir, "thumbs"));
            File.WriteAllBytes(Path.Combine(dir, "thumbs", "11111111-aaaa-bbbb-cccc-000000000001.webp"), webp);
            WrappedFolder.Inspect(dir, null, null).Single().ThumbsFound.Should().Be(1);
            WrappedUploader.ThumbFile(dir, "public", "11111111-aaaa-bbbb-cccc-000000000001").Should().BeNull("public never falls back to private pictures");
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Speed", "Fast")]
    public void Folder_RefusesThePublicBundle_WhenTheScanHits_OrNoNamesCouldBeLoaded()
    {
        var dir = Path.Combine(Path.GetTempPath(), "wrapped-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            WriteFolderBundle(dir, "private", ClientPrivate());
            WriteFolderBundle(dir, "public", PublicBundle("00cafe000000", "En ny forside til Mikkel Lund."));

            var hit = WrappedFolder.Inspect(dir, Foreign(("Mikkel Lund", "mikkel ?lund")), null);
            hit.Single(b => b.Audience == "private").Refused.Should().BeNull("the private bundle is not scanned");
            var pub = hit.Single(b => b.Audience == "public");
            pub.Refused.Should().Contain("Mikkel Lund");
            pub.Json.Should().BeNull("a refused bundle carries nothing to send");

            WrappedFolder.Inspect(dir, Foreign(("Cafe", "cafe")), null).Single(b => b.Audience == "public").Refused
                .Should().BeNull("the hex id is not a name");
            WrappedFolder.Inspect(dir, null, "no names file").Single(b => b.Audience == "public").Refused
                .Should().Be("no names file");
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Speed", "Fast")]
    public void Folder_ChecksAudienceYearAndPrivateOnlyFields()
    {
        var dir = Path.Combine(Path.GetTempPath(), "wrapped-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var wrongAudience = ClientPrivate();
            WriteFolderBundle(dir, "public", wrongAudience);
            WrappedFolder.Inspect(dir, Foreign(), null).Single().Refused.Should().Contain("audience");

            var pub = PublicBundle("000000000000", "En ny forside.");
            var json = JsonSerializer.Serialize(pub, WrappedJson.Options).Replace("\"n\":5,", "\"n\":5,\"cwd\":\"~/x\",");
            File.WriteAllText(Path.Combine(dir, "public", "wrapped.json"), json);
            WrappedFolder.Inspect(dir, Foreign(), null).Single().Refused.Should().Contain("cwd");

            pub.Year = 2025;
            WriteFolderBundle(dir, "public", pub);
            WrappedFolder.Inspect(dir, Foreign(), null).Single().Refused.Should().Contain("year");

            pub.Year = 2026;
            WriteFolderBundle(dir, "public", pub);
            var other = ClientPrivate();
            other.Year = 2025; other.From = "2025-01-01"; other.To = "2025-12-31";
            WriteFolderBundle(dir, "private", other);
            WrappedFolder.Inspect(dir, Foreign(), null).Should().OnlyContain(b => b.Refused != null && b.Refused.Contains("different years"));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Speed", "Fast")]
    public void Folder_RefusesAMalformedBundle_InsteadOfCrashing()
    {
        var dir = Path.Combine(Path.GetTempPath(), "wrapped-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var json = JsonSerializer.Serialize(PublicBundle("000000000000", "En ny forside."), WrappedJson.Options)
                .Replace("\"area\":0", "\"area\":\"x\"");
            Directory.CreateDirectory(Path.Combine(dir, "public"));
            File.WriteAllText(Path.Combine(dir, "public", "wrapped.json"), json);
            WrappedFolder.Inspect(dir, Foreign(), null).Single().Refused.Should().Contain("area");

            File.WriteAllText(Path.Combine(dir, "public", "wrapped.json"), "{\"v\":1,\"v\":1}");
            WrappedFolder.Inspect(dir, Foreign(), null).Single().Refused.Should().NotBeNull();
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Speed", "Fast")]
    public async Task UploadJson_SendsTheTextAsIs_ThenThumbsFromTheGivenLookup()
    {
        var dir = Path.Combine(Path.GetTempPath(), "wrapped-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(Path.Combine(dir, "private", "thumbs"));
            byte[] webp = [.. "RIFF"u8.ToArray(), 0, 0, 0, 0, .. "WEBP"u8.ToArray()];
            const string id = "11111111-aaaa-bbbb-cccc-000000000001";
            File.WriteAllBytes(Path.Combine(dir, "private", "thumbs", id + ".webp"), webp);
            var handler = new RecordingHandler($"{{\"stored\":true,\"missingThumbs\":[\"{id}\"]}}");
            var r = await new WrappedUploader(new HttpClient(handler)).UploadJsonAsync(
                "https://example.test/api/brain/v1", "tok", 2026, "private", "{\"v\":1}", x => WrappedUploader.ThumbFile(dir, "private", x));

            handler.Requests.Select(x => $"{x.Method} {x.Uri}").Should().Equal(
                "PUT https://example.test/api/brain/v1/wrapped/2026/private",
                $"PUT https://example.test/api/brain/v1/wrapped/2026/private/thumbs/{id}");
            handler.Requests.Should().NotContain(x => x.Method == HttpMethod.Delete || x.Uri.EndsWith("/state"));
            r.ThumbsSent.Should().Be(1);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    private sealed class RecordingHandler(string bundleResponse, string? rejectToken = null, Func<HttpRequestMessage, HttpStatusCode>? statusFor = null) : HttpMessageHandler
    {
        public List<(HttpMethod Method, string Uri, string? Auth)> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add((request.Method, request.RequestUri!.ToString(), request.Headers.Authorization?.ToString()));
            if (rejectToken is not null && request.Headers.Authorization?.Parameter == rejectToken)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
            if (statusFor?.Invoke(request) is { } st && st != HttpStatusCode.OK)
                return Task.FromResult(new HttpResponseMessage(st) { Content = new StringContent(bundleResponse) });
            var body = request.RequestUri!.AbsolutePath.Contains("/thumbs/") ? "{}" : bundleResponse;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });
        }
    }
}

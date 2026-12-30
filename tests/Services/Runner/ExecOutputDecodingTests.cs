using System.Text;
using FluentAssertions;
using PKS.Infrastructure.Services;
using Xunit;

namespace PKS.CLI.Tests.Services.Runner;

/// <summary>
/// Container exec output is read in 4 KB pieces. A multi-byte UTF-8 character (æ, ø, å, emoji)
/// split across two reads must come out whole, not as two U+FFFD.
/// </summary>
[Trait("Category", "Unit")]
public class ExecOutputDecodingTests
{
    [Theory]
    [InlineData("venter på GitHub: æøå", 1)]
    [InlineData("venter på GitHub: æøå", 9)]
    [InlineData("rød 🔴 check", 5)]
    [InlineData("rød 🔴 check", 6)]
    [InlineData("rød 🔴 check", 7)]
    public void A_character_split_across_reads_comes_out_whole(string text, int split)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        var decoder = Encoding.UTF8.GetDecoder();

        var first = DevcontainerSpawnerService.DecodeChunk(decoder, bytes[..split], split, flush: false);
        var second = DevcontainerSpawnerService.DecodeChunk(decoder, bytes[split..], bytes.Length - split, flush: false);
        var tail = DevcontainerSpawnerService.DecodeChunk(decoder, Array.Empty<byte>(), 0, flush: true);

        (first + second + tail).Should().Be(text);
        (first + second + tail).Should().NotContain("\uFFFD");
    }

    [Fact]
    public void Every_split_of_a_danish_line_round_trips()
    {
        var text = "Grenen er bagud — opdaterer den fra standardgrenen … æ ø å Æ Ø Å";
        var bytes = Encoding.UTF8.GetBytes(text);
        for (var split = 0; split <= bytes.Length; split++)
        {
            var decoder = Encoding.UTF8.GetDecoder();
            var a = DevcontainerSpawnerService.DecodeChunk(decoder, bytes[..split], split, flush: false);
            var b = DevcontainerSpawnerService.DecodeChunk(decoder, bytes[split..], bytes.Length - split, flush: true);
            (a + b).Should().Be(text, $"split at byte {split}");
        }
    }

    [Fact]
    public void An_incomplete_character_at_the_very_end_is_released_on_flush()
    {
        var bytes = Encoding.UTF8.GetBytes("ok æ");
        var decoder = Encoding.UTF8.GetDecoder();
        var held = DevcontainerSpawnerService.DecodeChunk(decoder, bytes, bytes.Length - 1, flush: false);
        held.Should().Be("ok ");
        DevcontainerSpawnerService.DecodeChunk(decoder, bytes, 0, flush: true).Should().Be("\uFFFD");
    }
}

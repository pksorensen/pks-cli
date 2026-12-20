using System.Text.RegularExpressions;
using FluentAssertions;
using Xunit;

namespace PKS.CLI.Tests.Infrastructure.Services.Machine;

/// <summary>
/// In a $$""" string C# interpolates {{x}}; a single-brace {Name.Member} is sent as text, and
/// PowerShell reads it as a script block (enroll step "Access" failed on 2026-12-20 that way).
/// </summary>
public class RawStringInterpolationTests
{
    [Fact]
    public void No_single_brace_csharp_member_in_double_dollar_raw_strings()
    {
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../src"));
        var hits = new List<string>();
        foreach (var file in Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories))
        {
            var text = File.ReadAllText(file);
            foreach (Match block in Regex.Matches(text, "\\$\\$\"\"\"(.*?)\"\"\"", RegexOptions.Singleline))
                foreach (Match hit in Regex.Matches(block.Groups[1].Value, @"(?<!\{)\{[A-Z][A-Za-z]+\.[A-Za-z.]+\}(?!\})"))
                    hits.Add($"{Path.GetFileName(file)}: {hit.Value}");
        }
        hits.Should().BeEmpty();
    }
}

using System.Runtime.CompilerServices;

namespace PKS.CLI.Tests.Commands.Ai;

/// <summary>
/// The kit's shared fixtures, copied byte for byte from <c>docs/kit/fixtures/</c>. Read from the
/// source tree (not the output directory) so the test project file needs no new item group.
/// </summary>
internal static class AiFixtures
{
    public static string Dir([CallerFilePath] string here = "") => Path.Combine(Path.GetDirectoryName(here)!, "fixtures");

    public static string Read(string name) => File.ReadAllText(Path.Combine(Dir(), name));

    public static string SourceDir([CallerFilePath] string here = "") => Path.GetDirectoryName(here)!;

    /// <summary>A fresh directory under the test output's own temp root, never /tmp.</summary>
    public static string TempDir(string scope)
    {
        var root = Path.Combine(AppContext.BaseDirectory, "ai-tests", scope + "-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(root);
        return root;
    }
}

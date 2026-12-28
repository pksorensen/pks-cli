using System.Runtime.CompilerServices;

namespace PKS.CLI.Tests.Infrastructure;

/// <summary>
/// No test may open a real browser. In a VS Code devcontainer <c>BROWSER</c> is a helper that opens the
/// address on the developer's own machine, so one full run used to ask them about a made-up sign-in page
/// some twenty times. Child processes started by a test inherit this too.
/// </summary>
internal static class NoBrowserInTests
{
    [ModuleInitializer]
    internal static void Init() => Environment.SetEnvironmentVariable("BROWSER", "true"); // the no-op command
}

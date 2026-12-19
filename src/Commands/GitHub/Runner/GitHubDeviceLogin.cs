using PKS.Infrastructure.Services;
using PKS.Infrastructure.Services.Models;
using PKS.Infrastructure.Services.Security;
using Spectre.Console;

namespace PKS.Commands.GitHub.Runner;

/// <summary>
/// The device-code login the runner commands fall back to when no GitHub token is stored:
/// print the URL and code, poll until authorized, store the token.
/// </summary>
internal static class GitHubDeviceLogin
{
    /// <summary>Returns true when a token is stored at the end, whether it was there already or not.</summary>
    public static async Task<bool> EnsureAuthenticatedAsync(
        IGitHubAuthenticationService authService,
        IAnsiConsole console,
        CancellationToken ct = default)
    {
        if (await authService.IsAuthenticatedAsync()) return true;

        console.MarkupLine("[yellow]Not signed in to GitHub. Starting the device login...[/]");
        console.WriteLine();

        var deviceCode = await authService.InitiateDeviceCodeFlowAsync();
        console.MarkupLine($"[yellow]Open:[/]  [link]{deviceCode.VerificationUri.EscapeMarkup()}[/]");
        console.MarkupLine($"[yellow]Code:[/]  [bold cyan]{deviceCode.UserCode.EscapeMarkup()}[/]");
        console.WriteLine();
        console.MarkupLine("[dim]Waiting for authorization...[/]");

        GitHubDeviceAuthStatus? result = null;
        var expiresAt = DateTime.UtcNow.AddSeconds(deviceCode.ExpiresIn);
        var interval = TimeSpan.FromSeconds(Math.Max(deviceCode.Interval, 5));

        while (DateTime.UtcNow < expiresAt)
        {
            await Task.Delay(interval, ct);
            result = await authService.PollForAuthenticationAsync(deviceCode.DeviceCode);
            if (result.IsAuthenticated) break;
            if (result.Error == "slow_down") { interval += TimeSpan.FromSeconds(5); continue; }
            if (result.Error == "authorization_pending") continue;
            break;
        }

        if (result is not { IsAuthenticated: true })
        {
            var detail = result?.ErrorDescription ?? result?.Error ?? "authorization timed out";
            console.MarkupLine($"[red]✗ GitHub login failed: {detail.EscapeMarkup()}[/]");
            return false;
        }

        await authService.StoreTokenAsync(new GitHubStoredToken
        {
            AccessToken = SecretValue.From(result.AccessToken),
            RefreshToken = SecretValue.From(result.RefreshToken),
            Scopes = result.Scopes,
            CreatedAt = DateTime.UtcNow,
            ExpiresAt = result.ExpiresAt,
            IsValid = true,
            LastValidated = DateTime.UtcNow
        });
        return true;
    }
}

using System.ComponentModel;
using PKS.Infrastructure.Services;
using PKS.Infrastructure.Services.Models;
using Spectre.Console;
using Spectre.Console.Cli;

namespace PKS.Commands.MsGraph;

[Description("Register and authenticate with Microsoft Graph (device code, or --browser)")]
public class MsGraphRegisterCommand : Command<MsGraphRegisterCommand.Settings>
{
    private readonly IMsGraphAuthenticationService _authService;
    private readonly IAnsiConsole _console;

    public MsGraphRegisterCommand(IMsGraphAuthenticationService authService, IAnsiConsole console)
    {
        _authService = authService;
        _console = console;
    }

    public class Settings : MsGraphSettings
    {
        [CommandOption("--client-id <CLIENT_ID>")]
        [Description("Azure AD app client ID")]
        public string? ClientId { get; set; }

        [CommandOption("--tenant-id <TENANT_ID>")]
        [Description("Azure AD tenant (default: common)")]
        public string? TenantId { get; set; }

        [CommandOption("--browser")]
        [Description("Sign in through the browser (authorization code + PKCE) instead of a device code. Use when Conditional Access blocks device code (AADSTS53003). Needs redirect URI http://localhost under 'Mobile and desktop applications'")]
        public bool Browser { get; set; }

        [CommandOption("--scopes <SCOPES>")]
        [Description("Comma-separated Graph scopes to request instead of the full set, e.g. User.Read,Mail.ReadWrite,offline_access. Use when the tenant has admin-consented only some of them")]
        public string? Scopes { get; set; }

        [CommandOption("--port <PORT>")]
        [Description("Local port for the browser sign-in redirect (default: a free port)")]
        public int Port { get; set; }

        [CommandOption("--force")]
        [Description("Re-register even if already authenticated")]
        public bool Force { get; set; }
    }

    public override int Execute(CommandContext context, Settings settings)
        => ExecuteAsync(settings).GetAwaiter().GetResult();

    private async Task<int> ExecuteAsync(Settings settings)
    {
        MsGraphProfile.Select(settings.Profile);
        var profileLabel = MsGraphProfile.Describe(MsGraphProfile.Current);
        if (!settings.Force && await _authService.IsAuthenticatedAsync())
        {
            var token = await _authService.GetStoredTokenAsync();
            if (token is not null)
            {
                _console.MarkupLine($"[green]Microsoft Graph already authenticated (profile {Markup.Escape(profileLabel)}).[/]");
                _console.MarkupLine($"  User:    [dim]{token.DisplayName}[/]");
                _console.MarkupLine($"  UPN:     [dim]{token.UserPrincipalName}[/]");
                _console.MarkupLine($"  Token:   [dim]{MaskToken(token.AccessToken ?? "")}[/]");
                _console.MarkupLine($"  Expires: [dim]{token.ExpiresAt:yyyy-MM-dd HH:mm}[/]");
                _console.WriteLine();
                _console.MarkupLine("[dim]Use [bold]--force[/] to re-authenticate.[/]");
                return 0;
            }
        }

        var clientId = settings.ClientId;
        if (string.IsNullOrWhiteSpace(clientId))
        {
            _console.Write(new Panel(
                "[dim]To use Microsoft Graph, you need an Azure AD app registration:\n\n" +
                "1. Go to https://portal.azure.com/#view/Microsoft_AAD_RegisteredApps\n" +
                "2. Click \"New registration\"\n" +
                "3. Name: \"PKS CLI\" (or any name)\n" +
                "4. Supported account types: Choose based on your needs\n" +
                "5. Redirect URI: Leave blank (we use device code flow)\n" +
                "6. After creating, copy the Application (client) ID\n" +
                "7. Under Authentication, enable \"Allow public client flows\"[/]")
                .Header("[bold cyan]Azure AD App Registration[/]")
                .Border(BoxBorder.Rounded));
            _console.WriteLine();

            clientId = _console.Ask<string>("[cyan]Application (client) ID:[/]");
        }

        var tenantId = settings.TenantId;
        if (string.IsNullOrWhiteSpace(tenantId))
        {
            tenantId = _console.Prompt(
                new TextPrompt<string>("[cyan]Tenant ID:[/]")
                    .DefaultValue("common"));
        }

        await _authService.StoreConfigAsync(clientId, tenantId);

        if (settings.Verbose)
            _console.MarkupLine($"[dim]Config stored: clientId={clientId}, tenantId={tenantId}[/]");

        // Mail.Read covers the signed-in user's own mailbox only. Mail.Read.Shared is what
        // makes /users/{upn}/messages work for a mailbox they hold FullAccess on.
        // Mail.ReadWrite (+ .Shared) is what lets 'pks email draft' put a message in the
        // Drafts folder. Mail.Send is deliberately absent and must stay absent: without it
        // nothing signed in through this CLI can put mail on the wire, only compose it.
        var scopes = new[]
        {
            "https://graph.microsoft.com/User.Read",
            "https://graph.microsoft.com/Mail.Read",
            "https://graph.microsoft.com/Mail.Read.Shared",
            "https://graph.microsoft.com/Mail.ReadBasic",
            "https://graph.microsoft.com/Mail.ReadWrite",
            "https://graph.microsoft.com/Mail.ReadWrite.Shared",
            "offline_access"
        };

        if (!string.IsNullOrWhiteSpace(settings.Scopes))
        {
            scopes = settings.Scopes
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(sc => sc.Contains("://") || sc is "offline_access" or "openid" or "profile" or "email"
                    ? sc
                    : $"https://graph.microsoft.com/{sc}")
                .ToArray();
            if (scopes.Any(sc => sc.EndsWith("/Mail.Send", StringComparison.OrdinalIgnoreCase)))
            {
                _console.MarkupLine("[red]Mail.Send is never requested by this CLI: it composes drafts, a person sends them.[/]");
                return 1;
            }
        }

        var authResult = settings.Browser
            ? await BrowserLoginAsync(scopes, clientId, tenantId, settings.Port)
            : await DeviceCodeLoginAsync(scopes, clientId, tenantId);

        if (authResult is not null && authResult.IsAuthenticated)
        {
            // The profile keeps the secret it signed in with, so a refresh an hour from now
            // works without the environment variable (AADSTS7000218 otherwise). A device-code
            // or secretless sign-in clears any secret left from an earlier one.
            var secret = settings.Browser ? Environment.GetEnvironmentVariable("PKS_MSGRAPH_CLIENT_SECRET") : null;
            await _authService.StoreClientSecretAsync(secret);
            if (!string.IsNullOrEmpty(secret))
                _console.MarkupLine($"[dim]Client secret kept in the pks secret store for profile {Markup.Escape(profileLabel)}.[/]");
        }

        if (authResult is null || !authResult.IsAuthenticated)
        {
            _console.MarkupLine("[red]Authentication failed.[/]");
            if (!string.IsNullOrEmpty(authResult?.ErrorDescription))
                _console.MarkupLine($"[dim]{Markup.Escape(authResult.ErrorDescription)}[/]");
            return 1;
        }

        _console.WriteLine();
        _console.MarkupLine("[green bold]Successfully authenticated with Microsoft Graph![/]");
        _console.WriteLine();

        // Fetch stored token to display user info
        var storedToken = await _authService.GetStoredTokenAsync();

        var table = new Table().Border(TableBorder.Rounded);
        table.AddColumn("[bold]Property[/]");
        table.AddColumn("[bold]Value[/]");
        table.AddRow("Profile", Markup.Escape(profileLabel));
        table.AddRow("Tenant", Markup.Escape(tenantId));
        table.AddRow("Display Name", Markup.Escape(storedToken?.DisplayName ?? "N/A"));
        table.AddRow("User Principal Name", Markup.Escape(storedToken?.UserPrincipalName ?? "N/A"));
        table.AddRow("Expires At", authResult.ExpiresAt?.ToString("yyyy-MM-dd HH:mm") ?? "N/A");
        _console.Write(table);

        return 0;
    }

    private async Task<MsGraphDeviceAuthStatus?> DeviceCodeLoginAsync(string[] scopes, string clientId, string tenantId)
    {
        // Step 1: Get device code (separate from polling so we can display it)
        MsGraphDeviceCodeResponse deviceCode;
        try
        {
            deviceCode = await _console.Status()
                .Spinner(Spinner.Known.Dots)
                .StartAsync("Requesting device code...",
                    async _ => await _authService.InitiateDeviceCodeFlowAsync(scopes));
        }
        catch (Exception ex)
        {
            _console.MarkupLine($"[red]Failed to get device code: {Markup.Escape(ex.Message)}[/]");
            return null;
        }

        // Step 2: Display the code prominently
        _console.WriteLine();
        _console.Write(new Panel(
            $"[bold yellow]{Markup.Escape(deviceCode.UserCode)}[/]\n\n" +
            $"[dim]Open[/] [cyan underline]{Markup.Escape(deviceCode.VerificationUri ?? "https://microsoft.com/devicelogin")}[/]\n" +
            $"[dim]and enter the code above to sign in.[/]")
            .Header("[bold cyan]Device Code[/]")
            .Border(BoxBorder.Double)
            .Padding(2, 1));
        _console.WriteLine();

        // Step 3: Poll for authentication with spinner
        MsGraphDeviceAuthStatus? authResult = null;
        try
        {
            authResult = await _console.Status()
                .Spinner(Spinner.Known.Dots)
                .StartAsync("Waiting for authorization...", async ctx =>
                {
                    var pollingDelay = TimeSpan.FromSeconds(Math.Max(deviceCode.Interval, 5));
                    var expiresAt = DateTime.UtcNow.AddSeconds(deviceCode.ExpiresIn);
                    var maxAttempts = deviceCode.ExpiresIn / deviceCode.Interval;

                    for (int attempt = 0; attempt < maxAttempts && DateTime.UtcNow < expiresAt; attempt++)
                    {
                        var status = await _authService.PollForAuthenticationAsync(deviceCode.DeviceCode);

                        if (status.IsAuthenticated)
                        {
                            ctx.Status("Validating token...");
                            var valid = await _authService.ValidateTokenAsync(status.AccessToken!);
                            if (valid)
                            {
                                var storedTok = new MsGraphStoredToken
                                {
                                    AccessToken = status.AccessToken!,
                                    RefreshToken = status.RefreshToken,
                                    Scopes = status.Scopes,
                                    ClientId = clientId,
                                    TenantId = tenantId,
                                    CreatedAt = DateTime.UtcNow,
                                    ExpiresAt = status.ExpiresAt,
                                    IsValid = true,
                                    LastValidated = DateTime.UtcNow
                                };
                                await _authService.StoreTokenAsync(storedTok);
                                return status;
                            }
                        }

                        if (status.Error == "authorization_pending")
                        {
                            var remaining = expiresAt - DateTime.UtcNow;
                            ctx.Status($"Waiting for authorization... Time remaining: {remaining:mm\\:ss}");
                            await Task.Delay(pollingDelay);
                            continue;
                        }

                        if (status.Error == "slow_down")
                        {
                            pollingDelay = pollingDelay.Add(TimeSpan.FromSeconds(5));
                            await Task.Delay(pollingDelay);
                            continue;
                        }

                        // Terminal error
                        return status;
                    }

                    return new MsGraphDeviceAuthStatus
                    {
                        IsAuthenticated = false,
                        Error = "timeout",
                        ErrorDescription = "Authentication timed out",
                        CheckedAt = DateTime.UtcNow
                    };
                });
        }
        catch (Exception ex)
        {
            _console.MarkupLine($"[red]Authentication failed: {Markup.Escape(ex.Message)}[/]");
            return null;
        }

        return authResult;
    }

    private async Task<MsGraphDeviceAuthStatus?> BrowserLoginAsync(string[] scopes, string clientId, string tenantId, int port)
    {
        var verifier = MsGraphPkce.CreateVerifier();
        var state = MsGraphPkce.CreateState();

        MsGraphLoopbackListener? listener = null;
        string redirectUri;
        try
        {
            listener = new MsGraphLoopbackListener(port);
            redirectUri = listener.RedirectUri;
        }
        catch (Exception ex)
        {
            // Still usable: the person pastes the redirect URL back by hand.
            redirectUri = $"http://localhost:{(port > 0 ? port : 53100)}";
            _console.MarkupLine($"[yellow]Could not listen on {Markup.Escape(redirectUri)} ({Markup.Escape(ex.Message)}); paste the redirect URL instead.[/]");
        }

        using var _ = listener;
        var url = _authService.BuildAuthorizationUrl(scopes, redirectUri, MsGraphPkce.ChallengeFor(verifier), state);

        _console.WriteLine();
        _console.Write(new Panel(
            "[dim]Open this URL in your browser and sign in:[/]\n\n" +
            $"[cyan]{Markup.Escape(url)}[/]\n\n" +
            "[dim]If the browser ends on a \"can't reach this page\" at localhost, copy the whole\n" +
            "address from the address bar and paste it here, then press Enter.[/]")
            .Header("[bold cyan]Browser sign-in[/]")
            .Border(BoxBorder.Double)
            .Padding(1, 1));
        // Plain copy as well: a wrapped panel line is awkward to select in a terminal.
        Console.WriteLine();
        Console.WriteLine(url);
        Console.WriteLine();

        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(15));
        var waits = new List<Task<MsGraphAuthorizationCallback?>>();
        if (listener is not null)
            waits.Add(listener.WaitAsync(cts.Token).ContinueWith(t => t.IsCompletedSuccessfully ? t.Result : null));
        waits.Add(Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested)
            {
                var line = await Console.In.ReadLineAsync(cts.Token);
                if (line is null) { await Task.Delay(Timeout.Infinite, cts.Token); return null; }
                var parsed = MsGraphAuthorizationCallback.Parse(line);
                if (parsed is not null) return parsed;
                if (!string.IsNullOrWhiteSpace(line))
                    _console.MarkupLine("[yellow]That does not contain ?code=… — paste the full address from the browser.[/]");
            }
            return null;
        }).ContinueWith(t => t.IsCompletedSuccessfully ? t.Result : null));

        // The deadline is its own task: a console read does not always honour cancellation,
        // and waiting on it after the deadline would hold the timeout until stdin closes.
        var deadline = Task.Delay(Timeout.Infinite, cts.Token)
            .ContinueWith(_ => (MsGraphAuthorizationCallback?)null);
        MsGraphAuthorizationCallback? callback = null;
        while (waits.Count > 0 && callback is null)
        {
            var done = await Task.WhenAny(waits.Append(deadline));
            if (done == deadline) break;
            waits.Remove(done);
            callback = await done;
        }
        cts.Cancel();

        if (callback is null)
        {
            _console.MarkupLine("[red]No sign-in received within 15 minutes.[/]");
            return null;
        }
        if (callback.Error is not null)
        {
            _console.MarkupLine($"[red]Sign-in failed: {Markup.Escape(callback.Error)}[/]");
            if (!string.IsNullOrEmpty(callback.ErrorDescription))
                _console.MarkupLine($"[dim]{Markup.Escape(callback.ErrorDescription)}[/]");
            return null;
        }
        if (callback.State != state)
        {
            _console.MarkupLine("[red]The sign-in response does not belong to this request (state mismatch). Start again.[/]");
            return null;
        }

        // A secret is read from the environment only (never argv, never stored): it serves
        // tenants whose app registration has the localhost redirect under "Web".
        var secret = Environment.GetEnvironmentVariable("PKS_MSGRAPH_CLIENT_SECRET");
        var status = await _authService.ExchangeAuthorizationCodeAsync(callback.Code!, redirectUri, verifier, scopes, default, secret);
        if (!status.IsAuthenticated)
        {
            _console.MarkupLine($"[red]Code redemption failed: {Markup.Escape(status.Error ?? "")}[/]");
            if (!string.IsNullOrEmpty(status.ErrorDescription))
                _console.MarkupLine($"[dim]{Markup.Escape(status.ErrorDescription)}[/]");
            return null;
        }

        if (!await _authService.ValidateTokenAsync(status.AccessToken!))
        {
            _console.MarkupLine("[red]Signed in, but Microsoft Graph /me rejected the token.[/]");
            return null;
        }

        await _authService.StoreTokenAsync(new MsGraphStoredToken
        {
            AccessToken = status.AccessToken!,
            RefreshToken = status.RefreshToken,
            Scopes = status.Scopes,
            ClientId = clientId,
            TenantId = tenantId,
            CreatedAt = DateTime.UtcNow,
            ExpiresAt = status.ExpiresAt,
            IsValid = true,
            LastValidated = DateTime.UtcNow
        });
        return status;
    }

    private static string MaskToken(string token)
    {
        if (token.Length <= 4) return "****";
        return token[..4] + new string('*', Math.Min(token.Length - 4, 8));
    }
}

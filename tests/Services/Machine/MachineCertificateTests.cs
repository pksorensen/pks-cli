using System.ComponentModel;
using System.Net;
using System.Text.Json;
using Moq;
using PKS.Infrastructure.Services;
using PKS.Infrastructure.Services.Agentics;
using PKS.Infrastructure.Services.Machine;
using PKS.Infrastructure.Services.Runner;
using Spectre.Console.Testing;
using Xunit;

namespace PKS.CLI.Tests.Services.Machine;

internal sealed class MachineHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> reply) : HttpMessageHandler
{
    public const string Url = "https://test.invalid";
    public const string Prefix = "/api/owners/alice/";
    private const string Token = "header.eyJwcmVmZXJyZWRfdXNlcm5hbWUiOiJhbGljZSJ9.signature";

    public MachineSigner CreateSigner()
    {
        var auth = new Mock<IAgenticsAuthService>(MockBehavior.Strict);
        auth.Setup(service => service.GetUserTokenAsync(Url, null)).ReturnsAsync(Token);
        return new MachineSigner(new HttpClient(this), auth.Object);
    }

    public async Task<MachineSigner> LoginAsync()
    {
        var signer = CreateSigner();
        await signer.LoginAsync(Url, null);
        return signer;
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Assert.Equal("Bearer " + Token, request.Headers.Authorization?.ToString());
        Assert.StartsWith(Url + Prefix, request.RequestUri!.AbsoluteUri);
        return reply(request);
    }
}

[Trait("Category", "Unit")]
public class MachineCertificateTests
{
    private const string Issued = """{"status":"issued","certificate":"ssh-ed25519-cert-v01@openssh.com fake"}""";
    private const string Pending = """{"status":"pending","requestId":"abc","pollAfterSeconds":0}""";

    [Theory]
    [InlineData(200, 0, null)]
    [InlineData(200, 2, null)]
    [InlineData(403, 1, "Afvist")]
    [InlineData(410, 1, "Udløbet/allerede brugt")]
    [InlineData(503, 0, "Godkendelse utilgængelig")]
    [InlineData(202, 0, "Timeout")]
    public async Task One_key_one_post_and_cleanup_on_every_outcome(int finalCode, int polls, string? expectedError)
    {
        var calls = 0;
        string? directory = null;
        var handler = new MachineHandler(async request =>
        {
            if (calls == 0)
            {
                Assert.Equal(HttpMethod.Post, request.Method);
                Assert.Equal(MachineHandler.Prefix + "sign", request.RequestUri!.AbsolutePath);
                using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
                var body = json.RootElement;
                Assert.Equal("lab", body.GetProperty("machine").GetString());
                Assert.Equal("files", body.GetProperty("profile").GetString());
                Assert.Equal("report", body.GetProperty("reason").GetString());
                Assert.StartsWith("pks-cli/", body.GetProperty("requester").GetString());
                var key = body.GetProperty("publicKey").GetString();
                Assert.StartsWith("ssh-ed25519 ", key);
                directory = Directory.EnumerateDirectories(Path.GetTempPath(), "pks-machine-*")
                    .Single(path => File.Exists(Path.Combine(path, "key.pub")) && File.ReadAllText(Path.Combine(path, "key.pub")).Trim() == key);
                Assert.True(File.Exists(Path.Combine(directory, "key")));
                if (!OperatingSystem.IsWindows())
                {
                    Assert.Equal((UnixFileMode)448, File.GetUnixFileMode(directory));
                    Assert.Equal((UnixFileMode)384, File.GetUnixFileMode(Path.Combine(directory, "key")));
                }
            }
            else
            {
                Assert.Equal(HttpMethod.Get, request.Method);
                Assert.Equal(MachineHandler.Prefix + "sign/abc", request.RequestUri!.AbsolutePath);
                Assert.Null(request.Content);
            }
            var code = calls++ < polls ? 202 : finalCode;
            var response = code == 200 ? Issued : finalCode == 202 ? Pending.Replace(":0", ":60") : Pending;
            return new HttpResponseMessage((HttpStatusCode)code) { Content = new StringContent(response) };
        });
        var client = new MachineCertificateClient(await handler.LoginAsync(), new TestConsole());
        var timeout = finalCode == 202 ? TimeSpan.FromMilliseconds(200) : TimeSpan.FromSeconds(5);
        Task<int> Run() => client.RunAsync("lab", "files", "report", timeout, (key, _) =>
        {
            Assert.Null(expectedError);
            Assert.Equal(Path.Combine(directory!, "key"), key);
            Assert.Contains("ssh-ed25519-cert", File.ReadAllText(key + "-cert.pub"));
            return Task.FromResult(42);
        }, CancellationToken.None);
        if (expectedError == null) Assert.Equal(42, await Run());
        else
        {
            var error = await Record.ExceptionAsync(Run);
            Assert.Contains(expectedError, error!.Message);
        }
        Assert.Equal(polls + 1, calls);
        Assert.NotNull(directory);
        Assert.False(Directory.Exists(directory));
    }

    [Fact]
    public async Task Cancellation_during_session_removes_key_and_certificate()
    {
        var handler = new MachineHandler(_ => Task.FromResult(new HttpResponseMessage { Content = new StringContent(Issued) }));
        var client = new MachineCertificateClient(await handler.LoginAsync(), new TestConsole());
        using var cancel = new CancellationTokenSource();
        string? path = null;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.RunAsync("lab", "shell", "", TimeSpan.FromSeconds(5),
            (key, ct) =>
            {
                path = key;
                cancel.Cancel();
                return Task.FromCanceled<int>(ct);
            }, cancel.Token));
        Assert.NotNull(path);
        Assert.False(File.Exists(path));
        Assert.False(File.Exists(path + "-cert.pub"));
    }

    [Fact]
    public async Task Managed_fallback_writes_matching_OpenSSH_keys()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var key = Path.Combine(directory.FullName, "key");
            MachineCertificateClient.GenerateManaged(key);
            var pem = File.ReadAllText(key);
            var data = Convert.FromBase64String(pem[System.Security.Cryptography.PemEncoding.Find(pem).Base64Data]);
            var secret = Assert.IsType<Org.BouncyCastle.Crypto.Parameters.Ed25519PrivateKeyParameters>(
                Org.BouncyCastle.Crypto.Utilities.OpenSshPrivateKeyUtilities.ParsePrivateKeyBlob(data));
            var encoded = Org.BouncyCastle.Crypto.Utilities.OpenSshPublicKeyUtilities.EncodePublicKey(secret.GeneratePublicKey());
            Assert.Equal("ssh-ed25519 " + Convert.ToBase64String(encoded), File.ReadAllText(key + ".pub").Trim());
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(key, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            try
            {
                var verify = await new ProcessRunner().RunAsync("ssh-keygen", $"-y -P \"\" -f \"{key}\"");
                Assert.True(verify.ExitCode == 0, verify.StandardError);
                Assert.Equal(File.ReadAllText(key + ".pub").Trim(), verify.StandardOutput.Trim());
            }
            catch (Win32Exception ex) when (ex.NativeErrorCode == 2) { }
        }
        finally { directory.Delete(true); }
    }

    [Theory]
    [InlineData("command", "ssh")]
    [InlineData("shell", "ssh")]
    [InlineData("files", "sftp")]
    [InlineData("upload", "scp")]
    [InlineData("download", "scp")]
    public void Client_uses_only_the_ephemeral_identity(string profile, string executable)
    {
        var connection = profile switch
        {
            "upload" => MachineConnection.Copy("report", "lab:/files/report"),
            "download" => MachineConnection.Copy("lab:/files/report", "report"),
            _ => MachineConnection.Connect("lab", profile, profile == "command" ? ["echo", "hi"] : [])
        };
        var start = connection.Build("lab.tail.net", "my key");
        Assert.Equal(executable, start.FileName);
        Assert.Equal(new[] { "-i", "my key", "-o", "CertificateFile=\"my key-cert.pub\"", "-o", "IdentitiesOnly=yes", "-o", "IdentityAgent=none" },
            start.ArgumentList.Take(8));
        if (executable == "scp") Assert.Equal("sa-agentics@lab.tail.net:/files/report", start.ArgumentList[profile == "upload" ? ^1 : ^2]);
        else Assert.Contains("sa-agentics@lab.tail.net", start.ArgumentList);
        if (profile == "command") Assert.Equal(new[] { "-T", "sa-agentics@lab.tail.net", "echo", "hi" }, start.ArgumentList.TakeLast(4));
    }

    [Fact]
    public void Commands_require_explicit_profile_and_copy_requires_one_remote()
    {
        Assert.Throws<ArgumentException>(() => MachineConnection.Connect("lab", "files", ["hostname"]));
        Assert.Throws<ArgumentException>(() => MachineConnection.Copy("one:path", "two:path"));
        Assert.Throws<ArgumentException>(() => MachineConnection.Copy("file", "path"));
        Assert.Equal("lab", MachineConnection.Copy(@"C:\file", "lab:/files").Machine);
    }
}

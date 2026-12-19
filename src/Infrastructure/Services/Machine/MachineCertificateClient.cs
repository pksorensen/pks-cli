using System.ComponentModel;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Utilities;
using Org.BouncyCastle.Security;
using PKS.Infrastructure.Services.Runner;
using Spectre.Console;

namespace PKS.Infrastructure.Services.Machine;

internal sealed class MachineCertificateClient(MachineSigner signer, IAnsiConsole console)
{
    public async Task<int> RunAsync(string machine, string profile, string reason, TimeSpan timeout,
        Func<string, CancellationToken, Task<int>> connect, CancellationToken ct)
    {
        MachineRegistration.ValidateName(machine);
        MachineRegistration.ValidateProfile(profile);
        if (reason.EnumerateRunes().Count() > 200) throw new ArgumentException("--reason must be at most 200 characters.");
        if (timeout <= TimeSpan.Zero) throw new ArgumentException("--timeout must be positive.");
        var directory = Directory.CreateTempSubdirectory("pks-machine-");
        try
        {
            if (OperatingSystem.IsWindows()) Restrict(directory);
            else File.SetUnixFileMode(directory.FullName, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            var key = Path.Combine(directory.FullName, "key");
            await GenerateAsync(key, ct);
            var publicKey = (await File.ReadAllTextAsync(key + ".pub", ct)).Trim();
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(timeout);
            string certificate;
            try
            {
                certificate = await IssueAsync(machine, profile, publicKey, reason, deadline.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new TimeoutException("Timeout: godkendelse ikke modtaget.");
            }
            await File.WriteAllTextAsync(key + "-cert.pub", certificate.TrimEnd() + "\n", ct);
            RestrictFile(key + "-cert.pub");
            return await connect(key, ct);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private async Task<string> IssueAsync(string machine, string profile, string publicKey, string reason, CancellationToken ct)
    {
        var version = typeof(MachineCertificateClient).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0];
        var requester = $"pks-cli/{version} {Environment.UserName}@{Environment.MachineName}";
        requester = requester[..Math.Min(requester.Length, 80)];
        Task<MachineSigner.Reply> Request(string? id) => signer.SignAsync(machine, profile, publicKey, requester, reason, id, ct);
        var reply = await Request(null);
        if (reply.Status == "issued") return reply.Certificate!;
        return await console.Status().Spinner(Spinner.Known.Dots).StartAsync("Venter på godkendelse på telefonen…", async _ =>
        {
            while (reply.Status == "pending")
            {
                await Task.Delay(TimeSpan.FromSeconds(reply.PollAfterSeconds), ct);
                reply = await Request(reply.RequestId);
            }
            return reply.Certificate!;
        });
    }

    private static async Task GenerateAsync(string key, CancellationToken ct)
    {
        var start = new ProcessStartInfo("ssh-keygen") { ArgumentList = { "-q", "-t", "ed25519", "-N", "", "-C", "", "-f", key } };
        try
        {
            if (await ProcessRunner.RunInteractiveAsync(start, ct) != 0) throw new InvalidOperationException("ssh-keygen failed.");
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 2)
        {
            GenerateManaged(key);
        }
        RestrictFile(key);
        RestrictFile(key + ".pub");
    }

    internal static void GenerateManaged(string key)
    {
        var secret = new Ed25519PrivateKeyParameters(new SecureRandom());
        var encoded = OpenSshPrivateKeyUtilities.EncodePrivateKey(secret);
        try
        {
            File.WriteAllText(key, PemEncoding.WriteString("OPENSSH PRIVATE KEY", encoded) + "\n");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(encoded);
        }
        var publicKey = OpenSshPublicKeyUtilities.EncodePublicKey(secret.GeneratePublicKey());
        File.WriteAllText(key + ".pub", $"ssh-ed25519 {Convert.ToBase64String(publicKey)}\n");
    }

    private static void RestrictFile(string path)
    {
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    [SupportedOSPlatform("windows")]
    private static void Restrict(DirectoryInfo directory)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var acl = new DirectorySecurity();
        acl.SetAccessRuleProtection(true, false);
        acl.AddAccessRule(new FileSystemAccessRule(identity.User!, FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        directory.SetAccessControl(acl);
    }
}

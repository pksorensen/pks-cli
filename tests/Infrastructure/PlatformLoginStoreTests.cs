using FluentAssertions;
using PKS.Infrastructure.Services.Agent.Setup;
using PKS.Infrastructure.Services.Security;
using Xunit;

namespace PKS.CLI.Tests.Infrastructure;

/// <summary>One file per platform, under the origin its profiles were fetched from.</summary>
[Trait(TestTraits.Category, TestCategories.Unit)]
[Trait(TestTraits.Category, "Core")]
[Trait(TestTraits.Speed, TestSpeed.Fast)]
public sealed class PlatformLoginStoreTests : IDisposable
{
    private const string P = "https://good.test";
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);

    private readonly string _root = Path.Combine(Path.GetTempPath(), "pks-asp-store-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly PlatformLoginStore _store;

    public PlatformLoginStoreTests() => _store = new PlatformLoginStore(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { /* best effort */ }
    }

    [Fact]
    public void AValue_IsReusedWhileMoreThanAThirdOfItsLifeIsLeft()
    {
        _store.SaveCredential(P, "a", new AspCredential(SecretValue.From("k"), T0.AddMinutes(90)), T0);

        _store.FindCredential(P, "a", T0.AddMinutes(59))!.Value.Should().Be(SecretValue.From("k"));
        _store.FindCredential(P, "a", T0.AddMinutes(60)).Should().BeNull("exactly a third is not more than a third");
        _store.FindCredential(P, "a", T0.AddMinutes(100)).Should().BeNull();
    }

    [Fact]
    public void AValueWithoutAnExpiry_IsNotKept()
    {
        _store.SaveCredential(P, "a", new AspCredential(SecretValue.From("k"), T0.AddHours(9)), T0);
        _store.SaveCredential(P, "a", new AspCredential(SecretValue.From("k2"), null), T0);

        _store.FindCredential(P, "a", T0).Should().BeNull();
        File.ReadAllText(Directory.GetFiles(_root, "*.json").Single()).Should().NotContain("k2");
    }

    [Fact]
    public void AValueThePersonGave_IsKeptUntilTheyRemoveIt()
    {
        _store.SaveSupplied(P, "a", SecretValue.From("mine"), T0);

        _store.FindSupplied(P, "a").Should().Be(SecretValue.From("mine"));
        _store.FindCredential(P, "a", T0).Should().BeNull("it was not fetched, and a fetched one is what is asked for here");
        _store.DeleteCredential(P, "a");
        _store.FindSupplied(P, "a").HasValue.Should().BeFalse();
    }

    /// <summary>Stands in for DPAPI, which only Windows has.</summary>
    private sealed class Reversing(byte user) : ISecretProtector
    {
        public byte[] Protect(byte[] secret) => [user, .. secret.Reverse()];

        public byte[] Unprotect(byte[] stored)
            => stored[0] == user ? stored[1..].Reverse().ToArray() : throw new System.Security.Cryptography.CryptographicException("another user");
    }

    [Fact]
    public void WithAProtector_NoSecretIsReadableInTheFile_AndOnlyTheSameUserGetsThemBack()
    {
        var store = new PlatformLoginStore(_root, new Reversing(1));
        store.SaveLogin(P, new PlatformLogin("https://i.test", "c", SecretValue.From("access-1"), SecretValue.From("refresh-1"), T0));
        store.SaveCredential(P, "a", new AspCredential(SecretValue.From("fetched-1"), T0.AddHours(9)), T0);
        store.SaveSupplied(P, "b", SecretValue.From("supplied-1"), T0);

        File.ReadAllText(Directory.GetFiles(_root, "*.json").Single()).Should()
            .NotContain("access-1").And.NotContain("refresh-1").And.NotContain("fetched-1").And.NotContain("supplied-1");
        store.LoadLogin(P)!.RefreshToken.Should().Be(SecretValue.From("refresh-1"));
        store.FindCredential(P, "a", T0)!.Value.Should().Be(SecretValue.From("fetched-1"));
        store.FindSupplied(P, "b").Should().Be(SecretValue.From("supplied-1"));

        foreach (var other in new[] { new PlatformLoginStore(_root, new Reversing(2)), _store })
        {
            other.LoadLogin(P).Should().BeNull("then there is a new sign-in, not an error");
            other.FindCredential(P, "a", T0).Should().BeNull();
            other.FindSupplied(P, "b").HasValue.Should().BeFalse();
        }
    }

    [Fact]
    public void WithAProtector_AFileFromBeforeThereWasOne_IsStillRead()
    {
        _store.SaveLogin(P, new PlatformLogin("https://i.test", "c", SecretValue.From("access-1"), default, T0));

        new PlatformLoginStore(_root, new Reversing(1)).LoadLogin(P)!.AccessToken.Should().Be(SecretValue.From("access-1"));
    }

    [Fact]
    public void AnotherOriginOrProfile_GetsNothing()
    {
        _store.SaveCredential(P, "a", new AspCredential(SecretValue.From("k"), T0.AddHours(9)), T0);

        _store.FindCredential("https://evil.test", "a", T0).Should().BeNull();
        _store.FindCredential(P, "b", T0).Should().BeNull();
    }

    [Fact]
    public void AFileThatSaysItIsForAnotherOrigin_IsNotUsed()
    {
        _store.SaveLogin(P, new PlatformLogin("https://i.test", "c", SecretValue.From("t"), default, T0));
        var mine = Directory.GetFiles(_root, "*.json").Single();
        _store.SaveLogin("https://evil.test", new PlatformLogin("https://i.test", "c", SecretValue.From("x"), default, T0));
        var theirs = Directory.GetFiles(_root, "*.json").Single(f => f != mine);

        File.Copy(mine, theirs, overwrite: true);

        _store.LoadLogin("https://evil.test").Should().BeNull();
    }

    [Fact]
    public void TheFiles_CanBeReadByTheOwnerOnly()
    {
        if (OperatingSystem.IsWindows()) return;

        _store.SaveLogin(P, new PlatformLogin("https://i.test", "c", SecretValue.From("t"), default, T0));

        foreach (var file in Directory.GetFiles(_root))
            File.GetUnixFileMode(file).Should().Be(UnixFileMode.UserRead | UnixFileMode.UserWrite, file);
        File.GetUnixFileMode(_root).Should().Be(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    [Fact]
    public void SavingALogin_KeepsTheCredentials_AndForgettingTakesBoth()
    {
        _store.SaveCredential(P, "a", new AspCredential(SecretValue.From("k"), T0.AddHours(9)), T0);
        _store.SaveLogin(P, new PlatformLogin("https://i.test", "c", SecretValue.From("t"), SecretValue.From("r"), T0));

        _store.FindCredential(P, "a", T0).Should().NotBeNull();
        _store.LoadLogin(P)!.RefreshToken.Should().Be(SecretValue.From("r"));

        _store.Forget(P);
        _store.LoadLogin(P).Should().BeNull();
        _store.FindCredential(P, "a", T0).Should().BeNull();
    }
}

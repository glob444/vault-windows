using System.Security.Cryptography;
using Vault.Core;

namespace Vault.Core.Tests;

/// <summary>
/// These tests use the real Credential Manager of the current user, under a random target name
/// that each test deletes again. They never read or write the entry named "local.vault".
/// </summary>
public sealed class PlatformCredentialStoreTests
{
    private sealed class TestTarget : IDisposable
    {
        public string Name { get; } = "vault-platform-test-" + Guid.NewGuid().ToString("N");

        public void Dispose()
        {
            try { _ = CredentialStore.Delete(Name); }
            catch (PlatformException) { /* Cleaning up must not hide the test's own failure. */ }
        }
    }

    [Fact]
    public void MissingCredentialIsNullNotAnError()
    {
        using var target = new TestTarget();
        Assert.Null(CredentialStore.Read(target.Name));
        Assert.False(CredentialStore.Delete(target.Name));
    }

    [Fact]
    public void WriteReadDeleteRoundTripsEveryByteAndTheLabels()
    {
        using var target = new TestTarget();
        var secret = new byte[32];
        for (var i = 0; i < secret.Length; i++) secret[i] = (byte)(i * 37 + 200); // includes 0x00 and bytes above 0x7F
        secret[5] = 0;
        var before = DateTimeOffset.UtcNow.AddMinutes(-1);

        CredentialStore.Write(target.Name, secret, userName: "master-key", comment: "Vault master key (test)");
        using (var read = CredentialStore.Read(target.Name))
        {
            Assert.NotNull(read);
            Assert.Equal(secret, read.Secret);
            Assert.Equal("master-key", read.UserName);
            Assert.Equal("Vault master key (test)", read.Comment);
            Assert.InRange(read.LastWritten, before, DateTimeOffset.UtcNow.AddMinutes(1));
            Assert.Equal("StoredCredential(redacted)", read.ToString());
        }
        // Reading again gives a fresh copy: erasing the first one did not touch the stored secret.
        using (var again = CredentialStore.Read(target.Name)) Assert.Equal(secret, again!.Secret);
        // Target names are not case-sensitive in Credential Manager.
        using (var upper = CredentialStore.Read(target.Name.ToUpperInvariant())) Assert.Equal(secret, upper!.Secret);

        Assert.True(CredentialStore.Delete(target.Name));
        Assert.Null(CredentialStore.Read(target.Name));
        Assert.False(CredentialStore.Delete(target.Name));
    }

    [Fact]
    public void DisposeErasesTheSecretTheCallerHolds()
    {
        using var target = new TestTarget();
        CredentialStore.Write(target.Name, [1, 2, 3, 4]);
        var read = CredentialStore.Read(target.Name)!;
        var bytes = read.Secret;
        Assert.Equal([1, 2, 3, 4], bytes);
        read.Dispose();
        Assert.Equal(new byte[4], bytes);
        Assert.Null(read.UserName);
        Assert.Null(read.Comment);
    }

    [Fact]
    public void AnExistingCredentialIsNeverReplacedUnlessAsked()
    {
        using var target = new TestTarget();
        CredentialStore.Write(target.Name, [1, 1, 1], userName: "first");
        var refused = Assert.Throws<PlatformException>(() => CredentialStore.Write(target.Name, [2, 2, 2], userName: "second"));
        Assert.True(refused.IsAlreadyExists);
        Assert.Equal("CredWrite", refused.Operation);
        using (var kept = CredentialStore.Read(target.Name))
        {
            Assert.Equal([1, 1, 1], kept!.Secret);
            Assert.Equal("first", kept.UserName);
        }
        CredentialStore.Write(target.Name, [3, 3, 3, 3], userName: "third", overwrite: true);
        using (var replaced = CredentialStore.Read(target.Name))
        {
            Assert.Equal([3, 3, 3, 3], replaced!.Secret);
            Assert.Equal("third", replaced.UserName);
        }
    }

    [Fact]
    public async Task OnlyOneOfManyConcurrentCreatorsWins()
    {
        using var target = new TestTarget();
        using var start = new ManualResetEventSlim();
        var attempts = Enumerable.Range(0, 12).Select(i => Task.Run(() =>
        {
            start.Wait();
            try
            {
                CredentialStore.Write(target.Name, [(byte)(i + 1), 9, 9]);
                return i + 1;
            }
            catch (PlatformException error) when (error.IsAlreadyExists)
            {
                return 0;
            }
        })).ToArray();
        start.Set();
        var results = await Task.WhenAll(attempts).WaitAsync(PlatformTestSupport.Limit);
        var winner = Assert.Single(results, value => value != 0);
        using var stored = CredentialStore.Read(target.Name);
        Assert.Equal([(byte)winner, 9, 9], stored!.Secret);
    }

    [Fact]
    public void SecretSizeLimitsAndBadNamesAreRejectedBeforeAnythingIsStored()
    {
        using var target = new TestTarget();
        Assert.Throws<ArgumentException>(() => CredentialStore.Write(target.Name, []));
        Assert.Throws<ArgumentException>(() => CredentialStore.Write(target.Name, new byte[CredentialStore.MaximumSecretLength + 1]));
        Assert.Throws<ArgumentException>(() => CredentialStore.Write("", [1]));
        Assert.Throws<ArgumentException>(() => CredentialStore.Write("bad\0name", [1]));
        Assert.Throws<ArgumentException>(() => CredentialStore.Write(target.Name, [1], userName: new string('u', 513)));
        Assert.Throws<ArgumentException>(() => CredentialStore.Write(target.Name, [1], comment: new string('c', 256)));
        Assert.Throws<ArgumentException>(() => CredentialStore.Write(new string('t', 32767), [1]));
        Assert.Throws<ArgumentException>(() => CredentialStore.Read(""));
        Assert.Throws<ArgumentException>(() => CredentialStore.Delete("bad\0name"));
        Assert.Null(CredentialStore.Read(target.Name));

        var largest = RandomNumberGenerator.GetBytes(CredentialStore.MaximumSecretLength);
        CredentialStore.Write(target.Name, largest, userName: new string('u', 512), comment: new string('c', 255));
        using var read = CredentialStore.Read(target.Name);
        Assert.Equal(largest, read!.Secret);
        Assert.Equal(512, read.UserName!.Length);
        Assert.Equal(255, read.Comment!.Length);
    }
}

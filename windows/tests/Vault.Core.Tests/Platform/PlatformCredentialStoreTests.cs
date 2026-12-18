using System.Security.Cryptography;
using Vault.Core;

namespace Vault.Core.Tests;

/// <summary>
/// The first tests use the real Credential Manager of the current user, under a random target name
/// that each test deletes again (and proves deleted: <see cref="PlatformTestSupport.RemoveCredential"/>).
/// They never read or write the entry named "local.vault", and each writes a handful of entries at most.
/// <para>The tests from <see cref="AnExistingCredentialIsBelievedAtOnceAndAnAbsenceOnlyAfterTheWholeWindow"/>
/// on run the same code against <see cref="UnreliableStore"/>, a store that gives the wrong answers measured
/// from Windows while several processes use Credential Manager at once (Platform README, "What Credential Manager
/// really guarantees"). That experiment needs thousands of operations by several processes on the user's real
/// store and once left it full of entries; it is deliberately not part of this suite.</para>
/// </summary>
public sealed class PlatformCredentialStoreTests
{
    private sealed class TestTarget : IDisposable
    {
        public string Name { get; } = "vault-platform-test-" + Guid.NewGuid().ToString("N");

        public void Dispose() => PlatformTestSupport.RemoveCredential(Name);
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

    [Fact]
    public void FindTargetsListsTheGenericCredentialsWithAPrefix()
    {
        using var first = new TestTarget();
        using var second = new TestTarget();
        Assert.Empty(CredentialStore.FindTargets(first.Name));
        CredentialStore.Write(first.Name, [1]);
        CredentialStore.Write(second.Name, [2]);
        Assert.Equal([first.Name], CredentialStore.FindTargets(first.Name));
        Assert.Equal([first.Name], CredentialStore.FindTargets(first.Name[..^4].ToUpperInvariant() + first.Name[^4..]));
        Assert.Equal([second.Name], CredentialStore.FindTargets(second.Name));
        Assert.True(CredentialStore.Delete(first.Name));
        Assert.Empty(CredentialStore.FindTargets(first.Name));
        Assert.Throws<ArgumentException>(() => CredentialStore.FindTargets(""));
        Assert.Throws<ArgumentException>(() => CredentialStore.FindTargets("vault-*"));
    }

    // ---- the same code against a store that answers as Windows was measured to answer under contention ----

    /// <summary>
    /// A credential store in memory with the measured faults of the real one, each switched on by a counter:
    /// a credential that exists is "not found" for some looks, a delete answers "not found" and leaves the
    /// credential, a deleted credential comes back. It also counts the calls and records the pauses the code
    /// under test asks for (nothing really waits).
    /// </summary>
    private sealed class UnreliableStore : ICredentialBackend
    {
        public const string Target = "the-key";
        private readonly Dictionary<string, byte[]> entries = new(StringComparer.OrdinalIgnoreCase);
        private byte[]? deleted;

        /// <summary>So many of the next reads and deletes do not see a credential that exists.</summary>
        public int HiddenLooks { get; set; }
        /// <summary>After every write the credential is invisible to so many reads.</summary>
        public int HiddenLooksAfterWrite { get; set; }
        /// <summary>So many times a deleted credential is back at the next look.</summary>
        public int Returns { get; set; }
        /// <summary>Another program, outside the lock, stores this right after every write.</summary>
        public byte[]? ForeignWriter { get; set; }
        /// <summary>The error every read answers with, instead of looking.</summary>
        public int ReadError { get; set; }

        public int Reads { get; private set; }
        public int Writes { get; private set; }
        public int DeleteCalls { get; private set; }
        public int Deletions { get; private set; }
        public List<int> Pauses { get; } = [];

        public CredentialOperations Operations => new(this, pause => Pauses.Add((int)pause.TotalMilliseconds));

        public byte[]? Stored => entries.GetValueOrDefault(Target);

        public void Put(byte[] secret) => entries[Target] = secret;

        private bool Look(string target)
        {
            if (deleted is not null && Returns > 0)
            {
                Returns--;
                entries[target] = deleted;
            }
            if (!entries.ContainsKey(target)) return false;
            if (HiddenLooks > 0)
            {
                HiddenLooks--;
                return false;
            }
            return true;
        }

        public int Read(string target, out StoredCredential? credential)
        {
            Reads++;
            credential = null;
            if (ReadError != 0) return ReadError;
            if (!Look(target)) return PlatformNative.ErrorNotFound;
            credential = new StoredCredential([.. entries[target]], null, null, DateTimeOffset.UnixEpoch);
            return 0;
        }

        public int Write(string target, ReadOnlySpan<byte> secret, string? userName, string? comment)
        {
            Writes++;
            entries[target] = ForeignWriter ?? secret.ToArray();
            HiddenLooks = HiddenLooksAfterWrite;
            return 0;
        }

        public int Delete(string target)
        {
            DeleteCalls++;
            if (!Look(target)) return PlatformNative.ErrorNotFound;
            deleted = entries[target];
            _ = entries.Remove(target);
            Deletions++;
            return 0;
        }
    }

    private static readonly int[] Window = [.. CredentialOperations.ConfirmationPauses];

    [Fact]
    public void AnExistingCredentialIsBelievedAtOnceAndAnAbsenceOnlyAfterTheWholeWindow()
    {
        // The window is longer than the longest gap measured (about 100 ms) and far below a second.
        Assert.Equal(250, Window.Sum());
        Assert.Equal(TimeSpan.FromMilliseconds(250), CredentialOperations.ConfirmationWindow);

        var store = new UnreliableStore();
        store.Put([7, 7]);
        using (var found = store.Operations.Read(UnreliableStore.Target))
        {
            Assert.Equal([7, 7], found!.Secret);
        }
        Assert.Equal(1, store.Reads); // the normal read of an existing key: one call, no pause
        Assert.Empty(store.Pauses);

        var empty = new UnreliableStore();
        Assert.Null(empty.Operations.Read(UnreliableStore.Target));
        Assert.Equal(Window.Length + 1, empty.Reads);
        Assert.Equal(Window, empty.Pauses);
    }

    [Fact]
    public void ACredentialThatWindowsHidesForAMomentIsStillRead()
    {
        for (var hidden = 1; hidden <= Window.Length; hidden++)
        {
            var store = new UnreliableStore { HiddenLooks = hidden };
            store.Put([1, 2, 3]);
            using var found = store.Operations.Read(UnreliableStore.Target);
            Assert.NotNull(found);
            Assert.Equal([1, 2, 3], found.Secret);
            Assert.Equal(Window[..hidden], store.Pauses);
        }
    }

    [Fact]
    public void OtherErrorsOfAReadAreReportedAtOnce()
    {
        var store = new UnreliableStore { ReadError = 5 };
        store.Put([1]);
        var error = Assert.Throws<PlatformException>(() => store.Operations.Read(UnreliableStore.Target));
        Assert.True(error.IsAccessDenied);
        Assert.Equal("CredRead", error.Operation);
        Assert.Equal(1, store.Reads);
        Assert.Empty(store.Pauses);
    }

    /// <summary>The case that would destroy a vault: the master key exists, Windows says "not found", a new key is written over it.</summary>
    [Fact]
    public void CreateOnlyWriteNeverReplacesACredentialThatWindowsHidesForAMoment()
    {
        for (var hidden = 0; hidden <= Window.Length; hidden++)
        {
            var store = new UnreliableStore { HiddenLooks = hidden };
            store.Put([1, 1, 1]);
            var refused = Assert.Throws<PlatformException>(() => store.Operations.Write(UnreliableStore.Target, [2, 2, 2], null, null, overwrite: false));
            Assert.True(refused.IsAlreadyExists);
            Assert.Equal(0, store.Writes);
            Assert.Equal([1, 1, 1], store.Stored);
        }
        // Absent at every look: created, after the whole window and not before.
        var empty = new UnreliableStore();
        empty.Operations.Write(UnreliableStore.Target, [2, 2, 2], null, null, overwrite: false);
        Assert.Equal([2, 2, 2], empty.Stored);
        Assert.Equal(1, empty.Writes);
        Assert.Equal(Window, empty.Pauses);
        // An overwrite does not look first.
        var replaced = new UnreliableStore();
        replaced.Put([1]);
        replaced.Operations.Write(UnreliableStore.Target, [3], null, null, overwrite: true);
        Assert.Equal([3], replaced.Stored);
        Assert.Empty(replaced.Pauses);
    }

    [Fact]
    public void WriteReturnsOnlyWhenTheCredentialCanBeReadBack()
    {
        // Invisible for three looks after the write (measured: up to about 100 ms): Write waits, and the caller's
        // next single look finds it.
        var store = new UnreliableStore { HiddenLooksAfterWrite = 3 };
        store.Operations.Write(UnreliableStore.Target, [4, 4], null, null, overwrite: true);
        Assert.Equal(CredentialOperations.VisibilityPauses.Take(3), store.Pauses);
        Assert.Equal(0, store.Read(UnreliableStore.Target, out var visible));
        visible!.Dispose();

        // Never readable: the write is reported as failed, after a second at most.
        var blind = new UnreliableStore { HiddenLooksAfterWrite = int.MaxValue };
        var timedOut = Assert.Throws<PlatformException>(() => blind.Operations.Write(UnreliableStore.Target, [4, 4], null, null, overwrite: true));
        Assert.Equal(PlatformNative.ErrorTimeout, timedOut.NativeErrorCode);
        Assert.Equal(CredentialOperations.VisibilityPauses, blind.Pauses);
        Assert.Equal(1000, blind.Pauses.Sum());

        // Another program stored its own secret under the name at the same moment: the caller must not believe
        // that its secret is the stored one. Create-only: "already exists", so that the caller reads what is there.
        var raced = new UnreliableStore { ForeignWriter = [9, 9] };
        Assert.True(Assert.Throws<PlatformException>(() => raced.Operations.Write(UnreliableStore.Target, [4, 4], null, null, overwrite: false)).IsAlreadyExists);
        Assert.Equal([9, 9], raced.Stored);
        var racedOverwrite = new UnreliableStore { ForeignWriter = [9, 9] };
        Assert.Equal(PlatformNative.ErrorRetry,
            Assert.Throws<PlatformException>(() => racedOverwrite.Operations.Write(UnreliableStore.Target, [4, 4], null, null, overwrite: true)).NativeErrorCode);
    }

    [Fact]
    public void DeleteDoesNotBelieveOneNotFoundAndDeletesWhatComesBack()
    {
        // "Not found" for a credential that exists (measured): the next looks delete it.
        for (var hidden = 1; hidden <= Window.Length; hidden++)
        {
            var store = new UnreliableStore { HiddenLooks = hidden };
            store.Put([1]);
            Assert.True(store.Operations.Delete(UnreliableStore.Target));
            Assert.Null(store.Stored);
            Assert.Equal(1, store.Deletions);
            // After the deletion the whole window passes without the credential.
            Assert.Equal([.. Window[..hidden], .. Window], store.Pauses);
        }

        // Deleted, and back a moment later (measured): deleted again, and the window starts anew each time.
        var returning = new UnreliableStore { Returns = 2 };
        returning.Put([1]);
        Assert.True(returning.Operations.Delete(UnreliableStore.Target));
        Assert.Null(returning.Stored);
        Assert.Equal(3, returning.Deletions);
        Assert.Equal([Window[0], Window[0], .. Window], returning.Pauses);

        // It never stays away: an error, not "deleted".
        var stubborn = new UnreliableStore { Returns = int.MaxValue };
        stubborn.Put([1]);
        var error = Assert.Throws<PlatformException>(() => stubborn.Operations.Delete(UnreliableStore.Target));
        Assert.Equal(PlatformNative.ErrorRetry, error.NativeErrorCode);
        Assert.Equal(CredentialOperations.MaximumDeletions + 1, stubborn.Deletions);

        // Nothing there: false, after the whole window.
        var empty = new UnreliableStore();
        Assert.False(empty.Operations.Delete(UnreliableStore.Target));
        Assert.Equal(Window.Length + 1, empty.DeleteCalls);
        Assert.Equal(Window, empty.Pauses);
    }
}

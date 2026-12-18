using Vault.Core;
using static Vault.Core.Tests.StorageTestSupport;

namespace Vault.Core.Tests;

/// <summary>
/// Windows exchanges two folders in three renames. These tests stop a recovery before every one
/// of its renames, as a crash or a power cut would, and then do what the app does on its next
/// start: <see cref="VaultRecovery.RepairInterruptedExchange"/>, then open the vault. At no point
/// may the old data or the new be gone.
/// </summary>
public sealed class ExchangeRecoveryRepairTests
{
    private sealed class PowerCutException : Exception;

    /// <summary>
    /// Does the moves of a recovery one rename at a time, exactly as <see cref="PlatformFiles.Exchange"/>
    /// orders them, and stops everything before the rename with the chosen number: that rename and
    /// every later step fail, so the folders stay as a power cut at that moment leaves them.
    /// </summary>
    private sealed class PowerCut(int beforeRename)
    {
        public int Renames { get; private set; }
        public bool Happened { get; private set; }

        public void Install(VaultRecovery recovery)
        {
            var synchronize = recovery.Synchronize;
            recovery.Move = Move;
            recovery.Synchronize = directory =>
            {
                if (Happened) throw new PowerCutException();
                synchronize(directory);
            };
        }

        private void Move(string source, string destination, bool swap)
        {
            if (!swap)
            {
                Rename(source, destination);
                return;
            }
            var parked = destination + ".exchange-" + Guid.NewGuid().ToString("N");
            Rename(destination, parked);
            Rename(source, destination);
            Rename(parked, source);
        }

        private void Rename(string from, string to)
        {
            if (Happened || Renames + 1 == beforeRename)
            {
                Happened = true;
                throw new PowerCutException();
            }
            PlatformFiles.RenameNoReplace(from, to);
            Renames += 1;
        }
    }

    private static List<string> Parked(RecoveryFixture f) =>
        Directory.Exists(f.Root)
            ? [.. Directory.EnumerateDirectories(f.Root).Where(path => Path.GetFileName(path).StartsWith("Vault.exchange-", StringComparison.Ordinal))]
            : [];

    /// <summary>The login of the first account of every vault document below the root, by folder.</summary>
    private static Dictionary<string, string?> Vaults(RecoveryFixture f) =>
        Directory.EnumerateFiles(f.Root, "vault.bin", SearchOption.AllDirectories)
            .ToDictionary(path => Path.GetDirectoryName(path)!, path => new VaultStore(Path.GetDirectoryName(path)!).Load(f.Key!).Accounts.First?.Login);

    private static bool PendingInboxFileExists(RecoveryFixture f) =>
        Directory.EnumerateFiles(f.Root, "pending.txt", SearchOption.AllDirectories)
            .Any(path => Read(path).AsSpan().SequenceEqual("pending inbox bytes"u8));

    private const string RecoveryName =
        @" Before Recovery \d{4}-\d{2}-\d{2}T\d{2}-\d{2}-\d{2}Z [0-9A-F]{8}-[0-9A-F]{4}-[0-9A-F]{4}-[0-9A-F]{4}-[0-9A-F]{12}$";

    /// <summary>
    /// What the app does on its next start, and what must be true then: the repair settles any half
    /// exchange, the vault opens with the key it always had, the old vault and the inbox still exist
    /// somewhere, and the recovery can simply be repeated.
    /// </summary>
    private static VaultRecovery.RepairResult NextStart(RecoveryFixture f, bool hadStore, bool hadInbox, byte[]? oldBytes)
    {
        var parked = Parked(f);
        var storeMissing = !Directory.Exists(f.Store.Directory);
        var repair = f.Recovery.RepairInterruptedExchange();
        var expected = parked.Count == 0 ? VaultRecovery.RepairOutcome.NotNeeded
            : storeMissing ? VaultRecovery.RepairOutcome.StoreRestored
            : VaultRecovery.RepairOutcome.ExchangeFinished;
        Assert.Equal(expected, repair.Outcome);
        Assert.Equal(expected == VaultRecovery.RepairOutcome.ExchangeFinished ? parked.Count : 0, repair.PreservedDirectories.Count);
        foreach (var preserved in repair.PreservedDirectories)
        {
            Assert.True(Directory.Exists(preserved));
            Assert.Matches("^Vault" + RecoveryName, Path.GetFileName(preserved));
        }
        Assert.Empty(Parked(f));
        Assert.Equal(VaultRecovery.RepairOutcome.NotNeeded, f.Recovery.RepairInterruptedExchange().Outcome);

        var vaults = Vaults(f); // every document below the root still opens with the key
        if (hadStore)
        {
            Assert.NotNull(oldBytes);
            Assert.True(Directory.Exists(f.Store.Directory), "the vault folder is gone");
            Assert.Contains(vaults.Keys, directory => Read(Path.Combine(directory, "vault.bin")).AsSpan().SequenceEqual(oldBytes));
            Assert.Contains("before", vaults.Values);
        }
        if (hadInbox) Assert.True(PendingInboxFileExists(f), "the inbox is gone");
        if (Directory.Exists(f.Store.Directory))
        {
            var opened = new VaultStorage(f.Store).Open(f.Load, f.Create);
            opened.Key.Dispose();
            Assert.Contains(opened.Document.Accounts.First?.Login, new[] { "before", "restored" });
        }
        Assert.Equal(0, f.Creates);
        Assert.Equal(0, f.Deletes);
        return repair;
    }

    private static void RepeatRecovery(RecoveryFixture f, bool hadStore, bool hadInbox, byte[]? oldBytes)
    {
        _ = f.Restore();
        Assert.Equal("restored", f.Store.Load(f.Key!).Accounts.First?.Login);
        Assert.Empty(Parked(f));
        if (hadStore) Assert.Contains(Vaults(f).Keys, directory => Read(Path.Combine(directory, "vault.bin")).AsSpan().SequenceEqual(oldBytes));
        if (hadInbox) Assert.True(PendingInboxFileExists(f));
        Assert.False(Directory.Exists(f.Inbox));
        Assert.Equal(0, f.Creates);
        Assert.Equal(0, f.Deletes);
    }

    private static (RecoveryFixture Fixture, byte[]? OldBytes) Prepared(bool store, bool inbox)
    {
        var f = new RecoveryFixture();
        f.Seed(inbox);
        var oldBytes = Read(f.Store.DocumentURL);
        if (!store)
        {
            Directory.Delete(f.Store.Directory, recursive: true);
            return (f, null);
        }
        return (f, oldBytes);
    }

    /// <summary>
    /// Runs a restore that is cut before rename number <paramref name="cut"/>. With
    /// <paramref name="rollback"/> the step after the installation fails first (as a failed
    /// verification would), so that the cut can fall into the way back as well.
    /// </summary>
    private static (PowerCut Power, Exception? Error) CutRestore(RecoveryFixture f, int cut, bool rollback, bool inbox)
    {
        var recovery = f.Recovery;
        var power = new PowerCut(cut);
        power.Install(recovery);
        if (rollback)
        {
            var synchronize = recovery.Synchronize;
            var calls = 0;
            var failing = inbox ? 2 : 1; // the synchronize that follows the installation
            recovery.Synchronize = directory =>
            {
                calls += 1;
                if (calls == failing && !power.Happened) throw IoError();
                synchronize(directory);
            };
        }
        try
        {
            _ = recovery.Restore(f.Archive(), f.Load, f.Create);
            return (power, null);
        }
        catch (Exception error)
        {
            return (power, error);
        }
    }

    // MARK: A cut before every rename

    [Theory]
    [InlineData(true, true, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, true)]
    [InlineData(true, false, true)]
    [InlineData(false, true, false)]
    [InlineData(false, false, false)]
    [InlineData(false, true, true)]
    [InlineData(false, false, true)]
    public void TestRestoreCutBeforeEveryRenameLosesNothingAndCanBeRepeated(bool store, bool inbox, bool rollback)
    {
        // Renames of a whole run: the inbox aside, the installation (three with a store, one without),
        // and with a rollback the same again backwards.
        var forward = (inbox ? 1 : 0) + (store ? 3 : 1);
        var all = rollback ? forward * 2 : forward;
        for (var cut = 1; cut <= all + 1; cut++)
        {
            var (f, oldBytes) = Prepared(store, inbox);
            using (f)
            {
                var (power, error) = CutRestore(f, cut, rollback, inbox);
                if (cut > all)
                {
                    // The cut was never reached: the run ended by itself.
                    Assert.False(power.Happened);
                    Assert.Equal(all, power.Renames);
                    if (rollback) _ = Assert.IsType<PlatformException>(error);
                    else Assert.Null(error);
                    continue;
                }
                Assert.True(power.Happened);
                Assert.Equal(cut - 1, power.Renames);
                Assert.NotNull(error);
                _ = NextStart(f, store, inbox, oldBytes);
                RepeatRecovery(f, store, inbox, oldBytes);
            }
        }
    }

    [Fact]
    public void TestCutAfterTheVaultWasTakenOutOfTheWayPutsItBack()
    {
        // State (A) of the class remarks: no Vault folder, the old one parked, the restored one staged.
        var (f, oldBytes) = Prepared(store: true, inbox: true);
        using (f)
        {
            var (_, error) = CutRestore(f, cut: 3, rollback: false, inbox: true);
            Assert.Equal(VaultRecoveryError.RecoveryFailed, error);
            Assert.False(Directory.Exists(f.Store.Directory));
            _ = Assert.Single(Parked(f));
            Assert.Equal(VaultStorageError.MissingDocument, Assert.Throws<VaultStorageError>(() => new VaultStorage(f.Store).Open(f.Load, f.Create)));

            var repair = NextStart(f, hadStore: true, hadInbox: true, oldBytes);
            Assert.Equal(VaultRecovery.RepairOutcome.StoreRestored, repair.Outcome);
            Assert.Equal(oldBytes, Read(f.Store.DocumentURL));
            Assert.Equal("before", f.Store.Load(f.Key!).Accounts.First?.Login);
            // The restored copy that never got installed is still there, under its dated name.
            Assert.Contains("restored", Vaults(f).Values);
        }
    }

    [Fact]
    public void TestCutAfterTheRestoredVaultWasInstalledKeepsItAndDatesTheOldOne()
    {
        // State (B): Vault is the restored one, the old one is still parked.
        var (f, oldBytes) = Prepared(store: true, inbox: true);
        using (f)
        {
            var (_, error) = CutRestore(f, cut: 4, rollback: false, inbox: true);
            Assert.Equal(VaultRecoveryError.RecoveryFailed, error);
            var parked = Assert.Single(Parked(f));
            Assert.Equal(oldBytes, Read(Path.Combine(parked, "vault.bin")));

            var repair = NextStart(f, hadStore: true, hadInbox: true, oldBytes);
            Assert.Equal(VaultRecovery.RepairOutcome.ExchangeFinished, repair.Outcome);
            Assert.Equal("restored", f.Store.Load(f.Key!).Accounts.First?.Login);
            Assert.Equal(oldBytes, Read(Path.Combine(Assert.Single(repair.PreservedDirectories), "vault.bin")));
            // The attachment of the archive came along with the document.
            var attachment = f.Store.Load(f.Key!).Accounts[0].Attachments.Single();
            Assert.Equal("proof"u8.ToArray(), f.Store.LoadAttachment(attachment.Id, f.Key!));
        }
    }

    [Fact]
    public void TestCutInTheMiddleOfARollbackIsSettledTheSameWay()
    {
        // The way back is an exchange too. Cut after its first rename: no Vault folder, the restored one parked.
        var (f, oldBytes) = Prepared(store: true, inbox: false);
        using (f)
        {
            var (_, error) = CutRestore(f, cut: 5, rollback: true, inbox: false);
            Assert.Equal(VaultRecoveryError.RecoveryFailed, error);
            Assert.False(Directory.Exists(f.Store.Directory));
            var repair = NextStart(f, hadStore: true, hadInbox: false, oldBytes);
            Assert.Equal(VaultRecovery.RepairOutcome.StoreRestored, repair.Outcome);
            Assert.Equal("restored", f.Store.Load(f.Key!).Accounts.First?.Login);
        }
        // Cut after its second rename: the old vault is back in place, the restored one parked.
        (f, oldBytes) = Prepared(store: true, inbox: false);
        using (f)
        {
            var (_, error) = CutRestore(f, cut: 6, rollback: true, inbox: false);
            Assert.Equal(VaultRecoveryError.RecoveryFailed, error);
            Assert.Equal(oldBytes, Read(f.Store.DocumentURL));
            var repair = NextStart(f, hadStore: true, hadInbox: false, oldBytes);
            Assert.Equal(VaultRecovery.RepairOutcome.ExchangeFinished, repair.Outcome);
            Assert.Equal(oldBytes, Read(f.Store.DocumentURL));
            Assert.Equal("restored", new VaultStore(Assert.Single(repair.PreservedDirectories)).Load(f.Key!).Accounts.First?.Login);
        }
    }

    [Theory]
    [InlineData(3)]
    [InlineData(4)]
    public void TestRestoreAndResetSettleAHalfExchangeThemselves(int cut)
    {
        // The app is told to repair before it opens the vault; the two recovery actions do not rely on it.
        var (f, oldBytes) = Prepared(store: true, inbox: true);
        using (f)
        {
            _ = CutRestore(f, cut, rollback: false, inbox: true);
            _ = Assert.Single(Parked(f));
            RepeatRecovery(f, hadStore: true, hadInbox: true, oldBytes);
        }
        (f, oldBytes) = Prepared(store: true, inbox: true);
        using (f)
        {
            _ = CutRestore(f, cut, rollback: false, inbox: true);
            var result = f.Reset();
            Assert.Empty(Parked(f));
            Assert.True(f.Store.Load(f.Key!).Accounts.IsEmpty);
            Assert.Equal(1, f.Deletes);
            Assert.Equal(1, f.Creates);
            // Whatever stood in the vault's place (the old vault after cut 3, the restored one after cut 4)
            // was moved aside, and the old vault's file is still somewhere below the root.
            Assert.NotEmpty(result.PreservedDirectories);
            Assert.Contains(Directory.EnumerateFiles(f.Root, "vault.bin", SearchOption.AllDirectories), path => Read(path).AsSpan().SequenceEqual(oldBytes));
        }
    }

    // MARK: An exchange that fails while Vault is running

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void TestExchangeThatCannotBeUndoneKeepsEverythingAndReportsRecoveryFailed(int renamesDone)
    {
        var (f, oldBytes) = Prepared(store: true, inbox: true);
        using (f)
        {
            var recovery = f.Recovery;
            var move = recovery.Move;
            recovery.Move = (source, destination, swap) =>
            {
                if (!swap)
                {
                    move(source, destination, swap);
                    return;
                }
                // What PlatformFiles.Exchange reports when a rename fails and the way back fails too.
                var parked = destination + ".exchange-" + Guid.NewGuid().ToString("N");
                PlatformFiles.RenameNoReplace(destination, parked);
                if (renamesDone == 2) PlatformFiles.RenameNoReplace(source, destination);
                throw new ExchangeIncompleteException(parked, IoError());
            };
            Assert.Equal(VaultRecoveryError.RecoveryFailed, Assert.Throws<VaultRecoveryError>(() => recovery.Restore(f.Archive(), f.Load, f.Create)));
            // Nothing was removed or moved back blindly: old and new both exist.
            Assert.Contains("before", Vaults(f).Values);
            Assert.Contains("restored", Vaults(f).Values);
            _ = NextStart(f, hadStore: true, hadInbox: true, oldBytes);
            RepeatRecovery(f, hadStore: true, hadInbox: true, oldBytes);
        }
    }

    [Fact]
    public void TestRealExchangeRefusedByAnOpenFileIsUndoneAndReportedUnchanged()
    {
        var (f, oldBytes) = Prepared(store: true, inbox: true);
        using (f)
        {
            var recovery = f.Recovery;
            recovery.RetryMilliseconds = 60;
            var move = recovery.Move;
            var attempts = 0;
            recovery.Move = (source, destination, swap) =>
            {
                if (!swap)
                {
                    move(source, destination, swap);
                    return;
                }
                attempts += 1;
                // A file open inside the staged folder: Windows renames the vault out of the way, then
                // refuses to rename the staged folder, and the exchange puts the vault back.
                using var open = new FileStream(Path.Combine(source, "vault.bin"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                move(source, destination, swap);
            };
            var error = Assert.Throws<PlatformException>(() => recovery.Restore(f.Archive(), f.Load, f.Create));
            Assert.True(error.IsAccessDenied || error.IsSharingViolation);
            Assert.Equal(1, attempts);
            Assert.Equal(["Accounts", "Vault"], Names(f.Root));
            Assert.Equal(oldBytes, Read(f.Store.DocumentURL));
            Assert.True(File.Exists(Path.Combine(f.Inbox, "pending.txt")));
            RepeatRecovery(f, hadStore: true, hadInbox: true, oldBytes);
        }
    }

    // MARK: The repair itself

    private static string ParkedPath(RecoveryFixture f, string hex = "0123456789abcdef0123456789ABCDEF") => Path.Combine(f.Root, "Vault.exchange-" + hex);

    [Fact]
    public void TestRepairIsNotNeededWithoutAParkedFolder()
    {
        using var f = new RecoveryFixture();
        // Nothing exists at all, not even the folder above the store.
        Assert.Equal(VaultRecovery.RepairOutcome.NotNeeded, f.Recovery.RepairInterruptedExchange().Outcome);
        Assert.False(Directory.Exists(f.Root));
        f.Seed();
        var before = Tree(f);
        var result = f.Recovery.RepairInterruptedExchange();
        Assert.Equal(VaultRecovery.RepairOutcome.NotNeeded, result.Outcome);
        Assert.Empty(result.PreservedDirectories);
        Assert.Equal(before, Tree(f));
        // The store's folder missing and nothing parked: nothing to repair (a first start, or a reset that stopped).
        Directory.Delete(f.Store.Directory, recursive: true);
        Assert.Equal(VaultRecovery.RepairOutcome.NotNeeded, f.Recovery.RepairInterruptedExchange().Outcome);
        Assert.False(Directory.Exists(f.Store.Directory));
    }

    private static List<string> Tree(RecoveryFixture f) => ExchangeTestSupport.Tree(f.Root);

    [Fact]
    public void TestRepairLeavesLookAlikesAlone()
    {
        using var f = new RecoveryFixture();
        f.Seed();
        Directory.Delete(f.Store.Directory, recursive: true);
        foreach (var name in new[]
        {
            "Vault.exchange-", "Vault.exchange-0123456789abcdef0123456789abcde", "Vault.exchange-0123456789abcdef0123456789abcdef0",
            "Vault.exchange-0123456789abcdef0123456789abcdeg", "Vault.exchange-0123456789abcdef0123456789abcde-",
            "Vault2.exchange-0123456789abcdef0123456789abcdef", "Other.exchange-0123456789abcdef0123456789abcdef",
            "Vault Before Recovery 2026-01-01T00-00-00Z 00000000-0000-0000-0000-000000000000", "Vault.exchange",
            "Accounts.exchange-0123456789abcdef0123456789abcdef",
        })
        {
            _ = Directory.CreateDirectory(Path.Combine(f.Root, name));
        }
        // A file with the parked name is not a parked folder.
        Write(ParkedPath(f), "a file"u8);
        var before = Tree(f);
        Assert.Equal(VaultRecovery.RepairOutcome.NotNeeded, f.Recovery.RepairInterruptedExchange().Outcome);
        Assert.Equal(before, Tree(f));
        Assert.False(Directory.Exists(f.Store.Directory));
    }

    [Fact]
    public void TestRepairRecognisesTheParkedNameInAnyCaseAndWithATrailingSeparator()
    {
        using var f = new RecoveryFixture();
        f.Seed(inbox: false);
        var bytes = Read(f.Store.DocumentURL);
        Directory.Move(f.Store.Directory, Path.Combine(f.Root, "VAULT.EXCHANGE-0123456789ABCDEFabcdef0123456789"));
        var recovery = new VaultRecovery(new VaultStore(f.Store.Directory + Path.DirectorySeparatorChar), f.Inbox);
        Assert.Equal(VaultRecovery.RepairOutcome.StoreRestored, recovery.RepairInterruptedExchange().Outcome);
        Assert.Equal(["Vault"], Names(f.Root));
        Assert.Equal(bytes, Read(f.Store.DocumentURL));
    }

    [Fact]
    public void TestRepairWithSeveralParkedFolders()
    {
        // With the store in place each of them is an old vault waiting for its dated name.
        using (var f = new RecoveryFixture())
        {
            f.Seed(inbox: false);
            _ = Directory.CreateDirectory(Path.Combine(ParkedPath(f, new string('a', 32)), "attachments"));
            Write(Path.Combine(ParkedPath(f, new string('a', 32)), "vault.bin"), "first"u8);
            _ = Directory.CreateDirectory(ParkedPath(f, new string('b', 32)));
            Write(Path.Combine(ParkedPath(f, new string('b', 32)), "vault.bin"), "second"u8);
            var result = f.Recovery.RepairInterruptedExchange();
            Assert.Equal(VaultRecovery.RepairOutcome.ExchangeFinished, result.Outcome);
            Assert.Equal(2, result.PreservedDirectories.Count);
            Assert.Equal(new[] { "first", "second" }, result.PreservedDirectories.Select(directory => ExchangeTestSupport.Text(Path.Combine(directory, "vault.bin"))));
            Assert.All(result.PreservedDirectories, directory => Assert.Matches("^Vault" + RecoveryName, Path.GetFileName(directory)));
            Assert.All(result.PreservedDirectories, directory => Assert.DoesNotContain(':', Path.GetFileName(directory)));
            Assert.Equal(3, Names(f.Root).Count);
            Assert.Equal("before", f.Store.Load(f.Key!).Accounts.First?.Login);
        }
        // Without the store it cannot be told which one is the vault: nothing is touched, the user is told to keep everything.
        using (var f = new RecoveryFixture())
        {
            f.Seed(inbox: false);
            Directory.Move(f.Store.Directory, ParkedPath(f, new string('a', 32)));
            _ = Directory.CreateDirectory(ParkedPath(f, new string('b', 32)));
            var before = Tree(f);
            Assert.Equal(VaultRecoveryError.RecoveryFailed, Assert.Throws<VaultRecoveryError>(() => f.Recovery.RepairInterruptedExchange()));
            Assert.Equal(before, Tree(f));
            // Restore and reset refuse as well, before they change anything or touch a key.
            Assert.Equal(VaultRecoveryError.RecoveryFailed, Assert.Throws<VaultRecoveryError>(() => f.Restore()));
            Assert.Equal(VaultRecoveryError.RecoveryFailed, Assert.Throws<VaultRecoveryError>(() => f.Reset()));
            Assert.Equal(before, Tree(f));
            Assert.Equal(0, f.Deletes);
            Assert.Equal(0, f.Creates);
        }
    }

    [Fact]
    public void TestFailedRepairChangesNothingItCannotFinishAndCanBeRepeated()
    {
        using var f = new RecoveryFixture();
        f.Seed(inbox: false);
        var bytes = Read(f.Store.DocumentURL);
        Directory.Move(f.Store.Directory, ParkedPath(f));
        // The rename fails.
        var recovery = f.Recovery;
        recovery.Move = (_, _, _) => throw IoError();
        Assert.Equal(VaultRecoveryError.RecoveryFailed, Assert.Throws<VaultRecoveryError>(() => recovery.RepairInterruptedExchange()));
        Assert.Equal(bytes, Read(Path.Combine(ParkedPath(f), "vault.bin")));
        Assert.False(Directory.Exists(f.Store.Directory));
        // The rename works but cannot be made durable: reported, and the next call finds nothing left to do.
        recovery = f.Recovery;
        recovery.Synchronize = _ => throw IoError();
        Assert.Equal(VaultRecoveryError.RecoveryFailed, Assert.Throws<VaultRecoveryError>(() => recovery.RepairInterruptedExchange()));
        Assert.Equal(bytes, Read(f.Store.DocumentURL));
        Assert.Equal(VaultRecovery.RepairOutcome.NotNeeded, f.Recovery.RepairInterruptedExchange().Outcome);
        Assert.Equal(["Vault"], Names(f.Root));
    }

    [Fact]
    public void TestRepairWaitsForAnOpenFileAndFailsCleanlyWhenItStaysOpen()
    {
        using var f = new RecoveryFixture();
        f.Seed(inbox: false);
        var bytes = Read(f.Store.DocumentURL);
        Directory.Move(f.Store.Directory, ParkedPath(f));
        var recovery = f.Recovery;
        recovery.RetryMilliseconds = 60;
        using (new FileStream(Path.Combine(ParkedPath(f), "vault.bin"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            Assert.Equal(VaultRecoveryError.RecoveryFailed, Assert.Throws<VaultRecoveryError>(() => recovery.RepairInterruptedExchange()));
            Assert.Equal(["Vault.exchange-0123456789abcdef0123456789ABCDEF"], Names(f.Root));
        }
        Assert.Equal(VaultRecovery.RepairOutcome.StoreRestored, recovery.RepairInterruptedExchange().Outcome);
        Assert.Equal(bytes, Read(f.Store.DocumentURL));
    }

    // MARK: A failure at every step, without a crash

    /// <summary>Fails the call with the given number among all moves and synchronizes of a recovery; with <paramref name="fromThenOn"/> every later one too.</summary>
    private static (VaultRecovery Recovery, Func<int> Calls) Failing(RecoveryFixture f, int failAt, bool fromThenOn)
    {
        var recovery = f.Recovery;
        var move = recovery.Move;
        var synchronize = recovery.Synchronize;
        var calls = 0;
        bool Fails()
        {
            calls += 1;
            return fromThenOn ? calls >= failAt : calls == failAt;
        }
        recovery.Move = (source, destination, swap) =>
        {
            if (Fails()) throw IoError();
            move(source, destination, swap);
        };
        recovery.Synchronize = directory =>
        {
            if (Fails()) throw IoError();
            synchronize(directory);
        };
        return (recovery, () => calls);
    }

    [Fact]
    public void TestRestoreUndoesItselfAfterASingleFailureAtAnyStep()
    {
        for (var failAt = 1; ; failAt++)
        {
            var (f, oldBytes) = Prepared(store: true, inbox: true);
            using (f)
            {
                var (recovery, calls) = Failing(f, failAt, fromThenOn: false);
                if (failAt > 4)
                {
                    // Inbox aside, synchronize, exchange, synchronize: four steps, and the fifth never comes.
                    _ = recovery.Restore(f.Archive(), f.Load, f.Create);
                    Assert.Equal(4, calls());
                    break;
                }
                _ = Assert.Throws<PlatformException>(() => recovery.Restore(f.Archive(), f.Load, f.Create));
                // Exactly as before: the vault, the inbox, and no folder besides them.
                Assert.Equal(["Accounts", "Vault"], Names(f.Root));
                Assert.Equal(oldBytes, Read(f.Store.DocumentURL));
                Assert.True(PendingInboxFileExists(f));
                Assert.True(File.Exists(Path.Combine(f.Inbox, "pending.txt")));
                Assert.Equal(0, f.Creates);
            }
        }
    }

    [Fact]
    public void TestRestoreThatCannotUndoItselfKeepsOldAndNew()
    {
        for (var failAt = 1; failAt <= 4; failAt++)
        {
            var (f, oldBytes) = Prepared(store: true, inbox: true);
            using (f)
            {
                var (recovery, _) = Failing(f, failAt, fromThenOn: true);
                var error = Assert.ThrowsAny<Exception>(() => recovery.Restore(f.Archive(), f.Load, f.Create));
                // The first step failing leaves nothing to undo; after that the undo fails too.
                if (failAt == 1) _ = Assert.IsType<PlatformException>(error);
                else Assert.Equal(VaultRecoveryError.RecoveryFailed, error);
                _ = NextStart(f, hadStore: true, hadInbox: true, oldBytes);
                // From the exchange on, the restored copy is kept too.
                if (failAt >= 3) Assert.Contains("restored", Vaults(f).Values);
                RepeatRecovery(f, hadStore: true, hadInbox: true, oldBytes);
            }
        }
    }

    [Fact]
    public void TestStagingFailureAtAnyFlushLeavesNoTrace()
    {
        for (var failAt = 1; ; failAt++)
        {
            var (f, oldBytes) = Prepared(store: true, inbox: true);
            using (f)
            {
                var recovery = f.Recovery;
                var flushes = 0;
                recovery.MakeStore = directory =>
                {
                    var store = new VaultStore(directory);
                    store.FileWriter.Synchronize = handle =>
                    {
                        flushes += 1;
                        if (flushes == failAt) throw IoError();
                        AtomicFileWriter.Flush(handle);
                    };
                    return store;
                };
                if (failAt > 60)
                {
                    Assert.Fail("The staged store needs more flushes than this test expects.");
                }
                try
                {
                    _ = recovery.Restore(f.Archive(), f.Load, f.Create);
                }
                catch (Exception error) when (error is PlatformException or VaultStoreError)
                {
                    Assert.Equal(["Accounts", "Vault"], Names(f.Root));
                    Assert.Equal(oldBytes, Read(f.Store.DocumentURL));
                    Assert.True(File.Exists(Path.Combine(f.Inbox, "pending.txt")));
                    continue;
                }
                // No flush was left to fail: the restore went through.
                Assert.True(flushes < failAt);
                Assert.True(flushes >= 3);
                Assert.Equal("restored", f.Store.Load(f.Key!).Accounts.First?.Login);
                break;
            }
        }
    }

    [Fact]
    public void TestResetUndoesItselfAfterASingleFailureAtAnyStepAndNeverTouchesTheKey()
    {
        for (var failAt = 1; ; failAt++)
        {
            var (f, oldBytes) = Prepared(store: true, inbox: true);
            using (f)
            {
                var (recovery, calls) = Failing(f, failAt, fromThenOn: false);
                if (failAt > 4)
                {
                    _ = recovery.Reset(f.Load, f.Create, f.Delete);
                    Assert.Equal(4, calls());
                    Assert.Equal(1, f.Deletes);
                    break;
                }
                _ = Assert.Throws<PlatformException>(() => recovery.Reset(f.Load, f.Create, f.Delete));
                Assert.Equal(["Accounts", "Vault"], Names(f.Root));
                Assert.Equal(oldBytes, Read(f.Store.DocumentURL));
                Assert.Equal("before", f.Store.Load(f.Key!).Accounts.First?.Login);
                Assert.Equal(0, f.Deletes);
                Assert.Equal(0, f.Creates);
            }
        }
    }

    [Fact]
    public void TestResetThatCannotUndoItselfKeepsTheKeyAndTheFiles()
    {
        for (var failAt = 1; failAt <= 4; failAt++)
        {
            var (f, oldBytes) = Prepared(store: true, inbox: true);
            using (f)
            {
                var (recovery, _) = Failing(f, failAt, fromThenOn: true);
                var error = Assert.ThrowsAny<Exception>(() => recovery.Reset(f.Load, f.Create, f.Delete));
                if (failAt == 1) _ = Assert.IsType<PlatformException>(error);
                else Assert.Equal(VaultRecoveryError.RecoveryFailed, error);
                // The key was not deleted (the files that need it are not safely replaced) and none was created.
                Assert.Equal(0, f.Deletes);
                Assert.Equal(0, f.Creates);
                Assert.NotNull(f.Key);
                Assert.Contains("before", Vaults(f).Values);
                Assert.True(PendingInboxFileExists(f));
                Assert.Contains(Vaults(f).Keys, directory => Read(Path.Combine(directory, "vault.bin")).AsSpan().SequenceEqual(oldBytes));
            }
        }
    }

    [Fact]
    public void TestResetWhoseKeyDeletionFailsAndWhoseUndoFailsReportsRecoveryFailed()
    {
        var (f, oldBytes) = Prepared(store: true, inbox: true);
        using (f)
        {
            var recovery = f.Recovery;
            var move = recovery.Move;
            var deleting = false;
            recovery.Move = (source, destination, swap) =>
            {
                if (deleting) throw IoError();
                move(source, destination, swap);
            };
            Assert.Equal(VaultRecoveryError.RecoveryFailed, Assert.Throws<VaultRecoveryError>(() => recovery.Reset(f.Load, f.Create, () =>
            {
                deleting = true;
                throw new OperationCanceledException();
            })));
            Assert.NotNull(f.Key);
            Assert.Equal(0, f.Creates);
            Assert.False(Directory.Exists(f.Store.Directory));
            Assert.Contains("before", Vaults(f).Values);
            Assert.Contains(Vaults(f).Keys, directory => Read(Path.Combine(directory, "vault.bin")).AsSpan().SequenceEqual(oldBytes));
        }
    }

    // MARK: Keys

    private sealed class KeyLog(RecoveryFixture f)
    {
        public List<SymmetricKey> Handed { get; } = [];

        public (SymmetricKey Key, KeyProtection Protection)? Load()
        {
            var loaded = f.Load();
            if (loaded is { } material) Handed.Add(material.Key);
            return loaded;
        }

        public (SymmetricKey Key, KeyProtection Protection) Create()
        {
            var created = f.Create();
            Handed.Add(created.Key);
            return created;
        }

        public void AssertAllErased()
        {
            Assert.NotEmpty(Handed);
            Assert.All(Handed, key => Assert.Throws<ObjectDisposedException>(() => key.ToArray()));
        }
    }

    [Fact]
    public void TestEveryKeyHandedToARecoveryIsErasedWhateverHappens()
    {
        // Restore with a key, and with a key that has to be created.
        foreach (var missingKey in new[] { false, true })
        {
            using var f = new RecoveryFixture();
            f.Seed();
            if (missingKey) f.Key = null;
            var log = new KeyLog(f);
            _ = f.Recovery.Restore(f.Archive(), log.Load, log.Create);
            Assert.Equal(missingKey ? 2 : 1, log.Handed.Count);
            log.AssertAllErased();
            Assert.Equal("restored", f.Store.Load(f.Key!).Accounts.First?.Login); // the fixture's own copy is untouched
        }
        // Restore that fails after the key was read.
        using (var f = new RecoveryFixture())
        {
            f.Seed();
            var log = new KeyLog(f);
            var recovery = f.Recovery;
            recovery.Move = (_, _, _) => throw IoError();
            _ = Assert.Throws<PlatformException>(() => recovery.Restore(f.Archive(), log.Load, log.Create));
            log.AssertAllErased();
        }
        // Restore whose new key does not read back.
        using (var f = new RecoveryFixture())
        {
            f.Seed();
            f.Key = null;
            var log = new KeyLog(f);
            var loads = 0;
            Assert.Equal(VaultStorageError.KeyNotSaved, Assert.Throws<VaultStorageError>(() => f.Recovery.Restore(f.Archive(),
                () => ++loads == 1 ? null : (Track(log, SymmetricKey.Generate()), KeyProtection.LoginKeychain), log.Create)));
            Assert.Equal(2, log.Handed.Count);
            log.AssertAllErased();
        }
        // Reset: the key that would not go away, and the keys of a reset that works.
        using (var f = new RecoveryFixture())
        {
            f.Seed();
            var log = new KeyLog(f);
            Assert.Equal(VaultRecoveryError.KeyNotDeleted, Assert.Throws<VaultRecoveryError>(() => f.Recovery.Reset(log.Load, log.Create, () => { })));
            _ = Assert.Single(log.Handed);
            log.AssertAllErased();
            _ = f.Recovery.Reset(log.Load, log.Create, f.Delete);
            log.AssertAllErased();
            Assert.True(f.Store.Load(f.Key!).Accounts.IsEmpty);
        }
    }

    private static SymmetricKey Track(KeyLog log, SymmetricKey key)
    {
        log.Handed.Add(key);
        return key;
    }

    [Fact]
    public void TestRestoreChecksTheKeyBeforeItWritesAnything()
    {
        using var f = new RecoveryFixture();
        f.Seed();
        var before = Tree(f);
        // A key of the wrong size.
        Assert.Equal(VaultStorageError.InvalidKey, Assert.Throws<VaultStorageError>(() =>
            f.Recovery.Restore(f.Archive(), () => (SymmetricKey.Generate(128), KeyProtection.LoginKeychain), f.Create)));
        // A new key that reads back with another protection, or as another key.
        var loads = 0;
        Assert.Equal(VaultStorageError.KeyNotSaved, Assert.Throws<VaultStorageError>(() => f.Recovery.Restore(f.Archive(),
            () => ++loads == 1 ? null : (new SymmetricKey(f.Key!.Span), KeyProtection.UserPresence), f.Create)));
        loads = 0;
        Assert.Equal(VaultStorageError.KeyNotSaved, Assert.Throws<VaultStorageError>(() => f.Recovery.Restore(f.Archive(),
            () => ++loads == 1 ? null : (SymmetricKey.Generate(), KeyProtection.LoginKeychain), f.Create)));
        // Creating the key fails.
        _ = Assert.Throws<PlatformException>(() => f.Recovery.Restore(f.Archive(), () => null, () => throw IoError()));
        Assert.Equal(before, Tree(f));
        Assert.Equal(0, f.Deletes);
    }

    [Fact]
    public void TestRestoreNeverCreatesAKeyWhileOneExistsAndResetCreatesOneOnlyAfterTheOldIsGone()
    {
        using var f = new RecoveryFixture();
        f.Seed();
        var oldBytes = Read(f.Store.DocumentURL);
        _ = f.Recovery.Restore(f.Archive(), f.Load, () => throw new InvalidOperationException("createKey must not be called while a key exists"));
        Assert.Equal(0, f.Creates);
        // (The restore moved the inbox aside; files that arrived since then make a new one.)
        _ = Directory.CreateDirectory(f.Inbox);
        Write(Path.Combine(f.Inbox, "later.txt"), "later"u8);

        var steps = new List<string>();
        var result = f.Recovery.Reset(
            () =>
            {
                steps.Add(f.Key is null ? "load: none" : "load: key");
                return f.Load();
            },
            () =>
            {
                // Only now, with the old key gone and its files out of the way, may a second key exist.
                Assert.Equal(1, f.Deletes);
                Assert.Null(f.Key);
                Assert.False(Directory.Exists(f.Store.Directory));
                steps.Add("create");
                return f.Create();
            },
            () =>
            {
                // The old key goes only after everything that needs it stands in dated folders.
                Assert.False(Directory.Exists(f.Store.Directory));
                Assert.False(Directory.Exists(f.Inbox));
                Assert.Equal(4, Names(f.Root).Count(name => name.Contains(" Before Recovery ", StringComparison.Ordinal)));
                Assert.Equal(4, Names(f.Root).Count);
                steps.Add("delete");
                f.Delete();
            });
        Assert.Equal(["delete", "load: none", "load: none", "create", "load: key"], steps);
        Assert.Equal(2, result.PreservedDirectories.Count);
        Assert.Matches("^Vault" + RecoveryName, Path.GetFileName(result.PreservedDirectories[0]));
        Assert.Matches("^Accounts" + RecoveryName, Path.GetFileName(result.PreservedDirectories[1]));
        Assert.All(Names(f.Root), name => Assert.DoesNotContain(':', name));
        Assert.Equal("later"u8.ToArray(), Read(Path.Combine(result.PreservedDirectories[1], "later.txt")));
        // The vault that the restore had replaced is still there as well.
        Assert.Contains(Directory.EnumerateFiles(f.Root, "vault.bin", SearchOption.AllDirectories), path => Read(path).AsSpan().SequenceEqual(oldBytes));
    }

    // MARK: What stands in the vault's place

    [Fact]
    public void TestAFileOrALinkInPlaceOfAFolderStopsTheRecoveryBeforeAnythingMoves()
    {
        using var f = new RecoveryFixture();
        _ = Directory.CreateDirectory(f.Root);
        Write(f.Store.Directory, "a file where the vault folder belongs"u8);
        _ = Directory.CreateDirectory(f.Inbox);
        var before = Tree(f);
        _ = Assert.ThrowsAny<IOException>(() => f.Restore());
        _ = Assert.ThrowsAny<IOException>(() => f.Reset());
        Assert.Equal(before, Tree(f));
        Assert.Equal(0, f.Deletes);
        // The same for the inbox.
        File.Delete(f.Store.Directory);
        Directory.Delete(f.Inbox);
        Write(f.Inbox, "a file where the inbox belongs"u8);
        f.Seed(inbox: false);
        before = Tree(f);
        _ = Assert.ThrowsAny<IOException>(() => f.Restore());
        _ = Assert.ThrowsAny<IOException>(() => f.Reset());
        Assert.Equal(before, Tree(f));
        Assert.Equal(0, f.Deletes);
        Assert.Equal("before", f.Store.Load(f.Key!).Accounts.First?.Login);
    }
}

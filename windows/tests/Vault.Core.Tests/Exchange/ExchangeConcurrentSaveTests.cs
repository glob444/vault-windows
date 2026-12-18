using System.Collections.Concurrent;
using System.ComponentModel;
using Vault.Core;
using static Vault.Core.Tests.StorageTestSupport;

namespace Vault.Core.Tests;

/// <summary>
/// A recovery while another <see cref="VaultStore"/> instance (another window, another process)
/// saves into the same folder. The app refuses a recovery while it is busy; these tests say what
/// happens to the files if a save slips through all the same: nothing is torn and nothing is lost.
/// </summary>
public sealed class ExchangeConcurrentSaveTests
{
    private static VaultDocument Late(string login = "late") =>
        new() { Accounts = [new Account { DisplayName = "Late", Login = login, Password = "saved while restoring" }] };

    private static FileStream Hold(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

    private static List<string> Parked(RecoveryFixture f) =>
        [.. Directory.EnumerateDirectories(f.Root).Where(path => Path.GetFileName(path).StartsWith("Vault.exchange-", StringComparison.Ordinal))];

    /// <summary>The first login of every vault document below the root. Every one of them must open: none is torn.</summary>
    private static List<string?> Logins(RecoveryFixture f) =>
        [.. Directory.EnumerateFiles(f.Root, "vault.bin", SearchOption.AllDirectories)
            .Select(path => new VaultStore(Path.GetDirectoryName(path)!).Load(f.Key!).Accounts.First?.Login)];

    [Fact]
    public void TestSaveJustBeforeTheExchangeIsKeptWithTheOldVault()
    {
        using var f = new RecoveryFixture();
        f.Seed();
        var before = Read(f.Store.DocumentURL);
        var other = new VaultStore(f.Store.Directory);
        var recovery = f.Recovery;
        var move = recovery.Move;
        recovery.Move = (source, destination, swap) =>
        {
            if (swap) other.Save(Late(), f.Key!); // the restored copy is staged and verified; the old vault is still in place
            move(source, destination, swap);
        };
        var result = recovery.Restore(f.Archive(), f.Load, f.Create);
        Assert.Equal("restored", f.Store.Load(f.Key!).Accounts.First?.Login);
        // What the other instance saved went aside with the vault it was saved into, complete with the backup that save made.
        var previous = new VaultStore(result.PreservedDirectories[0]);
        Assert.Equal("late", previous.Load(f.Key!).Accounts.First?.Login);
        var backup = Assert.Single(Directory.EnumerateFiles(previous.BackupsDirectory));
        Assert.Equal(before, Read(backup));
    }

    [Fact]
    public void TestSaveJustAfterTheExchangeFailsTheVerificationAndTheOldVaultComesBack()
    {
        using var f = new RecoveryFixture();
        f.Seed(inbox: false);
        var before = Read(f.Store.DocumentURL);
        var other = new VaultStore(f.Store.Directory);
        var recovery = f.Recovery;
        var synchronize = recovery.Synchronize;
        var calls = 0;
        recovery.Synchronize = directory =>
        {
            // The first synchronize follows the exchange: the other instance overwrites the restored document.
            if (++calls == 1) other.Save(Late(), f.Key!);
            synchronize(directory);
        };
        Assert.Equal(VaultStoreError.WriteVerificationFailed,
            Assert.Throws<VaultStoreError>(() => recovery.Restore(f.Archive(), f.Load, f.Create)));
        // As on the Mac: the restore is undone, the vault is what it was before the restore began.
        Assert.Equal(before, Read(f.Store.DocumentURL));
        Assert.Equal(["Vault"], Names(f.Root));
    }

    [Fact]
    public void TestSaveInTheMiddleOfTheExchangeLosesNothing()
    {
        // The one moment Windows has and the Mac has not: the vault's folder is out of the way and the
        // restored one not yet in. A save in that moment creates the folder anew.
        using var f = new RecoveryFixture();
        f.Seed();
        var oldBytes = Read(f.Store.DocumentURL);
        var other = new VaultStore(f.Store.Directory);
        var recovery = f.Recovery;
        var move = recovery.Move;
        recovery.Move = (source, destination, swap) =>
        {
            if (!swap)
            {
                move(source, destination, swap);
                return;
            }
            // PlatformFiles.Exchange, step by step, with the save between its first and its second rename.
            var parked = destination + ".exchange-" + Guid.NewGuid().ToString("N");
            PlatformFiles.RenameNoReplace(destination, parked);
            other.Save(Late(), f.Key!);
            _ = Assert.Throws<PlatformException>(() => PlatformFiles.RenameNoReplace(source, destination));
            var undo = Assert.Throws<PlatformException>(() => PlatformFiles.RenameNoReplace(parked, destination));
            throw new ExchangeIncompleteException(parked, undo);
        };
        Assert.Equal(VaultRecoveryError.RecoveryFailed, Assert.Throws<VaultRecoveryError>(() => recovery.Restore(f.Archive(), f.Load, f.Create)));

        // The old vault, the late save and the restored copy all exist, each whole.
        Assert.Equal(new[] { "before", "late", "restored" }, Logins(f).Order(StringComparer.Ordinal));
        // Next start: the repair gives the old vault its dated name; what opens is what was saved last.
        var repair = f.Recovery.RepairInterruptedExchange();
        Assert.Equal(VaultRecovery.RepairOutcome.ExchangeFinished, repair.Outcome);
        Assert.Equal(oldBytes, Read(Path.Combine(Assert.Single(repair.PreservedDirectories), "vault.bin")));
        Assert.Empty(Parked(f));
        var opened = new VaultStorage(f.Store).Open(f.Load, f.Create);
        opened.Key.Dispose();
        Assert.Equal("late", opened.Document.Accounts.First?.Login);
        Assert.Equal(0, f.Creates);
        // And the recovery can be repeated.
        _ = f.Restore();
        Assert.Equal("restored", f.Store.Load(f.Key!).Accounts.First?.Login);
        Assert.Contains("before", Logins(f));
        Assert.Contains("late", Logins(f));
    }

    [Fact]
    public void TestRecoveryWaitsForAFileThatAnotherStoreHasOpen()
    {
        using var f = new RecoveryFixture();
        f.Seed();
        var oldBytes = Read(f.Store.DocumentURL);
        var held = Hold(f.Store.DocumentURL);
        using var exchanging = new ManualResetEventSlim();
        var release = new Thread(() =>
        {
            exchanging.Wait();
            held.Dispose();
        });
        release.Start();
        var recovery = f.Recovery;
        var move = recovery.Move;
        recovery.Move = (source, destination, swap) =>
        {
            if (swap) exchanging.Set();
            // Windows refuses to rename the folder until the file is closed; the move tries again for up to two seconds.
            move(source, destination, swap);
        };
        var result = recovery.Restore(f.Archive(), f.Load, f.Create);
        release.Join();
        Assert.Equal("restored", f.Store.Load(f.Key!).Accounts.First?.Login);
        Assert.Equal(oldBytes, Read(Path.Combine(result.PreservedDirectories[0], "vault.bin")));
        Assert.Empty(Parked(f));
    }

    [Fact]
    public void TestRecoveryGivesUpCleanlyWhileAFileInTheVaultStaysOpen()
    {
        using var f = new RecoveryFixture();
        f.Seed();
        var oldBytes = Read(f.Store.DocumentURL);
        using (Hold(f.Store.DocumentURL))
        {
            var recovery = f.Recovery;
            recovery.RetryMilliseconds = 80;
            var error = Assert.Throws<PlatformException>(() => recovery.Restore(f.Archive(), f.Load, f.Create));
            Assert.True(error.IsAccessDenied || error.IsSharingViolation);
            Assert.Equal(["Accounts", "Vault"], Names(f.Root));
            Assert.True(File.Exists(Path.Combine(f.Inbox, "pending.txt")));

            // A reset fails the same way, before the key is touched.
            recovery = f.Recovery;
            recovery.RetryMilliseconds = 80;
            error = Assert.Throws<PlatformException>(() => recovery.Reset(f.Load, f.Create, f.Delete));
            Assert.True(error.IsAccessDenied || error.IsSharingViolation);
            Assert.Equal(0, f.Deletes);
            Assert.Equal(0, f.Creates);
            Assert.Equal(["Accounts", "Vault"], Names(f.Root));
        }
        Assert.Equal(oldBytes, Read(f.Store.DocumentURL));
        _ = f.Restore();
        Assert.Equal("restored", f.Store.Load(f.Key!).Accounts.First?.Login);
    }

    [Fact]
    public void TestRecoveryGivesUpCleanlyWhileAFileInTheInboxStaysOpen()
    {
        using var f = new RecoveryFixture();
        f.Seed();
        var oldBytes = Read(f.Store.DocumentURL);
        using (Hold(Path.Combine(f.Inbox, "pending.txt")))
        {
            var recovery = f.Recovery;
            recovery.RetryMilliseconds = 80;
            _ = Assert.Throws<PlatformException>(() => recovery.Restore(f.Archive(), f.Load, f.Create));
            Assert.Equal(["Accounts", "Vault"], Names(f.Root));
            Assert.Equal(oldBytes, Read(f.Store.DocumentURL));
            // A reset has moved the vault aside by then, and puts it back.
            recovery = f.Recovery;
            recovery.RetryMilliseconds = 80;
            _ = Assert.Throws<PlatformException>(() => recovery.Reset(f.Load, f.Create, f.Delete));
            Assert.Equal(["Accounts", "Vault"], Names(f.Root));
            Assert.Equal(oldBytes, Read(f.Store.DocumentURL));
            Assert.Equal(0, f.Deletes);
        }
        _ = f.Reset();
        Assert.True(f.Store.Load(f.Key!).Accounts.IsEmpty);
    }

    [Fact]
    public void TestRestoresWhileAnotherStoreKeepsSavingNeverTearOrStrandAVault()
    {
        using var f = new RecoveryFixture();
        f.Seed(inbox: false);
        var saverErrors = new ConcurrentBag<Exception>();
        var saves = 0;
        using var stop = new CancellationTokenSource();
        using var firstSave = new ManualResetEventSlim();
        Exception? unexpected = null;
        var saver = new Thread(() =>
        {
            try
            {
                KeepSaving();
            }
            catch (Exception error)
            {
                unexpected = error;
                firstSave.Set();
            }
        });

        void KeepSaving()
        {
            var other = new VaultStore(f.Store.Directory);
            using var key = new SymmetricKey(f.Key!.Span);
            for (var n = 1; !stop.IsCancellationRequested; n++)
            {
                try
                {
                    other.Save(Late($"saver-{n}"), key);
                    _ = Interlocked.Increment(ref saves);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception or VaultStoreError)
                {
                    // Its folder was exchanged under it: the save fails as a whole, like any failed save.
                    saverErrors.Add(error);
                }
                firstSave.Set();
            }
        }

        saver.Start();
        firstSave.Wait();

        var succeeded = 0;
        var failures = new List<Exception>();
        for (var round = 0; round < 10; round++)
        {
            try
            {
                _ = f.Restore();
                succeeded += 1;
            }
            catch (Exception error) when (error is VaultRecoveryError or VaultStoreError or IOException or UnauthorizedAccessException or Win32Exception)
            {
                // Refused while a file was open, undone after the other store overwrote the restored
                // document, or stopped half way (RecoveryFailed). Anything else fails the test.
                failures.Add(error);
            }
        }
        stop.Cancel();
        saver.Join();
        Assert.Null(unexpected);
        Assert.True(Volatile.Read(ref saves) > 0);
        Assert.Equal(10, succeeded + failures.Count);

        // The next start.
        _ = f.Recovery.RepairInterruptedExchange();
        Assert.Empty(Parked(f));
        Assert.Equal(VaultRecovery.RepairOutcome.NotNeeded, f.Recovery.RepairInterruptedExchange().Outcome);
        Assert.True(Directory.Exists(f.Store.Directory));
        // Every vault document below the root opens: none is torn, whichever folder it ended up in.
        var logins = Logins(f);
        Assert.NotEmpty(logins);
        Assert.All(logins, login => Assert.True(login == "restored" || login == "before" || login!.StartsWith("saver-", StringComparison.Ordinal), login));
        var opened = new VaultStorage(f.Store).Open(f.Load, f.Create);
        opened.Key.Dispose();
        Assert.Equal(0, f.Creates);
        Assert.Equal(0, f.Deletes);
        // With the other store quiet the recovery goes through.
        _ = f.Restore();
        Assert.Equal("restored", f.Store.Load(f.Key!).Accounts.First?.Login);
        Assert.Empty(Parked(f));
    }
}

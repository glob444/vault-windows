using System.Globalization;
using System.Security.AccessControl;
using System.Security.Principal;
using Vault.Core;
using static Vault.Core.Tests.StorageTestSupport;

namespace Vault.Core.Tests;

/// <summary>
/// What the atomic writer has to get right on Windows beyond the Swift tests: files that another
/// program holds open, failures at every step, read-only files, folders that cannot be written,
/// and paths that are long or not ASCII.
/// </summary>
public sealed class StorageAtomicWriteTests
{
    private static readonly byte[] Old = "old encrypted bytes"u8.ToArray();
    private static readonly byte[] New = "new encrypted bytes, and a few more of them"u8.ToArray();

    private static List<string> TemporaryNames(string root) =>
        [.. Names(root).Where(name => name.EndsWith(".tmp", StringComparison.Ordinal) || name.EndsWith(".rollback", StringComparison.Ordinal))];

    // ---- A target that another program holds open ----

    [Fact]
    public void ATargetHeldOpenSharingDeletionIsReplacedAndTheHolderKeepsTheOldFile()
    {
        using var folder = new TempDirectory();
        var target = folder.File("fixture.bin");
        new AtomicFileWriter().Write(Old, target);
        using (var holder = new FileStream(target, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            var retries = 0;
            var writer = new AtomicFileWriter { Retried = _ => retries += 1 };
            writer.Write(New, target);
            Assert.Equal(New, Read(target));
            Assert.Equal(0, retries);
            // The holder still has the file it opened, complete.
            var seen = new byte[Old.Length + 8];
            Assert.Equal(Old.Length, holder.ReadAtLeast(seen, seen.Length, throwOnEndOfStream: false));
            Assert.Equal(Old, seen[..Old.Length]);
            // Nothing is left behind, although the old file is still open.
            Assert.Equal(new[] { "fixture.bin" }, Names(folder.Path));
        }
        Assert.Equal(New, Read(target));
    }

    [Theory]
    [InlineData(FileShare.Read)]
    [InlineData(FileShare.ReadWrite)]
    public void ATargetHeldOpenWithoutSharingDeletionFailsCleanlyAndKeepsTheOldBytes(FileShare share)
    {
        using var folder = new TempDirectory();
        var target = folder.File("fixture.bin");
        new AtomicFileWriter().Write(Old, target);
        var retries = new List<PlatformException>();
        using (var holder = new FileStream(target, FileMode.Open, FileAccess.Read, share))
        {
            var writer = new AtomicFileWriter { RetryMilliseconds = 120, Retried = retries.Add };
            var error = Assert.Throws<PlatformException>(() => writer.Write(New, target));
            Assert.True(error.IsAccessDenied || error.IsSharingViolation, error.NativeErrorCode.ToString(CultureInfo.InvariantCulture));
            // It was tried again before it was reported, and only for that kind of error.
            Assert.NotEmpty(retries);
            Assert.All(retries, retried => Assert.True(retried.IsAccessDenied || retried.IsSharingViolation));
            // The target is the old file, whole, and the holder was not disturbed.
            Assert.Equal(Old, Read(target));
            var seen = new byte[Old.Length];
            holder.ReadExactly(seen);
            Assert.Equal(Old, seen);
            // The staged file is gone. The recovery link is a second name of the held file, which
            // Windows will not remove while the holder is there; it is the only thing that may be left.
            Assert.DoesNotContain(Names(folder.Path), name => name.EndsWith(".tmp", StringComparison.Ordinal));
            Assert.InRange(TemporaryNames(folder.Path).Count, 0, 1);
            foreach (var left in TemporaryNames(folder.Path)) Assert.Equal(Old, Read(Path.Combine(folder.Path, left)));
        }
        // Once the holder has let go, the same save works and the leftover goes with it.
        new AtomicFileWriter().Write(New, target);
        Assert.Equal(New, Read(target));
        Assert.Equal(new[] { "fixture.bin" }, Names(folder.Path));
    }

    [Fact]
    public void ATargetOpenedExclusivelyFailsCleanly()
    {
        using var folder = new TempDirectory();
        var target = folder.File("fixture.bin");
        new AtomicFileWriter().Write(Old, target);
        using (new FileStream(target, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var writer = new AtomicFileWriter { RetryMilliseconds = 60 };
            var error = Assert.Throws<PlatformException>(() => writer.Write(New, target));
            Assert.True(error.IsAccessDenied || error.IsSharingViolation, error.NativeErrorCode.ToString(CultureInfo.InvariantCulture));
            Assert.DoesNotContain(Names(folder.Path), name => name.EndsWith(".tmp", StringComparison.Ordinal));
        }
        Assert.Equal(Old, Read(target));
        new AtomicFileWriter().Write(New, target);
        Assert.Equal(New, Read(target));
        Assert.Equal(new[] { "fixture.bin" }, Names(folder.Path));
    }

    [Fact]
    public void TheWriterWaitsForAHolderThatLetsGo()
    {
        using var folder = new TempDirectory();
        var target = folder.File("fixture.bin");
        new AtomicFileWriter().Write(Old, target);
        var holder = new FileStream(target, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            var retries = 0;
            // The default allowance (two seconds). The holder lets go when the writer first has to wait.
            var writer = new AtomicFileWriter
            {
                Retried = _ =>
                {
                    retries += 1;
                    holder.Dispose();
                },
            };
            writer.Write(New, target);
            Assert.Equal(1, retries);
            Assert.Equal(New, Read(target));
            Assert.Equal(new[] { "fixture.bin" }, Names(folder.Path));
        }
        finally
        {
            holder.Dispose();
        }
    }

    [Fact]
    public void TheWaitIsBoundedAtAboutTwoSeconds()
    {
        using var folder = new TempDirectory();
        var target = folder.File("fixture.bin");
        new AtomicFileWriter().Write(Old, target);
        var retries = 0;
        using (new FileStream(target, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var writer = new AtomicFileWriter { Retried = _ => retries += 1 };
            Assert.Equal(2000, writer.RetryMilliseconds);
            var error = Assert.Throws<PlatformException>(() => writer.Write(New, target));
            Assert.True(error.IsAccessDenied || error.IsSharingViolation);
        }
        // Pauses of 10, 20, 40, 80, 160, six of 250 and a last one of 190 milliseconds: 2000 in all.
        Assert.Equal(12, retries);
        Assert.Equal(Old, Read(target));
    }

    [Fact]
    public void WithNoAllowanceNothingIsRetried()
    {
        using var folder = new TempDirectory();
        var target = folder.File("fixture.bin");
        new AtomicFileWriter().Write(Old, target);
        var retries = 0;
        using (new FileStream(target, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var writer = new AtomicFileWriter { RetryMilliseconds = 0, Retried = _ => retries += 1 };
            _ = Assert.Throws<PlatformException>(() => writer.Write(New, target));
        }
        Assert.Equal(0, retries);
        Assert.Equal(Old, Read(target));
    }

    [Fact]
    public void AStoreWhoseVaultIsHeldOpenReportsAnErrorAndLosesNothing()
    {
        foreach (var share in new[] { FileShare.None, FileShare.Read })
        {
            using var folder = new TempDirectory();
            using var key = SymmetricKey.Generate();
            var store = new VaultStore(folder.File("store"));
            store.Save(Document("first"), key);
            store.Save(Document("second"), key);
            store.FileWriter.RetryMilliseconds = 60;
            using (new FileStream(store.DocumentURL, FileMode.Open, FileAccess.Read, share))
            {
                // Not sharing reading: the backup cannot be taken (IOException). Sharing reading but
                // not deletion: the backup is taken, the replacement is refused (PlatformException).
                var error = Assert.ThrowsAny<Exception>(() => store.Save(Document("third"), key));
                if (share == FileShare.None) _ = Assert.IsAssignableFrom<IOException>(error);
                else Assert.True(Assert.IsType<PlatformException>(error).IsAccessDenied);
            }
            Assert.Equal("second", store.Load(key).Accounts[0].Notes);
            store.Save(Document("fourth"), key);
            Assert.Equal("fourth", store.Load(key).Accounts[0].Notes);
            AssertNoTemporaryFilesAnywhere(store.Directory);
            // Every backup is a whole, valid document.
            var backups = Directory.GetFiles(store.BackupsDirectory);
            Assert.All(backups, backup => Assert.True(VaultStore.BackupDate(Path.GetFileName(backup), "vault-") is not null));
            var notes = backups.Order(StringComparer.Ordinal)
                .Select(backup => VaultJson.Decode<VaultDocument>(VaultStore.Open(Read(backup), key), JsonDateStrategy.Iso8601).Accounts[0].Notes).ToList();
            Assert.Equal(share == FileShare.None ? new[] { "first", "second" } : new[] { "first", "second", "second" }, notes);
        }
    }

    [Fact]
    public void ReadingAVaultDoesNotBlockASave()
    {
        using var folder = new TempDirectory();
        using var key = SymmetricKey.Generate();
        var store = new VaultStore(folder.File("store"));
        store.Save(Document("first"), key);
        // A reader that opens the file the way VaultStore.ReadFile does, and keeps it open.
        using var reader = new FileStream(store.DocumentURL, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var retries = 0;
        store.FileWriter.Retried = _ => retries += 1;
        store.Save(Document("second"), key);
        Assert.Equal(0, retries);
        Assert.Equal("second", store.Load(key).Accounts[0].Notes);
        AssertNoTemporaryFilesAnywhere(store.Directory);
    }

    // ---- A failure at every step ----

    /// <summary>One place in a write where a failure is injected, and what the save then reports.</summary>
    public enum Fault
    {
        AfterDirectoryCreated, AfterStagedFileCreated, AfterDirectoryOpened, AfterBytesWritten, AfterRecoveryLinkCreated, AfterRenamed,
        FirstFlush, SecondFlush, ThirdFlush,
        FirstReadFails, SecondReadFails, FirstReadIsWrong, SecondReadIsWrong,
    }

    public static TheoryData<Fault> Faults()
    {
        var data = new TheoryData<Fault>();
        foreach (var fault in Enum.GetValues<Fault>()) data.Add(fault);
        return data;
    }

    private static bool IsVerification(Fault fault) => fault is Fault.FirstReadIsWrong or Fault.SecondReadIsWrong;

    /// <summary>
    /// Makes the writer fail at <paramref name="fault"/> in its <paramref name="targetWrite"/>-th
    /// write from now on (1 is the next one). Returns a function that says whether it happened.
    /// </summary>
    private static Func<bool> Arm(AtomicFileWriter writer, Fault fault, int targetWrite)
    {
        int write = 0, flushes = 0, reads = 0;
        var fired = false;
        bool Hit(bool condition)
        {
            if (!condition || write != targetWrite || fired) return false;
            fired = true;
            return true;
        }
        writer.AfterStep = step =>
        {
            if (step == AtomicFileWriterStep.DirectoryCreated)
            {
                write += 1;
                flushes = 0;
                reads = 0;
            }
            var wanted = fault switch
            {
                Fault.AfterDirectoryCreated => AtomicFileWriterStep.DirectoryCreated,
                Fault.AfterStagedFileCreated => AtomicFileWriterStep.StagedFileCreated,
                Fault.AfterDirectoryOpened => AtomicFileWriterStep.DirectoryOpened,
                Fault.AfterBytesWritten => AtomicFileWriterStep.BytesWritten,
                Fault.AfterRecoveryLinkCreated => AtomicFileWriterStep.RecoveryLinkCreated,
                Fault.AfterRenamed => AtomicFileWriterStep.Renamed,
                _ => (AtomicFileWriterStep?)null,
            };
            if (Hit(step == wanted)) throw IoError();
        };
        writer.Synchronize = handle =>
        {
            flushes += 1;
            if (Hit((fault == Fault.FirstFlush && flushes == 1) || (fault == Fault.SecondFlush && flushes == 2) || (fault == Fault.ThirdFlush && flushes == 3))) throw IoError();
            AtomicFileWriter.Flush(handle);
        };
        writer.Read = path =>
        {
            reads += 1;
            if (Hit((fault == Fault.FirstReadFails && reads == 1) || (fault == Fault.SecondReadFails && reads == 2))) throw IoError();
            if (Hit((fault == Fault.FirstReadIsWrong && reads == 1) || (fault == Fault.SecondReadIsWrong && reads == 2))) return [];
            return PlatformFiles.ReadAllBytesUncached(path);
        };
        return () => fired;
    }

    private static void Disarm(AtomicFileWriter writer)
    {
        writer.AfterStep = null;
        writer.Synchronize = AtomicFileWriter.Flush;
        writer.Read = PlatformFiles.ReadAllBytesUncached;
    }

    private static void AssertFailedAs(Fault fault, Action save)
    {
        if (IsVerification(fault))
        {
            Assert.Equal(VaultStoreError.WriteVerificationFailed, Assert.Throws<VaultStoreError>(save));
        }
        else
        {
            Assert.Equal(ErrorIoDevice, Assert.Throws<PlatformException>(save).NativeErrorCode);
        }
    }

    [Theory]
    [MemberData(nameof(Faults))]
    public void AFailedReplacementKeepsThePreviousFileAndLeavesNothingBehind(Fault fault)
    {
        using var folder = new TempDirectory();
        var target = folder.File("fixture.bin");
        new AtomicFileWriter().Write(Old, target);
        var writer = new AtomicFileWriter();
        var fired = Arm(writer, fault, targetWrite: 1);
        AssertFailedAs(fault, () => writer.Write(New, target));
        Assert.True(fired());
        Assert.Equal(Old, Read(target));
        Assert.Equal(new[] { "fixture.bin" }, Names(folder.Path));
        Assert.True(IsPrivate(target));

        Disarm(writer);
        writer.Write(New, target);
        Assert.Equal(New, Read(target));
        Assert.Equal(new[] { "fixture.bin" }, Names(folder.Path));
    }

    [Theory]
    [MemberData(nameof(Faults))]
    public void AFailedFirstWriteLeavesNoFileAndNothingBehind(Fault fault)
    {
        using var folder = new TempDirectory();
        var directory = folder.File("new folder");
        var target = Path.Combine(directory, "fixture.bin");
        var writer = new AtomicFileWriter();
        var fired = Arm(writer, fault, targetWrite: 1);
        AssertFailedAs(fault, () => writer.Write(New, target));
        Assert.True(fired());
        // The folder was made before anything could fail, as in Swift; it is empty.
        Assert.Empty(Names(directory));

        Disarm(writer);
        writer.Write(New, target);
        Assert.Equal(New, Read(target));
        Assert.Equal(new[] { "fixture.bin" }, Names(directory));
    }

    public static TheoryData<Fault, int> FaultsInEitherWrite()
    {
        var data = new TheoryData<Fault, int>();
        foreach (var fault in Enum.GetValues<Fault>())
        {
            data.Add(fault, 1); // while the backup is written
            data.Add(fault, 2); // while the document is written
        }
        return data;
    }

    private static List<string> BackupNotes(VaultStore store, SymmetricKey key) =>
        [.. Directory.GetFiles(store.BackupsDirectory).Order(StringComparer.Ordinal)
            .Select(backup => VaultJson.Decode<VaultDocument>(VaultStore.Open(Read(backup), key), JsonDateStrategy.Iso8601).Accounts[0].Notes)];

    [Theory]
    [MemberData(nameof(FaultsInEitherWrite))]
    public void AnInterruptedSaveLeavesThePreviousVaultReadableAndTheNextSaveLeavesNoTemporaryFiles(Fault fault, int targetWrite)
    {
        using var folder = new TempDirectory();
        using var key = SymmetricKey.Generate();
        var store = new VaultStore(folder.File("store"));
        store.Save(Document("first"), key);
        store.Save(Document("second"), key);
        var before = Read(store.DocumentURL);

        var fired = Arm(store.FileWriter, fault, targetWrite);
        AssertFailedAs(fault, () => store.Save(Document("third"), key));
        Assert.True(fired());
        // The vault is the previous one, byte for byte, and opens.
        Assert.Equal(before, Read(store.DocumentURL));
        Assert.Equal("second", store.Load(key).Accounts[0].Notes);
        AssertNoTemporaryFilesAnywhere(store.Directory);
        Assert.Equal(new[] { "backups", "vault.bin" }, Names(store.Directory));
        // Every backup is whole. When the document write failed, the backup taken just before it stays.
        Assert.Equal(targetWrite == 1 ? new[] { "first" } : new[] { "first", "second" }, BackupNotes(store, key));

        Disarm(store.FileWriter);
        store.Save(Document("fourth"), key);
        Assert.Equal("fourth", store.Load(key).Accounts[0].Notes);
        AssertNoTemporaryFilesAnywhere(store.Directory);
        Assert.Equal(new[] { "backups", "vault.bin" }, Names(store.Directory));
        Assert.Equal(targetWrite == 1 ? new[] { "first", "second" } : new[] { "first", "second", "second" }, BackupNotes(store, key));
    }

    [Theory]
    [MemberData(nameof(Faults))]
    public void AnInterruptedFirstSaveCreatesNoVault(Fault fault)
    {
        using var folder = new TempDirectory();
        using var key = SymmetricKey.Generate();
        var store = new VaultStore(folder.File("store"));
        var fired = Arm(store.FileWriter, fault, targetWrite: 1);
        AssertFailedAs(fault, () => store.Save(Document("first"), key));
        Assert.True(fired());
        Assert.False(store.Exists);
        Assert.Empty(Names(store.Directory));

        Disarm(store.FileWriter);
        store.Save(Document("first"), key);
        Assert.Equal("first", store.Load(key).Accounts[0].Notes);
        Assert.Equal(new[] { "vault.bin" }, Names(store.Directory));
    }

    [Theory]
    [MemberData(nameof(Faults))]
    public void AnInterruptedHistoryAttachmentOrCustomerSaveKeepsWhatWasThere(Fault fault)
    {
        using var folder = new TempDirectory();
        using var key = SymmetricKey.Generate();
        var store = new VaultStore(folder.File("store"));
        var id = Guid.NewGuid();
        var entry = new HistoryEntry { AccountID = Guid.NewGuid(), Kind = HistoryKind.Created, Summary = "Created" };
        store.SaveHistory(new HistoryDocument { Entries = [entry] }, key);
        store.SaveAttachment([1, 2, 3], id, key);
        store.SaveCustomerFile([4, 5, 6], id, key);
        store.SaveCustomers(new CustomerLedger { Customers = [new Customer { Name = "kept" }] }, key);

        void Fails(Action save)
        {
            var fired = Arm(store.FileWriter, fault, targetWrite: 1);
            AssertFailedAs(fault, save);
            Assert.True(fired());
            Disarm(store.FileWriter);
        }
        Fails(() => store.SaveHistory(new HistoryDocument(), key));
        Fails(() => store.SaveAttachment([9], id, key));
        Fails(() => store.SaveCustomerFile([9], id, key));
        Fails(() => store.SaveCustomers(new CustomerLedger(), key, forceBackup: true));

        Assert.Equal(entry.Id, Assert.Single(store.LoadHistory(key).Entries).Id);
        Assert.Equal(new byte[] { 1, 2, 3 }, store.LoadAttachment(id, key));
        Assert.Equal(new byte[] { 4, 5, 6 }, store.LoadCustomerFile(id, key));
        Assert.Equal("kept", Assert.Single(store.LoadCustomers(key).Customers).Name);
        AssertNoTemporaryFilesAnywhere(store.Directory);
    }

    [Fact]
    public void WhatACrashLeavesBehindNeitherBlocksTheVaultNorIsTouched()
    {
        // A process that dies in the middle of a save cannot clean up, here or on the Mac: its
        // staged file and its recovery link stay. This is the state just before the rename.
        using var folder = new TempDirectory();
        using var key = SymmetricKey.Generate();
        var store = new VaultStore(folder.File("store"));
        store.Save(Document("first"), key);
        var staged = Path.Combine(store.Directory, ".vault.bin.11111111-2222-4333-8444-555555555555.tmp");
        var recovery = Path.Combine(store.Directory, ".vault.bin.11111111-2222-4333-8444-555555555555.rollback");
        Write(staged, "half a file"u8);
        PlatformFiles.CreateHardLink(store.DocumentURL, recovery);
        var first = Read(store.DocumentURL);

        Assert.Equal("first", store.Load(key).Accounts[0].Notes);
        store.Save(Document("second"), key);
        Assert.Equal("second", store.Load(key).Accounts[0].Notes);
        // The leftovers are as they were: the recovery link still is the vault of that moment.
        Assert.Equal("half a file"u8.ToArray(), Read(staged));
        Assert.Equal(first, Read(recovery));
        // And startup does not take such a folder for an empty one.
        File.Delete(store.DocumentURL);
        Assert.Equal(VaultStorageError.MissingDocument, Assert.Throws<VaultStorageError>(() =>
            new VaultStorage(store).Open(() => null, () => (SymmetricKey.Generate(), KeyProtection.LoginKeychain))));
    }

    // ---- Read-only files ----

    [Fact]
    public void AReadOnlyTargetIsReplacedAsOnTheMac()
    {
        // On the Mac the folder's permissions decide whether a file may be replaced, not the file's.
        using var folder = new TempDirectory();
        var target = folder.File("fixture.bin");
        new AtomicFileWriter().Write(Old, target);
        File.SetAttributes(target, File.GetAttributes(target) | FileAttributes.ReadOnly);
        try
        {
            new AtomicFileWriter().Write(New, target);
            Assert.Equal(New, Read(target));
            Assert.Equal((FileAttributes)0, File.GetAttributes(target) & FileAttributes.ReadOnly);
            Assert.Equal(new[] { "fixture.bin" }, Names(folder.Path));
        }
        finally
        {
            ClearReadOnly(folder.Path);
        }
    }

    [Theory]
    [MemberData(nameof(Faults))]
    public void AReadOnlyTargetSurvivesAFailedSaveUnchanged(Fault fault)
    {
        using var folder = new TempDirectory();
        var target = folder.File("fixture.bin");
        new AtomicFileWriter().Write(Old, target);
        File.SetAttributes(target, File.GetAttributes(target) | FileAttributes.ReadOnly);
        try
        {
            var writer = new AtomicFileWriter();
            var fired = Arm(writer, fault, targetWrite: 1);
            AssertFailedAs(fault, () => writer.Write(New, target));
            Assert.True(fired());
            Assert.Equal(Old, Read(target));
            Assert.Equal(FileAttributes.ReadOnly, File.GetAttributes(target) & FileAttributes.ReadOnly);
            Assert.Equal(new[] { "fixture.bin" }, Names(folder.Path));
        }
        finally
        {
            ClearReadOnly(folder.Path);
        }
    }

    [Fact]
    public void AStoreWithReadOnlyFilesSavesAndRemoves()
    {
        using var folder = new TempDirectory();
        using var key = SymmetricKey.Generate();
        var store = new VaultStore(folder.File("store"));
        var id = Guid.NewGuid();
        try
        {
            for (var version = 0; version < 12; version++)
            {
                store.Save(Document(version.ToString(CultureInfo.InvariantCulture)), key);
                store.SaveAttachment([(byte)version], id, key);
                store.SaveCustomerFile([(byte)version], id, key);
                // Everything written so far becomes read-only, backups included.
                foreach (var file in Directory.EnumerateFiles(store.Directory, "*", SearchOption.AllDirectories))
                {
                    File.SetAttributes(file, File.GetAttributes(file) | FileAttributes.ReadOnly);
                }
            }
            Assert.Equal("11", store.Load(key).Accounts[0].Notes);
            Assert.Equal(new byte[] { 11 }, store.LoadAttachment(id, key));
            // Rotation removed the read-only backups that were beyond the newest ten.
            Assert.Equal(Enumerable.Range(1, 10).Select(n => n.ToString(CultureInfo.InvariantCulture)), BackupNotes(store, key));
            store.DeleteAttachment(id);
            store.DeleteCustomerFile(id);
            Assert.Empty(Names(store.AttachmentsDirectory));
            Assert.Empty(Names(store.CustomerFilesDirectory));
            AssertNoTemporaryFilesAnywhere(store.Directory);
        }
        finally
        {
            ClearReadOnly(folder.Path);
        }
    }

    private static void ClearReadOnly(string root)
    {
        foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
        {
            File.SetAttributes(file, File.GetAttributes(file) & ~FileAttributes.ReadOnly);
        }
    }

    // ---- A folder that cannot be written ----

    /// <summary>Forbids the current user to add files or folders to <paramref name="directory"/> until disposed.</summary>
    private sealed class NoNewEntries : IDisposable
    {
        private readonly DirectoryInfo directory;
        private readonly FileSystemAccessRule rule;

        public NoNewEntries(string path)
        {
            directory = new DirectoryInfo(path);
            using var identity = WindowsIdentity.GetCurrent();
            rule = new FileSystemAccessRule(identity.User!, FileSystemRights.CreateFiles | FileSystemRights.CreateDirectories,
                InheritanceFlags.None, PropagationFlags.None, AccessControlType.Deny);
            var security = directory.GetAccessControl();
            security.AddAccessRule(rule);
            directory.SetAccessControl(security);
        }

        public void Dispose()
        {
            var security = directory.GetAccessControl();
            _ = security.RemoveAccessRule(rule);
            directory.SetAccessControl(security);
        }
    }

    /// <summary>
    /// True when the access list set by <see cref="NoNewEntries"/> also stops this process from making
    /// folders in <paramref name="deniedFolder"/>, as it does for every ordinary program. A process
    /// that holds the restore privilege is not asked: Windows lets it create folders anywhere
    /// (files are still refused). An elevated Git Bash or Cygwin shell switches that privilege on
    /// for everything it starts, a test run included; there is then no such thing as a folder in
    /// which folders cannot be made, and the tests leave that one case out.
    /// </summary>
    private static bool FolderCreationIsRefused(string deniedFolder)
    {
        var probe = Path.Combine(deniedFolder, "probe-" + Guid.NewGuid().ToString("N"));
        try
        {
            _ = Directory.CreateDirectory(probe);
        }
        catch (UnauthorizedAccessException)
        {
            return true;
        }
        Directory.Delete(probe);
        return false;
    }

    [Fact]
    public void AFolderThatCannotBeWrittenGivesAccessDeniedAndKeepsTheFile()
    {
        using var folder = new TempDirectory();
        var target = folder.File("fixture.bin");
        new AtomicFileWriter().Write(Old, target);
        using (new NoNewEntries(folder.Path))
        {
            var retries = 0;
            var writer = new AtomicFileWriter { Retried = _ => retries += 1 };
            var error = Assert.Throws<PlatformException>(() => writer.Write(New, target));
            Assert.True(error.IsAccessDenied, error.NativeErrorCode.ToString(CultureInfo.InvariantCulture));
            // Refused when the staged file was to be created: nothing to wait for, nothing to undo.
            Assert.Equal(0, retries);
            Assert.Equal(Old, Read(target));
            Assert.Equal(new[] { "fixture.bin" }, Names(folder.Path));

            // A new file in that folder, and a new folder below it, are refused as well.
            Assert.True(Assert.Throws<PlatformException>(() => writer.Write(New, folder.File("other.bin"))).IsAccessDenied);
            if (FolderCreationIsRefused(folder.Path))
            {
                _ = Assert.Throws<UnauthorizedAccessException>(() => writer.Write(New, Path.Combine(folder.Path, "sub", "other.bin")));
            }
            Assert.Equal(new[] { "fixture.bin" }, Names(folder.Path));
        }
        new AtomicFileWriter().Write(New, target);
        Assert.Equal(New, Read(target));
        Assert.Equal(new[] { "fixture.bin" }, Names(folder.Path));
    }

    [Fact]
    public void AStoreInAFolderThatCannotBeWrittenReportsItAndKeepsTheVault()
    {
        using var folder = new TempDirectory();
        using var key = SymmetricKey.Generate();
        var store = new VaultStore(folder.File("store"));
        store.Save(Document("first"), key);
        using (new NoNewEntries(store.Directory))
        {
            Assert.True(Assert.Throws<PlatformException>(() => store.SaveHistory(new HistoryDocument(), key)).IsAccessDenied);
            Assert.True(Assert.Throws<PlatformException>(() => store.SaveCustomers(new CustomerLedger(), key)).IsAccessDenied);
            Assert.Equal(new[] { "vault.bin" }, Names(store.Directory));
            // The first backup needs the backups folder. Where that cannot be made the save stops
            // there; where it can (see FolderCreationIsRefused) the backup is taken and the
            // document is refused. Access denied either way, and the vault is the one it was.
            var refused = FolderCreationIsRefused(store.Directory);
            var error = Assert.ThrowsAny<Exception>(() => store.Save(Document("second"), key));
            if (refused) _ = Assert.IsType<UnauthorizedAccessException>(error);
            else Assert.True(Assert.IsType<PlatformException>(error).IsAccessDenied);
            Assert.Equal("first", store.Load(key).Accounts[0].Notes);
            Assert.Equal(refused ? new[] { "vault.bin" } : new[] { "backups", "vault.bin" }, Names(store.Directory));
            AssertNoTemporaryFilesAnywhere(store.Directory);
        }
        store.Save(Document("second"), key);
        using (new NoNewEntries(store.Directory))
        {
            // Now the backup can be taken (its folder exists and is writable); the document cannot be replaced.
            Assert.True(Assert.Throws<PlatformException>(() => store.Save(Document("third"), key)).IsAccessDenied);
            Assert.Equal("second", store.Load(key).Accounts[0].Notes);
        }
        store.Save(Document("fourth"), key);
        Assert.Equal("fourth", store.Load(key).Accounts[0].Notes);
        // Every backup is whole; the last two are the two that were taken of "second".
        var notes = BackupNotes(store, key);
        Assert.All(notes, text => Assert.True(text is "first" or "second", text));
        Assert.Equal(new[] { "second", "second" }, notes[^2..]);
        AssertNoTemporaryFilesAnywhere(store.Directory);
    }

    [Fact]
    public void AStoreWhoseFolderCannotBeCreatedReportsIt()
    {
        using var folder = new TempDirectory();
        using var key = SymmetricKey.Generate();
        var store = new VaultStore(folder.File("store"));
        using (new NoNewEntries(folder.Path))
        {
            if (!FolderCreationIsRefused(folder.Path)) return; // see there: this process may make folders anywhere
            _ = Assert.Throws<UnauthorizedAccessException>(() => store.Save(Document("first"), key));
            Assert.False(store.Exists);
            Assert.Empty(Names(folder.Path));

            // Startup makes the key first and the vault second, as in Swift: the key exists, no vault does.
            var creates = 0;
            SymmetricKey? saved = null;
            _ = Assert.Throws<UnauthorizedAccessException>(() => new VaultStorage(store).Open(
                () => saved is null ? null : (new SymmetricKey(saved.Span), KeyProtection.LoginKeychain),
                () =>
                {
                    creates += 1;
                    saved = SymmetricKey.Generate();
                    return (new SymmetricKey(saved.Span), KeyProtection.LoginKeychain);
                }));
            Assert.Equal(1, creates);
            Assert.False(store.Exists);
            saved?.Dispose();
        }
    }

    [Fact]
    public void AStoreBelowSomethingThatIsNotAFolderReportsItAndStartupCreatesNoKey()
    {
        using var folder = new TempDirectory();
        using var key = SymmetricKey.Generate();
        var blocker = folder.File("blocker");
        Write(blocker, "a file where a folder should be"u8);
        foreach (var directory in new[] { blocker, Path.Combine(blocker, "store"), Path.Combine(blocker, "deeper", "store") })
        {
            var store = new VaultStore(directory);
            Assert.False(store.Exists);
            _ = Assert.ThrowsAny<IOException>(() => store.Save(Document("first"), key));
            _ = Assert.ThrowsAny<IOException>(() => store.SaveAttachment([1], Guid.NewGuid(), key));
            _ = Assert.ThrowsAny<IOException>(() => store.Load(key));
            Assert.Equal(new HistoryDocument(), store.LoadHistory(key));
            Assert.Equal(new CustomerLedger(), store.LoadCustomers(key));
            // Startup cannot look into such a place, so it must not conclude "empty" and make a key.
            var creates = 0;
            _ = Assert.ThrowsAny<IOException>(() => new VaultStorage(store).Open(() => null, () =>
            {
                creates += 1;
                return (SymmetricKey.Generate(), KeyProtection.LoginKeychain);
            }));
            Assert.Equal(0, creates);
        }
        Assert.Equal("a file where a folder should be"u8.ToArray(), Read(blocker));
        Assert.Equal(new[] { "blocker" }, Names(folder.Path));
    }

    // ---- Paths ----

    private static string LongFolder(string root) => Path.Combine(root,
        "Vault données ✓ 日本語 😀 Ωmega", new string('a', 100) + " é", new string('b', 100), "ünïcödé " + new string('c', 90));

    [Fact]
    public void PathsWithSpacesOtherScriptsAndMoreThan260CharactersWork()
    {
        using var folder = new TempDirectory();
        using var key = SymmetricKey.Generate();
        var directory = LongFolder(folder.Path);
        Assert.True(directory.Length > 300, directory.Length.ToString(CultureInfo.InvariantCulture));
        var store = new VaultStore(directory);
        Assert.False(store.Exists);
        var id = Guid.NewGuid();
        for (var version = 0; version < 13; version++)
        {
            var text = version.ToString(CultureInfo.InvariantCulture);
            store.Save(Document(text), key);
            store.SaveHistory(new HistoryDocument { Entries = [new HistoryEntry { AccountID = id, Kind = HistoryKind.Changed, Summary = text }] }, key);
            store.SaveCustomers(new CustomerLedger { Customers = [new Customer { Name = text }] }, key, forceBackup: true);
            store.SaveAttachment([(byte)version, 1], id, key);
            store.SaveCustomerFile([(byte)version, 2], id, key);
        }
        Assert.True(store.Exists);
        Assert.True(store.DocumentURL.Length > 260);
        Assert.Equal("12", store.Load(key).Accounts[0].Notes);
        Assert.Equal("12", store.LoadHistory(key).Entries[0].Summary);
        Assert.Equal("12", store.LoadCustomers(key).Customers[0].Name);
        Assert.Equal(new byte[] { 12, 1 }, store.LoadAttachment(id, key));
        Assert.Equal(new byte[] { 12, 2 }, store.LoadCustomerFile(id, key));
        // 10 of the document, 3 of the history, 10 of the customers.
        Assert.Equal(23, Names(store.BackupsDirectory).Count);
        Assert.NotNull(store.LatestCustomersBackup());
        AssertNoTemporaryFilesAnywhere(directory);
        // The files and the folders the writer made are the user's alone, as with 0600 and 0700.
        foreach (var path in new[] { store.DocumentURL, store.HistoryURL, store.CustomersURL, store.Directory, store.BackupsDirectory, store.AttachmentsDirectory, store.CustomerFilesDirectory })
        {
            Assert.True(IsPrivate(path), path);
        }
        foreach (var backup in Directory.GetFiles(store.BackupsDirectory)) Assert.True(IsPrivate(backup), backup);

        // A failed save in such a place is undone like anywhere else.
        var before = Read(store.DocumentURL);
        foreach (var fault in new[] { Fault.ThirdFlush, Fault.SecondReadIsWrong })
        {
            var fired = Arm(store.FileWriter, fault, targetWrite: 2);
            AssertFailedAs(fault, () => store.Save(Document("lost"), key));
            Assert.True(fired());
            Disarm(store.FileWriter);
            Assert.Equal(before, Read(store.DocumentURL));
            AssertNoTemporaryFilesAnywhere(directory);
        }

        store.DeleteAttachment(id);
        store.DeleteCustomerFile(id);
        store.DeleteAttachment(id); // already gone: nothing happens, as in Swift
        _ = Assert.Throws<FileNotFoundException>(() => store.LoadAttachment(id, key));
        _ = Assert.Throws<FileNotFoundException>(() => store.LoadCustomerFile(id, key));

        // Startup reads the same place.
        var opened = new VaultStorage(new VaultStore(directory)).Open(() => (key, KeyProtection.LoginKeychain), () => throw new InvalidOperationException("no key may be created"));
        Assert.Equal("12", opened.Document.Accounts[0].Notes);
        Assert.Equal("12", opened.History.Entries[0].Summary);
    }

    [Fact]
    public void AFolderGivenWithATrailingSeparatorOrForwardSlashesWorks()
    {
        using var folder = new TempDirectory();
        using var key = SymmetricKey.Generate();
        var plain = new VaultStore(folder.File("my vault"));
        var trailing = new VaultStore(folder.File("my vault") + Path.DirectorySeparatorChar);
        var forward = new VaultStore(folder.Path.Replace('\\', '/') + "/my vault");
        trailing.Save(Document("first"), key);
        forward.Save(Document("second"), key);
        plain.Save(Document("third"), key);
        Assert.Equal("third", trailing.Load(key).Accounts[0].Notes);
        Assert.Equal("third", forward.Load(key).Accounts[0].Notes);
        Assert.Equal(new[] { "first", "second" }, BackupNotes(plain, key));
        Assert.Equal(new[] { "backups", "vault.bin" }, Names(plain.Directory));
    }

    [Fact]
    public void TheFoldersTheStoreMakesAreTheUsersAloneAndExistingOnesAreLeftAsTheyAre()
    {
        using var folder = new TempDirectory();
        using var key = SymmetricKey.Generate();
        // The folder exists already, with whatever access list it inherited (Swift does not chmod an existing folder).
        var existing = folder.File("existing");
        _ = Directory.CreateDirectory(existing);
        var inherited = PlatformFiles.IsRestrictedToCurrentUser(existing);
        var store = new VaultStore(existing);
        store.Save(Document("first"), key);
        store.Save(Document("second"), key);
        store.SaveAttachment([1], Guid.NewGuid(), key);
        store.SaveCustomerFile([1], Guid.NewGuid(), key);
        Assert.Equal(inherited, PlatformFiles.IsRestrictedToCurrentUser(existing));
        // What the store made itself is private: files 0600, folders 0700.
        foreach (var path in new[] { store.DocumentURL, store.BackupsDirectory, store.AttachmentsDirectory, store.CustomerFilesDirectory })
        {
            Assert.True(IsPrivate(path), path);
        }
        foreach (var file in Directory.EnumerateFiles(existing, "*", SearchOption.AllDirectories)) Assert.True(IsPrivate(file), file);

        // A store whose folder, and the folder above it, do not exist yet: both are made private.
        var deep = new VaultStore(Path.Combine(folder.Path, "above", "store"));
        deep.Save(Document("first"), key);
        Assert.True(IsPrivate(Path.Combine(folder.Path, "above")));
        Assert.True(IsPrivate(deep.Directory));
        Assert.True(IsPrivate(deep.DocumentURL));
    }

    [Fact]
    public void TheDefaultLocationIsTheVaultFolderInLocalAppData()
    {
        // Only the path is looked at; the folder itself is never touched by a test.
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        Assert.Equal(Path.Combine(local, "Vault"), VaultStore.DefaultLocation().Directory);
        Assert.Equal(Path.Combine(local, "Vault", "vault.bin"), VaultStore.DefaultLocation().DocumentURL);
        Assert.Equal(Path.Combine(local, "Vault", "history.bin"), VaultStore.DefaultLocation().HistoryURL);
        Assert.Equal(Path.Combine(local, "Vault", "customers.bin"), VaultStore.DefaultLocation().CustomersURL);
        Assert.Equal(Path.Combine(local, "Vault", "attachments"), VaultStore.DefaultLocation().AttachmentsDirectory);
        Assert.Equal(Path.Combine(local, "Vault", "backups"), VaultStore.DefaultLocation().BackupsDirectory);
        Assert.Equal(Path.Combine(local, "Vault", "customer-files"), VaultStore.DefaultLocation().CustomerFilesDirectory);
    }

    // ---- The helpers the next ports use ----

    [Fact]
    public void RemoveItemRemovesFilesReadOnlyFilesAndWholeFolders()
    {
        using var folder = new TempDirectory();
        var file = folder.File("plain.bin");
        Write(file, [1]);
        AtomicFileWriter.RemoveItem(file);
        Assert.False(File.Exists(file));

        var locked = folder.File("read only.bin");
        Write(locked, [1]);
        File.SetAttributes(locked, FileAttributes.ReadOnly);
        AtomicFileWriter.RemoveItem(locked);
        Assert.False(File.Exists(locked));

        var tree = folder.File("tree");
        _ = Directory.CreateDirectory(Path.Combine(tree, "inner"));
        Write(Path.Combine(tree, "inner", "a.bin"), [1]);
        Write(Path.Combine(tree, "b.bin"), [1]);
        AtomicFileWriter.RemoveItem(tree);
        Assert.False(Directory.Exists(tree));

        // Missing: an error, as FileManager.removeItem reports one.
        _ = Assert.ThrowsAny<IOException>(() => AtomicFileWriter.RemoveItem(folder.File("missing.bin")));
        Assert.Empty(Names(folder.Path));
    }

    [Fact]
    public void FileExistsAndReadFileBehaveLikeFoundation()
    {
        using var folder = new TempDirectory();
        var file = folder.File("some file.bin");
        Assert.False(VaultStore.FileExists(file));
        Assert.False(VaultStore.FileExists(Path.Combine(folder.Path, "no folder", "file.bin")));
        Write(file, [1, 2, 3]);
        Assert.True(VaultStore.FileExists(file));
        Assert.True(VaultStore.FileExists(folder.Path)); // fileExists(atPath:) is true for a folder too
        Assert.Equal(new byte[] { 1, 2, 3 }, VaultStore.ReadFile(file));
        _ = Assert.Throws<FileNotFoundException>(() => VaultStore.ReadFile(folder.File("missing.bin")));
        _ = Assert.Throws<DirectoryNotFoundException>(() => VaultStore.ReadFile(Path.Combine(folder.Path, "no folder", "file.bin")));

        // Readable while a writer has it open, and while reading it can be replaced and removed.
        using (var writer = PlatformFiles.CreateExclusive(folder.File("open.bin")))
        {
            PlatformFiles.Write(writer, [7, 7]);
            Assert.Equal(new byte[] { 7, 7 }, VaultStore.ReadFile(folder.File("open.bin")));
        }
        var empty = folder.File("empty.bin");
        Write(empty, []);
        Assert.Empty(VaultStore.ReadFile(empty));
        var large = Enumerable.Range(0, 300_000).Select(i => (byte)(i * 31)).ToArray();
        Write(folder.File("large.bin"), large);
        Assert.Equal(large, VaultStore.ReadFile(folder.File("large.bin")));
    }
}

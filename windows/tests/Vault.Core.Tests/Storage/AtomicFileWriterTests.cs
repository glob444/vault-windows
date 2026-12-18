using System.Globalization;
using Vault.Core;
using static Vault.Core.Tests.StorageTestSupport;

namespace Vault.Core.Tests;

// Port of Tests/VaultCoreTests/AtomicFileWriterTests.swift.
public sealed class AtomicFileWriterTests
{
    private sealed class Counter
    {
        // Each writer runs synchronously; the hooks capture this instead of global fault-injection state.
        public int Value;
    }

    private static void WithDirectory(Action<string> body)
    {
        using var folder = new TempDirectory();
        body(folder.Path);
    }

    [Fact]
    public void TestFlushAndReadBackOfStagedAndInstalledBytes()
    {
        WithDirectory(root =>
        {
            var target = Path.Combine(root, "fixture.bin");
            Counter flushes = new(), reads = new();
            var writer = new AtomicFileWriter();
            writer.Synchronize = fd => { flushes.Value += 1; AtomicFileWriter.Flush(fd); };
            writer.Read = url => { reads.Value += 1; return Read(url); };
            var bytes = Enumerable.Repeat((byte)17, 65537).ToArray();
            writer.Write(bytes, target);
            Assert.Equal(bytes, Read(target));
            // Flush staged bytes, recovery entry, and installed directory entry
            Assert.Equal(3, flushes.Value);
            Assert.Equal(2, reads.Value);
            // Swift: posixPermissions == 0o600.
            Assert.True(IsPrivate(target));
            AssertNoTemporaryFiles(root);
        });
    }

    [Fact]
    public void TestFlushFailuresBeforeAndAfterRenameKeepOriginalBytes()
    {
        for (var failAt = 1; failAt <= 3; failAt++)
        {
            WithDirectory(root =>
            {
                var target = Path.Combine(root, "fixture.bin");
                var original = "old encrypted bytes"u8.ToArray();
                new AtomicFileWriter().Write(original, target);
                var flushes = new Counter();
                var writer = new AtomicFileWriter();
                writer.Synchronize = fd =>
                {
                    flushes.Value += 1;
                    if (flushes.Value == failAt) throw IoError();
                    AtomicFileWriter.Flush(fd);
                };
                var error = Assert.Throws<PlatformException>(() => writer.Write("new encrypted bytes"u8, target));
                Assert.Equal(ErrorIoDevice, error.NativeErrorCode);
                Assert.Equal(original, Read(target));
                AssertNoTemporaryFiles(root);
            });
        }
    }

    [Fact]
    public void TestReadbackMismatchBeforeAndAfterRenameKeepsOriginalBytes()
    {
        foreach (var corruptInstalled in new[] { false, true })
        {
            WithDirectory(root =>
            {
                var target = Path.Combine(root, "fixture.bin");
                var original = "old encrypted bytes"u8.ToArray();
                new AtomicFileWriter().Write(original, target);
                var writer = new AtomicFileWriter();
                writer.Read = url =>
                {
                    if ((url == target) == corruptInstalled)
                    {
                        // Corrupt the real file so rollback is tested against
                        // changed on-disk bytes, not just a fabricated response.
                        // Swift writes into the file. Windows lets nobody write a file that the
                        // writer has open, so the name is given other bytes instead.
                        var other = Path.Combine(root, "corrupt.side");
                        Write(other, "broken"u8);
                        PlatformFiles.Rename(other, url);
                    }
                    return Read(url);
                };
                Assert.Equal(VaultStoreError.WriteVerificationFailed,
                    Assert.Throws<VaultStoreError>(() => writer.Write("new encrypted bytes"u8, target)));
                Assert.Equal(original, Read(target));
                AssertNoTemporaryFiles(root);
            });
        }
    }

    [Fact]
    public void TestFailedFirstWriteLeavesNoInstalledFile()
    {
        WithDirectory(root =>
        {
            var target = Path.Combine(root, "fixture.bin");
            var writer = new AtomicFileWriter();
            writer.Read = url =>
            {
                if (url == target) throw IoError();
                return Read(url);
            };
            Assert.Equal(ErrorIoDevice, Assert.Throws<PlatformException>(() => writer.Write("encrypted fixture"u8, target)).NativeErrorCode);
            Assert.False(File.Exists(target));
            AssertNoTemporaryFiles(root);
        });
    }

    [Fact]
    public void TestRenameFailurePreservesDestinationAndCleansStagedFile()
    {
        WithDirectory(root =>
        {
            var target = Path.Combine(root, "directory.bin");
            Directory.CreateDirectory(target);
            Assert.Throws<PlatformException>(() => new AtomicFileWriter().Write("fixture"u8, target));
            Assert.True(Directory.Exists(target));
            AssertNoTemporaryFiles(root);
        });
    }

    [Fact]
    public void TestStoreReadbackFailurePreservesDocumentAndAllPriorBackups()
    {
        WithDirectory(root =>
        {
            var store = new VaultStore(root);
            using var key = SymmetricKey.Generate();
            for (var version = 0; version < 12; version++)
            {
                store.Save(Document(version.ToString(CultureInfo.InvariantCulture)), key);
            }
            var before = Read(store.DocumentURL);
            var backups = Directory.GetFileSystemEntries(store.BackupsDirectory);
            var backupBytes = backups.Select(Read).ToList();
            var target = store.DocumentURL;
            store.FileWriter.Read = url => url == target ? [] : Read(url);
            Assert.Equal(VaultStoreError.WriteVerificationFailed, Assert.Throws<VaultStoreError>(() => store.Save(new VaultDocument(), key)));
            Assert.Equal(before, Read(target));
            Assert.Equal(backupBytes, backups.Select(Read).ToList());
            Assert.Equal("11", store.Load(key).Accounts.First?.Notes);
            AssertNoTemporaryFiles(root);
        });
    }

    [Fact]
    public void TestHistoryAttachmentAndBackupWritesAlsoVerifyBytes()
    {
        WithDirectory(root =>
        {
            using var key = SymmetricKey.Generate();
            var store = new VaultStore(root);
            var history = new HistoryDocument { Entries = [new HistoryEntry { AccountID = Guid.NewGuid(), Kind = HistoryKind.Created, Summary = "Created" }] };
            store.SaveHistory(history, key);
            var priorHistory = Read(store.HistoryURL);
            var id = Guid.NewGuid();
            var attachment = "attachment"u8.ToArray();
            store.SaveAttachment(attachment, id, key);
            store.Save(new VaultDocument(), key);
            var priorDocument = Read(store.DocumentURL);
            // Every staged write fails verification, including a backup made
            // before document or history replacement.
            store.FileWriter.Read = _ => [];
            Assert.Equal(VaultStoreError.WriteVerificationFailed, Assert.Throws<VaultStoreError>(() => store.SaveHistory(new HistoryDocument(), key)));
            Assert.Equal(VaultStoreError.WriteVerificationFailed, Assert.Throws<VaultStoreError>(() => store.SaveAttachment([], id, key)));
            Assert.Equal(VaultStoreError.WriteVerificationFailed, Assert.Throws<VaultStoreError>(() => store.Save(new VaultDocument(), key)));
            Assert.Equal(priorHistory, Read(store.HistoryURL));
            Assert.Equal(priorDocument, Read(store.DocumentURL));
            Assert.Equal(attachment, store.LoadAttachment(id, key));
        });
    }
}

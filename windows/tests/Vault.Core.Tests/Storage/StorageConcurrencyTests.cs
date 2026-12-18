using System.Collections.Concurrent;
using System.Globalization;
using Vault.Core;
using Xunit.Abstractions;
using static Vault.Core.Tests.StorageTestSupport;

namespace Vault.Core.Tests;

/// <summary>
/// Two <see cref="VaultStore"/> objects on one folder. The Swift code has no guard against that,
/// within a process or between processes, and none was added: these tests pin down what happens.
/// A save may be refused (each writer checks that the file it installed is still its own, and
/// puts the previous one back when it is not), but the vault is always one complete file and
/// every backup is a whole document.
/// </summary>
public sealed class StorageConcurrencyTests(ITestOutputHelper output)
{
    private static bool IsCleanSaveError(Exception error) =>
        error is VaultStoreError or PlatformException or IOException or UnauthorizedAccessException;

    [Fact]
    public void TwoStoresSavingTheSameVaultAtOnceLeaveOneCompleteVaultAndWholeBackups()
    {
        using var folder = new TempDirectory();
        using var key = SymmetricKey.Generate();
        var directory = folder.File("store");
        new VaultStore(directory).Save(Document("start"), key);

        const int writers = 2;
        const int rounds = 40;
        var attempted = new ConcurrentDictionary<string, bool>(StringComparer.Ordinal) { ["start"] = true };
        var accepted = new ConcurrentQueue<string>();
        var refused = new ConcurrentQueue<Exception>();
        var unexpected = new ConcurrentQueue<Exception>();
        var seen = new ConcurrentQueue<string>();
        var done = 0;
        using var start = new Barrier(writers + 1);

        var threads = new List<Thread>();
        for (var writer = 0; writer < writers; writer++)
        {
            var name = writer.ToString(CultureInfo.InvariantCulture);
            threads.Add(new Thread(() =>
            {
                try
                {
                    // Each writer has its own store object, as two windows or two processes would.
                    var store = new VaultStore(directory);
                    _ = start.SignalAndWait(TimeSpan.FromSeconds(30));
                    for (var round = 0; round < rounds; round++)
                    {
                        var notes = string.Create(CultureInfo.InvariantCulture, $"{name}-{round}");
                        attempted[notes] = true;
                        try
                        {
                            store.Save(Document(notes), key);
                            accepted.Enqueue(notes);
                        }
                        catch (Exception error) when (IsCleanSaveError(error))
                        {
                            refused.Enqueue(error);
                        }
                    }
                }
                catch (Exception error)
                {
                    unexpected.Enqueue(error);
                }
                finally
                {
                    _ = Interlocked.Increment(ref done);
                }
            }));
        }
        // A reader that opens the vault over and over while it is being replaced: whatever it gets
        // to read must be a whole, authentic document.
        threads.Add(new Thread(() =>
        {
            try
            {
                var store = new VaultStore(directory);
                _ = start.SignalAndWait(TimeSpan.FromSeconds(30));
                while (Volatile.Read(ref done) < writers)
                {
                    byte[] bytes;
                    try { bytes = VaultStore.ReadFile(store.DocumentURL); }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException) { continue; }
                    seen.Enqueue(VaultJson.Decode<VaultDocument>(VaultStore.Open(bytes, key), JsonDateStrategy.Iso8601).Accounts[0].Notes);
                }
            }
            catch (Exception error)
            {
                unexpected.Enqueue(error);
            }
        }));
        foreach (var thread in threads) thread.Start();
        foreach (var thread in threads) Assert.True(thread.Join(TimeSpan.FromMinutes(3)));

        output.WriteLine($"accepted {accepted.Count} of {writers * rounds} saves; refused {refused.Count}: " +
            string.Join(", ", refused.GroupBy(error => error is VaultStoreError store ? store.Kind.ToString() : error.GetType().Name)
                .Select(group => $"{group.Key} x{group.Count()}")));
        Assert.Empty(unexpected);
        Assert.Equal(writers * rounds, accepted.Count + refused.Count);
        Assert.All(seen, notes => Assert.True(attempted.ContainsKey(notes), notes));

        // One complete, valid vault, holding one of the versions somebody tried to save.
        var quiet = new VaultStore(directory);
        var last = quiet.Load(key).Accounts[0].Notes;
        Assert.True(attempted.ContainsKey(last), last);
        // Every backup is a whole document that once was the vault, under a proper backup name.
        void AssertBackupsAreWhole()
        {
            var backups = Directory.GetFiles(quiet.BackupsDirectory);
            Assert.NotEmpty(backups);
            foreach (var backup in backups)
            {
                Assert.True(VaultStore.BackupDate(Path.GetFileName(backup), "vault-") is not null, backup);
                var notes = VaultJson.Decode<VaultDocument>(VaultStore.Open(Read(backup), key), JsonDateStrategy.Iso8601).Accounts[0].Notes;
                Assert.True(attempted.ContainsKey(notes), notes);
            }
        }
        AssertBackupsAreWhole();

        // The next ordinary save works, and leaves the folder tidy: no staged or recovery files,
        // and no more than ten backups.
        quiet.Save(Document("after"), key);
        attempted["after"] = true;
        Assert.Equal("after", quiet.Load(key).Accounts[0].Notes);
        AssertNoTemporaryFilesAnywhere(directory);
        AssertBackupsAreWhole();
        Assert.InRange(Directory.GetFiles(quiet.BackupsDirectory).Length, 1, 10);
        Assert.Equal(new[] { "backups", "vault.bin" }, Names(directory));
    }

    [Fact]
    public void SavingDifferentFilesOfOneVaultAtOnceNeverFails()
    {
        using var folder = new TempDirectory();
        using var key = SymmetricKey.Generate();
        var directory = folder.File("store");
        const int rounds = 30;
        var failures = new ConcurrentQueue<Exception>();
        using var start = new Barrier(4);
        var attachment = Guid.NewGuid();

        Thread Worker(Action<VaultStore, int> save) => new(() =>
        {
            try
            {
                var store = new VaultStore(directory);
                _ = start.SignalAndWait(TimeSpan.FromSeconds(30));
                for (var round = 0; round < rounds; round++) save(store, round);
            }
            catch (Exception error)
            {
                failures.Enqueue(error);
            }
        });
        Thread[] threads =
        [
            Worker((store, round) => store.Save(Document(round.ToString(CultureInfo.InvariantCulture)), key)),
            Worker((store, round) => store.SaveHistory(new HistoryDocument
            {
                Entries = [.. Enumerable.Range(0, round + 1).Select(_ => new HistoryEntry { AccountID = attachment, Kind = HistoryKind.Changed, Summary = "Changed" })],
            }, key)),
            Worker((store, round) => store.SaveCustomers(new CustomerLedger { Customers = [new Customer { Name = round.ToString(CultureInfo.InvariantCulture) }] }, key, forceBackup: true)),
            Worker((store, round) =>
            {
                store.SaveAttachment([(byte)round], attachment, key);
                store.SaveCustomerFile([(byte)round], attachment, key);
                Assert.Equal(new[] { (byte)round }, store.LoadAttachment(attachment, key));
            }),
        ];
        foreach (var thread in threads) thread.Start();
        foreach (var thread in threads) Assert.True(thread.Join(TimeSpan.FromMinutes(3)));
        Assert.Empty(failures);

        var quiet = new VaultStore(directory);
        var final = (rounds - 1).ToString(CultureInfo.InvariantCulture);
        Assert.Equal(final, quiet.Load(key).Accounts[0].Notes);
        Assert.Equal(rounds, quiet.LoadHistory(key).Entries.Count);
        Assert.Equal(final, quiet.LoadCustomers(key).Customers[0].Name);
        Assert.Equal(new[] { (byte)(rounds - 1) }, quiet.LoadAttachment(attachment, key));
        Assert.Equal(new[] { (byte)(rounds - 1) }, quiet.LoadCustomerFile(attachment, key));
        AssertNoTemporaryFilesAnywhere(directory);
        // Each file's own retention held: ten, three and ten backups, all of them whole.
        var names = Names(quiet.BackupsDirectory);
        Assert.Equal(10, names.Count(name => VaultStore.BackupDate(name, "vault-") is not null));
        Assert.Equal(3, names.Count(name => VaultStore.BackupDate(name, "history-") is not null));
        Assert.Equal(10, names.Count(name => VaultStore.BackupDate(name, "customers-") is not null));
        Assert.Equal(23, names.Count);
        foreach (var name in names) _ = VaultStore.Open(Read(Path.Combine(quiet.BackupsDirectory, name)), key);
    }
}

using System.Globalization;
using Vault.Core;
using static Vault.Core.Tests.StorageTestSupport;

namespace Vault.Core.Tests;

/// <summary>
/// Backup file names on Windows: <c>&lt;prefix&gt;yyyy-MM-ddTHH-mm-ss.fffZ.bin</c> (the Mac's ISO 8601
/// name with "-" for ":"). They must be legal, sort in time order, read back exactly, and nothing
/// else may count as a backup.
/// </summary>
public sealed class StorageBackupNameTests
{
    private static DateTimeOffset Utc(int year, int month, int day, int hour, int minute, int second, int millisecond) =>
        new(year, month, day, hour, minute, second, millisecond, TimeSpan.Zero);

    private static readonly DateTimeOffset[] Samples =
    [
        Utc(2026, 12, 17, 9, 30, 15, 123), Utc(2026, 12, 17, 9, 30, 15, 124), Utc(2026, 12, 17, 9, 30, 16, 0),
        Utc(2024, 2, 29, 23, 59, 59, 999), Utc(2025, 1, 1, 0, 0, 0, 0), Utc(1970, 1, 1, 0, 0, 0, 0),
        Utc(1, 1, 1, 0, 0, 0, 0), Utc(999, 12, 31, 23, 59, 59, 999), Utc(9999, 12, 31, 23, 59, 59, 999),
        Utc(2026, 3, 29, 1, 30, 0, 5), Utc(2026, 10, 25, 1, 30, 0, 50), Utc(2026, 1, 9, 8, 7, 6, 500),
    ];

    [Fact]
    public void TheStampIsTheISOTimeWithHyphensForColons()
    {
        Assert.Equal("2026-12-17T09-30-15.123Z", VaultStore.BackupStamp(Utc(2026, 12, 17, 9, 30, 15, 123)));
        Assert.Equal("0001-01-01T00-00-00.000Z", VaultStore.BackupStamp(DateTimeOffset.MinValue));
        Assert.Equal("9999-12-31T23-59-59.999Z", VaultStore.BackupStamp(DateTimeOffset.MaxValue));
        // Always UTC, whatever offset the value carries.
        Assert.Equal("2026-12-17T09-30-15.123Z", VaultStore.BackupStamp(new DateTimeOffset(2026, 12, 17, 14, 0, 15, 123, TimeSpan.FromMinutes(270))));
        // Milliseconds, rounded down.
        Assert.Equal("2026-12-17T09-30-15.123Z", VaultStore.BackupStamp(Utc(2026, 12, 17, 9, 30, 15, 123).AddTicks(9999)));
        Assert.Equal("2026-12-17T09-30-15.124Z", VaultStore.BackupStamp(Utc(2026, 12, 17, 9, 30, 15, 123).AddTicks(10000)));
    }

    [Fact]
    public void TheStampDoesNotDependOnTheCultureOrTheTimeZone()
    {
        var before = CultureInfo.CurrentCulture;
        try
        {
            foreach (var culture in new[] { "ar-SA", "th-TH", "fa-IR", "de-DE", "ja-JP" })
            {
                CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(culture);
                Assert.Equal("2026-12-17T09-30-15.123Z", VaultStore.BackupStamp(Utc(2026, 12, 17, 9, 30, 15, 123)));
                Assert.Equal(Utc(2026, 12, 17, 9, 30, 15, 123), VaultStore.ParseBackupStamp("2026-12-17T09-30-15.123Z"));
            }
        }
        finally
        {
            CultureInfo.CurrentCulture = before;
        }
    }

    [Fact]
    public void NamesAreLegalOnWindows()
    {
        var illegal = Path.GetInvalidFileNameChars();
        foreach (var date in Samples)
        {
            foreach (var prefix in new[] { "vault-", "history-", "customers-" })
            {
                var name = prefix + VaultStore.BackupStamp(date) + ".bin";
                Assert.Equal(-1, name.IndexOfAny(illegal));
                Assert.DoesNotContain(':', name);
                Assert.True(name.All(char.IsAscii));
                Assert.Equal(prefix.Length + 24 + 4, name.Length);
            }
        }
    }

    [Fact]
    public void AStampReadsBackExactly()
    {
        foreach (var date in Samples)
        {
            var stamp = VaultStore.BackupStamp(date);
            var parsed = VaultStore.ParseBackupStamp(stamp);
            Assert.Equal(date, parsed);
            Assert.Equal(TimeSpan.Zero, parsed!.Value.Offset);
            Assert.Equal(stamp, VaultStore.BackupStamp(parsed.Value));
            Assert.Equal(date, VaultStore.BackupDate("vault-" + stamp + ".bin", "vault-"));
        }
        // Every millisecond around a second, a minute, an hour, a day, a month and a year boundary.
        var boundary = Utc(2027, 1, 1, 0, 0, 0, 0);
        for (var offset = -1500; offset <= 1500; offset++)
        {
            var date = boundary.AddMilliseconds(offset);
            Assert.Equal(date, VaultStore.ParseBackupStamp(VaultStore.BackupStamp(date)));
        }
        var random = new Random(20261217);
        for (var i = 0; i < 2000; i++)
        {
            var ticks = random.NextInt64(DateTimeOffset.MinValue.UtcTicks, DateTimeOffset.MaxValue.UtcTicks);
            var date = new DateTimeOffset(ticks - (ticks % TimeSpan.TicksPerMillisecond), TimeSpan.Zero);
            Assert.Equal(date, VaultStore.ParseBackupStamp(VaultStore.BackupStamp(date)));
        }
    }

    [Fact]
    public void NamesSortInTimeOrder()
    {
        var random = new Random(4410);
        var dates = new List<DateTimeOffset>(Samples);
        for (var i = 0; i < 500; i++)
        {
            var ticks = random.NextInt64(DateTimeOffset.MinValue.UtcTicks, DateTimeOffset.MaxValue.UtcTicks);
            dates.Add(new DateTimeOffset(ticks - (ticks % TimeSpan.TicksPerMillisecond), TimeSpan.Zero));
        }
        // Neighbours two milliseconds apart, as rapid saves make them.
        for (var i = 0; i < 200; i++) dates.Add(Utc(2026, 12, 31, 23, 59, 59, 800).AddMilliseconds(2 * i));
        var byName = dates.Select(VaultStore.BackupStamp).Order(StringComparer.Ordinal).ToList();
        var byTime = dates.Order().Select(VaultStore.BackupStamp).ToList();
        Assert.Equal(byTime, byName);
    }

    [Theory]
    [InlineData("")]
    [InlineData("manual")]
    [InlineData("2026-12-17T09:30:15.123Z")] // the Mac's own name: not a Windows file name, and not written here
    [InlineData("2026-12-17T09-30-15Z")] // no milliseconds
    [InlineData("2026-12-17T09-30-15.12Z")]
    [InlineData("2026-12-17T09-30-15.1234Z")]
    [InlineData("2026-12-17t09-30-15.123z")]
    [InlineData("2026-12-17T09-30-15.123z")]
    [InlineData("2026-12-17 09-30-15.123Z")]
    [InlineData("2026-12-17T09-30-15,123Z")]
    [InlineData("2026-12-17T09-30-15.123")]
    [InlineData("2026-12-17T09-30-15.123+0")]
    [InlineData("2026-12-17T09.30.15.123Z")]
    [InlineData("2026/12/17T09-30-15.123Z")]
    [InlineData("20261217T093015.123Z0000")]
    [InlineData("2026-13-17T09-30-15.123Z")] // no such month
    [InlineData("2026-02-30T09-30-15.123Z")] // no such day
    [InlineData("2025-02-29T09-30-15.123Z")] // not a leap year
    [InlineData("2026-12-17T24-00-00.000Z")]
    [InlineData("2026-12-17T09-60-15.123Z")]
    [InlineData("2026-12-17T09-30-60.123Z")]
    [InlineData("0000-12-17T09-30-15.123Z")]
    [InlineData(" 2026-12-17T09-30-15.123Z")]
    [InlineData("2026-12-17T09-30-15.123Z ")]
    [InlineData("2026-12-17T09-30-15.123Z (2)")]
    [InlineData("-026-12-17T09-30-15.123Z")]
    [InlineData("2026-12-17T-9-30-15.123Z")]
    [InlineData("2026-12-17T09-30-15.-23Z")]
    [InlineData("٢٠٢٦-12-17T09-30-15.123Z")] // Arabic-Indic digits
    [InlineData("２０２６-12-17T09-30-15.123Z")] // full-width digits
    public void OnlyTheExactStampIsAccepted(string text)
    {
        Assert.Null(VaultStore.ParseBackupStamp(text));
        Assert.Null(VaultStore.BackupDate("vault-" + text + ".bin", "vault-"));
    }

    [Fact]
    public void OnlyTheExactNameIsABackup()
    {
        const string stamp = "2026-12-17T09-30-15.123Z";
        var date = Utc(2026, 12, 17, 9, 30, 15, 123);
        Assert.Equal(date, VaultStore.BackupDate($"vault-{stamp}.bin", "vault-"));
        Assert.Equal(date, VaultStore.BackupDate($"history-{stamp}.bin", "history-"));
        Assert.Equal(date, VaultStore.BackupDate($"customers-{stamp}.bin", "customers-"));
        foreach (var name in new[]
                 {
                     $"history-{stamp}.bin", $"Vault-{stamp}.bin", $"VAULT-{stamp}.bin", $"vault{stamp}.bin", $"vault-{stamp}.BIN", $"vault-{stamp}.Bin",
                     $"vault-{stamp}", $"vault-{stamp}.bin.old", $"vault-{stamp}.bin ", $" vault-{stamp}.bin", $"vault-{stamp} (2).bin",
                     $"vault-{stamp} - Copy.bin", $"vault-{stamp}.txt", $"vault-vault-{stamp}.bin", $"x-vault-{stamp}.bin", $".vault-{stamp}.bin",
                     "vault-manual.bin", "vault-.bin", "vault-", ".bin", "vault.bin", "",
                     $".vault-{stamp}.bin.11111111-2222-4333-8444-555555555555.tmp",
                     $".vault-{stamp}.bin.11111111-2222-4333-8444-555555555555.rollback",
                 })
        {
            Assert.True(VaultStore.BackupDate(name, "vault-") is null, name);
        }
    }

    // ---- In a store ----

    private static List<string> Backups(VaultStore store, string prefix) =>
        [.. Names(store.BackupsDirectory).Where(name => VaultStore.BackupDate(name, prefix) is not null)];

    [Fact]
    public void EveryBackupTheStoreWritesHasSuchANameAndTheyAreInSaveOrder()
    {
        using var folder = new TempDirectory();
        using var key = SymmetricKey.Generate();
        var store = new VaultStore(folder.File("store"));
        var before = DateTimeOffset.UtcNow.AddMilliseconds(-1);
        for (var version = 0; version < 6; version++)
        {
            store.Save(Document(version.ToString(CultureInfo.InvariantCulture)), key);
            store.SaveHistory(new HistoryDocument { Entries = [.. Enumerable.Range(0, version).Select(_ => new HistoryEntry { AccountID = Guid.NewGuid(), Kind = HistoryKind.Created, Summary = "Created" })] }, key);
            store.SaveCustomers(new CustomerLedger { Customers = [new Customer { Name = version.ToString(CultureInfo.InvariantCulture) }] }, key, forceBackup: true);
        }
        var after = DateTimeOffset.UtcNow.AddSeconds(1);
        var names = Names(store.BackupsDirectory);
        // 5 of the document, 3 of the history (it keeps three), 5 of the customers.
        Assert.Equal(13, names.Count);
        foreach (var name in names)
        {
            var date = VaultStore.BackupDate(name, "vault-") ?? VaultStore.BackupDate(name, "history-") ?? VaultStore.BackupDate(name, "customers-");
            Assert.True(date is not null, name);
            Assert.InRange(date.Value, before, after);
        }
        // Ordinal name order is the order in which the versions were saved.
        var documents = Backups(store, "vault-");
        Assert.Equal(new[] { "0", "1", "2", "3", "4" },
            documents.Select(name => VaultJson.Decode<VaultDocument>(VaultStore.Open(Read(Path.Combine(store.BackupsDirectory, name)), key), JsonDateStrategy.Iso8601).Accounts[0].Notes));
        var customers = Backups(store, "customers-");
        Assert.Equal(new[] { "0", "1", "2", "3", "4" },
            customers.Select(name => VaultJson.Decode<CustomerLedger>(VaultStore.Open(Read(Path.Combine(store.BackupsDirectory, name)), key), JsonDateStrategy.Iso8601).Customers[0].Name));
        Assert.Equal(VaultStore.BackupDate(customers[^1], "customers-"), store.LatestCustomersBackup());
    }

    [Fact]
    public void NothingElseInTheFolderIsCountedOrPruned()
    {
        using var folder = new TempDirectory();
        using var key = SymmetricKey.Generate();
        var store = new VaultStore(folder.File("store"));
        _ = Directory.CreateDirectory(store.BackupsDirectory);
        // Files that look like backups but are not what this code writes. All of them sort before today's names.
        string[] strangers =
        [
            "vault-manual.bin", "vault-2020-01-01T00-00-00Z.bin", "vault-2020-01-01T00-00-00.000Z (2).bin", "vault-2020-01-01T00-00-00.000Z - Copy.bin",
            "vault-2020-01-01T00-00-00.000Z.bin.old", "vault-2020-13-01T00-00-00.000Z.bin", "Vault-2020-01-01T00-00-00.000Z.txt", "notes.txt",
        ];
        foreach (var name in strangers) Write(Path.Combine(store.BackupsDirectory, name), "not mine"u8);
        // A folder with a perfect backup name is not a backup either (Swift: isRegularFile).
        var folderWithBackupName = Path.Combine(store.BackupsDirectory, "vault-2020-01-01T00-00-00.000Z.bin");
        _ = Directory.CreateDirectory(folderWithBackupName);
        Write(Path.Combine(folderWithBackupName, "inside.txt"), "kept"u8);
        // Backups of the other files are not the document's.
        Write(Path.Combine(store.BackupsDirectory, "history-2020-01-01T00-00-00.000Z.bin"), "history"u8);
        Write(Path.Combine(store.BackupsDirectory, "customers-2020-01-01T00-00-00.000Z.bin"), "customers"u8);

        for (var version = 0; version < 14; version++) store.Save(Document(version.ToString(CultureInfo.InvariantCulture)), key);

        foreach (var name in strangers) Assert.Equal("not mine"u8.ToArray(), Read(Path.Combine(store.BackupsDirectory, name)));
        Assert.Equal("kept"u8.ToArray(), Read(Path.Combine(folderWithBackupName, "inside.txt")));
        Assert.Equal("history"u8.ToArray(), Read(Path.Combine(store.BackupsDirectory, "history-2020-01-01T00-00-00.000Z.bin")));
        Assert.Equal("customers"u8.ToArray(), Read(Path.Combine(store.BackupsDirectory, "customers-2020-01-01T00-00-00.000Z.bin")));
        // Ten real backups, the newest ten, in spite of the older-looking strangers.
        var real = Names(store.BackupsDirectory)
            .Where(name => VaultStore.BackupDate(name, "vault-") is not null && File.Exists(Path.Combine(store.BackupsDirectory, name)))
            .ToList();
        Assert.Equal(Enumerable.Range(3, 10).Select(n => n.ToString(CultureInfo.InvariantCulture)),
            real.Select(name => VaultJson.Decode<VaultDocument>(VaultStore.Open(Read(Path.Combine(store.BackupsDirectory, name)), key), JsonDateStrategy.Iso8601).Accounts[0].Notes));
        Assert.Equal("13", store.Load(key).Accounts[0].Notes);
        AssertNoTemporaryFilesAnywhere(store.Directory);
    }

    [Fact]
    public void AClockThatMovedBackwardsStillGivesALaterName()
    {
        using var folder = new TempDirectory();
        using var key = SymmetricKey.Generate();
        var store = new VaultStore(folder.File("store"));
        store.Save(Document("first"), key);
        // A backup from "tomorrow": the clock was ahead when it was taken.
        var tomorrow = DateTimeOffset.UtcNow.AddDays(1);
        tomorrow = new DateTimeOffset(tomorrow.UtcTicks - (tomorrow.UtcTicks % TimeSpan.TicksPerMillisecond), TimeSpan.Zero);
        _ = Directory.CreateDirectory(store.BackupsDirectory);
        var ahead = Path.Combine(store.BackupsDirectory, $"vault-{VaultStore.BackupStamp(tomorrow)}.bin");
        Write(ahead, Read(store.DocumentURL));

        store.Save(Document("second"), key);
        store.Save(Document("third"), key);
        var names = Backups(store, "vault-");
        Assert.Equal(new[]
        {
            $"vault-{VaultStore.BackupStamp(tomorrow)}.bin",
            $"vault-{VaultStore.BackupStamp(tomorrow.AddMilliseconds(2))}.bin",
            $"vault-{VaultStore.BackupStamp(tomorrow.AddMilliseconds(4))}.bin",
        }, names);
        Assert.Equal(new[] { "first", "first", "second" },
            names.Select(name => VaultJson.Decode<VaultDocument>(VaultStore.Open(Read(Path.Combine(store.BackupsDirectory, name)), key), JsonDateStrategy.Iso8601).Accounts[0].Notes));
    }

    [Fact]
    public void ABackupDatedAtTheEndOfTheCalendarStopsTheSaveAndKeepsTheVault()
    {
        using var folder = new TempDirectory();
        using var key = SymmetricKey.Generate();
        var store = new VaultStore(folder.File("store"));
        store.Save(Document("kept"), key);
        var bytes = Read(store.DocumentURL);
        _ = Directory.CreateDirectory(store.BackupsDirectory);
        Write(Path.Combine(store.BackupsDirectory, "vault-9999-12-31T23-59-59.999Z.bin"), bytes);
        _ = Assert.Throws<IOException>(() => store.Save(Document("lost"), key));
        Assert.Equal(bytes, Read(store.DocumentURL));
        Assert.Equal(new[] { "vault-9999-12-31T23-59-59.999Z.bin" }, Names(store.BackupsDirectory));
        AssertNoTemporaryFilesAnywhere(store.Directory);
    }

    [Fact]
    public void TheLatestCustomersBackupIsReadFromItsName()
    {
        using var folder = new TempDirectory();
        var store = new VaultStore(folder.File("store"));
        Assert.Null(store.LatestCustomersBackup()); // no folder yet
        _ = Directory.CreateDirectory(store.BackupsDirectory);
        Assert.Null(store.LatestCustomersBackup());
        Write(Path.Combine(store.BackupsDirectory, "customers-2026-12-17T09-30-15.123Z.bin"), [1]);
        Write(Path.Combine(store.BackupsDirectory, "customers-2026-12-17T09-30-15.125Z.bin"), [1]);
        Write(Path.Combine(store.BackupsDirectory, "customers-2026-12-16T23-59-59.999Z.bin"), [1]);
        Write(Path.Combine(store.BackupsDirectory, "customers-2027-01-01T00-00-00Z.bin"), [1]); // not a backup name
        Write(Path.Combine(store.BackupsDirectory, "vault-2028-01-01T00-00-00.000Z.bin"), [1]); // another file's
        Assert.Equal(Utc(2026, 12, 17, 9, 30, 15, 125), store.LatestCustomersBackup());
    }
}

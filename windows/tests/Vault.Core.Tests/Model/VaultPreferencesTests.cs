namespace Vault.Core.Tests;

// Port of Tests/VaultCoreTests/VaultPreferencesTests.swift.
public sealed class VaultPreferencesTests
{
    [Fact]
    public void TestDefaultsAndPartialOlderSettingsPreserveBehavior()
    {
        var defaults = new VaultPreferences();
        Assert.Equal(0, defaults.AutoLockSeconds);
        Assert.Equal(0, defaults.ClearClipboardSeconds);
        Assert.False(defaults.LockOnSleep);
        Assert.True(defaults.CopyCodeOnClick);
        Assert.Equal(0, defaults.DeletedRetentionDays);
        var older = VaultJson.Decode<VaultPreferences>("""{"appearance":"dark"}""");
        Assert.Equal(VaultPreferencesAppearance.Dark, older.Appearance);
        Assert.Equal(defaults.AutoLockSeconds, older.AutoLockSeconds);
        Assert.True(older.CopyCodeOnClick);
        Assert.Equal(0, older.DeletedRetentionDays);
        Assert.Equal(VaultPreferencesAccountSort.Name, defaults.AccountSort);
        Assert.Equal(VaultPreferencesAccountSort.Name, older.AccountSort);
        Assert.True(older.CollapsedSections.IsEmpty);
        var folded = defaults with { CollapsedSections = ["ungrouped", "B1E5E0C2-0000-4000-8000-000000000001"] };
        Assert.Equal(folded, VaultJson.Decode<VaultPreferences>(VaultJson.Encode(folded)));
    }

    [Fact]
    public void TestAccountSortByNameAndDateAdded()
    {
        static DateTimeOffset Day(double n) => SwiftDate.FromUnixSeconds(1_700_000_000 + n * 86_400);
        ValueList<Account> accounts =
        [
            new Account { DisplayName = "Bravo", Login = "bravo", CreatedAt = Day(3) },
            new Account { DisplayName = "alpha", Login = "alpha", CreatedAt = Day(2) },
            new Account { DisplayName = "Delta 10", Login = "delta10", CreatedAt = Day(1) },
            new Account { DisplayName = "Delta 9", Login = "delta9", CreatedAt = Day(1) },
        ];
        string[] Names(VaultPreferencesAccountSort sort) => [.. sort.Sorted(accounts).Select(account => account.DisplayName)];
        Assert.Equal(["alpha", "Bravo", "Delta 9", "Delta 10"], Names(VaultPreferencesAccountSort.Name));
        // Equal dates (restores and bulk imports) fall back to name order.
        Assert.Equal(["Bravo", "alpha", "Delta 9", "Delta 10"], Names(VaultPreferencesAccountSort.Newest));
        Assert.Equal(["Delta 9", "Delta 10", "alpha", "Bravo"], Names(VaultPreferencesAccountSort.Oldest));
    }

    [Fact]
    public void TestPreferencesRoundTripAndInvalidValues()
    {
        var values = new VaultPreferences
        {
            AutoLockSeconds = 300, ClearClipboardSeconds = 30,
            ClearClipboardOnLock = true, LockOnSleep = true,
            Appearance = VaultPreferencesAppearance.Dark, KeepInDock = true,
            HideListCodes = true, CopyCodeOnClick = false,
            DeletedRetentionDays = 90,
            AccountSort = VaultPreferencesAccountSort.Newest,
        };
        Assert.Equal(values, VaultJson.Decode<VaultPreferences>(VaultJson.Encode(values)));
        var badSort = VaultJson.Decode<VaultPreferences>("""{"accountSort":"sideways"}""");
        Assert.Equal(VaultPreferencesAccountSort.Name, badSort.AccountSort);
        var invalid = VaultJson.Decode<VaultPreferences>("""{"autoLockSeconds":-1,"clearClipboardSeconds":999,"appearance":"unknown"}""");
        Assert.Equal(0, invalid.AutoLockSeconds);
        Assert.Equal(0, invalid.ClearClipboardSeconds);
        Assert.Equal(VaultPreferencesAppearance.System, invalid.Appearance);
        var badRetention = VaultJson.Decode<VaultPreferences>("""{"deletedRetentionDays":1}""");
        Assert.Equal(0, badRetention.DeletedRetentionDays);
    }

    [Fact]
    public void TestIdleLockBoundaryAndDisabledState()
    {
        Assert.False(VaultSecurityPolicy.ShouldLock(unlocked: true, idleSeconds: 299.9, timeout: 300));
        Assert.True(VaultSecurityPolicy.ShouldLock(unlocked: true, idleSeconds: 300, timeout: 300));
        Assert.False(VaultSecurityPolicy.ShouldLock(unlocked: false, idleSeconds: 400, timeout: 300));
        Assert.False(VaultSecurityPolicy.ShouldLock(unlocked: true, idleSeconds: 10000, timeout: 0));
    }

    [Fact]
    public void TestClipboardClearingNeverOverwritesAnotherCopy()
    {
        foreach (var locking in new[] { false, true })
        {
            Assert.False(VaultSecurityPolicy.ShouldClearClipboard(ownedChangeCount: 10, currentChangeCount: 11, elapsedSeconds: 500, timeout: 30, locking: locking, clearOnLock: true));
            Assert.False(VaultSecurityPolicy.ShouldClearClipboard(ownedChangeCount: null, currentChangeCount: 10, elapsedSeconds: 500, timeout: 30, locking: locking, clearOnLock: true));
        }
    }

    [Fact]
    public void TestClipboardExpiryAndLockAreIndependent()
    {
        Assert.False(VaultSecurityPolicy.ShouldClearClipboard(ownedChangeCount: 10, currentChangeCount: 10, elapsedSeconds: 29, timeout: 30, locking: false, clearOnLock: true));
        Assert.True(VaultSecurityPolicy.ShouldClearClipboard(ownedChangeCount: 10, currentChangeCount: 10, elapsedSeconds: 30, timeout: 30, locking: false, clearOnLock: false));
        Assert.True(VaultSecurityPolicy.ShouldClearClipboard(ownedChangeCount: 10, currentChangeCount: 10, elapsedSeconds: 1, timeout: 0, locking: true, clearOnLock: true));
        Assert.False(VaultSecurityPolicy.ShouldClearClipboard(ownedChangeCount: 10, currentChangeCount: 10, elapsedSeconds: 500, timeout: 0, locking: true, clearOnLock: false));
    }
}

using Vault.App.Tests.Support;
using Vault.Core;

namespace Vault.App.Tests.Services;

/// <summary>Port of Tests/VaultAppTests/SteamGuardClockTests.swift.</summary>
[Collection(WpfCollection.Name)]
public sealed class SteamGuardClockTests
{
    [Fact]
    public void TicksUpdateCodesWithoutInvalidatingTheModelThatOwnsMenus() => AppTest.Run(() =>
    {
        var account = TestVault.Account("Clock fixture", login: "fixture", guard: true);
        var secret = Enumerable.Repeat((byte)1, 20).ToArray();
        using var vault = new TestVault(new VaultDocument { Accounts = [account] });
        var model = vault.Model;
        // Swift's objectWillChange fires inside the setter; ModelObject.Changed fires once per dispatcher
        // turn, so the test lets the dispatcher run where the Swift test counts.
        AppTest.Drain();
        int modelChanges = 0, clockChanges = 0;
        model.Changed += (_, _) => modelChanges++;
        model.GuardClock.Changed += (_, _) => clockChanges++;

        model.GuardClock.Update(59);
        Assert.Equal(1, model.SecondsRemaining);
        Assert.Equal(SteamGuard.Code(secret, 59), model.Code(account));
        AppTest.Drain();

        model.GuardClock.Update(60);
        Assert.Equal(30, model.SecondsRemaining);
        Assert.Equal(SteamGuard.Code(secret, 60), model.Code(account));
        Assert.Equal(model.Code(account), model.GuardClock.Code(account));
        AppTest.Drain();
        Assert.Equal(2, clockChanges);
        // Countdown ticks must not rebuild the account context menu.
        Assert.Equal(0, modelChanges);

        model.GuardClock.Update(60);
        AppTest.Drain();
        // Repeated timestamps must not publish another redraw.
        Assert.Equal(2, clockChanges);

        model.SelectedID = account.Id;
        AppTest.Drain();
        // Real account changes must still reach menus and rows.
        Assert.True(modelChanges > 0);
    });

    [Fact]
    public void AnAccountWithoutGuardSecretsHasNoCode() => AppTest.Run(() =>
    {
        var clock = new SteamGuardClock(now: 90);
        Assert.Equal(90, clock.Now);
        Assert.Equal(30, clock.SecondsRemaining);
        Assert.Null(clock.Code(TestVault.Account("No guard")));
    });
}

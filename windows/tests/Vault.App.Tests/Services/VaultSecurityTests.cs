using Vault.App.Platform;
using Vault.App.Tests.Support;
using Vault.Core;

namespace Vault.App.Tests.Services;

/// <summary>
/// Tests of <see cref="VaultSecurity"/>. Swift has none for this class (its rules are tested in the core, as
/// VaultSecurityPolicy); what is new on Windows is tested here: the clock that only moves forwards is given
/// by the test, sleep and Win+L arrive as the Windows messages a real <see cref="SessionEvents"/> receives, and
/// the clipboard is the model's pasteboard in memory.
/// </summary>
[Collection(WpfCollection.Name)]
public sealed class VaultSecurityTests
{
    /// <summary>One unlocked vault whose security service reads the time from <see cref="Now"/>.</summary>
    private sealed class Bench : IDisposable
    {
        private readonly TestVault vault;

        public Bench(VaultPreferences? preferences = null, Func<SessionEvents>? makeSession = null, Func<AppActivityMonitor?>? makeMonitor = null)
        {
            vault = new TestVault(new VaultDocument { Accounts = [TestVault.Account("Main", guard: true)] }, preferences: preferences);
            Security = new VaultSecurity(vault.Model, () => Now, makeMonitor ?? (() => null), makeSession ?? (() => new SessionEvents()));
            vault.Model.Security = Security;
        }

        /// <summary>Seconds on the clock the service reads.</summary>
        public double Now { get; set; }

        public VaultModel Model => vault.Model;

        public MemoryPasteboard Pasteboard => vault.Pasteboard;

        public VaultSecurity Security { get; }

        /// <summary>Moves the clock to <paramref name="seconds"/> and lets one second's tick run, as the model's timer does.</summary>
        public void TickAt(double seconds)
        {
            Now = seconds;
            Security.Tick();
        }

        /// <summary>Delivers a Windows message to the service's session events, as Windows does.</summary>
        public void Send(int message, int wParam)
        {
            Assert.NotNull(Security.Session);
            _ = AppNative.SendMessageW(Security.Session.Handle, (uint)message, wParam, 0);
        }

        public void Dispose()
        {
            try { vault.Dispose(); }
            // model.Preferences saves to the process's defaults, which are in memory in a test run.
            finally { UserDefaults.Standard.RemoveObject("VaultPreferences"); }
        }
    }

    [Fact]
    public void TestTheVaultLocksAfterTheChosenIdleTimeAndActivityStartsItAgain() => AppTest.Run(() =>
    {
        using var bench = new Bench(new VaultPreferences { AutoLockSeconds = 60 });
        var model = bench.Model;
        bench.TickAt(59.9);
        Assert.True(model.Unlocked);
        bench.Security.Activity();
        bench.TickAt(119.8);
        Assert.True(model.Unlocked);
        // Unlocking counts as activity.
        bench.Security.Unlocked();
        bench.TickAt(179.7);
        Assert.True(model.Unlocked);
        bench.TickAt(179.8);
        Assert.False(model.Unlocked);
        // A locked vault stays as it is.
        bench.TickAt(10_000);
        Assert.False(model.Unlocked);
    });

    [Fact]
    public void TestWithoutAnIdleTimeTheVaultStaysOpenAndANewlyChosenTimeStartsNow() => AppTest.Run(() =>
    {
        using var bench = new Bench();
        var model = bench.Model;
        bench.TickAt(100_000);
        Assert.True(model.Unlocked);
        // Choosing five minutes after a long idle time does not lock halfway through choosing the setting.
        model.Preferences = model.Preferences with { AutoLockSeconds = 300 };
        bench.Security.Tick();
        Assert.True(model.Unlocked);
        bench.TickAt(100_299.5);
        Assert.True(model.Unlocked);
        bench.TickAt(100_300);
        Assert.False(model.Unlocked);
    });

    [Fact]
    public void TestActivityInTheAppReachesTheIdleClock() => AppTest.Run(() =>
    {
        AppActivityMonitor? monitor = null;
        using var bench = new Bench(new VaultPreferences { AutoLockSeconds = 60 }, makeMonitor: () => monitor = new AppActivityMonitor());
        var model = bench.Model;
        Assert.NotNull(monitor);
        var activity = 0;
        monitor.Activity += (_, _) => activity += 1;
        bench.Now = 50;
        // Windows saw input while Vault was in front: that is the user at work in Vault.
        monitor.CheckSystemInput(uint.MaxValue - 7, appInForeground: true);
        Assert.Equal(1, activity);
        bench.TickAt(109.9);
        Assert.True(model.Unlocked);
        // Input given to another program does not count.
        monitor.CheckSystemInput(uint.MaxValue - 6, appInForeground: false);
        bench.TickAt(110);
        Assert.False(model.Unlocked);

        // After Dispose the service listens to nothing, and the monitor it made is stopped.
        bench.Security.Dispose();
        monitor.CheckSystemInput(uint.MaxValue - 5, appInForeground: true);
        Assert.Equal(1, activity);
        bench.Security.Dispose();
    });

    [Fact]
    public void TestARunningExpanderBatchIsNeverCutByTheIdleLock() => AppTest.Run(() =>
    {
        using var bench = new Bench(new VaultPreferences { AutoLockSeconds = 60 });
        var model = bench.Model;
        var id = model.Accounts[0].Id;
        model.Backpacks = model.Backpacks.SetItem(id, new BackpackUtilityState { Busy = true, UsingItem = true, UseTotal = 40 });
        bench.TickAt(60);
        Assert.True(model.Unlocked);
        bench.TickAt(1_300);
        Assert.True(model.Unlocked);
        Assert.True(model.Backpacks.Get(id)?.UsingItem);
        // The batch has ended: the idle time counts from its last second, not from before it began.
        model.Backpacks = model.Backpacks.SetItem(id, new BackpackUtilityState { Message = "40 expanders used. Backpack now has 4000 slots.", Succeeded = true });
        bench.TickAt(1_359.9);
        Assert.True(model.Unlocked);
        bench.TickAt(1_360);
        Assert.False(model.Unlocked);
    });

    [Fact]
    public void TestABackpackCheckDoesNotHoldTheIdleLockBack() => AppTest.Run(() =>
    {
        using var bench = new Bench(new VaultPreferences { AutoLockSeconds = 60 });
        var model = bench.Model;
        // A check changes nothing at Steam, so stopping it leaves nothing uncertain.
        model.Backpacks = model.Backpacks.SetItem(model.Accounts[0].Id, new BackpackUtilityState { Busy = true, Phase = "Checking the TF2 backpack…" });
        bench.TickAt(60);
        Assert.False(model.Unlocked);
        Assert.Empty(model.Backpacks);
    });

    [Theory]
    [InlineData(AppNative.WmWtsSessionChange, AppNative.WtsSessionLock)] // Win+L, lock on idle
    [InlineData(AppNative.WmWtsSessionChange, AppNative.WtsConsoleDisconnect)] // another user takes the screen
    [InlineData(AppNative.WmWtsSessionChange, AppNative.WtsRemoteDisconnect)]
    [InlineData(AppNative.WmPowerBroadcast, AppNative.PbtApmSuspend)] // sleep, hibernate
    public void TestSleepAndTheWindowsLockScreenLockTheVaultWhenThatIsChosen(int message, int wParam) => AppTest.Run(() =>
    {
        using var bench = new Bench();
        var model = bench.Model;
        Assert.False(model.Preferences.LockOnSleep);
        bench.Send(message, wParam);
        Assert.True(model.Unlocked);
        // The matching "back again" message, so that the next one is a new event.
        if (message == AppNative.WmPowerBroadcast) bench.Send(message, AppNative.PbtApmResumeSuspend);

        model.Preferences = model.Preferences with { LockOnSleep = true };
        Assert.True(model.Unlocked);
        // A running batch holds back the idle lock only: sleep and the lock screen still lock.
        model.Backpacks = model.Backpacks.SetItem(model.Accounts[0].Id, new BackpackUtilityState { Busy = true, UsingItem = true, UseTotal = 2 });
        bench.Send(message, wParam);
        // Locked inside the Windows message itself: before the PC sleeps, not some time after.
        Assert.False(model.Unlocked);
    });

    [Fact]
    public void TestUnlockingWindowsOrWakingUpLocksNothing() => AppTest.Run(() =>
    {
        using var bench = new Bench(new VaultPreferences { LockOnSleep = true });
        bench.Send(AppNative.WmWtsSessionChange, AppNative.WtsSessionUnlock);
        bench.Send(AppNative.WmPowerBroadcast, AppNative.PbtApmResumeAutomatic);
        Assert.True(bench.Model.Unlocked);
    });

    [Fact]
    public void TestSessionEventsThatWindowsRefusesAreAskedForAgainAndTheOwnerIsToldOnce() => AppTest.Run(() =>
    {
        var attempts = 0;
        var failing = 5;
        using var bench = new Bench(new VaultPreferences { LockOnSleep = true }, makeSession: () =>
        {
            attempts += 1;
            // What WTSRegisterSessionNotification answers while Windows is still starting its services.
            return attempts <= failing ? throw new PlatformException("WTSRegisterSessionNotification", 1717) : new SessionEvents();
        });
        var model = bench.Model;
        Assert.Equal(1, attempts);
        Assert.Null(bench.Security.Session);
        Assert.Null(model.ErrorMessage);
        // Not asked again every second.
        bench.TickAt(9.9);
        Assert.Equal(1, attempts);
        bench.TickAt(VaultSecurity.SessionRetrySeconds);
        Assert.Equal(2, attempts);
        Assert.Null(model.ErrorMessage);
        bench.TickAt(19.9);
        Assert.Equal(2, attempts);
        // The third refusal in a row: the owner must know that the vault will not lock itself.
        bench.TickAt(20);
        Assert.Equal(VaultSecurity.SessionFailuresBeforeWarning, attempts);
        Assert.StartsWith("Vault cannot tell when this PC sleeps or is locked, so it will not lock itself then. Lock Vault by hand, or restart it. ",
            model.ErrorMessage, StringComparison.Ordinal);
        Assert.True(model.Unlocked);
        // Said once, however long it lasts.
        model.ErrorMessage = null;
        bench.TickAt(30);
        bench.TickAt(40);
        Assert.Equal(5, attempts);
        Assert.Null(model.ErrorMessage);
        Assert.Null(bench.Security.Session);
        // Windows is ready: from now on sleep and Win+L lock the vault.
        bench.TickAt(50);
        Assert.Equal(6, attempts);
        Assert.NotNull(bench.Security.Session);
        Assert.Null(model.ErrorMessage);
        bench.TickAt(60);
        bench.TickAt(1_000);
        Assert.Equal(6, attempts);
        bench.Send(AppNative.WmWtsSessionChange, AppNative.WtsSessionLock);
        Assert.False(model.Unlocked);
    });

    [Fact]
    public void TestDisposeStopsListeningAndTicking() => AppTest.Run(() =>
    {
        SessionEvents? session = null;
        using var bench = new Bench(new VaultPreferences { LockOnSleep = true, AutoLockSeconds = 60 }, makeSession: () => session = new SessionEvents());
        var model = bench.Model;
        Assert.Same(session, bench.Security.Session);
        var requests = 0;
        session!.LockRequested += (_, _) => requests += 1;
        var handle = session.Handle;
        bench.Security.Dispose();
        Assert.Null(bench.Security.Session);
        // The window that received the Windows messages is gone, so nothing can arrive.
        _ = AppNative.SendMessageW(handle, (uint)AppNative.WmWtsSessionChange, AppNative.WtsSessionLock, 0);
        Assert.Equal(0, requests);
        bench.TickAt(10_000);
        Assert.True(model.Unlocked);
        bench.Security.Dispose();
    });

    [Fact]
    public void TestACopiedSecretIsClearedAfterTheChosenTime() => AppTest.Run(() =>
    {
        using var bench = new Bench(new VaultPreferences { ClearClipboardSeconds = 30 });
        var (model, pasteboard) = (bench.Model, bench.Pasteboard);
        bench.Now = 100;
        model.CopyText("a secret");
        Assert.Equal("a secret", pasteboard.ReadString());
        var copied = pasteboard.ChangeCount;
        bench.TickAt(129.9);
        Assert.Equal("a secret", pasteboard.ReadString());
        Assert.Equal(copied, pasteboard.ChangeCount);
        bench.TickAt(130);
        Assert.Null(pasteboard.ReadString());
        var cleared = pasteboard.ChangeCount;
        Assert.NotEqual(copied, cleared);
        // Cleared once: what the user copies afterwards is not Vault's and stays.
        _ = pasteboard.SetString("copied elsewhere, later");
        bench.TickAt(10_000);
        Assert.Equal("copied elsewhere, later", pasteboard.ReadString());

        // A second copy starts its own time.
        model.CopyText("first");
        bench.Now = 10_020;
        model.CopyText("second");
        bench.TickAt(10_049.9);
        Assert.Equal("second", pasteboard.ReadString());
        bench.TickAt(10_050);
        Assert.Null(pasteboard.ReadString());
    });

    [Fact]
    public void TestWhatSomebodyElseCopiedIsNeverCleared() => AppTest.Run(() =>
    {
        using var bench = new Bench(new VaultPreferences { ClearClipboardSeconds = 30, ClearClipboardOnLock = true });
        var (model, pasteboard) = (bench.Model, bench.Pasteboard);
        model.CopyText("a secret");
        _ = pasteboard.SetString("the user's own text");
        var theirs = pasteboard.ChangeCount;
        bench.TickAt(30);
        bench.TickAt(3_000);
        model.Lock();
        Assert.Equal("the user's own text", pasteboard.ReadString());
        Assert.Equal(theirs, pasteboard.ChangeCount);
    });

    [Fact]
    public void TestLockingClearsACopiedSecretOnlyWhenThatIsChosen() => AppTest.Run(() =>
    {
        using (var keeping = new Bench())
        {
            keeping.Model.CopyText("a secret");
            keeping.TickAt(100_000);
            keeping.Model.Lock();
            Assert.Equal("a secret", keeping.Pasteboard.ReadString());
        }
        using var bench = new Bench(new VaultPreferences { ClearClipboardOnLock = true });
        bench.Model.CopyText("a secret");
        // No time is chosen, so time alone clears nothing.
        bench.TickAt(100_000);
        Assert.Equal("a secret", bench.Pasteboard.ReadString());
        bench.Model.Lock();
        Assert.Null(bench.Pasteboard.ReadString());
    });

    [Fact]
    public void TestChangingThePreferencesAppliesTheNewClipboardTimeAtOnce() => AppTest.Run(() =>
    {
        using var bench = new Bench();
        var (model, pasteboard) = (bench.Model, bench.Pasteboard);
        model.CopyText("a secret");
        bench.TickAt(100);
        Assert.Equal("a secret", pasteboard.ReadString());
        model.Preferences = model.Preferences with { ClearClipboardSeconds = 120 };
        Assert.Equal("a secret", pasteboard.ReadString());
        bench.Now = 130;
        model.Preferences = model.Preferences with { ClearClipboardSeconds = 30 };
        // 130 seconds have passed since the copy, more than the 30 just chosen.
        Assert.Null(pasteboard.ReadString());
    });

    [Fact]
    public void TestAClipboardAnotherProgramHoldsOpenIsClearedAtTheNextTick() => AppTest.Run(() =>
    {
        using var bench = new Bench(new VaultPreferences { ClearClipboardSeconds = 30 });
        var (model, pasteboard) = (bench.Model, bench.Pasteboard);
        model.CopyText("a secret");
        pasteboard.IsBusy = true;
        bench.TickAt(30);
        bench.TickAt(31);
        Assert.Equal("a secret", pasteboard.ReadString());
        pasteboard.IsBusy = false;
        bench.TickAt(32);
        Assert.Null(pasteboard.ReadString());
    });

    [Fact]
    public void TestAClearThatWasDueAtLockIsNotForgottenWhenTheClipboardWasBusy() => AppTest.Run(() =>
    {
        // Cleared on lock only: no time limit that a later tick could go by.
        using var bench = new Bench(new VaultPreferences { ClearClipboardOnLock = true });
        var (model, pasteboard) = (bench.Model, bench.Pasteboard);
        model.CopyText("a secret");
        pasteboard.IsBusy = true;
        model.Lock();
        Assert.False(model.Unlocked);
        Assert.Equal("a secret", pasteboard.ReadString());
        bench.TickAt(1);
        Assert.Equal("a secret", pasteboard.ReadString());
        pasteboard.IsBusy = false;
        bench.TickAt(2);
        Assert.Null(pasteboard.ReadString());
    });

    [Fact]
    public void TestAClearThatIsOwedNeverTouchesWhatWasCopiedSince() => AppTest.Run(() =>
    {
        using var bench = new Bench(new VaultPreferences { ClearClipboardOnLock = true });
        var (model, pasteboard) = (bench.Model, bench.Pasteboard);
        model.CopyText("a secret");
        pasteboard.IsBusy = true;
        bench.Security.Locked();
        pasteboard.IsBusy = false;
        // The program that held the clipboard put its own text there.
        _ = pasteboard.SetString("the user's own text");
        bench.TickAt(1);
        Assert.Equal("the user's own text", pasteboard.ReadString());

        // The same, with a new copy from Vault instead: it is a new secret with its own rules (no time limit here).
        model.CopyText("first");
        pasteboard.IsBusy = true;
        bench.Security.Locked();
        pasteboard.IsBusy = false;
        model.CopyText("second");
        bench.TickAt(100_000);
        Assert.Equal("second", pasteboard.ReadString());
        bench.Security.Locked();
        Assert.Null(pasteboard.ReadString());
    });

    [Fact]
    public void TestEveryApprovalIsAskedForAndARefusalIsAnError() => AppTest.RunAsync(async () =>
    {
        var before = VaultSecurity.UserPresence;
        try
        {
            var allow = FixedUserPresence.Allow();
            VaultSecurity.UserPresence = allow;
            Assert.True(await VaultSecurity.AuthenticateAsync("Export the vault"));
            Assert.True(await VaultSecurity.AuthenticateAsync("Reveal a password"));
            // Two approvals, two prompts: an approval is never reused on Windows.
            Assert.Equal<string>(["Export the vault", "Reveal a password"], allow.Reasons);

            VaultSecurity.UserPresence = FixedUserPresence.Deny();
            var cancelled = await Assert.ThrowsAsync<UserPresenceError>(() => VaultSecurity.AuthenticateAsync("Export the vault"));
            Assert.True(cancelled.IsCancellation);
            VaultSecurity.UserPresence = FixedUserPresence.Deny(UserPresenceStatus.Failed);
            var failed = await Assert.ThrowsAsync<UserPresenceError>(() => VaultSecurity.AuthenticateAsync("Export the vault"));
            Assert.False(failed.IsCancellation);
        }
        finally { VaultSecurity.UserPresence = before; }
    });

    /// <summary>
    /// Windows addition, at the owner's request: while <see cref="VaultSecurity.AsksForWindowsHello"/> is off,
    /// unlock and every sensitive action go ahead without any Windows prompt.
    /// </summary>
    [Fact]
    public void TestTheDefaultPromptFollowsTheWindowsHelloSwitch() => AppTest.RunAsync(async () =>
    {
        var before = VaultSecurity.UserPresence;
        try
        {
            VaultSecurity.UserPresence = null!; // back to the default, made on first use
            var prompt = VaultSecurity.UserPresence;
            bool asks = VaultSecurity.AsksForWindowsHello; // a variable, so the test compiles cleanly either way
            if (asks)
            {
                Assert.IsType<WindowsUserPresence>(prompt);
                return;
            }
            Assert.IsType<NoUserPresence>(prompt);
            Assert.True(await VaultSecurity.AuthenticateAsync("Export the vault"));
            Assert.True((await prompt.VerifyAsync("unlock Vault")).IsSuccess);
            // A request that was already cancelled still ends as cancelled, as with a real prompt.
            Assert.True((await prompt.VerifyAsync("unlock Vault", cancellationToken: new CancellationToken(canceled: true))).IsCancellation);
        }
        finally { VaultSecurity.UserPresence = before; }
    });
}

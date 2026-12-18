using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32;
using Vault.App.Platform;
using Vault.App.Tests.Support;

namespace Vault.App.Tests;

[Collection(WpfCollection.Name)]
public sealed unsafe class PlatformSessionEventsTests
{
    private sealed class Seen
    {
        public List<string> Events { get; } = [];
        public List<LockTrigger> Locks { get; } = [];
        public List<SessionEndingInfo> Endings { get; } = [];

        public Seen(SessionEvents events)
        {
            events.Suspending += (_, _) => Events.Add("suspending");
            events.Resumed += (_, _) => Events.Add("resumed");
            events.DisplayOff += (_, _) => Events.Add("display off");
            events.DisplayOn += (_, _) => Events.Add("display on");
            events.SessionLocked += (_, _) => Events.Add("locked");
            events.SessionUnlocked += (_, _) => Events.Add("unlocked");
            events.SessionSwitchedAway += (_, _) => Events.Add("away");
            events.SessionSwitchedBack += (_, _) => Events.Add("back");
            events.SessionEndCancelled += (_, _) => Events.Add("end cancelled");
            events.SessionEnding += (_, e) => { Events.Add("ending"); Endings.Add(e); };
            events.LockRequested += (_, trigger) => Locks.Add(trigger);
        }
    }

    private static nint Send(SessionEvents events, int message, long wParam = 0, long lParam = 0) =>
        PlatformTestNative.SendMessageW(events.Handle, message, (nint)wParam, (nint)lParam);

    private static void SendDisplay(SessionEvents events, uint state, Guid? setting = null)
    {
        // POWERBROADCAST_SETTING as Windows sends it: the setting, the length of the data, the data.
        var buffer = stackalloc byte[24];
        *(Guid*)buffer = setting ?? new Guid("2B84C20E-AD23-4DDF-93DB-05FFBD7EFCA5");
        *(uint*)(buffer + 16) = 4;
        *(uint*)(buffer + 20) = state;
        _ = Send(events, 0x0218, 0x8013, (nint)buffer);
    }

    [Fact]
    public void TheNumbersAreTheOnesWindowsDocuments()
    {
        Assert.Equal(0x02B1, AppNative.WmWtsSessionChange);
        Assert.Equal(0x0218, AppNative.WmPowerBroadcast);
        Assert.Equal(0x0011, AppNative.WmQueryEndSession);
        Assert.Equal(0x0016, AppNative.WmEndSession);
        Assert.Equal([1, 2, 3, 4, 7, 8], new[] { AppNative.WtsConsoleConnect, AppNative.WtsConsoleDisconnect, AppNative.WtsRemoteConnect, AppNative.WtsRemoteDisconnect, AppNative.WtsSessionLock, AppNative.WtsSessionUnlock });
        Assert.Equal([0x4, 0x7, 0x12, 0x8013], new[] { AppNative.PbtApmSuspend, AppNative.PbtApmResumeSuspend, AppNative.PbtApmResumeAutomatic, AppNative.PbtPowerSettingChange });
        Assert.Equal(new Guid("2B84C20E-AD23-4DDF-93DB-05FFBD7EFCA5"), AppNative.SessionDisplayStatus);
        Assert.Equal(20, (int)Marshal.OffsetOf<AppNative.PowerBroadcastSetting>(nameof(AppNative.PowerBroadcastSetting.Data)));
    }

    [Fact]
    public void LockingSwitchingUserAndRemoteDesktopAreReported() => StaTest.Run(() =>
    {
        using var events = new SessionEvents();
        var seen = new Seen(events);

        _ = Send(events, AppNative.WmWtsSessionChange, 7);
        _ = Send(events, AppNative.WmWtsSessionChange, 8);
        _ = Send(events, AppNative.WmWtsSessionChange, 2);
        _ = Send(events, AppNative.WmWtsSessionChange, 1);
        _ = Send(events, AppNative.WmWtsSessionChange, 4);
        _ = Send(events, AppNative.WmWtsSessionChange, 3);
        // Logon, logoff and the others say nothing the app acts on.
        _ = Send(events, AppNative.WmWtsSessionChange, 5);
        _ = Send(events, AppNative.WmWtsSessionChange, 6);
        _ = Send(events, AppNative.WmWtsSessionChange, 9);

        Assert.Equal(["locked", "unlocked", "away", "back", "away", "back"], seen.Events);
        Assert.Equal([LockTrigger.SessionLocked, LockTrigger.SessionSwitchedAway, LockTrigger.SessionSwitchedAway], seen.Locks);
    });

    [Fact]
    public void SleepIsReportedOnceAlthoughWindowsSaysItTwice() => StaTest.Run(() =>
    {
        using var events = new SessionEvents();
        var seen = new Seen(events);

        // Waking up without having seen the sleep: nothing to report.
        _ = Send(events, AppNative.WmPowerBroadcast, 0x12);
        Assert.Empty(seen.Events);

        _ = Send(events, AppNative.WmPowerBroadcast, 0x4);
        _ = Send(events, AppNative.WmPowerBroadcast, 0x4);
        // Windows sends "resumed automatically" always and "resumed by the user" when somebody is there.
        _ = Send(events, AppNative.WmPowerBroadcast, 0x12);
        _ = Send(events, AppNative.WmPowerBroadcast, 0x7);
        _ = Send(events, AppNative.WmPowerBroadcast, 0x4);
        _ = Send(events, AppNative.WmPowerBroadcast, 0x7);
        // Battery low, power source changed: not for the app.
        _ = Send(events, AppNative.WmPowerBroadcast, 0x9);
        _ = Send(events, AppNative.WmPowerBroadcast, 0xA);

        Assert.Equal(["suspending", "resumed", "suspending", "resumed"], seen.Events);
        Assert.Equal([LockTrigger.Suspend, LockTrigger.Suspend], seen.Locks);
    });

    [Fact]
    public void TheDisplayGoingOffIsReportedButNotTheStateAtTheStart() => StaTest.Run(() =>
    {
        using var events = new SessionEvents();
        var seen = new Seen(events);
        Assert.True(events.IsDisplayOn);

        // The first notification only tells the state at registration.
        SendDisplay(events, 1);
        Assert.Empty(seen.Events);
        Assert.True(events.IsDisplayOn);

        SendDisplay(events, 0);
        Assert.False(events.IsDisplayOn);
        SendDisplay(events, 0);
        // Dimmed is still showing.
        SendDisplay(events, 2);
        Assert.True(events.IsDisplayOn);
        SendDisplay(events, 1);
        SendDisplay(events, 0);
        // Another power setting, an empty notification: ignored.
        SendDisplay(events, 1, Guid.NewGuid());
        _ = Send(events, AppNative.WmPowerBroadcast, 0x8013, 0);
        Assert.False(events.IsDisplayOn);

        Assert.Equal(["display off", "display on", "display off"], seen.Events);
        Assert.Equal([LockTrigger.DisplayOff, LockTrigger.DisplayOff], seen.Locks);
    });

    [Fact]
    public void AStartThatFindsTheDisplayOffReportsNothingUntilItChanges() => StaTest.Run(() =>
    {
        using var events = new SessionEvents();
        var seen = new Seen(events);
        SendDisplay(events, 0);
        Assert.Empty(seen.Events);
        Assert.False(events.IsDisplayOn);
        SendDisplay(events, 1);
        Assert.Equal(["display on"], seen.Events);
        Assert.Empty(seen.Locks);
    });

    [Fact]
    public void SigningOutIsReportedOnceAndTheAppNeverRefuses() => StaTest.Run(() =>
    {
        using var events = new SessionEvents();
        var seen = new Seen(events);

        // Windows asks; the app agrees (the answer 1) and is told.
        Assert.Equal(1, Send(events, AppNative.WmQueryEndSession, 0, unchecked((int)0x80000000)));
        Assert.Equal(["ending"], seen.Events);
        Assert.Equal(new SessionEndingInfo(IsLogoff: true, IsCritical: false, IsApplicationRestart: false), seen.Endings[0]);
        // The same sign-out going ahead is not a second one.
        _ = Send(events, AppNative.WmEndSession, 1, unchecked((int)0x80000000));
        Assert.Equal(["ending"], seen.Events);

        // Another program refused: the session goes on.
        _ = Send(events, AppNative.WmEndSession, 0, 0);
        Assert.Equal(["ending", "end cancelled"], seen.Events);
        _ = Send(events, AppNative.WmEndSession, 0, 0);
        Assert.Equal(["ending", "end cancelled"], seen.Events);

        // A forced shut-down for an update comes without the question.
        _ = Send(events, AppNative.WmEndSession, 1, 0x40000001);
        Assert.Equal(["ending", "end cancelled", "ending"], seen.Events);
        Assert.Equal(new SessionEndingInfo(IsLogoff: false, IsCritical: true, IsApplicationRestart: true), seen.Endings[1]);
        Assert.Empty(seen.Locks);
    });

    [Fact]
    public void AfterDisposeTheWindowAndTheRegistrationsAreGone() => StaTest.Run(() =>
    {
        var events = new SessionEvents();
        var seen = new Seen(events);
        var handle = events.Handle;
        Assert.True(PlatformTestNative.IsWindow(handle));
        // What Windows itself sent at registration (the display state) does not count as a change.
        StaTest.Flush();
        Assert.Empty(seen.Events);

        events.Dispose();
        events.Dispose();

        Assert.False(PlatformTestNative.IsWindow(handle));
        Assert.Equal(0, events.Handle);
        _ = PlatformTestNative.SendMessageW(handle, AppNative.WmWtsSessionChange, 7, 0);
        Assert.Empty(seen.Events);
    });

    [Fact]
    public void BothClocksOnlyMoveForwards()
    {
        var continuous = MonotonicClock.ContinuousSeconds;
        var uptime = MonotonicClock.UptimeSeconds;
        Assert.True(continuous > 0);
        Assert.True(uptime > 0);
        // Time asleep is in the first and not in the second.
        Assert.True(uptime <= continuous + 0.5);
        // The first is the clock that Windows' own "milliseconds since start" follows.
        Assert.InRange(continuous - Environment.TickCount64 / 1000.0, -5, 5);

        var watch = Stopwatch.StartNew();
        double later;
        do
        {
            later = MonotonicClock.ContinuousSeconds;
            Assert.True(later >= continuous);
        }
        while (later == continuous && watch.Elapsed < TimeSpan.FromSeconds(5));
        Assert.True(later > continuous, "The clock did not move in five seconds.");
        Assert.True(MonotonicClock.UptimeSeconds >= uptime);
        Assert.InRange(later - continuous, 0, 5);
    }
}

[Collection(WpfCollection.Name)]
public sealed class PlatformSingleInstanceTests
{
    private static string NewIdentity() => "local.vault.test-" + Guid.NewGuid().ToString("N");

    private static string Sid() => WindowsIdentity.GetCurrent().User!.Value;

    private static Process StartPowerShell(string script)
    {
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var argument in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-EncodedCommand", Convert.ToBase64String(Encoding.Unicode.GetBytes(script)) })
        {
            start.ArgumentList.Add(argument);
        }
        return Process.Start(start)!;
    }

    [Fact]
    public void TheNamesHoldTheAppVariantAndTheUser()
    {
        Assert.Equal(@"Global\Vault.local.vault.instance.S-1-5-21-1-2-3-1001", SingleInstance.ObjectName("instance", "local.vault", "S-1-5-21-1-2-3-1001"));
        Assert.Equal(@"Global\Vault.local.vault.testing.activate.S-1-5-21-9", SingleInstance.ObjectName("activate", "local.vault.testing", "S-1-5-21-9"));
        // Nothing that could change where the object lives.
        Assert.Equal(@"Global\Vault.a_b_c_d.acknowledge.S-1", SingleInstance.ObjectName("acknowledge", @"a\b c/d", "S-1"));
        Assert.Equal(TimeSpan.FromSeconds(5), SingleInstance.DefaultHandOffTimeout);
    }

    [Fact]
    public void TheFirstCopyIsPrimaryAndALaterOneIsNotUntilTheFirstIsGone() => StaTest.Run(() =>
    {
        var identity = NewIdentity();
        var first = SingleInstance.Acquire(identity);
        var second = SingleInstance.Acquire(identity);
        try
        {
            Assert.True(first.IsPrimary);
            Assert.False(second.IsPrimary);
            // Another variant of the app is not in the way.
            using (var other = SingleInstance.Acquire(NewIdentity()))
            {
                Assert.True(other.IsPrimary);
            }
            Assert.Throws<InvalidOperationException>(() => first.NotifyPrimary(TimeSpan.Zero));
            Assert.Throws<InvalidOperationException>(() => second.Listen(StaTest.Dispatcher));

            first.Dispose();
            first.Dispose();
            // The second copy is still on its way out (it still has the marker open): the next one started is primary all the same.
            using var third = SingleInstance.Acquire(identity);
            Assert.True(third.IsPrimary);
            Assert.Throws<ObjectDisposedException>(() => first.Listen(StaTest.Dispatcher));
        }
        finally
        {
            second.Dispose();
            first.Dispose();
        }
        Assert.Throws<ArgumentException>(() => SingleInstance.Acquire(""));
    });

    [Fact]
    public void OfCopiesStartedInTheSameInstantExactlyOneIsPrimary()
    {
        var identity = NewIdentity();
        const int Copies = 12;
        using var start = new Barrier(Copies);
        using var release = new ManualResetEventSlim();
        using var acquired = new CountdownEvent(Copies);
        var primary = 0;
        var failures = new List<Exception>();
        var threads = Enumerable.Range(0, Copies).Select(copy => new Thread(() =>
        {
            try
            {
                _ = start.SignalAndWait(TimeSpan.FromSeconds(30));
                using var instance = SingleInstance.Acquire(identity);
                if (instance.IsPrimary) _ = Interlocked.Increment(ref primary);
                _ = acquired.Signal();
                // Held until all have tried, and let go on the thread that took it.
                release.Wait(TimeSpan.FromSeconds(30));
            }
            catch (Exception error)
            {
                lock (failures) failures.Add(error);
                if (!acquired.IsSet) _ = acquired.Signal();
            }
        })).ToList();
        threads.ForEach(thread => thread.Start());
        Assert.True(acquired.Wait(TimeSpan.FromSeconds(30)), "The copies did not all get an answer.");
        var counted = Volatile.Read(ref primary);
        release.Set();
        threads.ForEach(thread => Assert.True(thread.Join(TimeSpan.FromSeconds(30))));
        Assert.Empty(failures);
        Assert.Equal(1, counted);

        using var afterwards = SingleInstance.Acquire(identity);
        Assert.True(afterwards.IsPrimary);
    }

    [Fact]
    public void ALaterCopyMakesThePrimaryOneShowItsWindow() => StaTest.Run(() =>
    {
        var identity = NewIdentity();
        using var first = SingleInstance.Acquire(identity);
        using var second = SingleInstance.Acquire(identity);
        var requests = 0;
        Thread? raisedOn = null;
        first.ActivationRequested += (_, _) =>
        {
            requests++;
            raisedOn = Thread.CurrentThread;
        };

        // Nobody listening yet: no answer.
        Assert.False(second.NotifyPrimary(TimeSpan.Zero));
        Assert.Equal(0, requests);

        // The request made before the primary copy listened is delivered when it does.
        first.Listen(StaTest.Dispatcher);
        Assert.Throws<InvalidOperationException>(() => first.Listen(StaTest.Dispatcher));
        PlatformWait.Until(() => requests == 1, "the earlier request to be delivered");
        Assert.Same(Thread.CurrentThread, raisedOn);

        var answer = Task.Run(() => second.NotifyPrimary(TimeSpan.FromSeconds(30)));
        PlatformWait.Until(() => answer.IsCompleted, "the primary copy to answer", PlatformWait.Long);
        Assert.True(answer.Result);
        Assert.Equal(2, requests);

        // A handler that fails does not leave the other copy waiting.
        first.ActivationRequested += (_, _) => throw new InvalidOperationException("handler failed");
        var failing = Task.Run(() => second.NotifyPrimary(TimeSpan.FromSeconds(30)));
        try
        {
            PlatformWait.Until(() => failing.IsCompleted, "the primary copy to answer although its handler failed", PlatformWait.Long);
        }
        catch (Exception error) when (error is InvalidOperationException or System.Reflection.TargetInvocationException)
        {
            // The handler's own error, surfacing on the user-interface thread as it would in the app.
            PlatformWait.Until(() => failing.IsCompleted, "the primary copy to answer although its handler failed", PlatformWait.Long);
        }
        Assert.True(failing.Result);
    });

    [Fact]
    public void TheWholeHandOffAsTheAppDoesItAtStart() => StaTest.Run(() =>
    {
        using var folder = new PlatformTempFolder();
        _ = folder.File("Info.json", "{\"CFBundleIdentifier\":\"" + NewIdentity() + "\"}");
        var app = AppInfo.Load(folder.Path);

        Assert.Null(SingleInstance.HandOffIfAlreadyRunning(app, out var first));
        Assert.NotNull(first);
        using (first)
        {
            Assert.True(first.IsPrimary);
            var requests = 0;
            first.ActivationRequested += (_, _) => requests++;
            first.Listen(StaTest.Dispatcher);

            SingleInstance? second = null;
            var exitCode = Task.Run(() => SingleInstance.HandOffIfAlreadyRunning(app, out second));
            PlatformWait.Until(() => exitCode.IsCompleted, "the second start to hand off", PlatformWait.Long);
            Assert.Equal(0, exitCode.Result);
            Assert.Null(second);
            Assert.Equal(1, requests);
        }

        // Started outside an installed app folder (no Info.json): no rule, as in Swift without a bundle identifier.
        using var bare = new PlatformTempFolder();
        Assert.Null(SingleInstance.HandOffIfAlreadyRunning(AppInfo.Load(bare.Path), out var none));
        Assert.Null(none);
    });

    [Fact]
    public void ARealSecondProcessFindsThePrimaryCopyAndIsAnswered() => StaTest.Run(() =>
    {
        var identity = NewIdentity();
        var sid = Sid();
        using var first = SingleInstance.Acquire(identity);
        Assert.True(first.IsPrimary);
        var requests = 0;
        first.ActivationRequested += (_, _) => requests++;
        first.Listen(StaTest.Dispatcher);

        // Exit 3: it could take the marker (two primaries). 7: asked and was answered. 9: no answer.
        var script = "$ErrorActionPreference = 'Stop'\n"
            + "$m = [Threading.Mutex]::OpenExisting('" + SingleInstance.ObjectName("instance", identity, sid) + "')\n"
            + "if ($m.WaitOne(0)) { exit 3 }\n"
            + "$a = [Threading.EventWaitHandle]::OpenExisting('" + SingleInstance.ObjectName("activate", identity, sid) + "')\n"
            + "$k = [Threading.EventWaitHandle]::OpenExisting('" + SingleInstance.ObjectName("acknowledge", identity, sid) + "')\n"
            + "[void]$a.Set()\n"
            + "if ($k.WaitOne(30000)) { exit 7 } else { exit 9 }\n";
        using var process = StartPowerShell(script);
        try
        {
            PlatformWait.Until(() => process.HasExited, "the second process to finish", PlatformWait.Long);
            Assert.True(process.ExitCode == 7, "Exit code " + process.ExitCode + ": " + process.StandardError.ReadToEnd());
            Assert.Equal(1, requests);
        }
        finally
        {
            if (!process.HasExited) process.Kill();
        }
    });

    [Fact]
    public void WhenThePrimaryCopyIsAnotherProcessThisOneHandsOffAndTakesOverWhenItDies() => StaTest.Run(() =>
    {
        var identity = NewIdentity();
        var sid = Sid();
        var script = "$ErrorActionPreference = 'Stop'\n"
            + "$a = New-Object Threading.EventWaitHandle($false, [Threading.EventResetMode]::AutoReset, '" + SingleInstance.ObjectName("activate", identity, sid) + "')\n"
            + "$k = New-Object Threading.EventWaitHandle($false, [Threading.EventResetMode]::AutoReset, '" + SingleInstance.ObjectName("acknowledge", identity, sid) + "')\n"
            + "$m = New-Object Threading.Mutex($true, '" + SingleInstance.ObjectName("instance", identity, sid) + "')\n"
            + "[Console]::Out.WriteLine('ready'); [Console]::Out.Flush()\n"
            + "if (-not $a.WaitOne(60000)) { exit 9 }\n"
            + "[void]$k.Set()\n"
            + "[Console]::Out.WriteLine('answered'); [Console]::Out.Flush()\n"
            + "[void][Console]::In.ReadLine()\n";
        using var process = StartPowerShell(script);
        try
        {
            var ready = process.StandardOutput.ReadLineAsync();
            PlatformWait.Until(() => ready.IsCompleted, "the other process to become the primary copy", PlatformWait.Long);
            Assert.Equal("ready", ready.Result);

            using var mine = SingleInstance.Acquire(identity);
            Assert.False(mine.IsPrimary);
            var answer = Task.Run(() => mine.NotifyPrimary(TimeSpan.FromSeconds(30)));
            PlatformWait.Until(() => answer.IsCompleted, "the other process to answer", PlatformWait.Long);
            Assert.True(answer.Result);
            var answered = process.StandardOutput.ReadLineAsync();
            PlatformWait.Until(() => answered.IsCompleted, "the other process to report", PlatformWait.Long);
            Assert.Equal("answered", answered.Result);

            // It is still running: still not primary.
            using (var again = SingleInstance.Acquire(identity))
            {
                Assert.False(again.IsPrimary);
            }

            // It dies without any goodbye. This process still has the marker open; the next start is primary.
            process.Kill();
            PlatformWait.Until(() => process.HasExited, "the other process to end", PlatformWait.Long);
            using var next = SingleInstance.Acquire(identity);
            Assert.True(next.IsPrimary);
            // And nobody answers a request any more.
            Assert.False(mine.NotifyPrimary(TimeSpan.Zero));
        }
        finally
        {
            if (!process.HasExited) process.Kill();
        }
    });
}

public sealed class PlatformLaunchAtLoginTests
{
    private const string Program = @"C:\Program Files\Vault\Vault.exe";

    private static string? RunValue(RegistryKey root, string name = "Vault")
    {
        using var key = root.OpenSubKey(LaunchAtLogin.RunKey);
        return key?.GetValue(name) as string;
    }

    private static void SetApproved(RegistryKey root, params byte[] data)
    {
        using var key = root.CreateSubKey(LaunchAtLogin.ApprovedKey, writable: true);
        key.SetValue("Vault", data, RegistryValueKind.Binary);
    }

    [Fact]
    public void TheKeysAreTheOnesWindowsReads()
    {
        Assert.Equal(@"Software\Microsoft\Windows\CurrentVersion\Run", LaunchAtLogin.RunKey);
        Assert.Equal(@"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run", LaunchAtLogin.ApprovedKey);
        using var registry = new PlatformTestRegistry();
        // The tests work under a key of their own, never under the user's real one.
        Assert.StartsWith(@"HKEY_CURRENT_USER\Software\Vault Tests\", registry.Root.Name, StringComparison.Ordinal);
    }

    [Fact]
    public void RegisteringWritesTheQuotedProgramPathAndUnregisteringRemovesIt()
    {
        using var registry = new PlatformTestRegistry();
        var login = new LaunchAtLogin(registry.Root, "Vault", Program);
        Assert.Equal(LaunchAtLoginStatus.NotRegistered, login.Status);
        login.Unregister(); // Nothing there: not an error.

        login.Register();
        Assert.Equal("\"" + Program + "\"", RunValue(registry.Root));
        using (var run = registry.Root.OpenSubKey(LaunchAtLogin.RunKey)!)
        {
            Assert.Equal(RegistryValueKind.String, run.GetValueKind("Vault"));
        }
        Assert.Equal(LaunchAtLoginStatus.Enabled, login.Status);
        login.Register();
        Assert.Equal(LaunchAtLoginStatus.Enabled, login.Status);
        // The same program, written differently.
        Assert.Equal(LaunchAtLoginStatus.Enabled, new LaunchAtLogin(registry.Root, "Vault", Program.ToUpperInvariant()).Status);
        Assert.Equal(LaunchAtLoginStatus.Enabled, new LaunchAtLogin(registry.Root, "Vault", @"C:\Program Files\Vault\.\Vault.exe").Status);
        // The test app has an entry of its own.
        Assert.Equal(LaunchAtLoginStatus.NotRegistered, new LaunchAtLogin(registry.Root, "Vault Test", Program).Status);

        login.Unregister();
        Assert.Null(RunValue(registry.Root));
        Assert.Equal(LaunchAtLoginStatus.NotRegistered, login.Status);
    }

    [Fact]
    public void TheUsersOffSwitchInWindowsSettingsIsRespected()
    {
        using var registry = new PlatformTestRegistry();
        var login = new LaunchAtLogin(registry.Root, "Vault", Program);
        login.Register();

        // What Windows writes when the user switches the entry off in Settings > Apps > Startup (or Task Manager).
        SetApproved(registry.Root, 0x03, 0, 0, 0, 0x10, 0x20, 0x30, 0x40, 0x50, 0x60, 0x70, 0x01);
        Assert.Equal(LaunchAtLoginStatus.RequiresApproval, login.Status);
        // Registering again does not overrule the user.
        login.Register();
        Assert.Equal(LaunchAtLoginStatus.RequiresApproval, login.Status);
        SetApproved(registry.Root, 0x07, 0, 0, 0);
        Assert.Equal(LaunchAtLoginStatus.RequiresApproval, login.Status);
        // Switched on again.
        SetApproved(registry.Root, 0x02, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0);
        Assert.Equal(LaunchAtLoginStatus.Enabled, login.Status);
        SetApproved(registry.Root, 0x06);
        Assert.Equal(LaunchAtLoginStatus.Enabled, login.Status);
        SetApproved(registry.Root);
        Assert.Equal(LaunchAtLoginStatus.Enabled, login.Status);

        // Removing the entry removes the choice with it, so a later registration starts enabled.
        SetApproved(registry.Root, 0x03, 0, 0, 0);
        login.Unregister();
        using (var approved = registry.Root.OpenSubKey(LaunchAtLogin.ApprovedKey)!)
        {
            Assert.Null(approved.GetValue("Vault"));
        }
        login.Register();
        Assert.Equal(LaunchAtLoginStatus.Enabled, login.Status);
    }

    [Fact]
    public void AnEntryForAnotherProgramIsNotOurs()
    {
        using var registry = new PlatformTestRegistry();
        var login = new LaunchAtLogin(registry.Root, "Vault", Program);
        using (var run = registry.Root.CreateSubKey(LaunchAtLogin.RunKey, writable: true))
        {
            // An older copy installed elsewhere.
            run.SetValue("Vault", "\"D:\\Old\\Vault.exe\"");
            Assert.Equal(LaunchAtLoginStatus.NotRegistered, login.Status);
            // Without quotes and with an argument.
            run.SetValue("Vault", @"C:\Tools\Vault.exe --hidden");
            Assert.Equal(LaunchAtLoginStatus.Enabled, new LaunchAtLogin(registry.Root, "Vault", @"C:\Tools\Vault.exe").Status);
            // Not text at all.
            run.SetValue("Vault", 5, RegistryValueKind.DWord);
            Assert.Equal(LaunchAtLoginStatus.NotRegistered, login.Status);
            // A path with a variable is not expanded and so is not this program.
            run.SetValue("Vault", "\"%ProgramFiles%\\Vault\\Vault.exe\"", RegistryValueKind.ExpandString);
            Assert.Equal(LaunchAtLoginStatus.NotRegistered, login.Status);
        }
        // Registering replaces it.
        login.Register();
        Assert.Equal(LaunchAtLoginStatus.Enabled, login.Status);
        Assert.Equal("\"" + Program + "\"", RunValue(registry.Root));
    }

    [Fact]
    public void WithoutAProgramPathTheServiceIsUnavailable()
    {
        using var registry = new PlatformTestRegistry();
        foreach (var path in new[] { null, "", "Vault.exe", @"..\Vault.exe" })
        {
            var login = new LaunchAtLogin(registry.Root, "Vault", path);
            Assert.Equal(LaunchAtLoginStatus.NotFound, login.Status);
            _ = Assert.Throws<LaunchAtLoginException>(login.Register);
            login.Unregister();
        }
        Assert.Null(registry.Root.OpenSubKey(LaunchAtLogin.RunKey));
        Assert.Throws<ArgumentException>(() => new LaunchAtLogin(registry.Root, "", Program));
        Assert.Throws<ArgumentNullException>(() => new LaunchAtLogin(null!, "Vault", Program));
    }

    [Fact]
    public void ARegistryThatCannotBeUsedIsReportedNotThrownFromStatus()
    {
        var registry = new PlatformTestRegistry();
        var login = new LaunchAtLogin(registry.Root, "Vault", Program);
        registry.Dispose();
        Assert.Equal(LaunchAtLoginStatus.NotFound, login.Status);
        var error = Assert.Throws<LaunchAtLoginException>(login.Register);
        Assert.NotNull(error.InnerException);
        _ = Assert.Throws<LaunchAtLoginException>(login.Unregister);
    }

    [Fact]
    public void TheTextsUnderTheSwitch()
    {
        // SettingsView.swift loginDescription, in Windows words.
        Assert.Equal("Enabled for this Windows user.", LaunchAtLogin.Describe(LaunchAtLoginStatus.Enabled));
        Assert.Equal("Waiting to be switched on in Windows Settings > Apps > Startup.", LaunchAtLogin.Describe(LaunchAtLoginStatus.RequiresApproval));
        Assert.Equal("Launch service unavailable for this app.", LaunchAtLogin.Describe(LaunchAtLoginStatus.NotFound));
        Assert.Equal("Off", LaunchAtLogin.Describe(LaunchAtLoginStatus.NotRegistered));
        Assert.Equal("Status unavailable", LaunchAtLogin.Describe((LaunchAtLoginStatus)99));
    }

    [Theory]
    [InlineData("\"C:\\a b\\x.exe\" --flag", "C:\\a b\\x.exe")]
    [InlineData("  \"C:\\a b\\x.exe\"  ", "C:\\a b\\x.exe")]
    [InlineData("C:\\x.exe --flag", "C:\\x.exe")]
    [InlineData("C:\\x.exe", "C:\\x.exe")]
    [InlineData("", null)]
    [InlineData("   ", null)]
    [InlineData("\"unterminated", null)]
    [InlineData("\"\"", null)]
    public void TheProgramOfAStartupCommand(string command, string? program) =>
        Assert.Equal(program, LaunchAtLogin.ExecutableOf(command));

    [Fact]
    public void AnOddFirstByteMeansSwitchedOff()
    {
        Assert.False(LaunchAtLogin.IsSwitchedOff(null));
        Assert.False(LaunchAtLogin.IsSwitchedOff([]));
        Assert.False(LaunchAtLogin.IsSwitchedOff([2]));
        Assert.False(LaunchAtLogin.IsSwitchedOff([6, 1, 1]));
        Assert.True(LaunchAtLogin.IsSwitchedOff([3]));
        Assert.True(LaunchAtLogin.IsSwitchedOff([7, 0, 0]));
    }
}

public sealed class PlatformUrlSchemeTests
{
    private const string Program = @"C:\Program Files\Vault\Vault.exe";

    [Fact]
    public void RegisteringMakesTheSchemeStartThisProgram()
    {
        using var registry = new PlatformTestRegistry();
        var scheme = new UrlSchemeRegistration(registry.Root, "Vault-Test", Program);
        Assert.False(scheme.IsRegistered);
        Assert.False(scheme.Unregister());

        Assert.True(scheme.Register());
        Assert.True(scheme.Register());
        Assert.True(scheme.IsRegistered);
        using (var key = registry.Root.OpenSubKey(@"Software\Classes\vault-test")!)
        {
            Assert.Equal("URL:vault-test", key.GetValue(null));
            Assert.Equal("", key.GetValue("URL Protocol"));
            using var command = key.OpenSubKey(@"shell\open\command")!;
            Assert.Equal("\"" + Program + "\" \"%1\"", command.GetValue(null));
        }

        // A copy installed elsewhere does not see it as its own and does not remove it.
        var elsewhere = new UrlSchemeRegistration(registry.Root, "vault-test", @"D:\Other\Vault.exe");
        Assert.False(elsewhere.IsRegistered);
        Assert.False(elsewhere.Unregister());
        Assert.True(scheme.IsRegistered);

        Assert.True(scheme.Unregister());
        Assert.False(scheme.IsRegistered);
        Assert.Null(registry.Root.OpenSubKey(@"Software\Classes\vault-test"));
    }

    [Fact]
    public void WithoutAProgramPathNothingIsWritten()
    {
        using var registry = new PlatformTestRegistry();
        var scheme = new UrlSchemeRegistration(registry.Root, "vault", null);
        Assert.False(scheme.Register());
        Assert.False(scheme.IsRegistered);
        Assert.Null(registry.Root.OpenSubKey(@"Software\Classes"));
    }

    [Theory]
    [InlineData("vault", true)]
    [InlineData("vault-test", true)]
    [InlineData("a+b.c-1", true)]
    [InlineData("", false)]
    [InlineData(null, false)]
    [InlineData("1vault", false)]
    [InlineData("vault test", false)]
    [InlineData("vault\\shell", false)]
    [InlineData("vault:", false)]
    [InlineData("väult", false)]
    public void OnlyARealSchemeNameBecomesARegistryKey(string? scheme, bool valid)
    {
        Assert.Equal(valid, UrlSchemeRegistration.IsValidScheme(scheme));
        using var registry = new PlatformTestRegistry();
        if (valid) _ = new UrlSchemeRegistration(registry.Root, scheme!, Program);
        else _ = Assert.Throws<ArgumentException>(() => new UrlSchemeRegistration(registry.Root, scheme!, Program));
        Assert.False(UrlSchemeRegistration.IsValidScheme(new string('a', 65)));
    }

    [Fact]
    public void TheMainWindowAddressIsRecognisedOnTheCommandLine()
    {
        Assert.True(UrlSchemeRegistration.IsMainWindowRequest(["vault://main"], "vault"));
        Assert.True(UrlSchemeRegistration.IsMainWindowRequest(["--flag", "VAULT://MAIN"], "vault"));
        Assert.True(UrlSchemeRegistration.IsMainWindowRequest(["vault://main/"], "vault"));
        Assert.True(UrlSchemeRegistration.IsMainWindowRequest(["vault://main?from=tray"], "vault"));
        Assert.True(UrlSchemeRegistration.IsMainWindowRequest(["vault-test://main#x"], "vault-test"));
        Assert.False(UrlSchemeRegistration.IsMainWindowRequest(["vault://mainframe"], "vault"));
        Assert.False(UrlSchemeRegistration.IsMainWindowRequest(["vault://other"], "vault"));
        Assert.False(UrlSchemeRegistration.IsMainWindowRequest(["vault-test://main"], "vault"));
        Assert.False(UrlSchemeRegistration.IsMainWindowRequest(["x vault://main"], "vault"));
        Assert.False(UrlSchemeRegistration.IsMainWindowRequest([], "vault"));
        Assert.False(UrlSchemeRegistration.IsMainWindowRequest(["vault://main"], null));
        Assert.False(UrlSchemeRegistration.IsMainWindowRequest(["://main"], ""));
    }
}

public sealed class PlatformAppInfoTests
{
    private const string VaultInfo = """
        {"CFBundleDevelopmentRegion":"en","CFBundleExecutable":"Vault","CFBundleIdentifier":"local.vault","CFBundleName":"Vault",
         "CFBundlePackageType":"APPL","CFBundleShortVersionString":"0.1.0","CFBundleVersion":"7","LSUIElement":false,
         "CFBundleURLTypes":[{"CFBundleURLName":"local.vault","CFBundleURLSchemes":["vault"]}]}
        """;

    [Fact]
    public void TheInstalledAppDescribesItself()
    {
        using var folder = new PlatformTempFolder();
        _ = folder.File("Info.json", VaultInfo);
        var app = AppInfo.Load(folder.Path);

        Assert.Equal("local.vault", app.BundleIdentifier);
        Assert.False(app.IsTestApp);
        Assert.Equal("Vault", app.Name);
        Assert.Equal("0.1.0", app.ShortVersion);
        Assert.Equal("7", app.BuildVersion);
        Assert.Equal("vault", app.UrlScheme);
        Assert.Equal("vault://main", app.MainWindowUrl);
        Assert.Equal("APPL", app.InfoString("CFBundlePackageType"));
        Assert.Null(app.InfoString("LSUIElement")); // Not text.
        Assert.Equal("false", app.InfoValue("LSUIElement")!.ToJsonString());
        Assert.Null(app.InfoString("Missing"));
        Assert.Null(app.InfoValue("Missing"));
        // A copy: changing it does not change the app's information.
        var types = app.InfoValue("CFBundleURLTypes")!.AsArray();
        types.Clear();
        Assert.Equal("vault", app.UrlScheme);

        Assert.Equal(folder.Path, app.ExecutableFolder);
        Assert.Equal(Path.Combine(folder.Path, "Resources"), app.ResourcesFolder);
        Assert.Equal(Path.Combine(folder.Path, "Resources", "LoginAssist", "manifest.json"), app.Resource("LoginAssist", "manifest.json"));
        Assert.Equal(Path.Combine(folder.Path, "Resources"), app.Resource());
        Assert.Equal(Path.Combine(folder.Path, "VaultBrowserBridge.exe"), app.Helper("VaultBrowserBridge"));
        Assert.Equal(Path.Combine(folder.Path, "node.exe"), app.Helper("node.exe"));
    }

    [Fact]
    public void TheTestAppIsKnownByItsIdentifier()
    {
        using var folder = new PlatformTempFolder();
        _ = folder.File("Info.json", VaultInfo.Replace("\"local.vault\"", "\"local.vault.testing\"", StringComparison.Ordinal)
            .Replace("\"CFBundleName\":\"Vault\"", "\"CFBundleName\":\"Vault Test\"", StringComparison.Ordinal)
            .Replace("[\"vault\"]", "[\"vault-test\"]", StringComparison.Ordinal));
        var app = AppInfo.Load(folder.Path);
        Assert.Equal(AppInfo.TestBundleIdentifier, app.BundleIdentifier);
        Assert.True(app.IsTestApp);
        Assert.Equal("Vault Test", app.Name);
        Assert.Equal("vault-test://main", app.MainWindowUrl);
    }

    [Fact]
    public void WithoutInfoJsonTheAppIsLikeASwiftProgramOutsideABundle()
    {
        using var folder = new PlatformTempFolder();
        var app = AppInfo.Load(folder.Path);
        Assert.Null(app.BundleIdentifier);
        Assert.False(app.IsTestApp);
        Assert.Equal("Vault", app.Name);
        Assert.Null(app.ShortVersion);
        Assert.Null(app.BuildVersion);
        Assert.Null(app.UrlScheme);
        Assert.Null(app.MainWindowUrl);
        // The settings screen: Bundle.main.object(forInfoDictionaryKey: "CFBundleShortVersionString") as? String ?? "0.1.0".
        Assert.Equal("0.1.0", app.ShortVersion ?? "0.1.0");

        // Present but without the values, or with values of another kind.
        _ = folder.File("Info.json", "{\"CFBundleName\":\"\",\"CFBundleVersion\":7,\"CFBundleURLTypes\":[{\"CFBundleURLSchemes\":[]}]}");
        var odd = AppInfo.Load(folder.Path);
        Assert.Equal("Vault", odd.Name);
        Assert.Null(odd.BuildVersion);
        Assert.Null(odd.UrlScheme);

        Assert.Same(AppInfo.Current, AppInfo.Current);
        Assert.True(Path.IsPathFullyQualified(AppInfo.Current.ExecutableFolder));
        Assert.Throws<ArgumentException>(() => AppInfo.Load(""));
    }

    [Fact]
    public void TheKeysReadAreTheKeysOfTheMacAppsInfoPlist()
    {
        var plist = File.ReadAllText(Path.Combine(RepoPaths.Root, "Resources", "Info.plist"));
        foreach (var key in new[] { "CFBundleIdentifier", "CFBundleName", "CFBundleShortVersionString", "CFBundleVersion", "CFBundleURLTypes", "CFBundleURLSchemes" })
        {
            Assert.Contains("<key>" + key + "</key>", plist, StringComparison.Ordinal);
        }
    }
}

public sealed class PlatformShellTests : IDisposable
{
    private sealed class Recorder : IShellLauncher
    {
        public List<string> Opened { get; } = [];
        public List<string> Selected { get; } = [];
        public bool Answer { get; set; } = true;
        public ApartmentState OpenedOn { get; private set; } = ApartmentState.Unknown;
        public int OpenedOnThread { get; private set; }

        public bool Open(string target)
        {
            lock (Opened) Opened.Add(target);
            OpenedOn = Thread.CurrentThread.GetApartmentState();
            OpenedOnThread = Environment.CurrentManagedThreadId;
            return Answer;
        }

        public bool Select(string path)
        {
            lock (Selected) Selected.Add(path);
            return Answer;
        }
    }

    private readonly IShellLauncher original = Shell.Launcher;
    private readonly Recorder recorder = new();

    public PlatformShellTests() => Shell.Launcher = recorder;

    public void Dispose() => Shell.Launcher = original;

    [Fact]
    public async Task OnlyHttpsAddressesReachTheBrowser()
    {
        Assert.True(await Shell.OpenInDefaultBrowserAsync(new Uri("https://steamcommunity.com/profiles/76561198000000000")));
        Assert.True(await Shell.OpenInDefaultBrowserAsync(new Uri("https://example.com/a b?q=\"x\"&r=<y>")));
        Assert.Equal(["https://steamcommunity.com/profiles/76561198000000000", "https://example.com/a%20b?q=%22x%22&r=%3Cy%3E"], recorder.Opened);
        // Off the user-interface thread, on a thread prepared for the shell.
        Assert.Equal(ApartmentState.STA, recorder.OpenedOn);
        Assert.NotEqual(Environment.CurrentManagedThreadId, recorder.OpenedOnThread);

        foreach (var refused in new[]
        {
            "http://example.com/", "file:///C:/Windows/System32/calc.exe", "ms-settings:privacy", "javascript:alert(1)",
            "ftp://example.com/", "steam://run/440", "vault://main", "mailto:a@example.com", "C:\\Windows\\System32\\calc.exe",
            "\\\\server\\share\\run.exe",
        })
        {
            Assert.True(Uri.TryCreate(refused, UriKind.RelativeOrAbsolute, out var url), refused);
            Assert.False(Shell.IsWebAddress(url), refused);
            Assert.False(await Shell.OpenInDefaultBrowserAsync(url), refused);
        }
        Assert.False(Shell.IsWebAddress(null));
        Assert.False(Shell.IsWebAddress(new Uri("/relative", UriKind.Relative)));
        Assert.False(Shell.IsWebAddress(new Uri("https://example.com/" + new string('a', 2100))));
        Assert.Equal(2, recorder.Opened.Count);
        await Assert.ThrowsAsync<ArgumentNullException>(() => Shell.OpenInDefaultBrowserAsync(null!));

        // Windows has no browser, or refuses: reported, not thrown.
        recorder.Answer = false;
        Assert.False(await Shell.OpenInDefaultBrowserAsync(new Uri("https://example.com/")));
    }

    [Fact]
    public async Task OnlyAnExistingFolderIsOpenedAndNeverAFile()
    {
        using var folder = new PlatformTempFolder();
        var file = folder.File("run me.cmd", "exit 1");
        var inner = folder.Folder("Account files");

        Assert.True(await Shell.OpenFolderAsync(inner));
        Assert.True(await Shell.OpenFolderAsync(inner + "\\"));
        Assert.True(await Shell.OpenFolderAsync(Path.Combine(inner, "..", "Account files")));
        // The closing backslash makes it a folder for Windows whatever a file of that name might be.
        Assert.Equal([inner + "\\", inner + "\\", inner + "\\"], recorder.Opened);

        Assert.False(await Shell.OpenFolderAsync(file));
        Assert.False(await Shell.OpenFolderAsync(Path.Combine(folder.Path, "missing")));
        Assert.False(await Shell.OpenFolderAsync("Account files"));
        Assert.False(await Shell.OpenFolderAsync(""));
        Assert.False(await Shell.OpenFolderAsync("https://example.com/"));
        Assert.Equal(3, recorder.Opened.Count);
        Assert.Empty(recorder.Selected);
    }

    [Fact]
    public async Task AFileOrFolderIsRevealedOnlyIfItExists()
    {
        using var folder = new PlatformTempFolder();
        var file = folder.File("receipt.pdf", "pdf");
        var inner = folder.Folder("Inner");

        Assert.True(await Shell.RevealInFileExplorerAsync(file));
        Assert.True(await Shell.RevealInFileExplorerAsync(inner + "\\"));
        Assert.Equal([file, inner], recorder.Selected);

        Assert.False(await Shell.RevealInFileExplorerAsync(Path.Combine(folder.Path, "missing.pdf")));
        Assert.False(await Shell.RevealInFileExplorerAsync("receipt.pdf"));
        Assert.False(await Shell.RevealInFileExplorerAsync(""));
        Assert.Equal(2, recorder.Selected.Count);
        Assert.Empty(recorder.Opened);

        recorder.Answer = false;
        Assert.False(await Shell.RevealInFileExplorerAsync(file));
    }

    [Fact]
    public async Task TheStartupAppsPageOfWindowsSettingsIsOpenedByItsAddress()
    {
        Assert.True(await Shell.OpenStartupAppsSettingsAsync());
        Assert.Equal(["ms-settings:startupapps"], recorder.Opened);
    }

    [Fact]
    public void AnInstalledProgramIsFoundByItsRegisteredName()
    {
        using var folder = new PlatformTempFolder();
        using var user = new PlatformTestRegistry();
        using var machine = new PlatformTestRegistry();
        var chrome = folder.File("chrome.exe");
        var edge = folder.File("msedge.exe");
        const string AppPaths = @"Software\Microsoft\Windows\CurrentVersion\App Paths\";
        using (var key = machine.Root.CreateSubKey(AppPaths + "chrome.exe"))
        {
            key.SetValue(null, chrome);
        }
        using (var key = machine.Root.CreateSubKey(AppPaths + "msedge.exe"))
        {
            key.SetValue(null, "\"" + edge + "\"");
        }
        using (var key = machine.Root.CreateSubKey(AppPaths + "gone.exe"))
        {
            key.SetValue(null, Path.Combine(folder.Path, "gone.exe"));
        }
        using (var key = machine.Root.CreateSubKey(AppPaths + "relative.exe"))
        {
            key.SetValue(null, "chrome.exe");
        }
        RegistryKey[] roots = [user.Root, machine.Root];

        Assert.Equal(chrome, Shell.FindApplication("chrome.exe", roots));
        Assert.Equal(edge, Shell.FindApplication("msedge.exe", roots));
        Assert.Null(Shell.FindApplication("gone.exe", roots));
        Assert.Null(Shell.FindApplication("relative.exe", roots));
        Assert.Null(Shell.FindApplication("firefox.exe", roots));
        // A name, never a path into the registry.
        Assert.Null(Shell.FindApplication(@"..\App Paths\chrome.exe", roots));
        Assert.Null(Shell.FindApplication("sub/chrome.exe", roots));

        // The user's own installation comes first.
        var mine = folder.File("my chrome.exe");
        using (var key = user.Root.CreateSubKey(AppPaths + "chrome.exe"))
        {
            key.SetValue(null, mine);
        }
        Assert.Equal(mine, Shell.FindApplication("chrome.exe", roots));
        Assert.Throws<ArgumentException>(() => Shell.FindApplication("", roots));
        // The real registry can be asked without an error, whatever is installed.
        var real = Shell.FindApplication("no-such-program-" + Guid.NewGuid().ToString("N") + ".exe");
        Assert.Null(real);
    }
}

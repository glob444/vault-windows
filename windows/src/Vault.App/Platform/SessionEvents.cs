namespace Vault.App.Platform;

/// <summary>Why Windows is ending the session (sign-out, shutdown, restart).</summary>
/// <param name="IsLogoff">The user is signing out; otherwise the PC is shutting down or restarting.</param>
/// <param name="IsCritical">Windows will end the program even if it does not answer.</param>
/// <param name="IsApplicationRestart">An installer asked the program to close so that it can replace its files.</param>
public sealed record SessionEndingInfo(bool IsLogoff, bool IsCritical, bool IsApplicationRestart);

/// <summary>Which event asked for the vault to be locked.</summary>
public enum LockTrigger
{
    /// <summary>The PC is going to sleep or hibernating (<c>NSWorkspace.willSleepNotification</c>).</summary>
    Suspend,

    /// <summary>The display was switched off to save power (<c>NSWorkspace.screensDidSleepNotification</c>).</summary>
    DisplayOff,

    /// <summary>Another user took over the screen, or the remote session was disconnected (<c>NSWorkspace.sessionDidResignActiveNotification</c>).</summary>
    SessionSwitchedAway,

    /// <summary>The user locked Windows (Win+L, lock on idle). macOS has no notification the Swift app listens to for this.</summary>
    SessionLocked,
}

/// <summary>
/// The session and power notifications of <c>NSWorkspace.shared.notificationCenter</c>, as one object.
/// Create it on the user-interface thread; every event is raised on that thread, from inside the
/// Windows message, so a handler that locks the vault has finished before the PC sleeps. Dispose it on exit.
/// </summary>
/// <remarks>
/// Windows repeats some notifications; each event here is raised once per real change (one
/// <see cref="Suspending"/> per sleep, one <see cref="Resumed"/> per wake, display events only when the
/// state changes, and nothing for the state reported at start).
/// </remarks>
public sealed unsafe class SessionEvents : IDisposable
{
    private readonly HiddenWindow window;
    private nint suspendRegistration;
    private nint displayRegistration;
    private bool sessionRegistered;
    private bool suspended;
    private bool? displayOn;
    private bool ending;
    private bool disposed;

    public SessionEvents()
    {
        window = new HiddenWindow("Vault session events", OnMessage);
        try
        {
            sessionRegistered = AppNative.WTSRegisterSessionNotification(window.Handle, AppNative.NotifyForThisSession);
            if (!sessionRegistered) throw AppNative.LastError("WTSRegisterSessionNotification");
            suspendRegistration = AppNative.RegisterSuspendResumeNotification(window.Handle, AppNative.DeviceNotifyWindowHandle);
            if (suspendRegistration == 0) throw AppNative.LastError("RegisterSuspendResumeNotification");
            var setting = AppNative.SessionDisplayStatus;
            displayRegistration = AppNative.RegisterPowerSettingNotification(window.Handle, &setting, AppNative.DeviceNotifyWindowHandle);
            if (displayRegistration == 0) throw AppNative.LastError("RegisterPowerSettingNotification");
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    /// <summary>The PC is about to sleep or hibernate (<c>willSleepNotification</c>). Handlers have about two seconds.</summary>
    public event EventHandler? Suspending;

    /// <summary>The PC woke up (<c>didWakeNotification</c>).</summary>
    public event EventHandler? Resumed;

    /// <summary>The display of this session went dark (<c>screensDidSleepNotification</c>).</summary>
    public event EventHandler? DisplayOff;

    /// <summary>The display came back (<c>screensDidWakeNotification</c>).</summary>
    public event EventHandler? DisplayOn;

    /// <summary>The user locked Windows.</summary>
    public event EventHandler? SessionLocked;

    /// <summary>The user unlocked Windows.</summary>
    public event EventHandler? SessionUnlocked;

    /// <summary>The session left the screen: fast user switching, or a remote session was disconnected (<c>sessionDidResignActiveNotification</c>).</summary>
    public event EventHandler? SessionSwitchedAway;

    /// <summary>The session is on a screen again (<c>sessionDidBecomeActiveNotification</c>).</summary>
    public event EventHandler? SessionSwitchedBack;

    /// <summary>
    /// The user is signing out or the PC is shutting down. Raised once, at the first sign of it; save now
    /// (the Swift app flushes its history on <c>NSApplication.willTerminateNotification</c>). Windows
    /// allows about five seconds.
    /// </summary>
    public event EventHandler<SessionEndingInfo>? SessionEnding;

    /// <summary>The sign-out or shutdown announced by <see cref="SessionEnding"/> was called off; the app keeps running.</summary>
    public event EventHandler? SessionEndCancelled;

    /// <summary>
    /// Raised together with <see cref="Suspending"/>, <see cref="DisplayOff"/>, <see cref="SessionSwitchedAway"/>
    /// and <see cref="SessionLocked"/>: everything after which nobody may be at the PC. The handler does what
    /// VaultSecurity.swift does: lock when the "lock on sleep" preference is on.
    /// </summary>
    public event EventHandler<LockTrigger>? LockRequested;

    /// <summary>Whether the display of this session is on; true until Windows reports otherwise.</summary>
    public bool IsDisplayOn => displayOn ?? true;

    /// <summary>The handle of the receiving window, for tests that send it messages.</summary>
    internal nint Handle => window.Handle;

    private nint OnMessage(int message, nint wParam, nint lParam, ref bool handled)
    {
        switch (message)
        {
            case AppNative.WmWtsSessionChange:
                OnSessionChange(wParam.ToInt32());
                break;
            case AppNative.WmPowerBroadcast:
                OnPower(wParam.ToInt32(), lParam);
                break;
            case AppNative.WmQueryEndSession:
                OnEnding(lParam);
                break;
            case AppNative.WmEndSession:
                if (wParam != 0)
                {
                    OnEnding(lParam);
                }
                else if (ending)
                {
                    ending = false;
                    SessionEndCancelled?.Invoke(this, EventArgs.Empty);
                }
                break;
            default:
                break;
        }
        // Never marked handled: the default answers (agree to end the session, allow sleep) stay.
        return 0;
    }

    private void OnSessionChange(int change)
    {
        switch (change)
        {
            case AppNative.WtsSessionLock:
                SessionLocked?.Invoke(this, EventArgs.Empty);
                LockRequested?.Invoke(this, LockTrigger.SessionLocked);
                break;
            case AppNative.WtsSessionUnlock:
                SessionUnlocked?.Invoke(this, EventArgs.Empty);
                break;
            case AppNative.WtsConsoleDisconnect:
            case AppNative.WtsRemoteDisconnect:
                SessionSwitchedAway?.Invoke(this, EventArgs.Empty);
                LockRequested?.Invoke(this, LockTrigger.SessionSwitchedAway);
                break;
            case AppNative.WtsConsoleConnect:
            case AppNative.WtsRemoteConnect:
                SessionSwitchedBack?.Invoke(this, EventArgs.Empty);
                break;
            default:
                break;
        }
    }

    private void OnPower(int kind, nint data)
    {
        switch (kind)
        {
            case AppNative.PbtApmSuspend:
                if (suspended) break;
                suspended = true;
                Suspending?.Invoke(this, EventArgs.Empty);
                LockRequested?.Invoke(this, LockTrigger.Suspend);
                break;
            case AppNative.PbtApmResumeAutomatic:
            case AppNative.PbtApmResumeSuspend:
                if (!suspended) break;
                suspended = false;
                Resumed?.Invoke(this, EventArgs.Empty);
                break;
            case AppNative.PbtPowerSettingChange:
                if (data == 0) break;
                var setting = (AppNative.PowerBroadcastSetting*)data;
                if (setting->PowerSetting != AppNative.SessionDisplayStatus || setting->DataLength < sizeof(uint)) break;
                // 0: off, 1: on, 2: dimmed (still showing).
                OnDisplay(*(uint*)&setting->Data != 0);
                break;
            default:
                break;
        }
    }

    private void OnDisplay(bool on)
    {
        var before = displayOn;
        displayOn = on;
        // The first notification only reports the state at registration.
        if (before is null || before == on) return;
        if (on)
        {
            DisplayOn?.Invoke(this, EventArgs.Empty);
        }
        else
        {
            DisplayOff?.Invoke(this, EventArgs.Empty);
            LockRequested?.Invoke(this, LockTrigger.DisplayOff);
        }
    }

    private void OnEnding(nint reason)
    {
        if (ending) return;
        ending = true;
        var flags = unchecked((uint)reason.ToInt64());
        SessionEnding?.Invoke(this, new SessionEndingInfo(
            IsLogoff: (flags & 0x80000000) != 0,
            IsCritical: (flags & 0x40000000) != 0,
            IsApplicationRestart: (flags & 0x00000001) != 0));
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        if (displayRegistration != 0) _ = AppNative.UnregisterPowerSettingNotification(displayRegistration);
        if (suspendRegistration != 0) _ = AppNative.UnregisterSuspendResumeNotification(suspendRegistration);
        if (sessionRegistered) _ = AppNative.WTSUnRegisterSessionNotification(window.Handle);
        displayRegistration = 0;
        suspendRegistration = 0;
        sessionRegistered = false;
        window.Dispose();
    }
}

/// <summary>
/// Time that only moves forwards, for measuring how long ago something happened. Both clocks start at
/// boot and are unaffected by changes to the wall clock.
/// </summary>
public static class MonotonicClock
{
    /// <summary>
    /// Seconds since boot <b>including</b> the time the PC was asleep: Swift's <c>ContinuousClock</c>. Use it
    /// where VaultSecurity.swift does (idle time before auto-lock, age of a copied secret), so a PC that
    /// slept for an hour counts as an hour idle.
    /// </summary>
    public static double ContinuousSeconds
    {
        get
        {
            AppNative.QueryInterruptTime(out var ticks);
            return ticks / 10_000_000.0;
        }
    }

    /// <summary>
    /// Seconds since boot <b>without</b> the time asleep: <c>ProcessInfo.processInfo.systemUptime</c>, which
    /// the overlays use for short-lived state (a few seconds).
    /// </summary>
    public static double UptimeSeconds =>
        AppNative.QueryUnbiasedInterruptTime(out var ticks) ? ticks / 10_000_000.0 : ContinuousSeconds;
}

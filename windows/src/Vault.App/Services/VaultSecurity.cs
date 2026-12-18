using Vault.App.Platform;
using Vault.Core;

namespace Vault.App;

// Port of Sources/VaultApp/VaultSecurity.swift.

/// <summary>
/// What an <c>LAContext</c> is after <c>evaluatePolicy</c> succeeded: the proof, handed to
/// <c>KeychainKey.Load</c> and <c>KeychainKey.Create</c>, that the owner has just been asked.
/// </summary>
public sealed class UserPresenceContext : IUserPresenceContext
{
    /// <summary>When the prompt succeeded (<see cref="MonotonicClock.ContinuousSeconds"/>).</summary>
    public double VerifiedAt { get; } = MonotonicClock.ContinuousSeconds;
}

/// <summary>
/// Idle lock, lock on sleep and clipboard clearing. Owned lazily by the model
/// (<see cref="VaultModel.Security"/>); disposed by <see cref="VaultModel.Dispose"/>.
/// </summary>
public sealed class VaultSecurity : IDisposable
{
    private static IUserPresence? userPresence;

    /// <summary>
    /// Whether Vault asks for Windows Hello (or the Windows password) at unlock and before sensitive actions.
    /// Off for now, at the owner's request: Vault is used as a simple tool, so it opens and acts without a
    /// prompt. Set it to true to bring the prompts back; <see cref="WindowsUserPresence"/> is unchanged.
    /// The vault key stays in Windows Credential Manager either way.
    /// </summary>
    public const bool AsksForWindowsHello = false;

    /// <summary>
    /// The prompt behind <see cref="AuthenticateAsync"/> and unlock: Windows Hello, or the Windows password, or
    /// none while <see cref="AsksForWindowsHello"/> is off.
    /// </summary>
    public static IUserPresence UserPresence
    {
        get => userPresence ??= AsksForWindowsHello ? new WindowsUserPresence() : new NoUserPresence();
        set => userPresence = value;
    }

    /// <summary>
    /// Swift's <c>static func authenticate(reason:) async throws -> Bool</c>: asks the owner, with no
    /// reuse of an earlier prompt. Returns true, or throws <see cref="UserPresenceError"/> (whose
    /// <c>IsCancellation</c> is Swift's LAError userCancel, appCancel and systemCancel).
    /// </summary>
    /// <remarks>
    /// Swift sets <c>touchIDAuthenticationAllowableReuseDuration = 0</c> here and 10 seconds at unlock: on a
    /// Mac a fingerprint that has just unlocked the Mac itself may also open the vault. Windows has nothing
    /// to reuse: Windows Hello and the password dialog ask every time they are called, and signing in to
    /// Windows leaves no proof an app could accept. So on Windows an approval is never reused, here and at
    /// unlock alike; each call shows one prompt.
    /// </remarks>
    public static Task<bool> AuthenticateAsync(string reason) => UserPresence.AuthenticateAsync(reason);

    /// <summary>How long to wait before asking Windows again for the sleep and lock notifications.</summary>
    internal const double SessionRetrySeconds = 10;

    /// <summary>After this many failures in a row the owner is told that lock on sleep does not work.</summary>
    internal const int SessionFailuresBeforeWarning = 3;

    private readonly VaultModel model;
    private readonly Func<double> clock;
    private readonly Func<SessionEvents> makeSession;
    private double lastActivity;
    private double? copiedAt;
    private int? ownedClipboardChange;
    // Windows addition: a clear that was due while another program held the clipboard open.
    private bool clearOwed;
    private AppActivityMonitor? monitor;
    private SessionEvents? session;
    private double sessionTriedAt;
    private int sessionFailures;
    private bool disposed;

    /// <summary>
    /// Starts watching: activity in Vault's windows (<see cref="AppActivityMonitor"/>) and sleep, display
    /// off, session lock and user switch (<see cref="SessionEvents.LockRequested"/>), which lock the vault
    /// when <c>preferences.lockOnSleep</c> is on.
    /// </summary>
    public VaultSecurity(VaultModel model)
        : this(model, () => MonotonicClock.ContinuousSeconds, () => new AppActivityMonitor(), () => new SessionEvents()) { }

    /// <summary>For tests: the clock (seconds that only move forwards) and the two Windows event sources.</summary>
    internal VaultSecurity(VaultModel model, Func<double> clock, Func<AppActivityMonitor?> makeMonitor, Func<SessionEvents> makeSession)
    {
        this.model = model ?? throw new ArgumentNullException(nameof(model));
        this.clock = clock ?? throw new ArgumentNullException(nameof(clock));
        ArgumentNullException.ThrowIfNull(makeMonitor);
        this.makeSession = makeSession ?? throw new ArgumentNullException(nameof(makeSession));
        lastActivity = clock();
        monitor = makeMonitor();
        if (monitor is not null) monitor.Activity += OnActivity;
        StartSessionEvents();
    }

    /// <summary>The session events in use; null while Windows refuses them (see <see cref="Tick"/>).</summary>
    internal SessionEvents? Session => session;

    public void Activity() => lastActivity = clock();

    public void Unlocked() => Activity();

    /// <summary><paramref name="changeCount"/> is what <see cref="IPasteboard.SetString"/> returned for Vault's own copy.</summary>
    public void Copied(int changeCount)
    {
        ownedClipboardChange = changeCount;
        copiedAt = clock();
        clearOwed = false;
    }

    public void PreferencesChanged()
    {
        // A newly enabled/changed idle period begins now, rather than locking
        // halfway through choosing the setting.
        Activity();
        ClearClipboardIfNeeded();
    }

    public void Locked() => ClearClipboardIfNeeded(locking: true);

    public void Tick()
    {
        if (disposed) return;
        if (session is null && clock() - sessionTriedAt >= SessionRetrySeconds) StartSessionEvents();
        ClearClipboardIfNeeded();
        // Idle lock would stop a running expander batch midway, leaving its
        // result uncertain. Manual lock and lock-on-sleep still apply.
        if (model.Backpacks.Values.Any(state => state.UsingItem)) Activity();
        if (VaultSecurityPolicy.ShouldLock(model.Unlocked, Elapsed(lastActivity), model.Preferences.AutoLockSeconds))
        {
            model.Lock();
        }
    }

    /// <summary>Stops the activity monitor and the session events. Windows addition (Swift relies on process exit).</summary>
    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        if (monitor is { } watching)
        {
            watching.Activity -= OnActivity;
            watching.Dispose();
            monitor = null;
        }
        if (session is { } events)
        {
            events.LockRequested -= OnLockRequested;
            events.Dispose();
            session = null;
        }
    }

    private void OnActivity(object? sender, EventArgs e) => Activity();

    /// <summary>
    /// Sleep, display off, user switch and Win+L. Runs inside the Windows message, so the vault is locked
    /// before the PC sleeps.
    /// </summary>
    private void OnLockRequested(object? sender, LockTrigger trigger)
    {
        if (disposed || !model.Preferences.LockOnSleep) return;
        model.Lock();
    }

    /// <summary>
    /// Windows addition. <c>NSWorkspace</c> observers cannot fail; the three Windows registrations can, and
    /// one of them (session notifications) is documented to fail while Windows is still starting its
    /// services, which is when an app that starts at sign-in runs. So a failure is tried again from
    /// <see cref="Tick"/> every <see cref="SessionRetrySeconds"/>, and when it lasts the owner is told once,
    /// because until it succeeds the vault does not lock when the PC sleeps or is locked.
    /// </summary>
    private void StartSessionEvents()
    {
        sessionTriedAt = clock();
        try
        {
            var events = makeSession();
            events.LockRequested += OnLockRequested;
            session = events;
            sessionFailures = 0;
        }
        catch (PlatformException error)
        {
            sessionFailures++;
            if (sessionFailures == SessionFailuresBeforeWarning)
            {
                model.ErrorMessage = "Vault cannot tell when this PC sleeps or is locked, so it will not lock itself then. "
                    + "Lock Vault by hand, or restart it. " + error.Message;
            }
        }
    }

    private double Elapsed(double since) => clock() - since;

    private void ClearClipboardIfNeeded(bool locking = false)
    {
        if (copiedAt is not { } copied || ownedClipboardChange is not { } owned) return;
        var pasteboard = model.Pasteboard;
        var current = pasteboard.ChangeCount;
        if (current != owned)
        {
            Forget();
            return;
        }
        if (clearOwed || VaultSecurityPolicy.ShouldClearClipboard(owned, current, Elapsed(copied), model.Preferences.ClearClipboardSeconds,
            locking, model.Preferences.ClearClipboardOnLock))
        {
            // Swift: pasteboard.clearContents(). Here the comparison and the clear are one step, so that
            // something copied in between is never wiped; and another program may hold the clipboard open.
            switch (pasteboard.ClearIfUnchanged(owned))
            {
                case PasteboardClearResult.Busy:
                    // Nothing was cleared: the secret is still there and still Vault's. The next tick tries
                    // again, also when this clear was due to locking and no time limit is set.
                    clearOwed = true;
                    break;
                default:
                    Forget();
                    break;
            }
        }
    }

    private void Forget()
    {
        ownedClipboardChange = null;
        copiedAt = null;
        clearOwed = false;
    }
}

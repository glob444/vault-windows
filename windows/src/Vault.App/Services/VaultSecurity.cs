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

    /// <summary>The prompt behind <see cref="AuthenticateAsync"/> and unlock: Windows Hello, or the Windows password.</summary>
    public static IUserPresence UserPresence
    {
        get => userPresence ??= new WindowsUserPresence();
        set => userPresence = value;
    }

    /// <summary>
    /// Swift's <c>static func authenticate(reason:) async throws -> Bool</c>: asks the owner, with no
    /// reuse of an earlier prompt. Returns true, or throws <see cref="UserPresenceError"/> (whose
    /// <c>IsCancellation</c> is Swift's LAError userCancel, appCancel and systemCancel).
    /// </summary>
    public static Task<bool> AuthenticateAsync(string reason) => throw new NotImplementedException();

    /// <summary>
    /// Starts watching: activity in Vault's windows (<see cref="AppActivityMonitor"/>) and sleep, display
    /// off, session lock and user switch (<see cref="SessionEvents.LockRequested"/>), which lock the vault
    /// when <c>preferences.lockOnSleep</c> is on.
    /// </summary>
    public VaultSecurity(VaultModel model) => throw new NotImplementedException();

    public void Activity() => throw new NotImplementedException();

    public void Unlocked() => throw new NotImplementedException();

    /// <summary><paramref name="changeCount"/> is what <see cref="IPasteboard.SetString"/> returned for Vault's own copy.</summary>
    public void Copied(int changeCount) => throw new NotImplementedException();

    public void PreferencesChanged() => throw new NotImplementedException();

    public void Locked() => throw new NotImplementedException();

    public void Tick() => throw new NotImplementedException();

    /// <summary>Stops the activity monitor and the session events. Windows addition (Swift relies on process exit).</summary>
    public void Dispose() => throw new NotImplementedException();
}

using System.Windows;
using System.Windows.Interop;

namespace Vault.App.Platform;

/// <summary>How a request to prove that the owner of the PC is present ended (the cases the Swift app tells apart for <c>LAContext</c>).</summary>
public enum UserPresenceStatus
{
    /// <summary>Windows verified the user (<c>evaluatePolicy</c> returned true).</summary>
    Success,

    /// <summary>The user closed the prompt, or the request was cancelled (<c>LAError.userCancel</c>, <c>.appCancel</c>, <c>.systemCancel</c>). Never shown as an error.</summary>
    Cancelled,

    /// <summary>The Windows account has neither Windows Hello nor a password that can be checked (<c>LAError.passcodeNotSet</c>).</summary>
    NotAvailable,

    /// <summary>Windows could not verify the user (<c>LAError.authenticationFailed</c> and every other error).</summary>
    Failed,

    /// <summary>Too many failed attempts; Windows refuses for now (<c>LAError.biometryLockout</c>).</summary>
    Lockout,
}

/// <summary>Which prompt Windows will show.</summary>
public enum UserPresenceMethod
{
    /// <summary>Windows Hello: face, fingerprint or PIN.</summary>
    WindowsHello,

    /// <summary>The Windows Security dialog asking for the account's own sign-in (password, PIN, security key).</summary>
    WindowsAccount,
}

/// <summary>The outcome of one request, with the sentence to show the user when it is not a success or a cancellation.</summary>
/// <param name="Status">What happened.</param>
/// <param name="Message">The text for the user (the counterpart of <c>error.localizedDescription</c>).</param>
public sealed record UserPresenceResult(UserPresenceStatus Status, string Message)
{
    public bool IsSuccess => Status == UserPresenceStatus.Success;

    /// <summary>True for the outcome the Swift app ignores silently.</summary>
    public bool IsCancellation => Status == UserPresenceStatus.Cancelled;

    internal static UserPresenceResult Success { get; } = new(UserPresenceStatus.Success, "Verified.");
    internal static UserPresenceResult Cancelled { get; } = new(UserPresenceStatus.Cancelled, "Authentication was cancelled.");

    internal static UserPresenceResult NotAvailable { get; } = new(UserPresenceStatus.NotAvailable,
        "Windows cannot verify that it is you: Windows Hello is not set up and this Windows account has no password. " +
        "Set up a PIN or a password in Windows Settings > Accounts > Sign-in options, then try again.");

    internal static UserPresenceResult Lockout { get; } = new(UserPresenceStatus.Lockout,
        "Too many failed attempts. Windows has locked sign-in for now; try again later.");

    internal static UserPresenceResult Failed(string detail) => new(UserPresenceStatus.Failed, detail);
}

/// <summary>
/// Thrown by <see cref="UserPresenceExtensions.AuthenticateAsync"/> for every outcome but success: the
/// counterpart of the <c>LAError</c> that <c>evaluatePolicy</c> throws. <see cref="Exception.Message"/> is the
/// text to show (<c>localizedDescription</c>).
/// </summary>
public sealed class UserPresenceError : Exception
{
    public UserPresenceError(UserPresenceResult result) : base(result?.Message)
    {
        ArgumentNullException.ThrowIfNull(result);
        Status = result.Status;
    }

    public UserPresenceStatus Status { get; }

    /// <summary>True where Swift tests <c>[.userCancel, .appCancel, .systemCancel].contains(error.code)</c>.</summary>
    public bool IsCancellation => Status == UserPresenceStatus.Cancelled;
}

/// <summary>
/// Proves that the person at the PC is its owner: the counterpart of
/// <c>LAContext.evaluatePolicy(.deviceOwnerAuthentication)</c>. The model takes this interface, so tests
/// inject <see cref="FixedUserPresence"/>.
/// </summary>
public interface IUserPresence
{
    /// <summary>Which prompt <see cref="VerifyAsync"/> would show now. Never throws.</summary>
    Task<UserPresenceMethod> GetMethodAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Shows the Windows prompt and reports how it ended. Call it on the user-interface thread; it never
    /// blocks that thread and never throws for an outcome (only for a null <paramref name="reason"/>).
    /// </summary>
    /// <param name="reason">
    /// What Vault is trying to do, as the end of a sentence: the Swift <c>localizedReason</c> unchanged
    /// (<c>"unlock Vault"</c>). The prompt shows "Vault is trying to unlock Vault."
    /// </param>
    /// <param name="owner">The window the prompt belongs to; null uses the active window of the app.</param>
    /// <param name="cancellationToken">
    /// Cancelling returns <see cref="UserPresenceStatus.Cancelled"/> at once. Windows offers no way to
    /// take its prompt off the screen, so it stays until the user closes it; its result is then discarded.
    /// </param>
    Task<UserPresenceResult> VerifyAsync(string reason, Window? owner = null, CancellationToken cancellationToken = default);
}

public static class UserPresenceExtensions
{
    /// <summary>
    /// The Swift shape <c>(String) async throws -&gt; Bool</c>: true when verified, otherwise throws
    /// <see cref="UserPresenceError"/>.
    /// </summary>
    public static async Task<bool> AuthenticateAsync(this IUserPresence presence, string reason, Window? owner = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(presence);
        var result = await presence.VerifyAsync(reason, owner, cancellationToken);
        return result.IsSuccess ? true : throw new UserPresenceError(result);
    }

    /// <summary>The sentence the prompt shows, as macOS composes it: "Vault is trying to unlock Vault."</summary>
    public static string PromptMessage(string appName, string reason)
    {
        ArgumentException.ThrowIfNullOrEmpty(appName);
        ArgumentNullException.ThrowIfNull(reason);
        var text = reason.Trim();
        if (text.Length == 0) return appName + " needs to verify that it is you.";
        var sentence = appName + " is trying to " + text;
        return text[^1] is '.' or '!' or '?' ? sentence : sentence + ".";
    }
}

/// <summary>
/// A stand-in that answers without any prompt, for tests and previews: the counterpart of the closures
/// <c>{ _ in true }</c> and <c>{ _ in false }</c> the Swift tests pass to the model.
/// </summary>
public sealed class FixedUserPresence : IUserPresence
{
    private readonly Func<string, UserPresenceResult> answer;
    private readonly List<string> reasons = [];

    public FixedUserPresence(UserPresenceStatus status) : this(_ => ResultFor(status)) { }

    public FixedUserPresence(Func<string, UserPresenceResult> answer)
    {
        ArgumentNullException.ThrowIfNull(answer);
        this.answer = answer;
    }

    /// <summary>Always verified.</summary>
    public static FixedUserPresence Allow() => new(UserPresenceStatus.Success);

    /// <summary>Always refused with <paramref name="status"/> (cancelled unless stated).</summary>
    public static FixedUserPresence Deny(UserPresenceStatus status = UserPresenceStatus.Cancelled) =>
        status == UserPresenceStatus.Success ? throw new ArgumentOutOfRangeException(nameof(status)) : new FixedUserPresence(status);

    /// <summary>The reasons asked for so far, in order.</summary>
    public IReadOnlyList<string> Reasons => reasons;

    public Task<UserPresenceMethod> GetMethodAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(UserPresenceMethod.WindowsHello);

    public Task<UserPresenceResult> VerifyAsync(string reason, Window? owner = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(reason);
        reasons.Add(reason);
        return Task.FromResult(cancellationToken.IsCancellationRequested ? UserPresenceResult.Cancelled : answer(reason));
    }

    private static UserPresenceResult ResultFor(UserPresenceStatus status) => status switch
    {
        UserPresenceStatus.Success => UserPresenceResult.Success,
        UserPresenceStatus.Cancelled => UserPresenceResult.Cancelled,
        UserPresenceStatus.NotAvailable => UserPresenceResult.NotAvailable,
        UserPresenceStatus.Lockout => UserPresenceResult.Lockout,
        _ => UserPresenceResult.Failed("Windows could not verify that it is you."),
    };
}

/// <summary>
/// No prompt at all: every request is verified at once. What Vault uses while
/// <see cref="VaultSecurity.AsksForWindowsHello"/> is off. Unlike <see cref="FixedUserPresence"/> it keeps nothing.
/// </summary>
public sealed class NoUserPresence : IUserPresence
{
    public Task<UserPresenceMethod> GetMethodAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(UserPresenceMethod.WindowsAccount);

    public Task<UserPresenceResult> VerifyAsync(string reason, Window? owner = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(reason);
        return Task.FromResult(cancellationToken.IsCancellationRequested ? UserPresenceResult.Cancelled : UserPresenceResult.Success);
    }
}

/// <summary>
/// A window that must stay open while a Windows prompt it owns is on the screen (the tray popup, which
/// otherwise closes as soon as another window becomes active).
/// </summary>
internal interface IPromptOwner
{
    /// <summary>Keeps the window open until the returned object is disposed.</summary>
    IDisposable HoldOpen();
}

/// <summary>
/// The real thing: Windows Hello when it is set up, otherwise the Windows Security dialog for the signed-in
/// account, whose answer Windows itself checks. See the README for the account configurations.
/// </summary>
public sealed class WindowsUserPresence : IUserPresence
{
    /// <summary>How often a wrong password may be re-entered in one request before it fails.</summary>
    internal const int MaximumCredentialAttempts = 3;

    private readonly IUserPresenceBackend backend;
    private readonly string appName;
    private readonly SemaphoreSlim oneAtATime = new(1, 1);

    public WindowsUserPresence() : this(new SystemUserPresenceBackend(), AppInfo.Current.Name) { }

    internal WindowsUserPresence(IUserPresenceBackend backend, string appName)
    {
        this.backend = backend;
        this.appName = appName;
    }

    public async Task<UserPresenceMethod> GetMethodAsync(CancellationToken cancellationToken = default) =>
        await backend.CheckHelloAsync() == HelloAvailability.Available ? UserPresenceMethod.WindowsHello : UserPresenceMethod.WindowsAccount;

    public async Task<UserPresenceResult> VerifyAsync(string reason, Window? owner = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(reason);
        // The prompt belongs to a window, and windows belong to the user-interface thread: called from
        // another thread, the work moves there.
        if (Application.Current?.Dispatcher is { HasShutdownStarted: false } dispatcher && !dispatcher.CheckAccess())
        {
            return await await dispatcher.InvokeAsync(() => VerifyAsync(reason, owner, cancellationToken));
        }
        var message = UserPresenceExtensions.PromptMessage(appName, reason);
        try
        {
            // One prompt at a time: a second request waits for the first prompt to close.
            await oneAtATime.WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            return UserPresenceResult.Cancelled;
        }
        // The prompt keeps its owner window and its turn until Windows closes it, also when the caller stops waiting.
        var work = PromptAsync(owner, message, cancellationToken);
        if (!cancellationToken.CanBeCanceled) return await work;

        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var registration = cancellationToken.Register(() => cancelled.TrySetResult());
        if (await Task.WhenAny(work, cancelled.Task) == work) return await work;
        // The prompt cannot be closed from here. Its result is observed and dropped.
        _ = work.ContinueWith(static finished => _ = finished.Exception, CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        return UserPresenceResult.Cancelled;
    }

    private async Task<UserPresenceResult> PromptAsync(Window? owner, string message, CancellationToken cancellationToken)
    {
        PromptOwner? ownerWindow = null;
        try
        {
            if (cancellationToken.IsCancellationRequested) return UserPresenceResult.Cancelled;
            ownerWindow = PromptOwner.Resolve(owner);
            return await VerifyCoreAsync(ownerWindow.Handle, message, cancellationToken);
        }
        finally
        {
            ownerWindow?.Dispose();
            _ = oneAtATime.Release();
        }
    }

    private async Task<UserPresenceResult> VerifyCoreAsync(nint owner, string message, CancellationToken cancellationToken)
    {
        var availability = await backend.CheckHelloAsync();
        if (cancellationToken.IsCancellationRequested) return UserPresenceResult.Cancelled;
        // A busy sensor still has the PIN in the same prompt, so Hello is tried then as well.
        if (availability is HelloAvailability.Available or HelloAvailability.Busy)
        {
            switch (await backend.RequestHelloAsync(owner, message, cancellationToken))
            {
                case HelloOutcome.Verified: return UserPresenceResult.Success;
                case HelloOutcome.Cancelled: return UserPresenceResult.Cancelled;
                case HelloOutcome.RetriesExhausted: return UserPresenceResult.Lockout;
                case HelloOutcome.Unavailable: break; // Fall through to the account prompt: there must always be a way in.
                default: break;
            }
            if (cancellationToken.IsCancellationRequested) return UserPresenceResult.Cancelled;
        }
        return await StaWorker.RunAsync(() => VerifyWithAccount(owner, message, cancellationToken));
    }

    /// <summary>The credential dialog and its checking. Blocking; runs on a background thread.</summary>
    internal UserPresenceResult VerifyWithAccount(nint owner, string message, CancellationToken cancellationToken)
    {
        uint previousError = 0;
        for (var attempt = 1; ; attempt++)
        {
            if (cancellationToken.IsCancellationRequested) return UserPresenceResult.Cancelled;
            var prompt = backend.PromptForCredentials(owner, appName, message, previousError);
            using var secret = prompt.Buffer;
            switch (prompt.Status)
            {
                case CredentialPromptStatus.Cancelled:
                    return UserPresenceResult.Cancelled;
                case CredentialPromptStatus.Failed:
                    return UserPresenceResult.Failed(WindowsMessages.Describe("Windows could not show its sign-in prompt", prompt.Error));
                case CredentialPromptStatus.Entered:
                    break;
                default:
                    return UserPresenceResult.Failed("Windows could not show its sign-in prompt.");
            }
            if (secret is null) return UserPresenceResult.Failed("Windows returned no sign-in information.");
            if (cancellationToken.IsCancellationRequested) return UserPresenceResult.Cancelled;

            var check = backend.CheckCredentials(secret, prompt.AuthPackage);
            switch (check.Status)
            {
                case CredentialCheckStatus.Verified:
                    return UserPresenceResult.Success;
                case CredentialCheckStatus.LockedOut:
                    return UserPresenceResult.Lockout;
                case CredentialCheckStatus.NoPassword:
                    return UserPresenceResult.NotAvailable;
                case CredentialCheckStatus.OtherUser:
                    return UserPresenceResult.Failed("That is not the Windows account Vault is running in.");
                case CredentialCheckStatus.Wrong when attempt < MaximumCredentialAttempts:
                    // Windows shows the dialog again with "The user name or password is incorrect."
                    previousError = check.Win32Error == 0 ? AppNative.ErrorLogonFailure : check.Win32Error;
                    continue;
                case CredentialCheckStatus.Wrong:
                    return UserPresenceResult.Failed("The password or PIN is incorrect.");
                case CredentialCheckStatus.Failed:
                    return UserPresenceResult.Failed(WindowsMessages.Describe("Windows could not verify that it is you", check.Win32Error));
                default:
                    return UserPresenceResult.Failed("Windows could not verify that it is you.");
            }
        }
    }
}

/// <summary>The window a prompt is attached to, and what has to be undone when the prompt closes.</summary>
internal sealed class PromptOwner : IDisposable
{
    private readonly IDisposable? hold;
    private readonly HiddenWindow? temporary;

    private PromptOwner(nint handle, IDisposable? hold, HiddenWindow? temporary)
    {
        Handle = handle;
        this.hold = hold;
        this.temporary = temporary;
    }

    public nint Handle { get; }

    /// <summary>
    /// The given window when it is showing, else the active window of the app, else its main window,
    /// else a temporary invisible window (Windows Hello needs some window of the calling program).
    /// </summary>
    public static PromptOwner Resolve(Window? requested)
    {
        var window = Pick(requested, Application.Current);
        var handle = window is null ? 0 : new WindowInteropHelper(window).Handle;
        if (window is null || handle == 0)
        {
            var temporary = new HiddenWindow("Vault prompt owner", static (int _, nint _, nint _, ref bool _) => 0);
            return new PromptOwner(temporary.Handle, null, temporary);
        }
        var hold = (window as IPromptOwner)?.HoldOpen();
        // A prompt of a window in the background can open behind other programs.
        _ = AppNative.SetForegroundWindow(handle);
        return new PromptOwner(handle, hold, null);
    }

    internal static Window? Pick(Window? requested, Application? application)
    {
        if (requested is { IsVisible: true }) return requested;
        if (application is null) return null;
        foreach (Window candidate in application.Windows)
        {
            if (candidate is { IsVisible: true, IsActive: true }) return candidate;
        }
        return application.MainWindow is { IsVisible: true } main ? main : null;
    }

    public void Dispose()
    {
        hold?.Dispose();
        temporary?.Dispose();
    }
}

/// <summary>Runs blocking system dialogs on their own single-threaded-apartment thread, away from the user interface.</summary>
internal static class StaWorker
{
    public static Task<T> RunAsync<T>(Func<T> work)
    {
        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                completion.SetResult(work());
            }
            catch (Exception error)
            {
                completion.SetException(error);
            }
        })
        {
            IsBackground = true,
            Name = "Vault system prompt",
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return completion.Task;
    }
}

internal static class WindowsMessages
{
    /// <summary>"What failed: Windows' own text for the error code."; never contains user data.</summary>
    public static string Describe(string what, uint win32Error)
    {
        if (win32Error == 0) return what + ".";
        var text = new System.ComponentModel.Win32Exception(unchecked((int)win32Error)).Message.Trim();
        return text.Length == 0
            ? what + " (error " + win32Error.ToString(System.Globalization.CultureInfo.InvariantCulture) + ")."
            : what + ": " + text;
    }
}

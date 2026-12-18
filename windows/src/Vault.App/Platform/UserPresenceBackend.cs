using System.Security.Principal;
using Microsoft.Win32.SafeHandles;
using Windows.Security.Credentials.UI;

namespace Vault.App.Platform;

internal enum HelloAvailability
{
    /// <summary>Windows Hello is set up for this user and can be asked.</summary>
    Available,

    /// <summary>Set up, but the sensor is in use right now.</summary>
    Busy,

    /// <summary>No sensor and no PIN, not set up for this user, disabled by policy, or the service cannot be reached.</summary>
    NotAvailable,
}

internal enum HelloOutcome
{
    Verified,
    Cancelled,
    RetriesExhausted,

    /// <summary>Hello could not run at all (not set up, policy, busy, service error): use the account prompt.</summary>
    Unavailable,
}

internal enum CredentialPromptStatus
{
    /// <summary>The user filled the dialog in; the result is in the buffer.</summary>
    Entered,
    Cancelled,
    Failed,
}

/// <summary>What the Windows Security dialog returned. The buffer holds the secret and is erased when disposed.</summary>
internal readonly record struct CredentialPromptResult(CredentialPromptStatus Status, SafeCoTaskMemSecret? Buffer, uint AuthPackage, uint Error);

internal enum CredentialCheckStatus
{
    Verified,

    /// <summary>Wrong password, PIN or user name: the dialog may be shown again.</summary>
    Wrong,
    LockedOut,

    /// <summary>The account has no password, and Windows does not sign such an account in for a program.</summary>
    NoPassword,

    /// <summary>The sign-in was right, but for another Windows account.</summary>
    OtherUser,
    Failed,
}

internal readonly record struct CredentialCheck(CredentialCheckStatus Status, uint Win32Error);

/// <summary>The system calls behind <see cref="WindowsUserPresence"/>; tests replace them.</summary>
internal interface IUserPresenceBackend
{
    Task<HelloAvailability> CheckHelloAsync();

    /// <summary>Shows the Windows Hello prompt for the window. Called on the user-interface thread.</summary>
    Task<HelloOutcome> RequestHelloAsync(nint owner, string message, CancellationToken cancellationToken);

    /// <summary>Shows the Windows Security dialog and blocks until it closes. Called on a background thread.</summary>
    CredentialPromptResult PromptForCredentials(nint owner, string caption, string message, uint previousError);

    /// <summary>Lets Windows check what the dialog returned. Blocking; called on a background thread.</summary>
    CredentialCheck CheckCredentials(SafeCoTaskMemSecret credentials, uint authPackage);
}

internal sealed class SystemUserPresenceBackend : IUserPresenceBackend
{
    public async Task<HelloAvailability> CheckHelloAsync()
    {
        try
        {
            return MapAvailability(await UserConsentVerifier.CheckAvailabilityAsync());
        }
        catch (Exception error) when (IsServiceFailure(error))
        {
            // Windows editions without the service, or the service not answering: the account prompt is used.
            return HelloAvailability.NotAvailable;
        }
    }

    public async Task<HelloOutcome> RequestHelloAsync(nint owner, string message, CancellationToken cancellationToken)
    {
        try
        {
            var operation = UserConsentVerifierInterop.RequestVerificationForWindowAsync(owner, message);
            return MapOutcome(await operation.AsTask(cancellationToken));
        }
        catch (OperationCanceledException)
        {
            return HelloOutcome.Cancelled;
        }
        catch (Exception error) when (IsServiceFailure(error))
        {
            return HelloOutcome.Unavailable;
        }
    }

    internal static HelloAvailability MapAvailability(UserConsentVerifierAvailability availability) => availability switch
    {
        UserConsentVerifierAvailability.Available => HelloAvailability.Available,
        UserConsentVerifierAvailability.DeviceBusy => HelloAvailability.Busy,
        _ => HelloAvailability.NotAvailable, // DeviceNotPresent, NotConfiguredForUser, DisabledByPolicy
    };

    internal static HelloOutcome MapOutcome(UserConsentVerificationResult result) => result switch
    {
        UserConsentVerificationResult.Verified => HelloOutcome.Verified,
        UserConsentVerificationResult.Canceled => HelloOutcome.Cancelled,
        UserConsentVerificationResult.RetriesExhausted => HelloOutcome.RetriesExhausted,
        _ => HelloOutcome.Unavailable, // DeviceNotPresent, NotConfiguredForUser, DisabledByPolicy, DeviceBusy
    };

    // Everything the Windows Runtime can throw for "this does not work here"; the answer is the other prompt.
    private static bool IsServiceFailure(Exception error) =>
        error is not (OutOfMemoryException or StackOverflowException or AccessViolationException);

    public unsafe CredentialPromptResult PromptForCredentials(nint owner, string caption, string message, uint previousError)
    {
        // CREDUI_MAX_CAPTION_LENGTH is 128 and CREDUI_MAX_MESSAGE_LENGTH 32767 characters.
        var captionText = caption.Length > 127 ? caption[..127] : caption;
        var messageText = message.Length > 32766 ? message[..32766] : message;
        uint package = 0;
        fixed (char* captionPointer = captionText)
        fixed (char* messagePointer = messageText)
        {
            var info = new AppNative.CredUiInfo
            {
                Size = (uint)sizeof(AppNative.CredUiInfo),
                Parent = owner != 0 && AppNative.IsWindow(owner) ? owner : 0,
                MessageText = messagePointer,
                CaptionText = captionPointer,
            };
            // ENUMERATE_CURRENT_USER: only the signed-in account is offered, with every way it can sign in.
            var result = AppNative.CredUIPromptForWindowsCredentialsW(&info, previousError, ref package, null, 0,
                out var buffer, out var size, null, AppNative.CredUiWinEnumerateCurrentUser);
            var secret = buffer == 0 ? null : new SafeCoTaskMemSecret(buffer, size);
            if (result == AppNative.ErrorSuccess && secret is not null && size > 0)
                return new CredentialPromptResult(CredentialPromptStatus.Entered, secret, package, 0);
            secret?.Dispose();
            return result == AppNative.ErrorCancelled
                ? new CredentialPromptResult(CredentialPromptStatus.Cancelled, null, 0, 0)
                : new CredentialPromptResult(CredentialPromptStatus.Failed, null, 0, result);
        }
    }

    public CredentialCheck CheckCredentials(SafeCoTaskMemSecret credentials, uint authPackage)
    {
        var connect = AppNative.LsaConnectUntrusted(out var lsa);
        using (lsa)
        {
            if (connect != 0 || lsa.IsInvalid) return new CredentialCheck(CredentialCheckStatus.Failed, AppNative.LsaNtStatusToWinError(connect));
            // An interactive sign-in is the one Windows can also check without a network (cached sign-in).
            var check = Logon(lsa, AppNative.SecurityLogonInteractive, credentials, authPackage, out var status);
            if (status == AppNative.StatusLogonTypeNotGranted)
            {
                // Accounts that may not sign in at this PC's console (remote-only users) are checked as a network sign-in.
                check = Logon(lsa, AppNative.SecurityLogonNetwork, credentials, authPackage, out _);
            }
            return check;
        }
    }

    private static unsafe CredentialCheck Logon(SafeLsaHandle lsa, int logonType, SafeCoTaskMemSecret credentials, uint authPackage, out uint status)
    {
        var origin = "Vault"u8;
        var source = default(AppNative.TokenSource);
        origin.CopyTo(new Span<byte>(source.SourceName, 8));
        _ = AppNative.AllocateLocallyUniqueId(out source.SourceIdentifier);

        var referenced = false;
        try
        {
            credentials.DangerousAddRef(ref referenced);
            fixed (byte* originPointer = origin)
            {
                var originName = new AppNative.LsaString
                {
                    Length = (ushort)origin.Length,
                    MaximumLength = (ushort)origin.Length,
                    Buffer = originPointer,
                };
                status = AppNative.LsaLogonUser(lsa, &originName, logonType, authPackage, (void*)credentials.DangerousGetHandle(), credentials.Length,
                    0, &source, out var profile, out _, out _, out var token, out _, out var subStatus);
                if (profile != 0) _ = AppNative.LsaFreeReturnBuffer(profile);
                using var tokenHandle = new SafeAccessTokenHandle(status == 0 ? token : 0);
                bool? sameUser = status == 0 ? IsCurrentUser(tokenHandle) : null;
                return MapLogonStatus(status, subStatus, sameUser, AppNative.LsaNtStatusToWinError);
            }
        }
        finally
        {
            if (referenced) credentials.DangerousRelease();
        }
    }

    /// <summary>Whether the sign-in Windows just accepted is for the account this process runs in.</summary>
    private static unsafe bool IsCurrentUser(SafeAccessTokenHandle token)
    {
        if (token.IsInvalid) return false;
        _ = AppNative.GetTokenInformation(token, AppNative.TokenUser, null, 0, out var needed);
        if (needed == 0) return false;
        var buffer = new byte[needed];
        fixed (byte* pointer = buffer)
        {
            if (!AppNative.GetTokenInformation(token, AppNative.TokenUser, pointer, needed, out _)) return false;
            // TOKEN_USER starts with the pointer to the SID.
            var sid = *(nint*)pointer;
            return sid != 0 && string.Equals(new SecurityIdentifier(sid).Value, CurrentUser.Sid, StringComparison.Ordinal);
        }
    }

    /// <summary>Turns the answer of <c>LsaLogonUser</c> into what the prompt does next.</summary>
    internal static CredentialCheck MapLogonStatus(uint status, uint subStatus, bool? sameUser, Func<uint, uint> toWin32)
    {
        if (status == 0)
            return new CredentialCheck(sameUser == true ? CredentialCheckStatus.Verified : CredentialCheckStatus.OtherUser, 0);
        if (status == AppNative.StatusAccountLockedOut || subStatus == AppNative.StatusAccountLockedOut)
            return new CredentialCheck(CredentialCheckStatus.LockedOut, toWin32(AppNative.StatusAccountLockedOut));
        switch (status)
        {
            case AppNative.StatusLogonFailure:
            case AppNative.StatusWrongPassword:
            case AppNative.StatusNoSuchUser:
                return new CredentialCheck(CredentialCheckStatus.Wrong, AppNative.ErrorLogonFailure);
            case AppNative.StatusAccountRestriction:
                // Without a more specific reason this is the rule that an account with a blank password
                // may only sign in at the Windows sign-in screen. With one (sign-in hours, disabled, expired
                // password) that reason is reported.
                return subStatus is 0 or AppNative.StatusAccountRestriction
                    ? new CredentialCheck(CredentialCheckStatus.NoPassword, toWin32(status))
                    : new CredentialCheck(CredentialCheckStatus.Failed, toWin32(subStatus));
            default:
                return new CredentialCheck(CredentialCheckStatus.Failed, toWin32(status));
        }
    }
}

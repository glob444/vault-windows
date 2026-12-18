using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using Vault.App.Platform;
using Vault.App.Tests.Support;
using Windows.Security.Credentials.UI;

namespace Vault.App.Tests;

[Collection(WpfCollection.Name)]
public sealed class PlatformUserPresenceTests
{
    /// <summary>Windows as the tests need it: everything up to the two prompts themselves is the real code.</summary>
    private sealed class Backend : IUserPresenceBackend
    {
        public HelloAvailability Availability { get; set; } = HelloAvailability.NotAvailable;
        public Queue<HelloOutcome> Hello { get; } = new();
        public Queue<CredentialPromptStatus> Prompts { get; } = new();
        public Queue<CredentialCheck> Checks { get; } = new();
        public uint PromptError { get; set; }
        public bool NoBuffer { get; set; }

        /// <summary>While set, the Windows Hello prompt stays open until it completes.</summary>
        public TaskCompletionSource<HelloOutcome>? HelloGate { get; set; }

        public List<string> Log { get; } = [];
        public List<nint> Owners { get; } = [];
        public List<bool> OwnerWasAWindow { get; } = [];
        public List<string> Messages { get; } = [];
        public List<string> Captions { get; } = [];
        public List<uint> PreviousErrors { get; } = [];
        public List<SafeCoTaskMemSecret> Buffers { get; } = [];
        public List<bool> BufferWasOpenAtCheck { get; } = [];
        public List<int> Threads { get; } = [];

        public Task<HelloAvailability> CheckHelloAsync()
        {
            lock (Log) Log.Add("check");
            Threads.Add(Environment.CurrentManagedThreadId);
            return Task.FromResult(Availability);
        }

        public async Task<HelloOutcome> RequestHelloAsync(nint owner, string message, CancellationToken cancellationToken)
        {
            lock (Log) Log.Add("hello");
            Owners.Add(owner);
            OwnerWasAWindow.Add(PlatformTestNative.IsWindow(owner));
            Messages.Add(message);
            var outcome = HelloGate is { } gate ? await gate.Task : Hello.Dequeue();
            lock (Log) Log.Add("hello closed");
            return outcome;
        }

        public unsafe CredentialPromptResult PromptForCredentials(nint owner, string caption, string message, uint previousError)
        {
            lock (Log) Log.Add("prompt");
            Owners.Add(owner);
            OwnerWasAWindow.Add(PlatformTestNative.IsWindow(owner));
            Messages.Add(message);
            Captions.Add(caption);
            PreviousErrors.Add(previousError);
            var status = Prompts.Dequeue();
            if (status != CredentialPromptStatus.Entered) return new CredentialPromptResult(status, null, 0, PromptError);
            if (NoBuffer) return new CredentialPromptResult(status, null, 7, 0);
            var memory = Marshal.AllocCoTaskMem(48);
            new Span<byte>((void*)memory, 48).Fill(0xAB);
            var buffer = new SafeCoTaskMemSecret(memory, 48);
            Buffers.Add(buffer);
            return new CredentialPromptResult(status, buffer, 7, 0);
        }

        public CredentialCheck CheckCredentials(SafeCoTaskMemSecret credentials, uint authPackage)
        {
            lock (Log) Log.Add("check credentials " + authPackage);
            BufferWasOpenAtCheck.Add(!credentials.IsClosed && !credentials.IsInvalid && credentials.Length == 48);
            return Checks.Dequeue();
        }
    }

    private static UserPresenceResult Verify(WindowsUserPresence presence, string reason = "unlock Vault.", CancellationToken cancellationToken = default)
    {
        UserPresenceResult? result = null;
        StaTest.RunAsync(async () => result = await presence.VerifyAsync(reason, null, cancellationToken), PlatformWait.Long);
        return result!;
    }

    private static (Backend Backend, WindowsUserPresence Presence) Account(params CredentialPromptStatus[] prompts)
    {
        var backend = new Backend();
        foreach (var prompt in prompts) backend.Prompts.Enqueue(prompt);
        return (backend, new WindowsUserPresence(backend, "Vault"));
    }

    private static (Backend Backend, WindowsUserPresence Presence) Hello(params HelloOutcome[] outcomes)
    {
        var backend = new Backend { Availability = HelloAvailability.Available };
        foreach (var outcome in outcomes) backend.Hello.Enqueue(outcome);
        return (backend, new WindowsUserPresence(backend, "Vault"));
    }

    private static readonly CredentialCheck Wrong = new(CredentialCheckStatus.Wrong, 1326);

    [Fact]
    public void WindowsHelloVerifyingIsSuccess()
    {
        var (backend, presence) = Hello(HelloOutcome.Verified);

        var result = Verify(presence);

        Assert.Equal(UserPresenceStatus.Success, result.Status);
        Assert.True(result.IsSuccess);
        Assert.False(result.IsCancellation);
        Assert.Equal(["check", "hello", "hello closed"], backend.Log);
        // The sentence macOS composes from the app's name and the reason.
        Assert.Equal(["Vault is trying to unlock Vault."], backend.Messages);
        // No window of the app is showing: the prompt had a window of its own, which is gone again.
        Assert.NotEqual(0, backend.Owners[0]);
        Assert.True(backend.OwnerWasAWindow[0]);
        Assert.False(PlatformTestNative.IsWindow(backend.Owners[0]));
    }

    [Theory]
    [InlineData((int)HelloOutcome.Cancelled, UserPresenceStatus.Cancelled)]
    [InlineData((int)HelloOutcome.RetriesExhausted, UserPresenceStatus.Lockout)]
    public void WindowsHelloRefusingMapsOneToOne(int outcome, UserPresenceStatus status)
    {
        var (backend, presence) = Hello((HelloOutcome)outcome);
        var result = Verify(presence);
        Assert.Equal(status, result.Status);
        Assert.Equal(status == UserPresenceStatus.Cancelled, result.IsCancellation);
        Assert.DoesNotContain("prompt", backend.Log);
        Assert.False(string.IsNullOrWhiteSpace(result.Message));
    }

    [Fact]
    public void WhenWindowsHelloTurnsOutUnusableTheAccountPromptIsTheWayIn()
    {
        var (backend, presence) = Hello(HelloOutcome.Unavailable);
        backend.Prompts.Enqueue(CredentialPromptStatus.Entered);
        backend.Checks.Enqueue(new CredentialCheck(CredentialCheckStatus.Verified, 0));

        var result = Verify(presence);

        Assert.Equal(UserPresenceStatus.Success, result.Status);
        Assert.Equal(["check", "hello", "hello closed", "prompt", "check credentials 7"], backend.Log);
        // The same owner window for both prompts.
        Assert.Equal(backend.Owners[0], backend.Owners[1]);
        Assert.True(backend.OwnerWasAWindow[1]);
    }

    [Fact]
    public void ABusySensorStillOffersThePinInTheHelloPrompt()
    {
        var backend = new Backend { Availability = HelloAvailability.Busy };
        backend.Hello.Enqueue(HelloOutcome.Verified);
        var presence = new WindowsUserPresence(backend, "Vault");
        Assert.Equal(UserPresenceStatus.Success, Verify(presence).Status);
        Assert.Contains("hello", backend.Log);
    }

    [Fact]
    public void WithoutWindowsHelloTheAccountIsAskedAndWindowsChecksTheAnswer()
    {
        var (backend, presence) = Account(CredentialPromptStatus.Entered);
        backend.Checks.Enqueue(new CredentialCheck(CredentialCheckStatus.Verified, 0));

        var result = Verify(presence, "export these account backups");

        Assert.Equal(UserPresenceStatus.Success, result.Status);
        Assert.Equal(["check", "prompt", "check credentials 7"], backend.Log);
        Assert.Equal(["Vault"], backend.Captions);
        Assert.Equal(["Vault is trying to export these account backups."], backend.Messages);
        Assert.Equal([0u], backend.PreviousErrors);
        // The secret was there for the check and is erased and given back afterwards.
        Assert.Equal([true], backend.BufferWasOpenAtCheck);
        Assert.All(backend.Buffers, buffer => Assert.True(buffer.IsClosed));
    }

    [Fact]
    public void ClosingTheAccountPromptIsACancellation()
    {
        var (backend, presence) = Account(CredentialPromptStatus.Cancelled);
        var result = Verify(presence);
        Assert.Equal(UserPresenceStatus.Cancelled, result.Status);
        Assert.Equal(["check", "prompt"], backend.Log);
    }

    [Fact]
    public void APromptThatWindowsCannotShowIsAFailureWithWindowsOwnWords()
    {
        var (backend, presence) = Account(CredentialPromptStatus.Failed);
        backend.PromptError = 5;
        var result = Verify(presence);
        Assert.Equal(UserPresenceStatus.Failed, result.Status);
        Assert.Equal("Windows could not show its sign-in prompt: " + new Win32Exception(5).Message.Trim(), result.Message);
    }

    [Fact]
    public unsafe void AWrongPasswordIsAskedAgainAndTheSecretOfEveryAttemptIsErased()
    {
        var (backend, presence) = Account(CredentialPromptStatus.Entered, CredentialPromptStatus.Entered, CredentialPromptStatus.Entered);
        backend.Checks.Enqueue(Wrong);
        backend.Checks.Enqueue(new CredentialCheck(CredentialCheckStatus.Wrong, 0));
        backend.Checks.Enqueue(new CredentialCheck(CredentialCheckStatus.Verified, 0));
        var erased = new List<(uint Length, bool AllZero)>();
        SafeCoTaskMemSecret.ErasedForTests = (memory, length) =>
        {
            lock (erased) erased.Add((length, new Span<byte>((void*)memory, (int)length).IndexOfAnyExcept((byte)0) < 0));
        };
        try
        {
            var result = Verify(presence);

            Assert.Equal(UserPresenceStatus.Success, result.Status);
            // The second and third prompt show Windows' "incorrect" line.
            Assert.Equal([0u, 1326u, 1326u], backend.PreviousErrors);
            Assert.Equal(3, backend.Buffers.Count);
            Assert.All(backend.Buffers, buffer => Assert.True(buffer.IsClosed));
            Assert.Equal([true, true, true], backend.BufferWasOpenAtCheck);
            Assert.Equal([(48u, true), (48u, true), (48u, true)], erased);
        }
        finally
        {
            SafeCoTaskMemSecret.ErasedForTests = null;
        }
    }

    [Fact]
    public void AfterThreeWrongAnswersTheRequestFails()
    {
        var (backend, presence) = Account(CredentialPromptStatus.Entered, CredentialPromptStatus.Entered, CredentialPromptStatus.Entered, CredentialPromptStatus.Entered);
        for (var attempt = 0; attempt < 4; attempt++) backend.Checks.Enqueue(Wrong);

        var result = Verify(presence);

        Assert.Equal(UserPresenceStatus.Failed, result.Status);
        Assert.Equal("The password or PIN is incorrect.", result.Message);
        Assert.Equal(3, WindowsUserPresence.MaximumCredentialAttempts);
        Assert.Equal(3, backend.PreviousErrors.Count);
        Assert.All(backend.Buffers, buffer => Assert.True(buffer.IsClosed));
    }

    [Fact]
    public void WhatWindowsSaysAboutTheAccountMapsOneToOne()
    {
        (CredentialCheck Check, UserPresenceStatus Status, string? Message)[] cases =
        [
            (new(CredentialCheckStatus.LockedOut, 1909), UserPresenceStatus.Lockout, null),
            (new(CredentialCheckStatus.NoPassword, 1327), UserPresenceStatus.NotAvailable, null),
            (new(CredentialCheckStatus.OtherUser, 0), UserPresenceStatus.Failed, "That is not the Windows account Vault is running in."),
            (new(CredentialCheckStatus.Failed, 1331), UserPresenceStatus.Failed, "Windows could not verify that it is you: " + new Win32Exception(1331).Message.Trim()),
            (new(CredentialCheckStatus.Failed, 0), UserPresenceStatus.Failed, "Windows could not verify that it is you."),
        ];
        foreach (var (check, status, message) in cases)
        {
            var (backend, presence) = Account(CredentialPromptStatus.Entered);
            backend.Checks.Enqueue(check);
            var result = Verify(presence);
            Assert.Equal(status, result.Status);
            if (message is not null) Assert.Equal(message, result.Message);
            // Only one prompt: none of these is a reason to ask again.
            Assert.Single(backend.PreviousErrors);
            Assert.All(backend.Buffers, buffer => Assert.True(buffer.IsClosed));
        }
        Assert.Contains("Windows Hello is not set up and this Windows account has no password", UserPresenceResult.NotAvailable.Message, StringComparison.Ordinal);
        Assert.Contains("Too many failed attempts", UserPresenceResult.Lockout.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void APromptThatReturnsNothingIsAFailureNotASuccess()
    {
        var (backend, presence) = Account(CredentialPromptStatus.Entered);
        backend.NoBuffer = true;
        var result = Verify(presence);
        Assert.Equal(UserPresenceStatus.Failed, result.Status);
        Assert.DoesNotContain(backend.Log, entry => entry.StartsWith("check credentials", StringComparison.Ordinal));
    }

    [Fact]
    public void ARequestCancelledBeforeItStartsShowsNoPrompt()
    {
        var (backend, presence) = Hello(HelloOutcome.Verified);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        var result = Verify(presence, cancellationToken: cancelled.Token);
        Assert.Equal(UserPresenceStatus.Cancelled, result.Status);
        Assert.Empty(backend.Log);
        // The next request is not blocked by it.
        Assert.Equal(UserPresenceStatus.Success, Verify(presence).Status);
    }

    [Fact]
    public void OnePromptAtATimeAndACancelledCallerDoesNotFreeTheTurnWhileThePromptIsOpen() => StaTest.Run(() =>
    {
        var backend = new Backend { Availability = HelloAvailability.Available, HelloGate = new TaskCompletionSource<HelloOutcome>() };
        var presence = new WindowsUserPresence(backend, "Vault");
        using var stop = new CancellationTokenSource();

        var first = presence.VerifyAsync("unlock Vault.", null, stop.Token);
        PlatformWait.Until(() => backend.Log.Contains("hello"), "the first prompt to open");
        var owner = backend.Owners[0];
        var second = presence.VerifyAsync("reveal this password", null, CancellationToken.None);
        StaTest.Flush();
        Assert.False(first.IsCompleted);
        Assert.False(second.IsCompleted);
        Assert.Equal(["check", "hello"], backend.Log);

        // The caller stops waiting. Its answer is "cancelled" at once, but Windows' prompt is still on the
        // screen: its window stays and the second request keeps waiting.
        stop.Cancel();
        PlatformWait.Until(() => first.IsCompleted, "the cancelled caller to get its answer");
        Assert.Equal(UserPresenceStatus.Cancelled, first.Result.Status);
        StaTest.Flush();
        Assert.True(PlatformTestNative.IsWindow(owner));
        Assert.False(second.IsCompleted);
        Assert.Equal(["check", "hello"], backend.Log);

        // The user closes the first prompt; now the second one opens.
        var firstGate = backend.HelloGate;
        backend.HelloGate = null;
        backend.Hello.Enqueue(HelloOutcome.Verified);
        firstGate.SetResult(HelloOutcome.Verified);
        PlatformWait.Until(() => second.IsCompleted, "the second request to finish");
        Assert.Equal(UserPresenceStatus.Success, second.Result.Status);
        Assert.Equal(["check", "hello", "hello closed", "check", "hello", "hello closed"], backend.Log);
        Assert.Equal(["Vault is trying to unlock Vault.", "Vault is trying to reveal this password."], backend.Messages);
        Assert.False(PlatformTestNative.IsWindow(owner));
    });

    [Fact]
    public async Task CalledFromAnotherThreadTheWorkMovesToTheUserInterfaceThread()
    {
        var uiThread = StaTest.Run(() => Environment.CurrentManagedThreadId);
        var (backend, presence) = Hello(HelloOutcome.Verified);

        var result = await Task.Run(() => presence.VerifyAsync("unlock Vault."));

        Assert.Equal(UserPresenceStatus.Success, result.Status);
        Assert.Equal([uiThread], backend.Threads);
        Assert.False(PlatformTestNative.IsWindow(backend.Owners[0]));
    }

    [Fact]
    public void TheMethodToldToTheUserIsTheOneThatWillBeUsed()
    {
        foreach (var (availability, method) in new[]
        {
            (HelloAvailability.Available, UserPresenceMethod.WindowsHello),
            (HelloAvailability.Busy, UserPresenceMethod.WindowsAccount),
            (HelloAvailability.NotAvailable, UserPresenceMethod.WindowsAccount),
        })
        {
            var presence = new WindowsUserPresence(new Backend { Availability = availability }, "Vault");
            UserPresenceMethod? answer = null;
            StaTest.RunAsync(async () => answer = await presence.GetMethodAsync());
            Assert.Equal(method, answer);
        }
    }

    [Theory]
    [InlineData("Vault", "unlock Vault.", "Vault is trying to unlock Vault.")]
    [InlineData("Vault", "reveal this password", "Vault is trying to reveal this password.")]
    [InlineData("Vault Test", "  delete this account?  ", "Vault Test is trying to delete this account?")]
    [InlineData("Vault", "continue!", "Vault is trying to continue!")]
    [InlineData("Vault", "", "Vault needs to verify that it is you.")]
    [InlineData("Vault", "   ", "Vault needs to verify that it is you.")]
    public void ThePromptSentenceIsComposedAsMacOSDoes(string app, string reason, string sentence) =>
        Assert.Equal(sentence, UserPresenceExtensions.PromptMessage(app, reason));

    [Fact]
    public async Task TheSwiftShapeReturnsTrueOrThrows()
    {
        var allow = FixedUserPresence.Allow();
        Assert.True(await allow.AuthenticateAsync("unlock Vault."));
        Assert.Equal(UserPresenceMethod.WindowsHello, await allow.GetMethodAsync());
        Assert.Equal(["unlock Vault."], allow.Reasons);

        var deny = FixedUserPresence.Deny();
        var cancelled = await Assert.ThrowsAsync<UserPresenceError>(() => deny.AuthenticateAsync("reveal this password"));
        Assert.Equal(UserPresenceStatus.Cancelled, cancelled.Status);
        Assert.True(cancelled.IsCancellation);
        Assert.Equal("Authentication was cancelled.", cancelled.Message);

        foreach (var status in new[] { UserPresenceStatus.NotAvailable, UserPresenceStatus.Failed, UserPresenceStatus.Lockout })
        {
            var error = await Assert.ThrowsAsync<UserPresenceError>(() => FixedUserPresence.Deny(status).AuthenticateAsync("x"));
            Assert.Equal(status, error.Status);
            Assert.False(error.IsCancellation);
            Assert.False(string.IsNullOrWhiteSpace(error.Message));
        }
        Assert.Throws<ArgumentOutOfRangeException>(() => FixedUserPresence.Deny(UserPresenceStatus.Success));

        // Decided per reason, as a test of a screen needs it.
        var picky = new FixedUserPresence(reason => reason.StartsWith("unlock", StringComparison.Ordinal) ? UserPresenceResult.Success : UserPresenceResult.Lockout);
        Assert.True((await picky.VerifyAsync("unlock Vault.")).IsSuccess);
        Assert.Equal(UserPresenceStatus.Lockout, (await picky.VerifyAsync("export")).Status);
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        Assert.Equal(UserPresenceStatus.Cancelled, (await picky.VerifyAsync("unlock Vault.", null, stop.Token)).Status);
        Assert.Equal(["unlock Vault.", "export", "unlock Vault."], picky.Reasons);
        await Assert.ThrowsAsync<ArgumentNullException>(() => ((IUserPresence)null!).AuthenticateAsync("x"));
    }

    [Fact]
    public void EveryAnswerOfWindowsHelloHasItsMeaning()
    {
        Assert.Equal(HelloAvailability.Available, SystemUserPresenceBackend.MapAvailability(UserConsentVerifierAvailability.Available));
        Assert.Equal(HelloAvailability.Busy, SystemUserPresenceBackend.MapAvailability(UserConsentVerifierAvailability.DeviceBusy));
        foreach (var none in new[] { UserConsentVerifierAvailability.DeviceNotPresent, UserConsentVerifierAvailability.NotConfiguredForUser, UserConsentVerifierAvailability.DisabledByPolicy, (UserConsentVerifierAvailability)99 })
        {
            Assert.Equal(HelloAvailability.NotAvailable, SystemUserPresenceBackend.MapAvailability(none));
        }

        Assert.Equal(HelloOutcome.Verified, SystemUserPresenceBackend.MapOutcome(UserConsentVerificationResult.Verified));
        Assert.Equal(HelloOutcome.Cancelled, SystemUserPresenceBackend.MapOutcome(UserConsentVerificationResult.Canceled));
        Assert.Equal(HelloOutcome.RetriesExhausted, SystemUserPresenceBackend.MapOutcome(UserConsentVerificationResult.RetriesExhausted));
        foreach (var unusable in new[] { UserConsentVerificationResult.DeviceNotPresent, UserConsentVerificationResult.NotConfiguredForUser, UserConsentVerificationResult.DisabledByPolicy, UserConsentVerificationResult.DeviceBusy, (UserConsentVerificationResult)99 })
        {
            Assert.Equal(HelloOutcome.Unavailable, SystemUserPresenceBackend.MapOutcome(unusable));
        }
        // Every value Windows defines today is covered above.
        Assert.Equal(5, Enum.GetValues<UserConsentVerifierAvailability>().Length);
        Assert.Equal(7, Enum.GetValues<UserConsentVerificationResult>().Length);
    }

    [Theory]
    [InlineData(0u, 0u, true, (int)CredentialCheckStatus.Verified, 0u)]
    [InlineData(0u, 0u, false, (int)CredentialCheckStatus.OtherUser, 0u)]
    [InlineData(0u, 0u, null, (int)CredentialCheckStatus.OtherUser, 0u)]
    [InlineData(0xC000006Du, 0u, null, (int)CredentialCheckStatus.Wrong, 1326u)]          // STATUS_LOGON_FAILURE
    [InlineData(0xC000006Du, 0xC000006Au, null, (int)CredentialCheckStatus.Wrong, 1326u)] // ... because STATUS_WRONG_PASSWORD
    [InlineData(0xC000006Au, 0u, null, (int)CredentialCheckStatus.Wrong, 1326u)]
    [InlineData(0xC0000064u, 0u, null, (int)CredentialCheckStatus.Wrong, 1326u)]          // STATUS_NO_SUCH_USER
    [InlineData(0xC0000234u, 0u, null, (int)CredentialCheckStatus.LockedOut, 1909u)]      // STATUS_ACCOUNT_LOCKED_OUT
    [InlineData(0xC000006Du, 0xC0000234u, null, (int)CredentialCheckStatus.LockedOut, 1909u)]
    [InlineData(0xC000006Eu, 0u, null, (int)CredentialCheckStatus.NoPassword, 1327u)]     // STATUS_ACCOUNT_RESTRICTION: blank password
    [InlineData(0xC000006Eu, 0xC000006Eu, null, (int)CredentialCheckStatus.NoPassword, 1327u)]
    [InlineData(0xC000006Eu, 0xC000006Fu, null, (int)CredentialCheckStatus.Failed, 1328u)] // ... because of sign-in hours
    [InlineData(0xC000006Eu, 0xC0000072u, null, (int)CredentialCheckStatus.Failed, 1331u)] // ... because the account is disabled
    [InlineData(0xC0000071u, 0u, null, (int)CredentialCheckStatus.Failed, 1330u)]         // STATUS_PASSWORD_EXPIRED
    [InlineData(0xC0000224u, 0u, null, (int)CredentialCheckStatus.Failed, 1907u)]         // STATUS_PASSWORD_MUST_CHANGE
    [InlineData(0xC000015Bu, 0u, null, (int)CredentialCheckStatus.Failed, 1385u)]         // STATUS_LOGON_TYPE_NOT_GRANTED
    public void WhatWindowsAnswersToASignInBecomesWhatThePromptDoesNext(uint status, uint subStatus, bool? sameUser, int expected, uint win32)
    {
        // The real translation of Windows, so the error texts shown are the ones Windows has for these cases.
        var check = SystemUserPresenceBackend.MapLogonStatus(status, subStatus, sameUser, AppNative.LsaNtStatusToWinError);
        Assert.Equal((CredentialCheckStatus)expected, check.Status);
        Assert.Equal(win32, check.Win32Error);
    }

    [Fact]
    public void WindowsCanBeAskedWhetherHelloIsSetUpWithoutAnyPrompt()
    {
        HelloAvailability? availability = null;
        UserPresenceMethod? method = null;
        StaTest.RunAsync(async () =>
        {
            availability = await new SystemUserPresenceBackend().CheckHelloAsync();
            method = await new WindowsUserPresence().GetMethodAsync();
        }, PlatformWait.Long);
        Assert.NotNull(availability);
        Assert.Equal(availability == HelloAvailability.Available ? UserPresenceMethod.WindowsHello : UserPresenceMethod.WindowsAccount, method);
    }

    [Fact]
    public unsafe void WindowsItselfRejectsASignInThatIsNotARealAccount()
    {
        // The real check, with a packed sign-in as the Windows Security dialog returns one, for a user
        // that does not exist: no prompt, no effect on any real account.
        var user = ".\\vault-test-" + Guid.NewGuid().ToString("N")[..12];
        const string Password = "not-a-real-password";
        uint size = 0;
        _ = AppNative.CredPackAuthenticationBufferW(0, user, Password, null, ref size);
        Assert.True(size > 0);
        var memory = Marshal.AllocCoTaskMem((int)size);
        using var packed = new SafeCoTaskMemSecret(memory, size);
        Assert.True(AppNative.CredPackAuthenticationBufferW(0, user, Password, (byte*)memory, ref size));

        Assert.Equal(0u, AppNative.LsaConnectUntrusted(out var lsa));
        uint package;
        using (lsa)
        {
            var name = "Negotiate"u8;
            fixed (byte* pointer = name)
            {
                var text = new AppNative.LsaString { Length = (ushort)name.Length, MaximumLength = (ushort)name.Length, Buffer = pointer };
                Assert.Equal(0u, AppNative.LsaLookupAuthenticationPackage(lsa, &text, out package));
            }
        }

        var check = new SystemUserPresenceBackend().CheckCredentials(packed, package);

        Assert.Equal(CredentialCheckStatus.Wrong, check.Status);
        Assert.Equal(1326u, check.Win32Error);
    }

    [Fact]
    public unsafe void ASecretBufferIsErasedBeforeItsMemoryIsGivenBack()
    {
        var memory = Marshal.AllocCoTaskMem(64);
        new Span<byte>((void*)memory, 64).Fill(0x5A);
        var seen = new List<(nint Memory, uint Length, bool AllZero)>();
        SafeCoTaskMemSecret.ErasedForTests = (erased, length) =>
        {
            if (erased == memory) seen.Add((erased, length, new Span<byte>((void*)erased, (int)length).IndexOfAnyExcept((byte)0) < 0));
        };
        try
        {
            var secret = new SafeCoTaskMemSecret(memory, 64);
            Assert.Equal(64u, secret.Length);
            Assert.False(secret.IsInvalid);
            secret.Dispose();
            secret.Dispose();
            Assert.True(secret.IsClosed);
        }
        finally
        {
            SafeCoTaskMemSecret.ErasedForTests = null;
        }
        Assert.Equal([(memory, 64u, true)], seen);
    }

    [Fact]
    public void ThePromptBelongsToTheWindowAskedForIfItIsShowing() => StaTest.Run(() =>
    {
        var hidden = new Window();
        Assert.Null(PromptOwner.Pick(hidden, null));
        Assert.Null(PromptOwner.Pick(null, null));
        hidden.Close();

        var shown = PlatformTestWindow.Show(width: 100, height: 100);
        try
        {
            Assert.Same(shown, PromptOwner.Pick(shown, null));
            Assert.Same(shown, PromptOwner.Pick(shown, Application.Current));
        }
        finally
        {
            shown.Close();
        }
        Assert.Null(PromptOwner.Pick(shown, null));
    });

    [Fact]
    public void WindowsOwnWordsDescribeAFailure()
    {
        Assert.Equal("Windows could not verify that it is you.", WindowsMessages.Describe("Windows could not verify that it is you", 0));
        Assert.Equal("It failed: " + new Win32Exception(5).Message.Trim(), WindowsMessages.Describe("It failed", 5));
        Assert.Equal(1326u, AppNative.ErrorLogonFailure);
        Assert.Equal(1223u, AppNative.ErrorCancelled);
        Assert.Equal(0x200u, AppNative.CredUiWinEnumerateCurrentUser);
    }
}

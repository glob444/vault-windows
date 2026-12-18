using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace Vault.Core;

/// <summary>
/// One generic credential read from Windows Credential Manager. <see cref="Secret"/> is a pinned
/// array that the garbage collector never moves or copies; <see cref="Dispose"/> erases it.
/// </summary>
internal sealed class StoredCredential : IDisposable
{
    /// <summary>The secret bytes. Erase them (or dispose this object) as soon as they are used.</summary>
    public byte[] Secret { get; }

    /// <summary>The "user name" field shown in Credential Manager, or null when it was not set.</summary>
    public string? UserName { get; }

    /// <summary>The comment field, or null when it was not set.</summary>
    public string? Comment { get; }

    /// <summary>When the credential was last written.</summary>
    public DateTimeOffset LastWritten { get; }

    internal StoredCredential(byte[] secret, string? userName, string? comment, DateTimeOffset lastWritten)
    {
        Secret = secret;
        UserName = userName;
        Comment = comment;
        LastWritten = lastWritten;
    }

    public void Dispose() => CryptographicOperations.ZeroMemory(Secret);

    public override string ToString() => "StoredCredential(redacted)";
}

/// <summary>
/// The three calls of Credential Manager as Windows answers them: 0, or the Windows error code.
/// <see cref="CredentialStore"/> uses the real ones; tests put a store that misbehaves in the
/// measured ways in their place.
/// </summary>
internal interface ICredentialBackend
{
    /// <summary><c>CredRead</c>. <paramref name="credential"/> is set exactly when the answer is 0.</summary>
    int Read(string target, out StoredCredential? credential);

    /// <summary><c>CredWrite</c>: creates the credential or replaces it.</summary>
    int Write(string target, ReadOnlySpan<byte> secret, string? userName, string? comment);

    /// <summary><c>CredDelete</c>.</summary>
    int Delete(string target);
}

/// <summary>
/// Read, write and delete on top of a Credential Manager whose single answers cannot be trusted
/// while other processes use it. Measured on Windows 11 (README.md, "What Credential Manager
/// really guarantees"): with several processes writing and deleting credentials at once,
/// <c>CredRead</c> and <c>CredEnumerate</c> answer "not found" for a credential that exists (also
/// to the process that has just written it) for up to about 100 ms, <c>CredDelete</c> answers
/// "not found" for one that exists and leaves it, and a credential whose deletion succeeded can
/// be back a moment later. A single process never sees any of this.
/// <para>So here "found" is believed at once, and "not found" only after it was the answer at
/// every one of several looks spread over <see cref="ConfirmationWindow"/>.</para>
/// </summary>
internal sealed class CredentialOperations(ICredentialBackend backend, Action<TimeSpan> wait)
{
    /// <summary>
    /// The pauses between the looks that confirm an absence, in milliseconds: 250 ms in all, two
    /// and a half times the longest time a credential that existed was measured to be invisible.
    /// The first looks come quickly, because most such gaps close within a few milliseconds.
    /// </summary>
    internal static readonly IReadOnlyList<int> ConfirmationPauses = [1, 4, 10, 25, 50, 60, 100];

    /// <summary>How long "not found" must hold before it is believed.</summary>
    internal static readonly TimeSpan ConfirmationWindow = TimeSpan.FromMilliseconds(ConfirmationPauses.Sum());

    /// <summary>
    /// The pauses while waiting for a credential that was just written to become readable: the
    /// confirmation window and three quarters of a second more, then the write is reported as failed.
    /// </summary>
    internal static readonly IReadOnlyList<int> VisibilityPauses = [.. ConfirmationPauses, 250, 500];

    /// <summary>How often a credential that keeps coming back is deleted before <see cref="Delete"/> gives up.</summary>
    internal const int MaximumDeletions = 5;

    /// <summary>
    /// The credential, at once when Windows has it; null only when Windows said "not found" at
    /// every look of the confirmation window.
    /// </summary>
    public StoredCredential? Read(string target)
    {
        if (ReadOnce(target) is { } found) return found;
        foreach (var pause in ConfirmationPauses)
        {
            wait(TimeSpan.FromMilliseconds(pause));
            if (ReadOnce(target) is { } late) return late;
        }
        return null;
    }

    /// <summary>
    /// Stores the secret and returns only when it can be read back. With
    /// <paramref name="overwrite"/> false nothing is written unless the absence of the credential
    /// was confirmed (<see cref="Read"/>). The caller holds the lock of the target.
    /// </summary>
    public void Write(string target, ReadOnlySpan<byte> secret, string? userName, string? comment, bool overwrite)
    {
        if (!overwrite)
        {
            using var existing = Read(target);
            if (existing is not null) throw new PlatformException("CredWrite", PlatformNative.ErrorAlreadyExists);
        }
        var error = backend.Write(target, secret, userName, comment);
        if (error != 0) throw new PlatformException("CredWrite", error);

        // A credential can be invisible for a moment after it was written. Returning before it can be read
        // would let the caller's next Read (or a second create-only Write) meet that gap.
        for (var look = 0; ; look++)
        {
            using (var stored = ReadOnce(target))
            {
                if (stored is not null)
                {
                    if (stored.Secret.AsSpan().SequenceEqual(secret)) return;
                    // Other bytes: a program that does not use this class's lock wrote the same name at the same
                    // time, and its secret is the one that is stored. The caller must not go on believing in its
                    // own: for a create-only write this is "already exists" (the caller then reads what is
                    // there, as after any lost race), otherwise "try again".
                    throw new PlatformException("CredWrite", overwrite ? PlatformNative.ErrorRetry : PlatformNative.ErrorAlreadyExists);
                }
            }
            if (look == VisibilityPauses.Count) throw new PlatformException("CredWrite", PlatformNative.ErrorTimeout);
            wait(TimeSpan.FromMilliseconds(VisibilityPauses[look]));
        }
    }

    /// <summary>
    /// Removes the credential and returns only when "not found" has held for the whole confirmation
    /// window after the last successful deletion: a "not found" from Windows is not believed at
    /// once, and a credential that comes back is deleted again. True when anything was deleted.
    /// The caller holds the lock of the target.
    /// </summary>
    public bool Delete(string target)
    {
        var deletions = 0;
        for (var look = 0; ; look++)
        {
            var error = backend.Delete(target);
            if (error == 0)
            {
                // It was there (again): the window starts anew.
                if (++deletions > MaximumDeletions) throw new PlatformException("CredDelete", PlatformNative.ErrorRetry);
                look = 0;
            }
            else if (error != PlatformNative.ErrorNotFound) throw new PlatformException("CredDelete", error);
            if (look == ConfirmationPauses.Count) return deletions > 0;
            wait(TimeSpan.FromMilliseconds(ConfirmationPauses[look]));
        }
    }

    private StoredCredential? ReadOnce(string target)
    {
        var error = backend.Read(target, out var credential);
        if (error == 0 && credential is not null) return credential;
        credential?.Dispose();
        if (error == PlatformNative.ErrorNotFound) return null;
        throw new PlatformException("CredRead", error == 0 ? PlatformNative.ErrorNotFound : error);
    }
}

/// <summary>
/// Windows Credential Manager, as the replacement for the generic-password Keychain item: one
/// generic credential per target name, stored for this user on this PC only
/// (<c>CRED_PERSIST_LOCAL_MACHINE</c>: it does not roam to other computers). See README.md.
/// </summary>
internal static unsafe class CredentialStore
{
    /// <summary>The largest secret Credential Manager stores (<c>CRED_MAX_CREDENTIAL_BLOB_SIZE</c>).</summary>
    public const int MaximumSecretLength = 5 * 512;

    // Windows documents 32767, 513 and 256, but those counts include the terminating NUL:
    // one character more is refused with RPC_X_BAD_STUB_DATA (1734). Measured on Windows 11.
    internal const int MaximumTargetLength = 32766;
    internal const int MaximumUserNameLength = 512;
    internal const int MaximumCommentLength = 255;

    private static readonly CredentialOperations Operations = new(new WindowsBackend(), Thread.Sleep);

    /// <summary>
    /// <c>SecItemCopyMatching</c>: the credential named <paramref name="target"/>, or null when there
    /// is none ("not found" is not an error). Any other failure throws <see cref="PlatformException"/>.
    /// The system's copy of the secret is erased before its memory is released.
    /// <para>A credential that exists is returned by the first call to Windows. Null is returned
    /// only after Windows said "not found" eight times over a quarter of a second
    /// (<see cref="CredentialOperations.ConfirmationWindow"/>), because a single "not found" can
    /// be wrong while other programs use Credential Manager.</para>
    /// </summary>
    public static StoredCredential? Read(string target)
    {
        ValidateTarget(target);
        return Operations.Read(target);
    }

    /// <summary>
    /// <c>SecItemAdd</c>: stores <paramref name="secret"/> under <paramref name="target"/> and
    /// returns when it can be read back.
    /// With <paramref name="overwrite"/> false (the default, and what <c>SecItemAdd</c> does) an
    /// existing credential is never replaced: the call fails with
    /// <see cref="PlatformException.IsAlreadyExists"/>. Windows has no "create only": the absence
    /// is confirmed as in <see cref="Read"/> and the write follows under a lock shared by all
    /// Vault processes of this session, so two of them cannot both "create".
    /// <para>Fails with error 1460 when the credential cannot be read back within a second, and,
    /// when a program outside that lock stored other bytes under the name at the same moment,
    /// with <see cref="PlatformException.IsAlreadyExists"/> (create only) or error 1237 (overwrite):
    /// the caller's secret is then not the stored one.</para>
    /// </summary>
    /// <param name="userName">Shown in Credential Manager next to the entry. Not secret.</param>
    /// <param name="comment">A description kept with the entry. Not secret.</param>
    public static void Write(string target, ReadOnlySpan<byte> secret, string? userName = null, string? comment = null, bool overwrite = false)
    {
        ValidateTarget(target);
        if (secret.IsEmpty || secret.Length > MaximumSecretLength)
            throw new ArgumentException("A credential secret must hold between 1 and 2560 bytes.", nameof(secret));
        ValidateText(userName, MaximumUserNameLength, nameof(userName));
        ValidateText(comment, MaximumCommentLength, nameof(comment));

        using var gate = Lock(target);
        Operations.Write(target, secret, userName, comment, overwrite);
    }

    /// <summary>
    /// <c>SecItemDelete</c>: removes the credential. Returns false when there was none
    /// (<c>errSecItemNotFound</c>), true when one was removed; any other failure throws.
    /// <para>Returns only when the credential has stayed away for the confirmation window
    /// (<see cref="CredentialOperations.ConfirmationWindow"/>): Windows can answer "not found" for a
    /// credential that exists, and a deleted one can come back, while other programs use
    /// Credential Manager. A credential that comes back is deleted again; after five times the
    /// call fails with error 1237.</para>
    /// </summary>
    public static bool Delete(string target)
    {
        ValidateTarget(target);
        using var gate = Lock(target);
        return Operations.Delete(target);
    }

    /// <summary>
    /// The target names of the generic credentials whose name starts with
    /// <paramref name="prefix"/> (compared as Windows does, without regard to case), as one
    /// <c>CredEnumerate</c> answers. For tests and clean-up: it is one look, with the same
    /// weakness as a single read, so an empty answer is not proof of absence.
    /// </summary>
    internal static IReadOnlyList<string> FindTargets(string prefix)
    {
        ValidateTarget(prefix);
        if (prefix.Contains('*', StringComparison.Ordinal)) throw new ArgumentException("A target prefix must not contain an asterisk.", nameof(prefix));
        if (!PlatformNative.CredEnumerateW(prefix + "*", 0, out var count, out var list))
        {
            var error = Marshal.GetLastPInvokeError();
            if (error == PlatformNative.ErrorNotFound) return [];
            throw new PlatformException("CredEnumerate", error);
        }
        try
        {
            var names = new List<string>();
            var entries = (PlatformNative.Credential**)list;
            for (var i = 0; i < count; i++)
            {
                // The answer carries every matching secret: erase each before the memory is released.
                if (entries[i]->CredentialBlob != 0 && entries[i]->CredentialBlobSize > 0)
                    CryptographicOperations.ZeroMemory(new Span<byte>((void*)entries[i]->CredentialBlob, checked((int)entries[i]->CredentialBlobSize)));
                if (entries[i]->Type == PlatformNative.CredTypeGeneric && Marshal.PtrToStringUni(entries[i]->TargetName) is { } name) names.Add(name);
            }
            return names;
        }
        finally
        {
            PlatformNative.CredFree(list);
        }
    }

    private static void ValidateTarget(string target)
    {
        ArgumentException.ThrowIfNullOrEmpty(target);
        if (target.Length > MaximumTargetLength || target.Contains('\0', StringComparison.Ordinal))
            throw new ArgumentException("A credential target name must hold at most 32766 characters and no NUL.", nameof(target));
    }

    private static void ValidateText(string? text, int maximum, string name)
    {
        if (text is not null && (text.Length > maximum || text.Contains('\0', StringComparison.Ordinal)))
            throw new ArgumentException("The text is too long for Credential Manager or holds a NUL.", name);
    }

    /// <summary>
    /// A mutex named after the target (Credential Manager compares names without regard to case).
    /// "Local\" keeps it inside this logon session; a holder that died does not block the next one.
    /// </summary>
    private static MutexGate Lock(string target)
    {
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes(target.ToUpperInvariant()));
        var mutex = new Mutex(initiallyOwned: false, @"Local\Vault.Credential." + Convert.ToHexString(digest, 0, 16));
        try
        {
            try { _ = mutex.WaitOne(); }
            catch (AbandonedMutexException) { /* The previous holder exited without releasing it. We own it now. */ }
            return new MutexGate(mutex);
        }
        catch
        {
            mutex.Dispose();
            throw;
        }
    }

    private sealed class MutexGate(Mutex mutex) : IDisposable
    {
        public void Dispose()
        {
            mutex.ReleaseMutex();
            mutex.Dispose();
        }
    }

    /// <summary>The real Credential Manager.</summary>
    private sealed class WindowsBackend : ICredentialBackend
    {
        public int Read(string target, out StoredCredential? credential)
        {
            credential = null;
            if (!PlatformNative.CredReadW(target, PlatformNative.CredTypeGeneric, 0, out var pointer)) return Failure();
            try
            {
                var native = (PlatformNative.Credential*)pointer;
                var length = checked((int)native->CredentialBlobSize);
                var secret = GC.AllocateUninitializedArray<byte>(length, pinned: true);
                if (length > 0)
                {
                    var blob = new Span<byte>((void*)native->CredentialBlob, length);
                    blob.CopyTo(secret);
                    CryptographicOperations.ZeroMemory(blob);
                }
                var written = ((long)native->LastWrittenHigh << 32) | native->LastWrittenLow;
                credential = new StoredCredential(secret, Marshal.PtrToStringUni(native->UserName), Marshal.PtrToStringUni(native->Comment),
                    PlatformNative.FromFileTime(written));
                return 0;
            }
            finally
            {
                PlatformNative.CredFree(pointer);
            }
        }

        public int Write(string target, ReadOnlySpan<byte> secret, string? userName, string? comment)
        {
            fixed (byte* blob = secret)
            fixed (char* targetChars = target, userChars = userName, commentChars = comment)
            {
                var native = new PlatformNative.Credential
                {
                    Type = PlatformNative.CredTypeGeneric,
                    TargetName = (nint)targetChars,
                    Comment = (nint)commentChars,
                    CredentialBlobSize = (uint)secret.Length,
                    CredentialBlob = (nint)blob,
                    Persist = PlatformNative.CredPersistLocalMachine,
                    UserName = (nint)userChars,
                };
                return PlatformNative.CredWriteW(&native, 0) ? 0 : Failure();
            }
        }

        public int Delete(string target) =>
            PlatformNative.CredDeleteW(target, PlatformNative.CredTypeGeneric, 0) ? 0 : Failure();

        /// <summary>The error of the call that just failed; never 0, so that a failure cannot read as success.</summary>
        private static int Failure()
        {
            var error = Marshal.GetLastPInvokeError();
            return error != 0 ? error : PlatformNative.ErrorRetry;
        }
    }
}

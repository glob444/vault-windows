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

    /// <summary>
    /// <c>SecItemCopyMatching</c>: the credential named <paramref name="target"/>, or null when there
    /// is none ("not found" is not an error). Any other failure throws <see cref="PlatformException"/>.
    /// The system's copy of the secret is erased before its memory is released.
    /// </summary>
    public static StoredCredential? Read(string target)
    {
        ValidateTarget(target);
        if (!PlatformNative.CredReadW(target, PlatformNative.CredTypeGeneric, 0, out var pointer))
        {
            var error = Marshal.GetLastPInvokeError();
            if (error == PlatformNative.ErrorNotFound) return null;
            throw new PlatformException("CredRead", error);
        }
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
            return new StoredCredential(secret, Marshal.PtrToStringUni(native->UserName), Marshal.PtrToStringUni(native->Comment),
                PlatformNative.FromFileTime(written));
        }
        finally
        {
            PlatformNative.CredFree(pointer);
        }
    }

    /// <summary>
    /// <c>SecItemAdd</c>: stores <paramref name="secret"/> under <paramref name="target"/>.
    /// With <paramref name="overwrite"/> false (the default, and what <c>SecItemAdd</c> does) an
    /// existing credential is never replaced: the call fails with
    /// <see cref="PlatformException.IsAlreadyExists"/>. The check and the write happen under a
    /// lock shared by all Vault processes of this session, so two of them cannot both "create".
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
        if (!overwrite)
        {
            using var existing = Read(target);
            if (existing is not null) throw new PlatformException("CredWrite", PlatformNative.ErrorAlreadyExists);
        }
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
            if (!PlatformNative.CredWriteW(&native, 0)) throw PlatformException.FromLastError("CredWrite");
        }
    }

    /// <summary>
    /// <c>SecItemDelete</c>: removes the credential. Returns false when there was none
    /// (<c>errSecItemNotFound</c>), true when one was removed; any other failure throws.
    /// </summary>
    public static bool Delete(string target)
    {
        ValidateTarget(target);
        using var gate = Lock(target);
        if (PlatformNative.CredDeleteW(target, PlatformNative.CredTypeGeneric, 0)) return true;
        var error = Marshal.GetLastPInvokeError();
        if (error == PlatformNative.ErrorNotFound) return false;
        throw new PlatformException("CredDelete", error);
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
}

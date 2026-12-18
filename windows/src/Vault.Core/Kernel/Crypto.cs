using System.Security.Cryptography;
using Org.BouncyCastle.Crypto.Parameters;

namespace Vault.Core;

/// <summary>
/// CryptoKit's <c>SymmetricKey</c>: key bytes that are pinned in memory, never printed, and
/// erased on <see cref="Dispose"/>.
/// </summary>
public sealed class SymmetricKey : IDisposable, IEquatable<SymmetricKey>
{
    private readonly byte[] bytes;
    private bool erased;

    /// <summary><c>SymmetricKey(data:)</c>. Copies the bytes.</summary>
    public SymmetricKey(ReadOnlySpan<byte> data)
    {
        bytes = GC.AllocateUninitializedArray<byte>(data.Length, pinned: true);
        data.CopyTo(bytes);
    }

    /// <summary><c>SymmetricKey(size: .bits256)</c>.</summary>
    public static SymmetricKey Generate(int bitCount = 256)
    {
        Span<byte> random = stackalloc byte[bitCount / 8];
        RandomNumberGenerator.Fill(random);
        try { return new SymmetricKey(random); }
        finally { CryptographicOperations.ZeroMemory(random); }
    }

    public int BitCount => bytes.Length * 8;

    /// <summary>The key bytes, valid until the key is disposed. Do not copy them into a string.</summary>
    public ReadOnlySpan<byte> Span => erased ? throw new ObjectDisposedException(nameof(SymmetricKey)) : bytes;

    /// <summary><c>withUnsafeBytes { Data($0) }</c>: a copy the caller must erase.</summary>
    public byte[] ToArray() => Span.ToArray();

    // No finalizer on purpose. A finalizer may run while a span taken from `Span` is still in use (the
    // span keeps the array alive, not this object), and would then zero the key in the middle of an
    // encryption. Owners dispose their keys explicitly.
    public void Dispose()
    {
        CryptographicOperations.ZeroMemory(bytes);
        erased = true;
    }

    public bool Equals(SymmetricKey? other) => other is not null && !erased && !other.erased && CryptographicOperations.FixedTimeEquals(bytes, other.bytes);
    public override bool Equals(object? obj) => Equals(obj as SymmetricKey);
    public override int GetHashCode() => bytes.Length;
    public override string ToString() => "<SymmetricKey: redacted>";
}

/// <summary>
/// CryptoKit's <c>ChaChaPoly</c> (ChaCha20-Poly1305, RFC 8439) in its "combined" layout:
/// 12-byte nonce, ciphertext, 16-byte tag.
/// </summary>
public static class ChaChaPoly
{
    public const int NonceSize = 12;
    public const int TagSize = 16;

    /// <summary>Windows 10 before build 20142 has no system ChaCha20-Poly1305; BouncyCastle covers it.</summary>
    internal static bool ForceManagedImplementation { get; set; }

    /// <summary><c>ChaChaPoly.seal(plaintext, using: key, nonce:, authenticating:).combined</c>. A missing nonce is random.</summary>
    public static byte[] Seal(ReadOnlySpan<byte> plaintext, SymmetricKey key, ReadOnlySpan<byte> authenticating = default, ReadOnlySpan<byte> nonce = default)
    {
        if (key.BitCount != 256) throw new CryptographicException("ChaChaPoly needs a 256-bit key.");
        if (!nonce.IsEmpty && nonce.Length != NonceSize) throw new CryptographicException("ChaChaPoly needs a 12-byte nonce.");
        var combined = new byte[NonceSize + plaintext.Length + TagSize];
        var nonceOut = combined.AsSpan(0, NonceSize);
        if (nonce.IsEmpty) RandomNumberGenerator.Fill(nonceOut); else nonce.CopyTo(nonceOut);
        var ciphertext = combined.AsSpan(NonceSize, plaintext.Length);
        var tag = combined.AsSpan(NonceSize + plaintext.Length, TagSize);
        if (ChaCha20Poly1305.IsSupported && !ForceManagedImplementation)
        {
            using var cipher = new ChaCha20Poly1305(key.Span);
            cipher.Encrypt(nonceOut, plaintext, ciphertext, tag, authenticating);
        }
        else
        {
            var cipher = new Org.BouncyCastle.Crypto.Modes.ChaCha20Poly1305();
            cipher.Init(true, new AeadParameters(new KeyParameter(key.Span), TagSize * 8, nonceOut.ToArray(), authenticating.ToArray()));
            var output = combined.AsSpan(NonceSize);
            var written = cipher.ProcessBytes(plaintext, output);
            _ = cipher.DoFinal(output[written..]);
        }
        return combined;
    }

    /// <summary>
    /// <c>ChaChaPoly.open(SealedBox(combined:), using: key, authenticating:)</c>. Throws
    /// <see cref="CryptographicException"/> for a short box, a wrong key, or altered bytes.
    /// </summary>
    public static byte[] Open(ReadOnlySpan<byte> combined, SymmetricKey key, ReadOnlySpan<byte> authenticating = default)
    {
        if (key.BitCount != 256) throw new CryptographicException("ChaChaPoly needs a 256-bit key.");
        if (combined.Length < NonceSize + TagSize) throw new CryptographicException("The sealed box is too short.");
        var nonce = combined[..NonceSize];
        var ciphertext = combined[NonceSize..^TagSize];
        var tag = combined[^TagSize..];
        var plaintext = new byte[ciphertext.Length];
        if (ChaCha20Poly1305.IsSupported && !ForceManagedImplementation)
        {
            using var cipher = new ChaCha20Poly1305(key.Span);
            cipher.Decrypt(nonce, ciphertext, tag, plaintext, authenticating);
            return plaintext;
        }
        try
        {
            var cipher = new Org.BouncyCastle.Crypto.Modes.ChaCha20Poly1305();
            cipher.Init(false, new AeadParameters(new KeyParameter(key.Span), TagSize * 8, nonce.ToArray(), authenticating.ToArray()));
            var written = cipher.ProcessBytes(combined[NonceSize..], plaintext);
            _ = cipher.DoFinal(plaintext.AsSpan(written));
            return plaintext;
        }
        catch (Org.BouncyCastle.Crypto.InvalidCipherTextException error)
        {
            CryptographicOperations.ZeroMemory(plaintext);
            throw new AuthenticationTagMismatchException(error.Message);
        }
    }
}

using System.Security.Cryptography;
using System.Text;
using Org.BouncyCastle.Math.EC.Rfc7748;
using Org.BouncyCastle.Math.EC.Rfc8032;

namespace Vault.Core;

// The CryptoKit calls of Sources/VaultCore/CargoHandoff.swift, which has no Windows equivalent in .NET:
//
// - `Curve25519.Signing` (Ed25519, RFC 8032) and `Curve25519.KeyAgreement` (X25519, RFC 7748) come from
//   BouncyCastle (Org.BouncyCastle.Math.EC.Rfc8032.Ed25519 and Rfc7748.X25519). A raw representation is 32 bytes
//   in both: the Ed25519 seed, the X25519 scalar, and the public keys as RFC 8032 / RFC 7748 encode them.
// - `HPKE.Sender` / `HPKE.Recipient` with `.Curve25519_SHA256_ChachaPoly` is RFC 9180 in base mode:
//   DHKEM(X25519, HKDF-SHA256) (KEM 0x0020), HKDF-SHA256 (KDF 0x0001), ChaCha20-Poly1305 (AEAD 0x0003). HKDF and
//   SHA-256 come from System.Security.Cryptography; the AEAD is the kernel's ChaChaPoly. Only the first message of a
//   context is ever sealed or opened (sequence number 0), so the nonce is the base nonce.
//
// Where CryptoKit throws (a key of the wrong size, an all-zero X25519 shared secret from a low-order public key, a
// box that does not open), this file throws CryptographicException: CryptoKitError is not a CargoHandoffError
// either, so callers see the same split between the two kinds of error as on the Mac.
//
// Secret material (private keys, the shared secret, every HKDF intermediate, the AEAD key) lives in pinned arrays
// that are erased before returning. BouncyCastle's own temporaries inside Ed25519.Sign and X25519 are outside this
// code's reach.

/// <summary>CryptoKit's <c>Curve25519</c> and <c>HPKE</c> as <see cref="CargoHandoff"/> uses them.</summary>
internal static class CargoCryptoKit
{
    public const int KeySize = 32;
    public const int SignatureSize = 64;

    /// <summary>Thrown where CryptoKit throws <c>CryptoKitError.incorrectKeySize</c>.</summary>
    private static CryptographicException IncorrectKeySize() => new("Incorrect key size.");

    /// <summary>A pinned, uninitialised buffer for secret bytes. Erase it with <see cref="CryptographicOperations.ZeroMemory"/>.</summary>
    internal static byte[] SecretBuffer(int length) => GC.AllocateUninitializedArray<byte>(length, pinned: true);

    // MARK: Curve25519.Signing

    /// <summary><c>Curve25519.Signing.PrivateKey()</c>: 32 random bytes in a pinned array the caller must erase.</summary>
    public static byte[] NewSigningPrivateKey()
    {
        var key = SecretBuffer(KeySize);
        RandomNumberGenerator.Fill(key);
        return key;
    }

    /// <summary><c>Curve25519.Signing.PrivateKey(rawRepresentation:).publicKey.rawRepresentation</c>.</summary>
    public static byte[] SigningPublicKey(ReadOnlySpan<byte> privateKey)
    {
        if (privateKey.Length != KeySize) throw IncorrectKeySize();
        var seed = SecretBuffer(KeySize);
        try
        {
            privateKey.CopyTo(seed);
            var publicKey = new byte[KeySize];
            Ed25519.GeneratePublicKey(seed, 0, publicKey, 0);
            return publicKey;
        }
        finally { CryptographicOperations.ZeroMemory(seed); }
    }

    /// <summary>
    /// <c>Curve25519.Signing.PrivateKey(rawRepresentation:).signature(for:)</c>. CryptoKit randomises its
    /// signatures; this is the deterministic RFC 8032 signature, which every Ed25519 verifier accepts alike.
    /// </summary>
    public static byte[] Sign(ReadOnlySpan<byte> privateKey, ReadOnlySpan<byte> message)
    {
        if (privateKey.Length != KeySize) throw IncorrectKeySize();
        var seed = SecretBuffer(KeySize);
        try
        {
            privateKey.CopyTo(seed);
            var signature = new byte[SignatureSize];
            var bytes = message.ToArray();
            Ed25519.Sign(seed, 0, bytes, 0, bytes.Length, signature, 0);
            return signature;
        }
        finally { CryptographicOperations.ZeroMemory(seed); }
    }

    /// <summary>
    /// <c>Curve25519.Signing.PublicKey(rawRepresentation:).isValidSignature(_:for:)</c>, for tests: Vault itself
    /// never verifies a grant. A key that is not 32 bytes throws, as in CryptoKit; a signature that is not 64 bytes
    /// is invalid. BouncyCastle, like CryptoKit, rejects a scalar S at or above the group order and compares R as
    /// encoded (cofactorless). It may be stricter than CryptoKit about non-canonical point encodings of the key or R,
    /// which no honest signer produces.
    /// </summary>
    public static bool IsValidSignature(ReadOnlySpan<byte> publicKey, ReadOnlySpan<byte> signature, ReadOnlySpan<byte> message)
    {
        if (publicKey.Length != KeySize) throw IncorrectKeySize();
        if (signature.Length != SignatureSize) return false;
        var bytes = message.ToArray();
        return Ed25519.Verify(signature.ToArray(), 0, publicKey.ToArray(), 0, bytes, 0, bytes.Length);
    }

    // MARK: Curve25519.KeyAgreement

    /// <summary><c>Curve25519.KeyAgreement.PrivateKey(rawRepresentation:).publicKey.rawRepresentation</c>.</summary>
    public static byte[] AgreementPublicKey(ReadOnlySpan<byte> privateKey)
    {
        if (privateKey.Length != KeySize) throw IncorrectKeySize();
        var scalar = SecretBuffer(KeySize);
        try
        {
            privateKey.CopyTo(scalar);
            var publicKey = new byte[KeySize];
            X25519.GeneratePublicKey(scalar, 0, publicKey, 0);
            return publicKey;
        }
        finally { CryptographicOperations.ZeroMemory(scalar); }
    }

    /// <summary>
    /// <c>sharedSecretFromKeyAgreement(with:)</c> into <paramref name="shared"/>. A public key of low order gives the
    /// all-zero secret, which CryptoKit refuses and RFC 9180 (section 7.1.4) requires to be refused.
    /// </summary>
    private static void Agree(byte[] privateKey, ReadOnlySpan<byte> publicKey, byte[] shared)
    {
        if (publicKey.Length != KeySize) throw IncorrectKeySize();
        if (!X25519.CalculateAgreement(privateKey, 0, publicKey.ToArray(), 0, shared, 0))
        {
            CryptographicOperations.ZeroMemory(shared);
            throw new CryptographicException("The X25519 key agreement produced an all-zero shared secret.");
        }
    }

    // MARK: HPKE (RFC 9180), base mode, DHKEM(X25519, HKDF-SHA256), HKDF-SHA256, ChaCha20-Poly1305

    private static readonly byte[] KemSuiteID = [.. "KEM"u8, 0x00, 0x20];
    private static readonly byte[] HpkeSuiteID = [.. "HPKE"u8, 0x00, 0x20, 0x00, 0x01, 0x00, 0x03];
    private const int HashSize = 32;
    private const int AeadKeySize = 32;
    private const int NonceSize = 12;

    /// <summary>
    /// <c>HPKE.Sender(recipientKey:ciphersuite:info:)</c> followed by one <c>seal(_:authenticating:)</c>:
    /// the encapsulated key (the ephemeral public key) and the ciphertext with its 16-byte tag appended.
    /// </summary>
    public static (byte[] EncapsulatedKey, byte[] Ciphertext) Seal(ReadOnlySpan<byte> recipientPublicKey, ReadOnlySpan<byte> info,
        ReadOnlySpan<byte> plaintext, ReadOnlySpan<byte> authenticating)
    {
        if (recipientPublicKey.Length != KeySize) throw IncorrectKeySize();
        var ephemeral = SecretBuffer(KeySize);
        var dh = SecretBuffer(KeySize);
        try
        {
            // Encap: skE is a fresh random key, as `Curve25519.KeyAgreement.PrivateKey()` makes it.
            RandomNumberGenerator.Fill(ephemeral);
            var encapsulated = AgreementPublicKey(ephemeral);
            Agree(ephemeral, recipientPublicKey, dh);
            var ciphertext = SealWithSharedSecret(dh, encapsulated, recipientPublicKey, info, plaintext, authenticating);
            return (encapsulated, ciphertext);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(ephemeral);
            CryptographicOperations.ZeroMemory(dh);
        }
    }

    /// <summary>
    /// <c>HPKE.Recipient(privateKey:ciphersuite:info:encapsulatedKey:)</c> followed by one <c>open(_:authenticating:)</c>.
    /// Throws <see cref="CryptographicException"/> when the box does not open. The caller must erase the result.
    /// </summary>
    public static byte[] Open(ReadOnlySpan<byte> recipientPrivateKey, ReadOnlySpan<byte> info, ReadOnlySpan<byte> encapsulatedKey,
        ReadOnlySpan<byte> ciphertext, ReadOnlySpan<byte> authenticating)
    {
        if (recipientPrivateKey.Length != KeySize || encapsulatedKey.Length != KeySize) throw IncorrectKeySize();
        var scalar = SecretBuffer(KeySize);
        var dh = SecretBuffer(KeySize);
        try
        {
            recipientPrivateKey.CopyTo(scalar);
            var recipientPublicKey = AgreementPublicKey(scalar);
            Agree(scalar, encapsulatedKey, dh);
            using var context = KeySchedule(dh, encapsulatedKey, recipientPublicKey, info);
            if (ciphertext.Length < ChaChaPoly.TagSize) throw new CryptographicException("The sealed box is too short.");
            var combined = new byte[NonceSize + ciphertext.Length];
            context.Nonce.CopyTo(combined, 0);
            ciphertext.CopyTo(combined.AsSpan(NonceSize));
            return ChaChaPoly.Open(combined, context.Key, authenticating);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(scalar);
            CryptographicOperations.ZeroMemory(dh);
        }
    }

    private static byte[] SealWithSharedSecret(byte[] dh, ReadOnlySpan<byte> encapsulated, ReadOnlySpan<byte> recipientPublicKey,
        ReadOnlySpan<byte> info, ReadOnlySpan<byte> plaintext, ReadOnlySpan<byte> authenticating)
    {
        using var context = KeySchedule(dh, encapsulated, recipientPublicKey, info);
        var combined = ChaChaPoly.Seal(plaintext, context.Key, authenticating, context.Nonce);
        // CryptoKit's HPKE ciphertext is the AEAD output without the nonce: ciphertext followed by the tag.
        return combined[NonceSize..];
    }

    private sealed class Context(SymmetricKey key, byte[] nonce) : IDisposable
    {
        public SymmetricKey Key { get; } = key;
        public byte[] Nonce { get; } = nonce;

        public void Dispose()
        {
            Key.Dispose();
            CryptographicOperations.ZeroMemory(Nonce);
        }
    }

    /// <summary>ExtractAndExpand of DHKEM (RFC 9180 4.1), then KeySchedule in mode_base (5.1) for sequence number 0.</summary>
    private static Context KeySchedule(byte[] dh, ReadOnlySpan<byte> encapsulated, ReadOnlySpan<byte> recipientPublicKey, ReadOnlySpan<byte> info)
    {
        var kemContext = new byte[KeySize * 2];
        encapsulated.CopyTo(kemContext);
        recipientPublicKey.CopyTo(kemContext.AsSpan(KeySize));
        var eaePrk = SecretBuffer(HashSize);
        var sharedSecret = SecretBuffer(HashSize);
        var secret = SecretBuffer(HashSize);
        var key = SecretBuffer(AeadKeySize);
        var nonce = SecretBuffer(NonceSize);
        try
        {
            LabeledExtract(KemSuiteID, salt: [], "eae_prk", dh, eaePrk);
            LabeledExpand(KemSuiteID, eaePrk, "shared_secret", kemContext, sharedSecret);

            Span<byte> pskIDHash = stackalloc byte[HashSize];
            Span<byte> infoHash = stackalloc byte[HashSize];
            LabeledExtract(HpkeSuiteID, salt: [], "psk_id_hash", [], pskIDHash);
            LabeledExtract(HpkeSuiteID, salt: [], "info_hash", info, infoHash);
            var keyScheduleContext = new byte[1 + HashSize * 2];
            keyScheduleContext[0] = 0x00; // mode_base
            pskIDHash.CopyTo(keyScheduleContext.AsSpan(1));
            infoHash.CopyTo(keyScheduleContext.AsSpan(1 + HashSize));

            LabeledExtract(HpkeSuiteID, salt: sharedSecret, "secret", [], secret); // psk is empty in base mode
            LabeledExpand(HpkeSuiteID, secret, "key", keyScheduleContext, key);
            LabeledExpand(HpkeSuiteID, secret, "base_nonce", keyScheduleContext, nonce);
            return new Context(new SymmetricKey(key), nonce);
        }
        catch
        {
            CryptographicOperations.ZeroMemory(nonce);
            throw;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(eaePrk);
            CryptographicOperations.ZeroMemory(sharedSecret);
            CryptographicOperations.ZeroMemory(secret);
            CryptographicOperations.ZeroMemory(key);
        }
    }

    private static readonly byte[] Version = "HPKE-v1"u8.ToArray();

    /// <summary><c>LabeledExtract(salt, label, ikm) = Extract(salt, "HPKE-v1" || suite_id || label || ikm)</c>.</summary>
    private static void LabeledExtract(ReadOnlySpan<byte> suiteID, ReadOnlySpan<byte> salt, string label, ReadOnlySpan<byte> ikm, Span<byte> output)
    {
        var labelBytes = Encoding.ASCII.GetBytes(label);
        var labeled = SecretBuffer(Version.Length + suiteID.Length + labelBytes.Length + ikm.Length);
        try
        {
            var at = 0;
            Version.CopyTo(labeled, at); at += Version.Length;
            suiteID.CopyTo(labeled.AsSpan(at)); at += suiteID.Length;
            labelBytes.CopyTo(labeled, at); at += labelBytes.Length;
            ikm.CopyTo(labeled.AsSpan(at));
            // An empty salt is HashLen zero bytes (RFC 5869 2.2); HMAC pads a short key with zeros, so both agree.
            _ = HKDF.Extract(HashAlgorithmName.SHA256, labeled, salt, output);
        }
        finally { CryptographicOperations.ZeroMemory(labeled); }
    }

    /// <summary><c>LabeledExpand(prk, label, info, L) = Expand(prk, I2OSP(L, 2) || "HPKE-v1" || suite_id || label || info, L)</c>.</summary>
    private static void LabeledExpand(ReadOnlySpan<byte> suiteID, ReadOnlySpan<byte> prk, string label, ReadOnlySpan<byte> info, Span<byte> output)
    {
        var labelBytes = Encoding.ASCII.GetBytes(label);
        var labeled = new byte[2 + Version.Length + suiteID.Length + labelBytes.Length + info.Length];
        labeled[0] = (byte)(output.Length >> 8);
        labeled[1] = (byte)output.Length;
        var at = 2;
        Version.CopyTo(labeled, at); at += Version.Length;
        suiteID.CopyTo(labeled.AsSpan(at)); at += suiteID.Length;
        labelBytes.CopyTo(labeled, at); at += labelBytes.Length;
        info.CopyTo(labeled.AsSpan(at));
        HKDF.Expand(HashAlgorithmName.SHA256, prk, output, labeled);
    }
}

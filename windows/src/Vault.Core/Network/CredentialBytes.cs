using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Vault.Core;

// Port of Sources/VaultCore/CredentialBytes.swift.
//
// Windows mechanisms that replace Swift ones:
// - The bytes live in an array allocated with GC.AllocateUninitializedArray(pinned: true), so the
//   collector never moves them and leaves no stale copy behind; erasure is CryptographicOperations.ZeroMemory.
// - Swift's deinit erases deterministically when the last reference goes. C# has no such moment, so the
//   finalizer erases (the same guarantee, later) and Dispose() erases at once for callers that want it.
// - CustomStringConvertible/CustomDebugStringConvertible become ToString() and [DebuggerDisplay];
//   CustomReflectable (an empty Mirror) becomes a [DebuggerTypeProxy] that shows no members.
// - Decodable: CredentialJSONDecoder decodes CredentialBytes through ICredentialDecodable. Any other JSON
//   reader (VaultJson / System.Text.Json) gets CredentialJSONError.RequiresByteDecoder from the converter,
//   exactly as Swift's JSONDecoder does.

/// <summary>
/// Independent, erasable ownership for Cargo's credential-bearing values.
/// Description and reflection deliberately expose no bytes.
/// </summary>
[DebuggerDisplay("<CredentialBytes: redacted>")]
[DebuggerTypeProxy(typeof(RedactedDebugView))]
[JsonConverter(typeof(CredentialBytesJsonConverter))]
public sealed class CredentialBytes : ICredentialDecodable<CredentialBytes>, IDisposable
{
    private readonly Lock mutex = new();
    private byte[] storage;
    private bool erased;
    private readonly Action<ReadOnlySpan<byte>>? afterErasure;

    public CredentialBytes(ReadOnlySpan<byte> copying) : this(copying, afterErasure: null) { }

    internal CredentialBytes(ReadOnlySpan<byte> copying, Action<ReadOnlySpan<byte>>? afterErasure)
    {
        storage = Allocate(copying.Length);
        copying.CopyTo(storage);
        this.afterErasure = afterErasure;
    }

    /// <summary>
    /// Swift's <c>init(from decoder: Decoder)</c>: only <see cref="CredentialJSONDecoder"/> can produce one.
    /// The decoder's copy is erased before this returns.
    /// </summary>
    public static CredentialBytes FromDecoder(CredentialDecoder decoder)
    {
        var data = decoder.CredentialData();
        try
        {
            var result = new CredentialBytes(data);
            decoder.Adopt(result);
            return result;
        }
        finally { CryptographicOperations.ZeroMemory(data); }
    }

    public int Count
    {
        get { lock (mutex) return storage.Length; }
    }

    /// <summary>Swift's <c>withBytes</c>: the bytes are valid only inside <paramref name="body"/>, which runs under the lock.</summary>
    public T WithBytes<T>(Func<ReadOnlySpan<byte>, T> body)
    {
        lock (mutex) return body(storage);
    }

    public void WithBytes(Action<ReadOnlySpan<byte>> body)
    {
        lock (mutex) body(storage);
    }

    public void Zeroize()
    {
        lock (mutex)
        {
            if (erased) return;
            CryptographicOperations.ZeroMemory(storage);
            afterErasure?.Invoke(storage);
            storage = [];
            erased = true;
        }
    }

    /// <summary>Swift's <c>deinit</c>, deterministically.</summary>
    public void Dispose()
    {
        Zeroize();
        GC.SuppressFinalize(this);
    }

    /// <summary>Swift's <c>deinit { zeroize() }</c> for an instance nobody disposed.</summary>
    ~CredentialBytes() => Zeroize();

    public override string ToString() => "<CredentialBytes: redacted>";

    /// <summary>A pinned buffer the collector never moves or copies. Empty needs no pinning.</summary>
    internal static byte[] Allocate(int count) => count == 0 ? [] : GC.AllocateUninitializedArray<byte>(count, pinned: true);
}

/// <summary>What the debugger shows for a redacted type: nothing (Swift's empty <c>Mirror</c>).</summary>
internal sealed class RedactedDebugView
{
    public RedactedDebugView(object value) => _ = value;
}

/// <summary>
/// CredentialBytes is <c>Decodable</c> only through a byte decoder. Swift's <c>init(from:)</c> throws
/// <c>requiresByteDecoder</c> for every other decoder; this converter does the same for VaultJson.
/// CredentialBytes is not <c>Encodable</c> in Swift, so writing one is refused.
/// </summary>
internal sealed class CredentialBytesJsonConverter : JsonConverter<CredentialBytes>
{
    public override CredentialBytes Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        throw CredentialJSONError.RequiresByteDecoder;

    public override void Write(Utf8JsonWriter writer, CredentialBytes value, JsonSerializerOptions options) =>
        throw new NotSupportedException("CredentialBytes is not Encodable: credentials are never written as JSON.");
}

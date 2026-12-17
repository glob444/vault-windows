using System.Security.Cryptography;

namespace Vault.Core;

/// <summary>
/// Immutable bytes with structural equality: the stand-in for a Swift <c>Data</c> stored in a
/// model struct. Encodes as base64, like Swift's default <c>Data</c> coding.
/// </summary>
public sealed class ValueBytes : IEquatable<ValueBytes>
{
    public static readonly ValueBytes Empty = new([]);

    private readonly byte[] bytes;

    public ValueBytes(ReadOnlySpan<byte> bytes) => this.bytes = bytes.ToArray();

    public int Count => bytes.Length;
    public bool IsEmpty => bytes.Length == 0;
    public ReadOnlySpan<byte> AsSpan() => bytes;
    public byte[] ToArray() => (byte[])bytes.Clone();
    public string ToBase64() => Convert.ToBase64String(bytes);

    public bool Equals(ValueBytes? other) => other is not null && bytes.AsSpan().SequenceEqual(other.bytes);
    public override bool Equals(object? obj) => Equals(obj as ValueBytes);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.AddBytes(bytes);
        return hash.ToHashCode();
    }

    public static bool operator ==(ValueBytes? left, ValueBytes? right) => left is null ? right is null : left.Equals(right);
    public static bool operator !=(ValueBytes? left, ValueBytes? right) => !(left == right);

    /// <summary>Never prints the contents: these are often keys.</summary>
    public override string ToString() => $"<ValueBytes: {bytes.Length} bytes>";

    /// <summary>Compares without revealing where the bytes differ. Use for secrets and tags.</summary>
    public bool FixedTimeEquals(ReadOnlySpan<byte> other) => CryptographicOperations.FixedTimeEquals(bytes, other);
}

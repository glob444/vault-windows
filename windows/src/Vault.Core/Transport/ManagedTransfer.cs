namespace Vault.Core;

// Placeholder so that callers compile. The transport work package replaces this file with the
// managed port of Sources/VaultTransport/VaultTransport.c.
internal sealed class ManagedTransfer : IVaultTransfer
{
    public void Cancel() { }

    public Task<int> SendAsync(ReadOnlyMemory<byte> url, string method, ReadOnlyMemory<byte> headers, ReadOnlyMemory<byte>? body,
        string proxy, ReadOnlyMemory<byte> username, ReadOnlyMemory<byte> password, int timeoutMilliseconds, string? certificateAuthority) =>
        throw new NotImplementedException("The managed transfer engine has not been merged yet.");

    public ReadOnlyMemory<byte> Body => default;
    public ReadOnlyMemory<byte> Headers => default;
    public int Status => 0;
    public void Dispose() { }
}

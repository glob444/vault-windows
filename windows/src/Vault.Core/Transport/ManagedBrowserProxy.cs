namespace Vault.Core;

// Placeholder so that callers compile. The transport work package replaces this file with the
// managed port of Sources/VaultTransport/BrowserProxy.c.
internal sealed class ManagedBrowserProxy : IVaultBrowserProxy
{
    public static ManagedBrowserProxy? Create(string proxy, ReadOnlySpan<byte> username, ReadOnlySpan<byte> password,
        string? certificateAuthority, string? allowedHosts, string? blockedHosts) =>
        throw new NotImplementedException("The managed browser relay has not been merged yet.");

    public ushort Port => 0;
    public void EnableDestinationAudit() { }
    public string? CopyDestinations() => null;
    public void Cancel() { }
    public void Dispose() { }
}

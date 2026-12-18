using Vault.Core;

namespace Vault.App;

// Port of Sources/VaultApp/AccountBrowserService.swift. Only the members that other files use are
// declared here; the private ones are the porter's to add, as in Swift.

/// <summary>
/// Opens one Chrome profile per account, routes it through the account's proxy and answers the Vault
/// browser extension. Owned lazily by the model (<see cref="VaultModel.Browser"/>).
/// </summary>
public sealed class AccountBrowserService : IDisposable
{
    public BrowserHTTPServer Server { get; } = new();
    public BrowserNativeServer NativeServer { get; } = new();
    public BrowserCredentialGrants CredentialGrants { get; } = new();
    public BrowserCredentialGrants LaunchGrants { get; } = new();
    public BrowserCredentialGrants AutomaticFillGrants { get; } = new();
    public BrowserCredentialGrants RegistrationGrants { get; } = new();
    public BrowserCaptureTokens? CaptureTokens { get; set; }
    public BrowserReceiptOverlay ReceiptOverlay { get; } = new();
    public string ExtensionID { get; private set; } = "";

    public AccountBrowserService(VaultModel model) => throw new NotImplementedException();

    /// <summary>The folder with one Chrome profile per account: &lt;store&gt;\Browser\Profiles.</summary>
    public string ProfileRoot => throw new NotImplementedException();

    /// <summary>The chrome.exe Vault will start, or null when none is found.</summary>
    public string? ChromeExecutable => throw new NotImplementedException();

    public string AvailabilityText => throw new NotImplementedException();

    public void ChooseChrome() => throw new NotImplementedException();

    public void Revoke(Guid accountID) => throw new NotImplementedException();

    public void Lock(bool stopProxies = true) => throw new NotImplementedException();

    public void ShowReceipt(BrowserCaptureReceipt receipt, Account account) => throw new NotImplementedException();

    /// <summary>Throws <see cref="ProxyError"/> locked, or <see cref="SteamWebError"/> when an open account browser would change its route.</summary>
    public void CheckProxyTransition(ProxySettings settings) => throw new NotImplementedException();

    public static readonly Uri PasswordManagerURL = new("chrome://password-manager/passwords");

    public Task CreateSteamAccountAsync(CancellationToken cancellationToken = default) => throw new NotImplementedException();

    public Task ResumeSteamRegistrationAsync(Guid accountID, CancellationToken cancellationToken = default) =>
        throw new NotImplementedException();

    /// <summary>
    /// <paramref name="page"/> replaces the action's default URL only with another launch page,
    /// such as a different backpack expander quantity.
    /// </summary>
    public Task OpenAsync(Guid accountID, BrowserAction action, Uri? page = null, CancellationToken cancellationToken = default) =>
        throw new NotImplementedException();

    public Task OpenPasswordManagerAsync(Guid accountID, CancellationToken cancellationToken = default) =>
        throw new NotImplementedException();

    public void Close(Guid accountID) => throw new NotImplementedException();

    /// <summary>Throws <see cref="ProxyError"/>.</summary>
    public void RequireBrowserRoute(Guid accountID) => throw new NotImplementedException();

    public void RefreshStatus(Guid accountID) => throw new NotImplementedException();

    public void RevealExtension() => throw new NotImplementedException();

    /// <summary>Called only by the private named pipe, never the HTTP capture listener.</summary>
    public Task<byte[]> HandleNativeMessageAsync(byte[] data, CancellationToken cancellationToken = default) =>
        throw new NotImplementedException();

    public BrowserHTTPResponse HandleCapture(BrowserHTTPRequest request) => throw new NotImplementedException();

    /// <summary>
    /// Windows addition, called by <see cref="VaultModel.Dispose"/> at quit: <see cref="Lock"/>, then
    /// stops both servers, every relay and the overlay for good. Account browsers keep running.
    /// </summary>
    public void Dispose() => throw new NotImplementedException();
}

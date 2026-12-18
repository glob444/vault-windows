using System.Windows;
using Vault.App.Platform;
using Vault.Core;

namespace Vault.App;

// Port of Sources/VaultApp/BrowserReceiptOverlay.swift, the class and the VaultModel extension. Its views
// (ReceiptStackView, ReceiptOverlayView) are in Views/. Only the members that other files use are declared.

/// <summary>A native window above the account browser, not a Steam DOM element.</summary>
public sealed class BrowserReceiptOverlay : IDisposable
{
    /// <summary>The panel while a receipt or the autofill card is up (shown or waiting for its browser window), else null.</summary>
    public OverlayPanel? Panel => throw new NotImplementedException();

    /// <summary>Receipts on screen for the current account, newest first.</summary>
    public ValueList<BrowserCaptureReceipt> Receipts => throw new NotImplementedException();

    public void Show(BrowserCaptureReceipt receipt, Account account, string profile, string executable) =>
        throw new NotImplementedException();

    /// <summary>Swift's generic <c>present(_ view: Content, …)</c>.</summary>
    public void Present(FrameworkElement view, Guid accountID, string profile, string executable, string title,
        Func<bool>? isCurrent = null) => throw new NotImplementedException();

    public void Dismiss(Guid? accountID = null) => throw new NotImplementedException();

    /// <summary>Whether a process with these arguments is this account's browser: this executable with this profile.</summary>
    public static bool MatchesAccount(IReadOnlyList<string> arguments, string profile, string executable) =>
        throw new NotImplementedException();

    /// <summary>
    /// Where the panel goes: the bottom right corner of the browser window, kept inside the display's
    /// work area. Null hides it (the browser window is off that display).
    /// </summary>
    public static PixelRect? Placement(PixelRect browser, PixelRect visible, PixelSize size, double scale) =>
        OverlayPlacement.BottomRight(browser, visible, size, scale);

    /// <summary>
    /// The browser window the receipt is pinned to, or null to hide it.
    /// <paramref name="windows"/> are the browser's own windows, front to back. macOS recognises an open
    /// or save dialog by its twin window in the file-panel service; on Windows such a dialog is a window
    /// of the dialog class, which <see cref="ExternalWindows.HostWindow(IReadOnlyList{ExternalWindow})"/> knows.
    /// </summary>
    public static ExternalWindow? HostWindow(IReadOnlyList<ExternalWindow> windows) => ExternalWindows.HostWindow(windows);

    /// <summary>Closes the panel and stops following the browser window. Windows addition, called at quit.</summary>
    public void Dispose() => throw new NotImplementedException();
}

public sealed partial class VaultModel
{
    public void EnableBrowserReceiptOverlay() => throw new NotImplementedException();
}

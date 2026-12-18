using System.Windows;
using Vault.Core;

namespace Vault.App.Views;

// Stub of `struct ReceiptStackView: View` in Sources/VaultApp/BrowserReceiptOverlay.swift. The class name, base class, constructor and
// parameters are final. To port: add ReceiptStackView.xaml (x:Class="Vault.App.Views.ReceiptStackView"), call
// InitializeComponent() at the end of the constructor, and remove this comment.

/// <summary>Every receipt still on screen for one account, newest first. Only the top card repeats the account, so two saves read as one group.</summary>
public partial class ReceiptStackView : AppView
{
    public ReceiptStackView(ValueList<BrowserCaptureReceipt> receipts, string accountName, string displayName, Action<Guid> close)
    {
        Receipts = receipts;
        AccountName = accountName;
        DisplayName = displayName;
        Close = close;
    }

    public ValueList<BrowserCaptureReceipt> Receipts { get; }

    public string AccountName { get; }

    public string DisplayName { get; }

    public Action<Guid> Close { get; }
}

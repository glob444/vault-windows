using System.Windows;
using Vault.Core;

namespace Vault.App.Views;

// Port of `struct ReceiptStackView: View` in Sources/VaultApp/BrowserReceiptOverlay.swift.
//
// Windows note: the receipts of one stack never change (the overlay makes a new stack instead), so the rows
// are made once, before the XAML is loaded, and the cards exist as soon as the stack is measured.

/// <summary>Every receipt still on screen for one account, newest first. Only the top card repeats the account, so two saves read as one group.</summary>
public partial class ReceiptStackView : AppView
{
    public ReceiptStackView(ValueList<BrowserCaptureReceipt> receipts, string accountName, string displayName, Action<Guid> close)
    {
        ArgumentNullException.ThrowIfNull(receipts);
        ArgumentNullException.ThrowIfNull(close);
        Receipts = receipts;
        AccountName = accountName;
        DisplayName = displayName;
        Close = close;
        // ForEach(Array(receipts.enumerated()), id: \.element.id) { index, receipt in … showsAccount: index == 0 … }
        Rows = receipts.Select((receipt, index) => new ReceiptStackRow(receipt, accountName, displayName, ShowsAccount: index == 0,
            Close: () => close(receipt.Id), Margin: new Thickness(0, index == 0 ? 0 : 8, 0, 0))).ToValueList();
        InitializeComponent();
    }

    public ValueList<BrowserCaptureReceipt> Receipts { get; }

    public string AccountName { get; }

    public string DisplayName { get; }

    public Action<Guid> Close { get; }

    /// <summary>One row per receipt, in the order of <see cref="Receipts"/>.</summary>
    public ValueList<ReceiptStackRow> Rows { get; }
}

/// <summary>What one card of a <see cref="ReceiptStackView"/> is given.</summary>
public sealed record ReceiptStackRow(BrowserCaptureReceipt Receipt, string AccountName, string DisplayName, bool ShowsAccount, Action Close,
    Thickness Margin)
{
    /// <summary>Names nothing of the receipt or the account.</summary>
    public override string ToString() => "<ReceiptStackRow>";
}

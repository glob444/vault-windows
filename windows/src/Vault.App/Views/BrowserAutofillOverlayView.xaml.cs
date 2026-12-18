using System.Windows;
using Vault.Core;

namespace Vault.App.Views;

// Port of `struct BrowserAutofillOverlayView: View` in Sources/VaultApp/BrowserAutofillOverlay.swift.

/// <summary>The autofill card shown over the account browser. Observes its state.</summary>
public partial class BrowserAutofillOverlayView : AppView
{
    public BrowserAutofillOverlayView(BrowserAutofillState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        State = state;
        Observe(() => State);
        Rows = SyncedList(() => State.Receipts.Select(receipt => new AutofillReceiptRow(this, receipt)), row => row.Receipt.Id);
        InitializeComponent();
    }

    public BrowserAutofillState State { get; }

    /// <summary><c>ForEach(state.receipts, id: \.id)</c>.</summary>
    public KeyedList<Guid, AutofillReceiptRow> Rows { get; }

    public bool CanFillLogin => State.CanFill("login");

    public bool CanFillCode => State.CanFill("guardCode");

    public bool HasReceipts => !State.Receipts.IsEmpty;

    public string CollapseSymbol => State.Collapsed ? "chevron.up" : "chevron.down";

    public string CollapseName => State.Collapsed ? "Expand autofill" : "Minimize autofill";

    private void CollapseClicked(object sender, RoutedEventArgs e) => State.Collapsed = !State.Collapsed;

    private void FillLoginClicked(object sender, RoutedEventArgs e) => State.Request("login");

    private void FillCodeClicked(object sender, RoutedEventArgs e) => State.Request("guardCode");

    /// <summary><c>close: { state.receipts.removeAll { $0.id == receipt.id } }</c> for the card of one row.</summary>
    internal void Remove(Guid id) => State.Receipts = State.Receipts.RemoveAll(other => other.Id == id);
}

/// <summary>What one receipt card of a <see cref="BrowserAutofillOverlayView"/> is given.</summary>
public sealed record AutofillReceiptRow(BrowserAutofillOverlayView Owner, BrowserCaptureReceipt Receipt)
{
    /// <summary>Takes this receipt off the card.</summary>
    public Action Close => () => Owner.Remove(Receipt.Id);

    /// <summary>Names nothing of the receipt.</summary>
    public override string ToString() => "<AutofillReceiptRow>";
}

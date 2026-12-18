using System.Windows;
using Vault.Core;

namespace Vault.App.Views;

// Port of `struct ReceiptOverlayView: View` in Sources/VaultApp/BrowserReceiptOverlay.swift.
//
// Windows notes:
// - The card lives in a panel whose size is measured from its content the moment it is created, so what it
//   shows may not wait for the view's next refresh. Everything the XAML reads is therefore one value, Card,
//   kept in a dependency property and rebuilt in the same call that changes a parameter or the copied state.
// - NSPasteboard.general is the model's pasteboard; the model comes from the scope the overlay panel is given.

/// <summary>One receipt card of the browser overlay.</summary>
public partial class ReceiptOverlayView : AppView
{
    public static readonly DependencyProperty ReceiptProperty = Parameter<ReceiptOverlayView, BrowserCaptureReceipt>(nameof(Receipt));
    public static readonly DependencyProperty AccountNameProperty = Parameter<ReceiptOverlayView, string>(nameof(AccountName));
    public static readonly DependencyProperty DisplayNameProperty = Parameter<ReceiptOverlayView, string>(nameof(DisplayName));
    public static readonly DependencyProperty ShowsAccountProperty = Parameter<ReceiptOverlayView, bool>(nameof(ShowsAccount), true);
    public static readonly DependencyProperty CloseProperty = Parameter<ReceiptOverlayView, Action>(nameof(Close));

    private static readonly DependencyPropertyKey CardPropertyKey = DependencyProperty.RegisterReadOnly(
        nameof(Card), typeof(ReceiptCard), typeof(ReceiptOverlayView), new PropertyMetadata(ReceiptCard.Empty));

    /// <summary>What the card shows now.</summary>
    public static readonly DependencyProperty CardProperty = CardPropertyKey.DependencyProperty;

    private string? copiedValue;

    public ReceiptOverlayView()
    {
        InitializeComponent();
    }

    public BrowserCaptureReceipt? Receipt
    {
        get => (BrowserCaptureReceipt?)GetValue(ReceiptProperty);
        set => SetValue(ReceiptProperty, value);
    }

    public string? AccountName
    {
        get => (string?)GetValue(AccountNameProperty);
        set => SetValue(AccountNameProperty, value);
    }

    public string? DisplayName
    {
        get => (string?)GetValue(DisplayNameProperty);
        set => SetValue(DisplayNameProperty, value);
    }

    public bool ShowsAccount
    {
        get => (bool)GetValue(ShowsAccountProperty);
        set => SetValue(ShowsAccountProperty, value);
    }

    public Action? Close
    {
        get => (Action?)GetValue(CloseProperty);
        set => SetValue(CloseProperty, value);
    }

    /// <summary>Everything the XAML shows, as one value that changes together with the parameters.</summary>
    public ReceiptCard Card => (ReceiptCard)GetValue(CardProperty);

    /// <summary><c>@State private var copiedValue</c>: the value whose Copy button was pressed last.</summary>
    private string? CopiedValue
    {
        get => copiedValue;
        set
        {
            if (!SetState(ref copiedValue, value)) return;
            UpdateCard();
        }
    }

    protected override void OnPropertyChanged(DependencyPropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.Property == ReceiptProperty || e.Property == AccountNameProperty || e.Property == DisplayNameProperty
            || e.Property == ShowsAccountProperty)
        {
            UpdateCard();
        }
    }

    private void UpdateCard() => SetValue(CardPropertyKey, ReceiptCard.For(Receipt, AccountName ?? "", DisplayName ?? "", ShowsAccount, copiedValue));

    private void DismissClicked(object sender, RoutedEventArgs e) => Close?.Invoke();

    private void CopyValueClicked(object sender, RoutedEventArgs e) => CopyValue(Receipt?.Value);

    private void CopyObservedClicked(object sender, RoutedEventArgs e) => CopyValue(Receipt?.ObservedValue);

    private void CopyValue(string? value)
    {
        if (value is null) return;
        var model = VaultScope.GetModel(this) ?? throw new InvalidOperationException(
            "ReceiptOverlayView has no VaultModel in scope. Whoever creates its window calls VaultScope.Set(root, model).");
        // NSPasteboard.general.clearContents(); setString(value, forType: .string)
        _ = model.Pasteboard.SetString(value);
        CopiedValue = value;
    }
}

/// <summary>One value box of a receipt card: the saved value, or the value seen on Steam that was not saved.</summary>
public sealed record ReceiptValueBox(bool Shown, string Title, string Value, bool Copied)
{
    public static ReceiptValueBox None { get; } = new(false, "", "", false);

    public string CopyLabel => Copied ? "Copied" : "Copy";

    public string CopySymbol => Copied ? "checkmark" : "doc.on.doc";

    /// <summary><c>.accessibilityLabel("Copy " + title.lowercased())</c>.</summary>
    public string CopyName => "Copy " + ModelText.Lowercased(Title);

    /// <summary>Never prints the captured value (a record's generated <c>ToString</c> would).</summary>
    public override string ToString() => "<ReceiptValueBox: redacted>";
}

/// <summary>What a <see cref="ReceiptOverlayView"/> shows: the Swift view's computed properties and conditions, evaluated once.</summary>
public sealed record ReceiptCard(bool Warning, string Title, string Outcome, bool ShowsAccount, string Initials, string DisplayName,
    string AccountName, ReceiptValueBox Saved, ReceiptValueBox Observed, bool ShowsFootnote, string Footnote, string Time)
{
    /// <summary>A view whose receipt has not been set yet.</summary>
    public static ReceiptCard Empty { get; } = new(false, "", "", false, "", "", "", ReceiptValueBox.None, ReceiptValueBox.None, false, "", "");

    public static ReceiptCard For(BrowserCaptureReceipt? receipt, string accountName, string displayName, bool showsAccount, string? copiedValue)
    {
        if (receipt is null) return Empty;
        var warning = receipt.Outcome is SteamDetailCaptureResult.OutcomeKind.Kept or SteamDetailCaptureResult.OutcomeKind.Conflict;
        var outcome = receipt.Outcome switch
        {
            SteamDetailCaptureResult.OutcomeKind.Saved => "Saved to your account",
            SteamDetailCaptureResult.OutcomeKind.AlreadySaved => "Already saved in Vault",
            SteamDetailCaptureResult.OutcomeKind.Kept => "Your saved value was kept",
            SteamDetailCaptureResult.OutcomeKind.Conflict => "Not saved · review needed",
            _ => throw new ArgumentOutOfRangeException(nameof(receipt), receipt.Outcome, null),
        };
        var saved = receipt.Value is { } value
            ? new ReceiptValueBox(true, warning ? "Saved in Vault" : "Saved value", value, copiedValue == value)
            : ReceiptValueBox.None;
        var observed = receipt.ObservedValue is { } seen
            ? new ReceiptValueBox(true, "Detected on Steam · not saved", seen, copiedValue == seen)
            : ReceiptValueBox.None;
        string? footnote = null;
        if (receipt.FieldLabel is { } label && receipt.Detail.IsRedemption()) footnote = label;
        else if (warning) footnote = receipt.Message;
        return new ReceiptCard(warning, receipt.Detail.Label(), outcome, showsAccount,
            new Account { DisplayName = displayName, Login = accountName }.Initials, displayName, accountName,
            saved, observed, footnote is not null, footnote ?? "",
            // Text(receipt.recordedAt, style: .time): the short time in the user's format.
            receipt.RecordedAt.ToLocalTime().ToString("t", UserCulture.Current));
    }

    /// <summary>Never prints the captured values (a record's generated <c>ToString</c> would).</summary>
    public override string ToString() => "<ReceiptCard: redacted>";
}

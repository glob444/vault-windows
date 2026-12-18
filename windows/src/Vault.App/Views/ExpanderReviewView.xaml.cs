using System.Globalization;
using System.Windows;
using Vault.Core;

namespace Vault.App.Views;

// Port of `struct ExpanderReviewView: View` in Sources/VaultApp/UtilitiesView.swift: the sheet that asks before
// expanders are consumed. Its Use button is prominent but not the default button (Swift gives it no
// .defaultAction), so Enter never consumes an expander; Escape is Cancel.

/// <summary>Asks before Vault permanently uses backpack expanders.</summary>
internal sealed partial class ExpanderReviewView : VaultView
{
    public static readonly DependencyProperty AccountProperty = Parameter<ExpanderReviewView, Account>(nameof(Account));
    public static readonly DependencyProperty ReviewProperty = Parameter<ExpanderReviewView, ExpanderReview>(nameof(Review));
    public static readonly DependencyProperty UseProperty = Parameter<ExpanderReviewView, Action>(nameof(Use));

    public ExpanderReviewView()
    {
        InitializeComponent();
    }

    public Account? Account
    {
        get => (Account?)GetValue(AccountProperty);
        set => SetValue(AccountProperty, value);
    }

    public ExpanderReview? Review
    {
        get => (ExpanderReview?)GetValue(ReviewProperty);
        set => SetValue(ReviewProperty, value);
    }

    public Action? Use
    {
        get => (Action?)GetValue(UseProperty);
        set => SetValue(UseProperty, value);
    }

    private int Count => Review?.Count ?? 0;

    private int Slots => Review?.Slots ?? 0;

    public string Title => Count == 1 ? "Use one backpack expander?" : $"Use {Number(Count)} backpack expanders?";

    public string FromSlots => Number(Slots);

    public string ToSlots => $"{Number((int)Math.Min(BackpackSnapshot.MaxSlots, Slots + 100L * Count))} slots";

    public string Explanation => Count == 1
        ? "This permanently consumes one expander from this account’s TF2 backpack. Vault will check the item and capacity again before using it."
        : $"This permanently consumes {Number(Count)} expanders from this account’s TF2 backpack. Vault uses them one at a time, checks the items and capacity first, waits for Steam to confirm each one, and stops at the first problem.";

    public string ItemsLine =>
        $"SteamID {Account?.SteamID ?? "—"} · {(Count == 1 ? "Item" : "Items")} {string.Join(", ", Review?.AssetIDs ?? ValueList<string>.Empty)}";

    public string UseTitle => Count == 1 ? "Use one expander" : $"Use {Number(Count)} expanders";

    private static string Number(int value) => value.ToString(CultureInfo.InvariantCulture);

    private void CancelClicked(object sender, RoutedEventArgs e) => Dismiss();

    private void UseClicked(object sender, RoutedEventArgs e) => Use?.Invoke();
}

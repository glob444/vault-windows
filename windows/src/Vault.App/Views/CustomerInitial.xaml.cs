using System.Windows;
using System.Windows.Automation.Peers;
using Vault.Core;

namespace Vault.App.Views;

// Port of `private struct CustomerInitial: View` in Sources/VaultApp/CustomerLedgerViews.swift. The Swift letter is
// SF Rounded semibold; the app's font (Inter) has no rounded design, so it is Inter semibold at the same size.

/// <summary>First letter of the name on a teal circle.</summary>
internal sealed partial class CustomerInitial : AppView
{
    public static readonly DependencyProperty CustomerProperty = Parameter<CustomerInitial, Customer>(nameof(Customer));
    public static readonly DependencyProperty SizeProperty = Parameter<CustomerInitial, double>(nameof(Size), 28.0);

    public CustomerInitial()
    {
        InitializeComponent();
    }

    public Customer? Customer
    {
        get => (Customer?)GetValue(CustomerProperty);
        set => SetValue(CustomerProperty, value);
    }

    public double Size
    {
        get => (double)GetValue(SizeProperty);
        set => SetValue(SizeProperty, value);
    }

    /// <summary><c>customer.name.trimmingCharacters(in: .whitespaces).first.map { String($0).uppercased() } ?? "?"</c>.</summary>
    public string Letter
    {
        get
        {
            var name = ModelText.TrimmingWhitespaces(Customer?.Name ?? "");
            if (name.Length == 0) return "?";
            // The first character as the user sees it (a surrogate pair or a letter with marks stays whole).
            var first = System.Globalization.StringInfo.GetNextTextElementLength(name);
            return name[..first].ToUpperInvariant();
        }
    }

    public double LetterSize => Size * 0.45;

    /// <summary><c>.accessibilityHidden(true)</c>.</summary>
    protected override AutomationPeer? OnCreateAutomationPeer() => null;
}

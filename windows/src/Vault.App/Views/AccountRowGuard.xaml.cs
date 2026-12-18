using System.Windows;
using System.Windows.Controls;
using Vault.Core;

namespace Vault.App.Views;

// Port of `struct AccountRowGuard: View` in Sources/VaultApp/SteamGuardClock.swift.

/// <summary>The Guard code and countdown ring of an account row. Observes the Guard clock (<c>Model.GuardClock</c>), so only it refreshes every second.</summary>
public partial class AccountRowGuard : VaultView
{
    public static readonly DependencyProperty AccountProperty = Parameter<AccountRowGuard, Account>(nameof(Account));
    public static readonly DependencyProperty CopiedProperty = Parameter<AccountRowGuard, bool>(nameof(Copied), false);
    public static readonly DependencyProperty HideCodeProperty = Parameter<AccountRowGuard, bool>(nameof(HideCode), false);

    public AccountRowGuard()
    {
        InitializeComponent();
        // Swift: @ObservedObject var clock.
        Observe(() => Model.GuardClock);
    }

    public Account? Account
    {
        get => (Account?)GetValue(AccountProperty);
        set => SetValue(AccountProperty, value);
    }

    public bool Copied
    {
        get => (bool)GetValue(CopiedProperty);
        set => SetValue(CopiedProperty, value);
    }

    public bool HideCode
    {
        get => (bool)GetValue(HideCodeProperty);
        set => SetValue(HideCodeProperty, value);
    }

    public bool HasGuard => Account?.HasGuard == true;

    /// <summary>Swift: <c>clock.code(for: account)</c>.</summary>
    public string Code => Account is { } account ? Model.GuardClock.Code(account) ?? "" : "";

    public int SecondsRemaining => Model.GuardClock.SecondsRemaining;

    /// <summary>Swift: <c>if hideCode &amp;&amp; account.hasGuard</c>.</summary>
    public bool ShowsHiddenCode => HideCode && HasGuard;

    /// <summary>Swift: <c>else if let code = clock.code(for: account)</c>.</summary>
    public bool ShowsCode => !ShowsHiddenCode && Account is { } account && Model.GuardClock.Code(account) is not null;

    public bool ShowsNoGuard => !ShowsHiddenCode && !ShowsCode;

    /// <summary>Swift: <c>.opacity(copied ? 0 : 1)</c>.</summary>
    public double CodeOpacity => Copied ? 0 : 1;

    /// <summary>Centers the "Copied" label on the code's middle line: the Canvas that carries it has no height.</summary>
    private void CopiedLabelSizeChanged(object sender, SizeChangedEventArgs e) => Canvas.SetTop(CopiedLabel, -e.NewSize.Height / 2);
}

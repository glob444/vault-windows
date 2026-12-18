using System.Windows;
using Vault.App.Platform;
using Vault.Core;

namespace Vault.App.Views;

// Port of `altRow(_:)` in CustomerEditor (Sources/VaultApp/CustomerLedgerViews.swift), with the hairline the
// ForEach puts above every row but the first, and `altBinding(_:_:)`.

/// <summary>One alt account of a customer: note, Steam ID, Open, Copy and remove.</summary>
internal sealed partial class CustomerAltRow : VaultView
{
    public static readonly DependencyProperty CustomerIDProperty = Parameter<CustomerAltRow, Guid>(nameof(CustomerID));
    public static readonly DependencyProperty AltProperty = Parameter<CustomerAltRow, AltAccount>(nameof(Alt));

    public CustomerAltRow()
    {
        InitializeComponent();
    }

    public Guid CustomerID
    {
        get => (Guid)GetValue(CustomerIDProperty);
        set => SetValue(CustomerIDProperty, value);
    }

    public AltAccount? Alt
    {
        get => (AltAccount?)GetValue(AltProperty);
        set => SetValue(AltProperty, value);
    }

    private AltAccount? Stored => Alt is { } alt ? Model.CustomerFor(CustomerID)?.Alts.FirstOrDefault(a => a.Id == alt.Id) : null;

    public bool IsFirst => Alt is { } alt && Model.CustomerFor(CustomerID)?.Alts.FirstOrDefault()?.Id == alt.Id;

    /// <summary><c>altBinding(alt.id, \.note)</c>.</summary>
    public string Note
    {
        get => Stored?.Note ?? "";
        set => Edit(a => a with { Note = value });
    }

    /// <summary><c>altBinding(alt.id, \.steam)</c>.</summary>
    public string Steam
    {
        get => Stored?.Steam ?? "";
        set => Edit(a => a with { Steam = value });
    }

    public bool HasSteam => (Alt?.Steam ?? "").Length != 0;

    public bool HasProfile => SteamIdentity.ProfileURL(Alt?.Steam ?? "") is not null;

    /// <summary><c>.focused($focusedAlt, equals: alt.id)</c>: the editor puts the cursor here after "Add alt".</summary>
    internal void FocusSteam() => _ = SteamField.Focus();

    private void Edit(Func<AltAccount, AltAccount> change)
    {
        if (Alt is not { } alt) return;
        var altID = alt.Id;
        Model.EditCustomer(CustomerID, c => c with { Alts = c.Alts.Replace(a => a.Id == altID, change) });
    }

    private void OpenClicked(object sender, RoutedEventArgs e)
    {
        if (SteamIdentity.ProfileURL(Alt?.Steam ?? "") is { } url) _ = Shell.OpenInDefaultBrowserAsync(url);
    }

    private void CopyClicked(object sender, RoutedEventArgs e)
    {
        if (Alt is { } alt) Model.CopyText(alt.Steam);
    }

    private void RemoveClicked(object sender, RoutedEventArgs e)
    {
        if (Alt is { } alt) Model.RemoveCustomerAlt(alt.Id, CustomerID);
    }
}

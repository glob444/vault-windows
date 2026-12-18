using System.Windows;
using System.Windows.Controls;
using Vault.App.Design;
using Vault.Core;

namespace Vault.App.Views;

// Port of `struct BrowserLoginButton: View` in Sources/VaultApp/BrowserMenu.swift.
//
// Windows notes:
// - A SwiftUI context menu shows this view as a menu item. A WPF menu takes MenuItems, so MenuItem(model,
//   account) gives the same button in that shape.
// - The Swift `Task { }` of the button goes on when the button has left the screen (a menu closes as it is
//   clicked), so it runs as a VaultTask of its own and not as a task of this view.

/// <summary>The one browser action most people need: open Steam's login page in this account's browser, where Vault fills the login.</summary>
public partial class BrowserLoginButton : VaultView
{
    public static readonly DependencyProperty AccountProperty = Parameter<BrowserLoginButton, Account>(nameof(Account));
    public static readonly DependencyProperty ProminentProperty = Parameter<BrowserLoginButton, bool>(nameof(Prominent), false);

    internal const string Title = "Log in in browser";
    internal const string Symbol = "person.crop.circle.badge.checkmark";

    public BrowserLoginButton()
    {
        InitializeComponent();
    }

    public Account? Account
    {
        get => (Account?)GetValue(AccountProperty);
        set => SetValue(AccountProperty, value);
    }

    public bool Prominent
    {
        get => (bool)GetValue(ProminentProperty);
        set => SetValue(ProminentProperty, value);
    }

    /// <summary><c>if prominent { button.buttonStyle(.borderedProminent) } else { button }</c>.</summary>
    public Style ButtonStyle => (Style)FindResource(Prominent ? "ProminentButton" : typeof(Button));

    public string HelpText => HelpFor(Account);

    /// <summary>The same button as an item of a context menu.</summary>
    internal static MenuItem MenuItem(VaultModel model, Account account)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(account);
        var item = new MenuItem { Name = "BrowserLoginItem", Header = Title, IsEnabled = model.Unlocked };
        Ui.SetIcon(item, Symbol);
        Ui.SetHelp(item, HelpFor(account));
        item.Click += (_, _) => Login(model, account, () => BrowserMenu.OwnerOf(item));
        return item;
    }

    private static string HelpFor(Account? account) =>
        $"Open Steam login in {account?.DisplayName}’s Chrome profile. Vault fills the login.";

    private static void Login(VaultModel model, Account account, Func<Window?> owner)
    {
        model.SelectedID = account.Id;
        _ = VaultTask.Run(async cancellation =>
        {
            model.ErrorMessage = null;
            await model.Browser.OpenAsync(account.Id, BrowserAction.Login, cancellationToken: cancellation);
            BrowserMenu.ShowErrorIfNeeded(model, owner());
        });
    }

    private void LoginClicked(object sender, RoutedEventArgs e)
    {
        if (Account is { } account) Login(Model, account, () => OwnerWindow);
    }
}

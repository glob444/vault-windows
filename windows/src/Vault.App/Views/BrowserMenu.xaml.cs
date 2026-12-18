using System.Windows;
using System.Windows.Controls;
using Vault.App.Design;
using Vault.Core;

namespace Vault.App.Views;

// Port of `struct BrowserMenu: View` in Sources/VaultApp/BrowserMenu.swift.
//
// Windows notes:
// - The items are built when the menu opens, from the account and the model as they are then (SwiftUI
//   evaluates a Menu's content when it shows it).
// - A SwiftUI context menu shows this view as the submenu "Misc". A WPF menu takes MenuItems, so
//   MenuItem(model, account) gives that submenu and MenuItems(model, account) its items.
// - CreateSteamAccountButton() inside the menu is an item with that button's title, help and action.
// - Every Swift `Task { }` here goes on after the menu has closed, so it runs as a VaultTask of its own and
//   not as a task of this view.
// - "Close account browser" takes seconds on Windows (AccountBrowser.CloseAsync) and must not hold the
//   window: the item waits for it without blocking and then shows the error, if there is one.
// - NSAlert.runModal() stops the whole app; the alert here is a sheet on the window the menu belongs to
//   (the main window when there is none), and the error is cleared when the sheet is dismissed.

/// <summary>Every other browser page and browser tool, kept out of the way.</summary>
public partial class BrowserMenu : VaultView
{
    public static readonly DependencyProperty AccountProperty = Parameter<BrowserMenu, Account>(nameof(Account));

    internal const string Title = "Misc";
    internal const string Symbol = "ellipsis.circle";

    public BrowserMenu()
    {
        InitializeComponent();
    }

    public Account? Account
    {
        get => (Account?)GetValue(AccountProperty);
        set => SetValue(AccountProperty, value);
    }

    public string HelpText => HelpFor(Account);

    /// <summary>The same menu as the submenu "Misc" of a context menu. It reads the model once, now.</summary>
    internal static MenuItem MenuItem(VaultModel model, Account account)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(account);
        var menu = new MenuItem { Name = "BrowserMenuItem", Header = Title, IsEnabled = model.Unlocked };
        Ui.SetIcon(menu, Symbol);
        Ui.SetHelp(menu, HelpFor(account));
        foreach (var item in MenuItems(model, account)) _ = menu.Items.Add(item);
        return menu;
    }

    /// <summary>The items of the menu, in Swift's order. They read the model once, now.</summary>
    internal static IReadOnlyList<Control> MenuItems(VaultModel model, Account account)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(account);
        List<Control> items = [];
        // CreateSteamAccountButton()
        var create = Item("CreateSteamAccountMenuItem", CreateSteamAccountButton.Title, _ => CreateSteamAccountButton.Start(model));
        create.IsEnabled = model.Unlocked;
        Ui.SetHelp(create, CreateSteamAccountButton.HelpText);
        items.Add(create);
        if (account.SteamRegistration?.Pending == true)
        {
            items.Add(Item("ResumeSignupMenuItem", "Open / reconnect signup", item => Start(async cancellation =>
            {
                await model.Browser.ResumeSteamRegistrationAsync(account.Id, cancellation);
                ShowErrorIfNeeded(model, OwnerOf(item));
            })));
        }
        items.Add(new Separator());
        // Text(…) in a menu: a line that cannot be chosen.
        if (model.ProxyProtected(account.Id))
            items.Add(new MenuItem { Name = "ProxyNoteMenuItem", Header = "Uses this account’s saved proxy", IsEnabled = false });
        foreach (var action in SwiftEnum.AllCases<BrowserAction>().Where(action => action != BrowserAction.Login))
        {
            items.Add(Item("Open" + action + "MenuItem", action.Title(), item =>
            {
                model.SelectedID = account.Id;
                Start(async cancellation =>
                {
                    model.ErrorMessage = null;
                    await model.Browser.OpenAsync(account.Id, action, cancellationToken: cancellation);
                    ShowErrorIfNeeded(model, OwnerOf(item));
                });
            }));
        }
        items.Add(new Separator());
        items.Add(Item("ChromePasswordsMenuItem", "Chrome passwords", item => Start(async cancellation =>
        {
            await model.Browser.OpenPasswordManagerAsync(account.Id, cancellation);
            ShowErrorIfNeeded(model, OwnerOf(item));
        })));
        items.Add(Item("CloseBrowserMenuItem", "Close account browser", item =>
        {
            model.ErrorMessage = null;
            // Revoked in the click itself, as Swift's close(accountID:); only the wait for the browser is a task.
            var closed = model.Browser.CloseAsync(account.Id);
            Start(async _ =>
            {
                await closed;
                ShowErrorIfNeeded(model, OwnerOf(item));
            });
        }));
        items.Add(Item("BrowserStatusMenuItem", "Check browser status", _ =>
        {
            model.Browser.RefreshStatus(account.Id);
            model.StatusMessage = model.BrowserRunning.Contains(account.Id)
                ? $"Browser running for {account.DisplayName}"
                : $"Browser closed for {account.DisplayName}";
        }));
        items.Add(new Separator());
        items.Add(Item("ChooseChromeMenuItem", "Choose Chrome…", _ => model.Browser.ChooseChrome()));
        items.Add(Item("ShowExtensionMenuItem", "Show Vault browser extension", item =>
        {
            model.ErrorMessage = null;
            model.Browser.RevealExtension();
            ShowErrorIfNeeded(model, OwnerOf(item));
        }));
        return items;
    }

    /// <summary>Shows the model's error message, if any, as an alert (Swift's <c>static func showErrorIfNeeded(_:)</c>).</summary>
    public static void ShowErrorIfNeeded(VaultModel model) => ShowErrorIfNeeded(model, null);

    /// <summary><see cref="ShowErrorIfNeeded(VaultModel)"/> as a sheet on <paramref name="owner"/>; on the main window when it is null or not on screen.</summary>
    internal static void ShowErrorIfNeeded(VaultModel model, Window? owner)
    {
        ArgumentNullException.ThrowIfNull(model);
        if (model.ErrorMessage is not { } error) return;
        if (owner is not { IsVisible: true }) owner = model.Windows.Find(WindowID.Main) is { IsVisible: true } main ? main : null;
        _ = VaultTask.Run(async () =>
        {
            _ = await Alerts.ShowMessage(owner, "Account browser", error);
            // Swift clears it when the alert, which stops the app, is dismissed. Here the app went on
            // meanwhile: an error that came later is another alert's to clear.
            if (string.Equals(model.ErrorMessage, error, StringComparison.Ordinal)) model.ErrorMessage = null;
        });
    }

    /// <summary>Builds the items again, as the menu does when it opens.</summary>
    internal void FillMenu()
    {
        MiscMenu.Items.Clear();
        // The window of an alert is found through the button, also when an item is chosen without the menu on screen.
        MiscMenu.PlacementTarget = MiscButton;
        if (Account is { } account)
        {
            foreach (var item in MenuItems(Model, account)) _ = MiscMenu.Items.Add(item);
        }
        // A menu without items does not open, and then it could not fill itself.
        if (MiscMenu.Items.Count == 0) _ = MiscMenu.Items.Add(new Separator { Visibility = Visibility.Collapsed });
    }

    private void MiscMenuOpened(object sender, RoutedEventArgs e) => FillMenu();

    private static string HelpFor(Account? account) =>
        $"Other pages and browser tools for {account?.DisplayName}’s Chrome profile";

    private static MenuItem Item(string name, string title, Action<MenuItem> action)
    {
        // A TextBlock header: a string header would make an underscore an access key.
        var item = new MenuItem { Name = name, Header = new TextBlock { Text = title } };
        item.Click += (_, _) => action(item);
        return item;
    }

    private static void Start(Func<CancellationToken, Task> body) => _ = VaultTask.Run(body);

    /// <summary>The window of the control whose menu holds <paramref name="item"/>, or null.</summary>
    internal static Window? OwnerOf(DependencyObject item)
    {
        for (var current = item; current is not null; current = LogicalTreeHelper.GetParent(current))
        {
            if (current is ContextMenu menu) return menu.PlacementTarget is { } target ? Window.GetWindow(target) : null;
        }
        return null;
    }
}

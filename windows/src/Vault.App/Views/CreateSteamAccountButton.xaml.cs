using System.Windows;
using System.Windows.Controls;
using Vault.App.Design;

namespace Vault.App.Views;

// Port of `struct CreateSteamAccountButton: View` in Sources/VaultApp/SteamRegistrationCard.swift.
//
// Swift places this view both as a button (the empty account list) and inside menus (the toolbar's action
// menu, BrowserMenu). A WPF menu takes MenuItem objects, so menus use CreateMenuItem; the view is the button.

/// <summary>Starts a Steam signup in a new account browser.</summary>
public partial class CreateSteamAccountButton : VaultView
{
    internal const string Title = "Create Steam account";
    internal const string HelpText = "Open a fresh Chrome profile and automatically save the Steam signup details in Vault";

    public CreateSteamAccountButton()
    {
        InitializeComponent();
    }

    /// <summary>
    /// The same action as a menu item, for a Menu or contextMenu. Enabled while the vault of
    /// <paramref name="owner"/> is unlocked; read again whenever the item is shown and on every model change while
    /// it is.
    /// </summary>
    /// <param name="owner">The view the menu belongs to (for the model).</param>
    public static MenuItem CreateMenuItem(VaultView owner)
    {
        ArgumentNullException.ThrowIfNull(owner);
        // A TextBlock header: a string header would make an underscore an access key.
        var item = new MenuItem { Name = "CreateSteamAccountMenuItem", Header = new TextBlock { Text = Title } };
        Ui.SetHelp(item, HelpText);
        VaultModel? observed = null;
        void Update(object? sender, EventArgs e) => item.IsEnabled = observed?.Unlocked == true;
        item.Loaded += (_, _) =>
        {
            if (observed is null)
            {
                observed = owner.Model;
                // Weak: an item dropped without being unloaded must not stay alive through the model.
                WeakEventManager<ModelObject, EventArgs>.AddHandler(observed, nameof(ModelObject.Changed), Update);
            }
            Update(null, EventArgs.Empty);
        };
        item.Unloaded += (_, _) =>
        {
            if (observed is not null) WeakEventManager<ModelObject, EventArgs>.RemoveHandler(observed, nameof(ModelObject.Changed), Update);
            observed = null;
        };
        item.Click += (_, _) => Start(owner.Model);
        return item;
    }

    /// <summary>
    /// Swift: <c>Task { await model.browser.createSteamAccount() }</c>. An unstructured task that outlives the
    /// button, as in Swift: the button often disappears at once (a closing menu, the empty list that gets its
    /// first account), and that must not cancel the browser it is starting.
    /// </summary>
    internal static void Start(VaultModel model) =>
        _ = VaultTask.Run(cancellation => model.Browser.CreateSteamAccountAsync(cancellation));

    private void CreateClicked(object sender, RoutedEventArgs e) => Start(Model);
}

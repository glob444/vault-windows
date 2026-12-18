using System.Windows;
using System.Windows.Controls;
using Vault.Core;

namespace Vault.App.Views;

// Port of `struct CargoAccountActions: View` in Sources/VaultApp/CargoSettingsPane.swift.
//
// In Swift the view is only ever placed inside a Menu or a contextMenu (DetailsHeader, the account row).
// A WPF menu takes MenuItem objects, so those callers use MenuItems (a factory, as GroupLogoMenuItems);
// the view itself shows the same two actions as buttons.

/// <summary>Grant and revoke buttons for some accounts. Observes the service.</summary>
public partial class CargoAccountActions : VaultView
{
    public static readonly DependencyProperty ServiceProperty = Parameter<CargoAccountActions, CargoGrantService>(nameof(Service));
    public static readonly DependencyProperty IdsProperty = Parameter<CargoAccountActions, ValueList<Guid>>(nameof(Ids));

    public CargoAccountActions()
    {
        InitializeComponent();
        Observe(() => Service);
    }

    public CargoGrantService? Service
    {
        get => (CargoGrantService?)GetValue(ServiceProperty);
        set => SetValue(ServiceProperty, value);
    }

    public ValueList<Guid>? Ids
    {
        get => (ValueList<Guid>?)GetValue(IdsProperty);
        set => SetValue(IdsProperty, value);
    }

    private ValueList<Guid> CurrentIds => Ids ?? ValueList<Guid>.Empty;

    public string GrantTitle => Service is { } service ? GrantTitleFor(Model, service, CurrentIds) : "";

    public string RevokeTitle => RevokeTitleFor(CurrentIds);

    public bool CanGrant => Service is { } service && CanGrantFor(service, CurrentIds);

    public bool CanRevoke => Service is { } service && CanRevokeFor(service);

    /// <summary>
    /// The two actions as menu items, for a Menu or contextMenu (DetailsHeader's "Cargo" submenu, the account
    /// row's context menu). The titles and enabled states are read again whenever the items are shown and
    /// on every change of the service or the model while they are.
    /// </summary>
    /// <param name="owner">The view the menu belongs to (for the model).</param>
    /// <param name="service">The model's Cargo service.</param>
    /// <param name="ids">The accounts the actions apply to.</param>
    public static IReadOnlyList<Control> MenuItems(VaultView owner, CargoGrantService service, ValueList<Guid> ids)
    {
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(service);
        ArgumentNullException.ThrowIfNull(ids);
        var grant = new MenuItem { Name = "CargoGrantMenuItem" };
        var revoke = new MenuItem { Name = "CargoRevokeMenuItem" };
        grant.Click += (_, _) => service.Grant(ids);
        revoke.Click += (_, _) => service.Revoke(ids);
        var updater = new MenuUpdater(owner, service, ids, grant, revoke);
        updater.Update();
        return [grant, revoke];
    }

    internal static string GrantTitleFor(VaultModel model, CargoGrantService service, IReadOnlyList<Guid> ids)
    {
        var destination = service.PinnedDestination.DisplayName();
        if (ids.Count > 1) return $"Grant selected accounts to {destination}";
        // Swift: model.accounts.first(where: { $0.id == ids.first })?.cargoGrant == nil
        var account = ids.Count == 0 ? null : model.Accounts.FirstOrDefault(account => account.Id == ids[0]);
        return account?.CargoGrant is null ? $"Grant to {destination}" : $"Grant again to {destination}";
    }

    internal static string RevokeTitleFor(IReadOnlyList<Guid> ids) =>
        ids.Count > 1 ? "Revoke selected accounts from Cargo" : "Revoke from Cargo";

    internal static bool CanGrantFor(CargoGrantService service, IReadOnlyList<Guid> ids)
    {
        if (!service.IsUnlocked) return false;
        var busy = service.Busy;
        return !ids.Any(busy.Contains);
    }

    internal static bool CanRevokeFor(CargoGrantService service) => service.IsUnlocked;

    private void GrantClicked(object sender, RoutedEventArgs e)
    {
        if (Service is { } service) service.Grant(CurrentIds);
    }

    private void RevokeClicked(object sender, RoutedEventArgs e)
    {
        if (Service is { } service) service.Revoke(CurrentIds);
    }

    /// <summary>Keeps the two menu items current while they are on screen (SwiftUI re-evaluates an open menu).</summary>
    private sealed class MenuUpdater
    {
        private readonly VaultView owner;
        private readonly CargoGrantService service;
        private readonly ValueList<Guid> ids;
        private readonly MenuItem grant;
        private readonly MenuItem revoke;
        private VaultModel? observedModel;
        private bool observing;

        public MenuUpdater(VaultView owner, CargoGrantService service, ValueList<Guid> ids, MenuItem grant, MenuItem revoke)
        {
            this.owner = owner;
            this.service = service;
            this.ids = ids;
            this.grant = grant;
            this.revoke = revoke;
            grant.Loaded += (_, _) => Start();
            grant.Unloaded += (_, _) => Stop();
        }

        public void Update()
        {
            // The model of the owner: a menu opened from a view always has one in scope.
            var model = owner.Model;
            grant.Header = PlainHeader(GrantTitleFor(model, service, ids));
            grant.IsEnabled = CanGrantFor(service, ids);
            revoke.Header = PlainHeader(RevokeTitleFor(ids));
            revoke.IsEnabled = CanRevokeFor(service);
        }

        private void Start()
        {
            Update();
            if (observing) return;
            observing = true;
            observedModel = owner.Model;
            // Weak: menu items that are dropped without being unloaded must not stay alive through the model.
            WeakEventManager<ModelObject, EventArgs>.AddHandler(service, nameof(ModelObject.Changed), Changed);
            WeakEventManager<ModelObject, EventArgs>.AddHandler(observedModel, nameof(ModelObject.Changed), Changed);
        }

        private void Stop()
        {
            if (!observing) return;
            observing = false;
            WeakEventManager<ModelObject, EventArgs>.RemoveHandler(service, nameof(ModelObject.Changed), Changed);
            if (observedModel is not null) WeakEventManager<ModelObject, EventArgs>.RemoveHandler(observedModel, nameof(ModelObject.Changed), Changed);
            observedModel = null;
        }

        private void Changed(object? sender, EventArgs e) => Update();

        // A TextBlock, not a string: a string header would turn an underscore into an access key.
        private static TextBlock PlainHeader(string text) => new() { Text = text };
    }
}

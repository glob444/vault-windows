using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Vault.App.Tests.Support;
using Vault.Core;

namespace Vault.App.Tests.Views;

/// <summary>Fixtures and helpers of the shell and sidebar tests (package 5).</summary>
internal static class ShellFix
{
    /// <summary>The picture folder: <c>%TEMP%\vault-snap\app-shell-renders</c>.</summary>
    public const string Pictures = "app-shell-renders";

    public static readonly Guid Trading = Id(101);
    public static readonly Guid Farm = Id(102);
    public static readonly Guid Runners = Id(103);

    public static readonly Guid Alpha = Id(1);
    public static readonly Guid Bravo = Id(2);
    public static readonly Guid Charlie = Id(3);
    public static readonly Guid Delta = Id(4);
    public static readonly Guid Echo = Id(5);
    public static readonly Guid Foxtrot = Id(6);
    public static readonly Guid Golf = Id(7);
    public static readonly Guid Hotel = Id(8);
    public static readonly Guid India = Id(9);

    public static Guid Id(int number) => new($"00000000-0000-0000-0000-{number:D12}");

    public static ValueList<Group> Groups =>
    [
        new Group { Id = Trading, Name = "Trading", ColorHex = "#5E5CE6" },
        new Group { Id = Farm, Name = "Farm", ColorHex = "#34C759", LogoSVG = GroupLogo.Clover },
        new Group { Id = Runners, Name = "Runners", ColorHex = "#1F3A5F", GrantsEngineAccess = true },
    ];

    public static Account Account(Guid id, string name, Guid? group = null, bool guard = true, bool favorite = false,
        bool archived = false, DateTimeOffset? guardAddedAt = null, int created = 0) => new()
    {
        Id = id,
        DisplayName = name,
        Login = name.ToLowerInvariant().Replace(' ', '_'),
        Password = "fixture-password",
        GroupID = group,
        GuardSecrets = guard ? TestVault.GuardSecrets() : null,
        Favorite = favorite ? true : null,
        Archived = archived,
        GuardAddedAt = guardAddedAt,
        CreatedAt = new DateTimeOffset(2026, 11, 2, 9, 0, 0, TimeSpan.Zero).AddDays(created),
        UpdatedAt = new DateTimeOffset(2026, 11, 2, 9, 0, 0, TimeSpan.Zero).AddDays(created),
    };

    /// <summary>
    /// Nine accounts: three groups (one with a logo, one with engine access), two accounts without a group
    /// (one with a very long name), a favorite, one without Guard, one with a running trade hold, one archived.
    /// </summary>
    public static VaultDocument ManyAccounts() => new()
    {
        Groups = Groups,
        Accounts =
        [
            Account(Alpha, "Alpha Trader", Trading, favorite: true, created: 1),
            Account(Bravo, "Bravo Trader", Trading, created: 2),
            Account(Charlie, "Charlie Trader", Trading, guard: false, created: 3),
            Account(Delta, "Delta Farm", Farm, created: 4),
            Account(Echo, "Echo Farm", Farm, guardAddedAt: DateTimeOffset.UtcNow.AddDays(-2), created: 5),
            Account(Foxtrot, "Foxtrot Runner", Runners, created: 6),
            Account(Golf, "Golf Solo", created: 7),
            Account(Hotel, "Hotel Solo with a very long display name that cannot fit the row", created: 8),
            Account(India, "India Old", Trading, archived: true, created: 9),
        ],
    };

    /// <summary>An unlocked vault with <see cref="ManyAccounts"/> (or <paramref name="document"/>), expanded window.</summary>
    public static TestVault Vault(VaultDocument? document = null, VaultPreferences? preferences = null, HistoryDocument? history = null,
        VaultRecoveryKeys? recoveryKeys = null) =>
        new(document ?? ManyAccounts(), history: history, preferences: preferences, recoveryKeys: recoveryKeys);

    public static TestVault LockedVault(VaultRecoveryKeys? recoveryKeys = null) => new(locked: true, recoveryKeys: recoveryKeys);

    public static HistoryEntry Deleted(Account account, int daysAgo = 1) => new()
    {
        AccountID = account.Id,
        Kind = HistoryKind.Deleted,
        At = DateTimeOffset.UtcNow.AddDays(-daysAgo),
        Summary = "Deleted",
        Before = account,
    };

    public static Account Find(VaultModel model, Guid id) => model.Accounts.First(account => account.Id == id);

    // MARK: Trees

    /// <summary>Every element under <paramref name="root"/>, visual and logical, in document order.</summary>
    public static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        var seen = new HashSet<DependencyObject>();
        var stack = new Stack<DependencyObject>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var current = stack.Pop();
            if (!seen.Add(current)) continue;
            yield return current;
            var children = new List<DependencyObject>();
            if (current is Visual or System.Windows.Media.Media3D.Visual3D)
            {
                for (var i = 0; i < VisualTreeHelper.GetChildrenCount(current); i++) children.Add(VisualTreeHelper.GetChild(current, i));
            }
            children.AddRange(LogicalTreeHelper.GetChildren(current).OfType<DependencyObject>());
            for (var i = children.Count - 1; i >= 0; i--) stack.Push(children[i]);
        }
    }

    /// <summary>The element named <paramref name="name"/> under <paramref name="root"/> (a row's part, which <c>host.Find</c> cannot tell from the next row's).</summary>
    public static T In<T>(DependencyObject root, string name)
        where T : FrameworkElement =>
        Descendants(root).OfType<T>().FirstOrDefault(element => element.Name == name)
        ?? throw new InvalidOperationException($"No {typeof(T).Name} named '{name}' under {root.GetType().Name}.");

    /// <summary>The texts the user can read under <paramref name="root"/>, in order.</summary>
    public static List<string> Texts(DependencyObject root) =>
        [.. Descendants(root).OfType<TextBlock>().Where(text => text.IsVisible && text.Text.Length > 0).Select(text => text.Text).Distinct()];

    public static bool Shows(FrameworkElement element) => element.IsVisible && element.ActualWidth > 0 && element.ActualHeight > 0;

    // MARK: Menus

    public static MenuItem Item(IEnumerable<object> items, string name) =>
        All(items).FirstOrDefault(item => item.Name == name)
        ?? throw new InvalidOperationException($"No menu item '{name}'. Items: {string.Join(", ", All(items).Select(item => item.Name))}");

    public static bool Has(IEnumerable<object> items, string name) => All(items).Any(item => item.Name == name);

    /// <summary>The menu items, with those of submenus, in order.</summary>
    public static IEnumerable<MenuItem> All(IEnumerable<object> items)
    {
        foreach (var item in items.OfType<MenuItem>())
        {
            yield return item;
            foreach (var nested in All(item.Items.Cast<object>())) yield return nested;
        }
    }

    /// <summary>The titles of a menu, "-" for a separator, a submenu's items indented with ">".</summary>
    public static List<string> Titles(IEnumerable<object> items, string indent = "")
    {
        var titles = new List<string>();
        foreach (var item in items)
        {
            if (item is Separator) titles.Add(indent + "-");
            else if (item is MenuItem menuItem)
            {
                titles.Add(indent + Title(menuItem));
                titles.AddRange(Titles(menuItem.Items.Cast<object>(), indent + ">"));
            }
        }
        return titles;
    }

    public static string Title(MenuItem item) => item.Header switch
    {
        TextBlock text => text.Text,
        string text => text,
        _ => item.Header?.ToString() ?? "",
    };

    /// <summary>Raises what a right click raises before a context menu opens. Handled means: no menu.</summary>
    public static ContextMenuEventArgs OpenContextMenu(FrameworkElement element)
    {
        var args = (ContextMenuEventArgs)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(ContextMenuEventArgs));
        args.RoutedEvent = FrameworkElement.ContextMenuOpeningEvent;
        args.Source = element;
        element.RaiseEvent(args);
        StaTest.Flush();
        return args;
    }

    /// <summary>The left mouse button going down on <paramref name="element"/>, as the elements above it see it.</summary>
    public static void PressMouse(UIElement element)
    {
        element.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left) { RoutedEvent = Mouse.PreviewMouseDownEvent });
        StaTest.Flush();
    }

    /// <summary>
    /// What a screen reader finds under <paramref name="root"/>: the names of the automation elements, in order,
    /// without the empty ones.
    /// </summary>
    public static List<string> AutomationNames(UIElement root)
    {
        var names = new List<string>();
        if (UIElementAutomationPeer.CreatePeerForElement(root) is { } peer) Collect(peer);
        return names;

        void Collect(AutomationPeer current)
        {
            if (current.GetName() is { Length: > 0 } name) names.Add(name);
            foreach (var child in current.GetChildren() ?? []) Collect(child);
        }
    }

    /// <summary>
    /// Draws menu items as their menu shows them, to <c>menu-…-light.png</c> / <c>-dark.png</c>. No menu is opened
    /// (that would be a pop-up on the PC's screen), and a context menu cannot be put in a window (WPF refuses it
    /// any parent): the context menu is laid out on its own, with the app's resources, so it has the kit's style.
    /// Pass items made for the picture; they are not usable afterwards.
    /// </summary>
    public static string SaveMenuPng(IEnumerable<Control> items, string name)
    {
        var menu = new ContextMenu();
        foreach (var item in items) _ = menu.Items.Add(item);
        menu.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        menu.Arrange(new Rect(menu.DesiredSize));
        menu.UpdateLayout();
        StaTest.Flush();
        return ViewHarness.SavePng(menu, Pictures, name);
    }

    /// <summary>The button of a sheet or an alert with this title.</summary>
    public static Button ButtonTitled(DependencyObject root, string title) =>
        Descendants(root).OfType<Button>().FirstOrDefault(button => button.Content as string == title)
        ?? throw new InvalidOperationException($"No button '{title}'. Buttons: {string.Join(", ", Descendants(root).OfType<Button>().Select(button => button.Content as string))}");

    /// <summary>Chooses the menu item as a click does. Fails for a disabled item.</summary>
    public static void Choose(MenuItem item)
    {
        if (!item.IsEnabled) throw new InvalidOperationException($"Menu item '{item.Name}' is disabled, so the user cannot choose it.");
        item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent, item));
        StaTest.Flush();
    }
}

/// <summary>The window service of a view test: records what the view asked for.</summary>
internal sealed class ShellWindows : IAppWindows
{
    public List<(string Id, Guid? Value)> Opened { get; } = [];

    public List<(string Id, Guid? Value)> Dismissed { get; } = [];

    public int Activations { get; private set; }

    public int SettingsOpened { get; private set; }

    public int Quits { get; private set; }

    public OpenWindowAction OpenWindow => (id, value) => Opened.Add((id, value));

    public DismissWindowAction DismissWindow => (id, value) => Dismissed.Add((id, value));

    public void OpenSettings() => SettingsOpened++;

    public void Activate() => Activations++;

    public void Quit() => Quits++;

    public Window? Find(string id, Guid? value = null) => null;
}

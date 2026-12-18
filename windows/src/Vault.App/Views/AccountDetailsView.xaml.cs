using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Shapes;
using Vault.Core;

namespace Vault.App.Views;

// Port of `struct AccountDetailsView: View` in Sources/VaultApp/UtilitiesView.swift. DetailsTabBar
// (DetailsHeader.swift) is the kit's PillTabs strip, with the Swift padding and bottom hairline; each section
// gets a tab bar of its own because AccountEditor draws its tab bar under its own header (Swift's AnyView).

/// <summary>The details of one account: header, tab bar and the selected tab (information, utilities, history).</summary>
public partial class AccountDetailsView : VaultView
{
    public static readonly DependencyProperty AccountProperty = Parameter<AccountDetailsView, Account>(nameof(Account));

    internal static readonly IReadOnlyList<DetailsTab> Tabs =
    [
        new("account", "Account information"), new("utilities", "Utilities"), new("network", "Network"),
        new("history", "History"), new("groups", "Groups"),
    ];

    private string section = "account";
    private Guid? sectionAccountID;
    private (string Section, Guid? Account)? shownKey;

    public AccountDetailsView()
    {
        InitializeComponent();
        HeaderGroupID = new ValueBinding<Guid?>(() => Account?.GroupID, id =>
        {
            if (Account is not { } account || Model.Accounts.FirstOrDefault(a => a.Id == account.Id) is not { } live) return;
            Model.Update(live with { GroupID = id });
        });
        OnChange(() => Account?.Id, () =>
        {
            if (section != "groups") Section = "account";
        });
        OnChange(() => SectionKey, (_, key) => ShowSection(key), initial: true);
    }

    public Account? Account
    {
        get => (Account?)GetValue(AccountProperty);
        set => SetValue(AccountProperty, value);
    }

    /// <summary>Swift's <c>@State section</c>.</summary>
    public string Section
    {
        get => section;
        private set => SetState(ref section, value);
    }

    /// <summary>Read synchronously, so switching accounts never shows one frame of the old account's tab.</summary>
    public string ShownSection => section == "groups" || sectionAccountID == Account?.Id ? section : "account";

    /// <summary>The tab bar's selection: <c>Binding(get: { shownSection }, set: { section = $0; sectionAccountID = account.id })</c>.</summary>
    public string SelectedTab
    {
        get => ShownSection;
        set
        {
            if (value is null) return;
            sectionAccountID = Account?.Id;
            if (!SetState(ref section, value)) Invalidate();
        }
    }

    /// <summary>The read-only header's group picker writes the live account (the header's copy may be older).</summary>
    public ValueBinding<Guid?> HeaderGroupID { get; }

    /// <summary>Groups are not per account: that tab stays open, with its unsaved edits, while you click through accounts.</summary>
    private (string Section, Guid? Account) SectionKey => ShownSection == "groups" ? ("groups", null) : (ShownSection, Account?.Id);

    private void ShowSection((string Section, Guid? Account) key)
    {
        if (shownKey == key) return;
        shownKey = key;
        if (Account is null)
        {
            SectionHost.Content = null;
            return;
        }
        SectionHost.Content = key.Section switch
        {
            "groups" => Stack(ReadOnlyHeader(), TabBar(), new GroupsManagerView()),
            "utilities" => Stack(ReadOnlyHeader(), TabBar(), Bound(new AccountUtilitiesView(), AccountUtilitiesView.AccountProperty)),
            "history" => Stack(ReadOnlyHeader(), TabBar(), Bound(new AccountHistoryView(), AccountHistoryView.AccountProperty)),
            "network" => Stack(ReadOnlyHeader(), TabBar(), new ScrollViewer
            {
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Content = new ProxySettingsPane { AccountID = Account.Id, Margin = new Thickness(20) },
            }),
            // AccountEditor's account is its starting value (Swift's @State var account): given once.
            _ => new AccountEditor { Account = Account, Tabs = TabBar() },
        };
    }

    /// <summary>
    /// The Account information tab renders this same header itself, with the name editable,
    /// so AccountEditor stays the only writer while it is open.
    /// </summary>
    private DetailsHeader ReadOnlyHeader()
    {
        var name = new TextBlock { TextTrimming = TextTrimming.CharacterEllipsis, TextWrapping = TextWrapping.NoWrap };
        _ = name.SetBinding(TextBlock.TextProperty, new Binding("Account.DisplayName") { Source = this, Mode = BindingMode.OneWay, FallbackValue = "" });
        var header = new DetailsHeader { GroupID = HeaderGroupID, NameContent = name };
        _ = header.SetBinding(DetailsHeader.AccountProperty, new Binding(nameof(Account)) { Source = this, Mode = BindingMode.OneWay });
        return header;
    }

    /// <summary>DetailsTabBar: PillTabs, <c>.padding(.horizontal, 12).padding(.bottom, 8)</c>, a hairline along the bottom.</summary>
    private Grid TabBar()
    {
        var tabs = new ListBox
        {
            ItemsSource = Tabs,
            DisplayMemberPath = nameof(DetailsTab.Title),
            SelectedValuePath = nameof(DetailsTab.Tag),
            Margin = new Thickness(12, 0, 12, 8),
            HorizontalAlignment = HorizontalAlignment.Left,
        };
        tabs.SetResourceReference(StyleProperty, "PillTabs");
        System.Windows.Automation.AutomationProperties.SetName(tabs, "Account details sections");
        _ = tabs.SetBinding(System.Windows.Controls.Primitives.Selector.SelectedValueProperty,
            new Binding(nameof(SelectedTab)) { Source = this, Mode = BindingMode.TwoWay });
        var hairline = new Rectangle { VerticalAlignment = VerticalAlignment.Bottom };
        hairline.SetResourceReference(StyleProperty, "Hairline");
        var bar = new Grid { Name = "DetailsTabBar" };
        _ = bar.Children.Add(tabs);
        _ = bar.Children.Add(hairline);
        return bar;
    }

    private T Bound<T>(T view, DependencyProperty accountProperty)
        where T : FrameworkElement
    {
        _ = view.SetBinding(accountProperty, new Binding(nameof(Account)) { Source = this, Mode = BindingMode.OneWay });
        return view;
    }

    /// <summary><c>VStack(spacing: 0)</c> whose last part takes the rest of the height.</summary>
    private static Grid Stack(params FrameworkElement[] parts)
    {
        var grid = new Grid();
        for (var i = 0; i < parts.Length; i++)
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = i == parts.Length - 1 ? new GridLength(1, GridUnitType.Star) : GridLength.Auto });
            Grid.SetRow(parts[i], i);
            _ = grid.Children.Add(parts[i]);
        }
        return grid;
    }

    internal sealed record DetailsTab(string Tag, string Title);
}

using System.Globalization;
using System.Windows;
using System.Windows.Media;
using Vault.App.Design;

namespace Vault.App.Views;

// Port of `fileprivate struct SidebarEntry<Tile: View>` and `fileprivate struct SidebarSymbolTile` in
// Sources/VaultApp/SidebarView.swift.
//
// Swift takes the tile as a view builder. Here the entry draws one of the two tiles the sidebar uses itself: a
// symbol tile (Symbol, SymbolTint, SymbolFill) or, without a symbol, a group tile (TileLetter, TileFill,
// TileLogo). Content handed in from the sidebar's XAML would bind against this view, not against the sidebar.

/// <summary>One sidebar row: tile, label and a quiet count. Dimmed, disabled and countless while locked.</summary>
public partial class SidebarEntry : VaultView
{
    public static readonly DependencyProperty TitleProperty = Parameter<SidebarEntry, string>(nameof(Title), "");
    public static readonly DependencyProperty CountProperty = Parameter<SidebarEntry, int>(nameof(Count), 0);
    public static readonly DependencyProperty NounProperty = Parameter<SidebarEntry, string>(nameof(Noun), "account");
    public static readonly DependencyProperty SelectedProperty = Parameter<SidebarEntry, bool>(nameof(Selected), false);
    public static readonly DependencyProperty QuietProperty = Parameter<SidebarEntry, bool>(nameof(Quiet), false);
    public static readonly DependencyProperty SymbolProperty = Parameter<SidebarEntry, string>(nameof(Symbol));
    public static readonly DependencyProperty SymbolTintProperty = Parameter<SidebarEntry, Brush>(nameof(SymbolTint));
    public static readonly DependencyProperty SymbolFillProperty = Parameter<SidebarEntry, Brush>(nameof(SymbolFill));
    public static readonly DependencyProperty TileLetterProperty = Parameter<SidebarEntry, string>(nameof(TileLetter), "–");
    public static readonly DependencyProperty TileFillProperty = Parameter<SidebarEntry, Brush>(nameof(TileFill));
    public static readonly DependencyProperty TileLogoProperty = Parameter<SidebarEntry, ImageSource>(nameof(TileLogo));

    public static readonly RoutedEvent ClickEvent = EventManager.RegisterRoutedEvent(
        nameof(Click), RoutingStrategy.Bubble, typeof(RoutedEventHandler), typeof(SidebarEntry));

    public SidebarEntry()
    {
        InitializeComponent();
    }

    /// <summary>Swift's <c>action</c>.</summary>
    public event RoutedEventHandler Click
    {
        add => AddHandler(ClickEvent, value);
        remove => RemoveHandler(ClickEvent, value);
    }

    public string Title
    {
        get => (string)GetValue(TitleProperty);
        set => SetValue(TitleProperty, value);
    }

    public int Count
    {
        get => (int)GetValue(CountProperty);
        set => SetValue(CountProperty, value);
    }

    /// <summary>What the count counts, for screen readers: "account" or "customer".</summary>
    public string Noun
    {
        get => (string)GetValue(NounProperty);
        set => SetValue(NounProperty, value);
    }

    public bool Selected
    {
        get => (bool)GetValue(SelectedProperty);
        set => SetValue(SelectedProperty, value);
    }

    /// <summary>The smaller, secondary look of Archive and Recently deleted.</summary>
    public bool Quiet
    {
        get => (bool)GetValue(QuietProperty);
        set => SetValue(QuietProperty, value);
    }

    /// <summary>The SF Symbol of a symbol tile; null for a group tile.</summary>
    public string? Symbol
    {
        get => (string?)GetValue(SymbolProperty);
        set => SetValue(SymbolProperty, value);
    }

    public Brush? SymbolTint
    {
        get => (Brush?)GetValue(SymbolTintProperty);
        set => SetValue(SymbolTintProperty, value);
    }

    public Brush? SymbolFill
    {
        get => (Brush?)GetValue(SymbolFillProperty);
        set => SetValue(SymbolFillProperty, value);
    }

    /// <summary>The group tile's letter ("–" for Ungrouped).</summary>
    public string TileLetter
    {
        get => (string)GetValue(TileLetterProperty);
        set => SetValue(TileLetterProperty, value);
    }

    /// <summary>The group's color; null is the gray of Ungrouped.</summary>
    public Brush? TileFill
    {
        get => (Brush?)GetValue(TileFillProperty);
        set => SetValue(TileFillProperty, value);
    }

    public ImageSource? TileLogo
    {
        get => (ImageSource?)GetValue(TileLogoProperty);
        set => SetValue(TileLogoProperty, value);
    }

    public bool Locked => !Model.Unlocked;

    public bool ShowsSymbolTile => Symbol is not null;

    /// <summary>Swift: <c>.frame(height: quiet ? 26 : 28)</c>.</summary>
    public double RowHeight => Quiet ? 26 : 28;

    /// <summary>Swift: <c>.font(.ui(quiet ? 12 : 13, selected ? .medium : .regular))</c>.</summary>
    public double TitleSize => Quiet ? 12 : 13;

    public FontWeight TitleWeight => Selected ? FontWeights.Medium : FontWeights.Normal;

    /// <summary>Swift: <c>.opacity(locked ? 0.45 : 1)</c>.</summary>
    public double EntryOpacity => Locked ? 0.45 : 1;

    /// <summary>Swift: <c>locked ? Color.clear : selected ? Palette.selection : …</c>.</summary>
    public bool ShowsSelected => Selected && !Locked;

    public string AccessibilityName => Locked
        ? Title
        : string.Create(CultureInfo.InvariantCulture, $"{Title}, {Count} {Noun}{(Count == 1 ? "" : "s")}");

    protected override void OnRefresh()
    {
        // .foregroundStyle(quiet && !selected ? Color.secondary : Color.primary); a resource reference follows the theme.
        TitleText.SetResourceReference(TrimmedText.ForegroundProperty, Quiet && !Selected ? "LabelSecondaryBrush" : "LabelPrimaryBrush");
        // .accessibilityAddTraits(selected && !locked ? .isSelected : [])
        System.Windows.Automation.AutomationProperties.SetItemStatus(EntryButton, ShowsSelected ? "Selected" : "");
    }

    private void EntryClicked(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        RaiseEvent(new RoutedEventArgs(ClickEvent, this));
    }
}

using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace Vault.App.Design;

/// <summary>
/// ConfirmationsPill (DesignKit.swift) without the model. With a known pending count it is an amber
/// "shield 2" pill; otherwise a faint shield shown only while <see cref="IsRevealed"/> (row hovered or
/// selected). Big while revealed, small at rest. Hidden for archived accounts. The screen binds
/// <see cref="Count"/>, <see cref="IsRevealed"/>, <see cref="IsArchived"/>, <see cref="AccountName"/> and
/// the command that opens the Confirmations window (and IsEnabled to the unlocked state).
/// </summary>
public sealed class ConfirmationsPill : Button
{
    public static readonly DependencyProperty CountProperty = DependencyProperty.Register(
        nameof(Count), typeof(int), typeof(ConfirmationsPill), new FrameworkPropertyMetadata(0, OnStateChanged));

    public static readonly DependencyProperty IsRevealedProperty = DependencyProperty.Register(
        nameof(IsRevealed), typeof(bool), typeof(ConfirmationsPill), new FrameworkPropertyMetadata(false, OnStateChanged));

    public static readonly DependencyProperty IsArchivedProperty = DependencyProperty.Register(
        nameof(IsArchived), typeof(bool), typeof(ConfirmationsPill), new FrameworkPropertyMetadata(false, OnStateChanged));

    public static readonly DependencyProperty AccountNameProperty = DependencyProperty.Register(
        nameof(AccountName), typeof(string), typeof(ConfirmationsPill), new FrameworkPropertyMetadata("", OnStateChanged));

    private static readonly DependencyPropertyKey HasCountPropertyKey = DependencyProperty.RegisterReadOnly(
        nameof(HasCount), typeof(bool), typeof(ConfirmationsPill), new FrameworkPropertyMetadata(false));

    public static readonly DependencyProperty HasCountProperty = HasCountPropertyKey.DependencyProperty;

    static ConfirmationsPill() =>
        DefaultStyleKeyProperty.OverrideMetadata(typeof(ConfirmationsPill), new FrameworkPropertyMetadata(typeof(ConfirmationsPill)));

    public ConfirmationsPill() => Update();

    public int Count { get => (int)GetValue(CountProperty); set => SetValue(CountProperty, value); }
    public bool IsRevealed { get => (bool)GetValue(IsRevealedProperty); set => SetValue(IsRevealedProperty, value); }
    public bool IsArchived { get => (bool)GetValue(IsArchivedProperty); set => SetValue(IsArchivedProperty, value); }
    public string? AccountName { get => (string?)GetValue(AccountNameProperty); set => SetValue(AccountNameProperty, value); }

    /// <summary>True when <see cref="Count"/> is above zero (drives the amber look).</summary>
    public bool HasCount => (bool)GetValue(HasCountProperty);

    /// <summary><c>!account.archived, count > 0 || revealed</c>.</summary>
    public static bool IsShown(int count, bool revealed, bool archived) => !archived && (count > 0 || revealed);

    /// <summary>The accessibility label: "Confirmations, N pending" or "Confirmations".</summary>
    public static string AccessibleName(int count) =>
        count > 0 ? string.Create(CultureInfo.InvariantCulture, $"Confirmations, {count} pending") : "Confirmations";

    private static void OnStateChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) => ((ConfirmationsPill)d).Update();

    private void Update()
    {
        SetValue(HasCountPropertyKey, Count > 0);
        Visibility = IsShown(Count, IsRevealed, IsArchived) ? Visibility.Visible : Visibility.Collapsed;
        ToolTip = "Open confirmations for " + (AccountName ?? "");
        AutomationProperties.SetName(this, AccessibleName(Count));
    }
}

/// <summary>
/// The details toolbar's ConfirmationsButton: shield, "Confirmations" and an amber count when one is known.
/// The screen binds <see cref="Count"/>, <see cref="AccountName"/>, the command, and IsEnabled
/// (<c>unlocked &amp;&amp; !archived</c>).
/// </summary>
public sealed class ConfirmationsButton : Button
{
    public static readonly DependencyProperty CountProperty = DependencyProperty.Register(
        nameof(Count), typeof(int), typeof(ConfirmationsButton), new FrameworkPropertyMetadata(0));

    public static readonly DependencyProperty AccountNameProperty = DependencyProperty.Register(
        nameof(AccountName), typeof(string), typeof(ConfirmationsButton), new FrameworkPropertyMetadata("", OnNameChanged));

    static ConfirmationsButton() =>
        DefaultStyleKeyProperty.OverrideMetadata(typeof(ConfirmationsButton), new FrameworkPropertyMetadata(typeof(ConfirmationsButton)));

    public ConfirmationsButton() => ToolTip = HelpText("");

    public int Count { get => (int)GetValue(CountProperty); set => SetValue(CountProperty, value); }
    public string? AccountName { get => (string?)GetValue(AccountNameProperty); set => SetValue(AccountNameProperty, value); }

    internal static string HelpText(string? name) => "Open confirmations for " + (name ?? "") + " in its own window";

    private static void OnNameChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) =>
        ((ConfirmationsButton)d).ToolTip = HelpText((string?)e.NewValue);
}

/// <summary>
/// FavoriteButton: star (secondary) or star.fill (yellow), medium weight, in a square of size + 11.
/// The screen binds <see cref="IsFavorite"/>, the toggle command and IsEnabled (<c>unlocked &amp;&amp; !archived</c>).
/// </summary>
public sealed class FavoriteButton : Button
{
    public static readonly DependencyProperty IsFavoriteProperty = DependencyProperty.Register(
        nameof(IsFavorite), typeof(bool), typeof(FavoriteButton), new FrameworkPropertyMetadata(false, OnChanged));

    public static readonly DependencyProperty SizeProperty = DependencyProperty.Register(
        nameof(Size), typeof(double), typeof(FavoriteButton), new FrameworkPropertyMetadata(13.0, OnChanged));

    static FavoriteButton() =>
        DefaultStyleKeyProperty.OverrideMetadata(typeof(FavoriteButton), new FrameworkPropertyMetadata(typeof(FavoriteButton)));

    public FavoriteButton() => Update();

    public bool IsFavorite { get => (bool)GetValue(IsFavoriteProperty); set => SetValue(IsFavoriteProperty, value); }

    /// <summary>The star's point size (13 in the details header).</summary>
    public double Size { get => (double)GetValue(SizeProperty); set => SetValue(SizeProperty, value); }

    internal static string Label(bool favorite) => favorite ? "Remove from Favorites" : "Add to Favorites";

    private static void OnChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) => ((FavoriteButton)d).Update();

    private void Update()
    {
        Width = Size + 11;
        Height = Size + 11;
        var label = Label(IsFavorite);
        ToolTip = label;
        AutomationProperties.SetName(this, label);
    }
}

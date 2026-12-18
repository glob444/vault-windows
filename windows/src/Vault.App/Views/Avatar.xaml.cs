using System.Windows;
using System.Windows.Media;
using Vault.Core;

namespace Vault.App.Views;

// Port of `struct Avatar: View` in Sources/VaultApp/Views.swift.

/// <summary>The round initials tile of an account.</summary>
public partial class Avatar : VaultView
{
    public static readonly DependencyProperty AccountProperty = Parameter<Avatar, Account>(nameof(Account));
    public static readonly DependencyProperty SizeProperty = Parameter<Avatar, double>(nameof(Size), Metrics.Avatar);

    public Avatar()
    {
        InitializeComponent();
    }

    public Account? Account
    {
        get => (Account?)GetValue(AccountProperty);
        set => SetValue(AccountProperty, value);
    }

    public double Size
    {
        get => (double)GetValue(SizeProperty);
        set => SetValue(SizeProperty, value);
    }

    public string Initials => Account?.Initials ?? "";

    public bool IsArchived => Account?.Archived == true;

    /// <summary>Swift: <c>model.group(for: account).map { Color(hex: $0.colorHex) }</c>; null is the tile's gray (systemGray 70 %).</summary>
    public Brush? Fill => Account is { } account && Model.GroupFor(account) is { } group ? GroupBrushes.For(group.ColorHex) : null;
}

using System.Windows;
using Vault.Core;

namespace Vault.App.Views;

// Stub of `struct ReceiptOverlayView: View` in Sources/VaultApp/BrowserReceiptOverlay.swift. The class name, base class, constructor and
// parameters are final. To port: add ReceiptOverlayView.xaml (x:Class="Vault.App.Views.ReceiptOverlayView"), call
// InitializeComponent() at the end of the constructor, and remove this comment.

/// <summary>One receipt card of the browser overlay.</summary>
public partial class ReceiptOverlayView : AppView
{
    public static readonly DependencyProperty ReceiptProperty = Parameter<ReceiptOverlayView, BrowserCaptureReceipt>(nameof(Receipt));
    public static readonly DependencyProperty AccountNameProperty = Parameter<ReceiptOverlayView, string>(nameof(AccountName));
    public static readonly DependencyProperty DisplayNameProperty = Parameter<ReceiptOverlayView, string>(nameof(DisplayName));
    public static readonly DependencyProperty ShowsAccountProperty = Parameter<ReceiptOverlayView, bool>(nameof(ShowsAccount), true);
    public static readonly DependencyProperty CloseProperty = Parameter<ReceiptOverlayView, Action>(nameof(Close));

    public ReceiptOverlayView()
    {
    }

    public BrowserCaptureReceipt? Receipt
    {
        get => (BrowserCaptureReceipt?)GetValue(ReceiptProperty);
        set => SetValue(ReceiptProperty, value);
    }

    public string? AccountName
    {
        get => (string?)GetValue(AccountNameProperty);
        set => SetValue(AccountNameProperty, value);
    }

    public string? DisplayName
    {
        get => (string?)GetValue(DisplayNameProperty);
        set => SetValue(DisplayNameProperty, value);
    }

    public bool ShowsAccount
    {
        get => (bool)GetValue(ShowsAccountProperty);
        set => SetValue(ShowsAccountProperty, value);
    }

    public Action? Close
    {
        get => (Action?)GetValue(CloseProperty);
        set => SetValue(CloseProperty, value);
    }
}

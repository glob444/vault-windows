using System.Windows;
using Vault.Core;

namespace Vault.App.Views;

// Stub of `struct BrowserLinkButton: View` in Sources/VaultApp/BrowserLinkButton.swift. The class name, base class, constructor and
// parameters are final. To port: add BrowserLinkButton.xaml (x:Class="Vault.App.Views.BrowserLinkButton"), call
// InitializeComponent() at the end of the constructor, and remove this comment.

/// <summary>A link-style button: click, middle click, Ctrl+click and keyboard activation open the link; its context menu opens it in a new tab or copies the URL.</summary>
public partial class BrowserLinkButton : AppView
{
    public static readonly DependencyProperty TitleProperty = Parameter<BrowserLinkButton, string>(nameof(Title));
    public static readonly DependencyProperty UrlProperty = Parameter<BrowserLinkButton, Uri>(nameof(Url));
    public static readonly DependencyProperty OpenProperty = Parameter<BrowserLinkButton, Action>(nameof(Open));
    public static readonly DependencyProperty CopyProperty = Parameter<BrowserLinkButton, Action>(nameof(Copy));

    public BrowserLinkButton()
    {
    }

    public string? Title
    {
        get => (string?)GetValue(TitleProperty);
        set => SetValue(TitleProperty, value);
    }

    public Uri? Url
    {
        get => (Uri?)GetValue(UrlProperty);
        set => SetValue(UrlProperty, value);
    }

    public Action? Open
    {
        get => (Action?)GetValue(OpenProperty);
        set => SetValue(OpenProperty, value);
    }

    public Action? Copy
    {
        get => (Action?)GetValue(CopyProperty);
        set => SetValue(CopyProperty, value);
    }
}

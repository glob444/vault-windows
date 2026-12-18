using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace Vault.App.Views;

// Port of Sources/VaultApp/BrowserLinkButton.swift: `struct BrowserLinkButton: NSViewRepresentable` and its
// `final class AccountBrowserLinkButton: NSButton`, which are one view here.
//
// Windows notes:
// - A click with Ctrl held is an ordinary click of a WPF button, as a Command-click is of an NSButton.
// - AppKit sends the release of a mouse button to the view that got the press. WPF does that only for a
//   view that captured the mouse, so the middle button captures it between press and release.

/// <summary>A link-style button: click, middle click, Ctrl+click and keyboard activation open the link; its context menu opens it in a new tab or copies the URL.</summary>
public partial class BrowserLinkButton : AppView
{
    public static readonly DependencyProperty TitleProperty = Parameter<BrowserLinkButton, string>(nameof(Title));
    public static readonly DependencyProperty UrlProperty = Parameter<BrowserLinkButton, Uri>(nameof(Url));
    public static readonly DependencyProperty OpenProperty = Parameter<BrowserLinkButton, Action>(nameof(Open));
    public static readonly DependencyProperty CopyProperty = Parameter<BrowserLinkButton, Action>(nameof(Copy));

    private bool middlePressed;

    public BrowserLinkButton()
    {
        InitializeComponent();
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

    /// <summary><c>button.toolTip</c>.</summary>
    public string ToolTipText => $"Open in new tab · {Url?.OriginalString}\nMiddle-click, Ctrl-click, or right-click for options.";

    /// <summary><c>button.setAccessibilityHelp(…)</c>.</summary>
    public string AccessibilityHelp => $"Open {Title} in a new tab in this account’s Chrome window.";

    /// <summary><c>@objc func openInNewTab(_:)</c>.</summary>
    internal void OpenInNewTab()
    {
        if (IsEnabled) Open?.Invoke();
    }

    /// <summary><c>@objc private func copyURL(_:)</c>.</summary>
    internal void CopyURL()
    {
        if (IsEnabled) Copy?.Invoke();
    }

    /// <summary><c>otherMouseDown(with:)</c> for mouse button 3, at a point in the button's own coordinates.</summary>
    internal void OtherMouseDown(Point location) => middlePressed = IsEnabled && Bounds.Contains(location);

    /// <summary><c>otherMouseUp(with:)</c> for mouse button 3, at a point in the button's own coordinates.</summary>
    internal void OtherMouseUp(Point location)
    {
        var pressed = middlePressed;
        middlePressed = false;
        // performClick(nil)
        if (pressed && IsEnabled && Bounds.Contains(location)) OpenInNewTab();
    }

    /// <summary><c>menu(for:)</c>: the context menu, or null while the button is disabled.</summary>
    internal ContextMenu? MenuFor() => IsEnabled ? LinkMenu : null;

    private Rect Bounds => new(LinkButton.RenderSize);

    private void LinkClicked(object sender, RoutedEventArgs e) => OpenInNewTab();

    private void OpenItemClicked(object sender, RoutedEventArgs e) => OpenInNewTab();

    private void CopyItemClicked(object sender, RoutedEventArgs e) => CopyURL();

    private void LinkMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Middle) return;
        OtherMouseDown(e.GetPosition(LinkButton));
        if (middlePressed) _ = LinkButton.CaptureMouse();
        e.Handled = true;
    }

    private void LinkMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Middle) return;
        var location = e.GetPosition(LinkButton);
        var pressed = middlePressed;
        // Releasing the capture reports its loss, which forgets the press: keep it across the call.
        if (LinkButton.IsMouseCaptured) LinkButton.ReleaseMouseCapture();
        middlePressed = pressed;
        OtherMouseUp(location);
        e.Handled = true;
    }

    private void LinkLostMouseCapture(object sender, MouseEventArgs e) => middlePressed = false;
}

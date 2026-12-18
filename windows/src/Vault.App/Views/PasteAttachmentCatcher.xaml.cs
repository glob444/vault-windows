using System.Windows;
using System.Windows.Input;
using Vault.App.Design;
using Vault.App.Platform;

namespace Vault.App.Views;

// Port of `struct PasteAttachmentCatcher: NSViewRepresentable` in Sources/VaultApp/PasteAttachments.swift.

/// <summary>Catches Ctrl+V in the window that shows it, before the focused text box does. A text box drops pasted images, so an image or file goes to <c>Attach</c> instead; any other paste reaches the focused field unchanged. Invisible: place it anywhere in the view that wants the paste.</summary>
public partial class PasteAttachmentCatcher : VaultView
{
    public static readonly DependencyProperty AttachProperty = Parameter<PasteAttachmentCatcher, Func<IPasteboard, bool>>(nameof(Attach));

    /// <summary>The window whose key presses are watched (Swift's event monitor, added in viewDidMoveToWindow).</summary>
    private Window? window;

    public PasteAttachmentCatcher()
    {
        InitializeComponent();
    }

    public Func<IPasteboard, bool>? Attach
    {
        get => (Func<IPasteboard, bool>?)GetValue(AttachProperty);
        set => SetValue(AttachProperty, value);
    }

    protected override void OnAppear()
    {
        Unhook();
        window = OwnerWindow;
        // The tunnelling event reaches the window before the focused text box sees the key.
        if (window is not null) window.PreviewKeyDown += WindowKeyDown;
    }

    protected override void OnDisappear() => Unhook();

    private void Unhook()
    {
        if (window is not null) window.PreviewKeyDown -= WindowKeyDown;
        window = null;
    }

    private void WindowKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Handled) return;
        if (Catch(e.OriginalSource, PasteShortcut.IsPaste(e))) e.Handled = true;
    }

    /// <summary>
    /// The Swift monitor for one key press: the press belongs to this window itself, the window shows no
    /// sheet, it is a plain paste, and <see cref="Attach"/> took it. True when the key press is used up.
    /// A hidden catcher (a view that stays loaded while it is not shown) catches nothing: SwiftUI has
    /// removed such a view.
    /// </summary>
    /// <param name="source">The element the key press went to.</param>
    /// <param name="isPaste">Whether the key press is a plain paste (<see cref="PasteShortcut"/>).</param>
    internal bool Catch(object? source, bool isPaste)
    {
        if (window is null || !IsLive || !IsVisible) return false;
        // A popover or menu of the window is a window of its own on macOS (event.window !== window); in
        // WPF its key presses travel through the owner window's events too.
        if (source is DependencyObject element &&
            PresentationSource.FromDependencyObject(element) is { } origin &&
            !ReferenceEquals(origin, PresentationSource.FromVisual(window)))
        {
            return false;
        }
        if (SheetHost.Current(window) is not null) return false;
        return isPaste && Attach?.Invoke(Model.Pasteboard) == true;
    }
}

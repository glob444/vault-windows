using System.Windows;
using Vault.Core;

namespace Vault.App.Views;

// Stub of `struct PasteAttachmentCatcher: View` in Sources/VaultApp/PasteAttachments.swift. The class name, base class, constructor and
// parameters are final. To port: add PasteAttachmentCatcher.xaml (x:Class="Vault.App.Views.PasteAttachmentCatcher"), call
// InitializeComponent() at the end of the constructor, and remove this comment.

/// <summary>Catches Ctrl+V in the window that shows it, before the focused text box does. A text box drops pasted images, so an image or file goes to <c>Attach</c> instead; any other paste reaches the focused field unchanged. Invisible: place it anywhere in the view that wants the paste.</summary>
public partial class PasteAttachmentCatcher : VaultView
{
    public static readonly DependencyProperty AttachProperty = Parameter<PasteAttachmentCatcher, Func<Vault.App.Platform.IPasteboard, bool>>(nameof(Attach));

    public PasteAttachmentCatcher()
    {
    }

    public Func<Vault.App.Platform.IPasteboard, bool>? Attach
    {
        get => (Func<Vault.App.Platform.IPasteboard, bool>?)GetValue(AttachProperty);
        set => SetValue(AttachProperty, value);
    }
}

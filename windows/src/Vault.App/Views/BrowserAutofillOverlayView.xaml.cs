using System.Windows;
using Vault.Core;

namespace Vault.App.Views;

// Stub of `struct BrowserAutofillOverlayView: View` in Sources/VaultApp/BrowserAutofillOverlay.swift. The class name, base class, constructor and
// parameters are final. To port: add BrowserAutofillOverlayView.xaml (x:Class="Vault.App.Views.BrowserAutofillOverlayView"), call
// InitializeComponent() at the end of the constructor, and remove this comment.

/// <summary>The autofill card shown over the account browser. Observes its state.</summary>
public partial class BrowserAutofillOverlayView : AppView
{
    public BrowserAutofillOverlayView(BrowserAutofillState state)
    {
        State = state;
    }

    public BrowserAutofillState State { get; }
}

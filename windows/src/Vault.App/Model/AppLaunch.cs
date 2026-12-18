using System.Windows;

namespace Vault.App;

// Port of Sources/VaultApp/AppLaunch.swift.
//
// - `VaultAppDelegate` is App.xaml.cs: applicationDidFinishLaunching is the end of OnStartup, and
//   applicationShouldHandleReopen is SingleInstance.ActivationRequested (a second launch of Vault).
// - `enum SingleInstance` is Platform/SingleInstance.cs.
// - `MainWindowRequest.send(to:)` and `.reopen(_:)` have no counterpart: they ask another running copy to
//   show its window, which on Windows is SingleInstance.NotifyPrimary.

/// <summary>
/// Routes <c>&lt;scheme&gt;://main</c> to the main window (<c>vault://main</c> for Vault,
/// <c>vault-test://main</c> for the test app).
/// </summary>
public static class MainWindowRequest
{
    private static WeakReference<Window>? window;

    /// <summary>The main window once its view has appeared (set by <see cref="VaultModel.Attach"/>).</summary>
    public static Window? Window
    {
        get => window is not null && window.TryGetTarget(out var target) ? target : null;
        set => window = value is null ? null : new WeakReference<Window>(value);
    }

    /// <summary><c>vault://main</c> for Vault, <c>vault-test://main</c> for the test app.</summary>
    public static string? Url => Platform.AppInfo.Current.MainWindowUrl;

    /// <summary>
    /// Brings the main window forward: a window that is already open is raised, a closed one is opened
    /// again. Set by App at start; does nothing before that (and in tests).
    /// </summary>
    public static Action Show { get; set; } = () => { };
}

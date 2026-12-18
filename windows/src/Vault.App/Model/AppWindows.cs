using System.Windows;

namespace Vault.App;

/// <summary>The ids of the app's windows: the <c>id:</c> of the Swift scenes in VaultApp.swift.</summary>
public static class WindowID
{
    /// <summary><c>Window("Vault", id: "main")</c>: the one main window.</summary>
    public const string Main = "main";

    /// <summary><c>WindowGroup("Confirmations", id: "confirmations", for: UUID.self)</c>: one window per account id.</summary>
    public const string Confirmations = "confirmations";

    /// <summary>The <c>Settings { }</c> scene. SwiftUI gives it no id; the model's window kind for it is "settings".</summary>
    public const string Settings = "settings";
}

/// <summary>
/// SwiftUI's <c>OpenWindowAction</c> (<c>@Environment(\.openWindow)</c>):
/// <c>openWindow(id: "main")</c> is <c>openWindow(WindowID.Main)</c> and
/// <c>openWindow(id: "confirmations", value: id)</c> is <c>openWindow(WindowID.Confirmations, id)</c>.
/// A window that is already open is brought to the front instead of opened twice.
/// </summary>
public delegate void OpenWindowAction(string id, Guid? value = null);

/// <summary>SwiftUI's <c>DismissWindowAction</c> (<c>@Environment(\.dismissWindow)</c>).</summary>
public delegate void DismissWindowAction(string id, Guid? value = null);

/// <summary>
/// Everything the app does with its top-level windows, behind an interface so that the model and the
/// views never create a window themselves and tests can watch what would open. The app's instance is
/// <c>Vault.App.Views.AppWindows</c>; views reach it as <c>VaultView.Windows</c>, the model as
/// <see cref="VaultModel.Windows"/>.
/// </summary>
public interface IAppWindows
{
    /// <summary><c>@Environment(\.openWindow)</c>.</summary>
    OpenWindowAction OpenWindow { get; }

    /// <summary><c>@Environment(\.dismissWindow)</c>.</summary>
    DismissWindowAction DismissWindow { get; }

    /// <summary><c>SettingsLink</c> and <c>openSettings</c>: opens the Settings window or brings it forward.</summary>
    void OpenSettings();

    /// <summary><c>NSApp.activate(ignoringOtherApps: true)</c>: brings the app's active window to the front.</summary>
    void Activate();

    /// <summary><c>NSApp.terminate(nil)</c>: quits the app through the ordered shutdown.</summary>
    void Quit();

    /// <summary>The window with this id that is open now, or null.</summary>
    Window? Find(string id, Guid? value = null);
}

/// <summary>The windows of a model that has no user interface: an isolated model in a test. Every call does nothing.</summary>
public sealed class NoAppWindows : IAppWindows
{
    public static NoAppWindows Instance { get; } = new();

    private NoAppWindows() { }

    public OpenWindowAction OpenWindow { get; } = (_, _) => { };

    public DismissWindowAction DismissWindow { get; } = (_, _) => { };

    public void OpenSettings()
    {
    }

    public void Activate()
    {
    }

    public void Quit()
    {
    }

    public Window? Find(string id, Guid? value = null) => null;
}

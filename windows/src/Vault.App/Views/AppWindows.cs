using System.Windows;
using Vault.App.Platform;

namespace Vault.App.Views;

/// <summary>
/// The app's windows: the Swift scenes of VaultApp.swift. One main window, one Settings window, one
/// Confirmations window per account. Opening a window that is open brings it to the front. Created once
/// by App at start; the model and every view reach it through <see cref="IAppWindows"/>.
/// </summary>
public sealed class AppWindows : IAppWindows
{
    private readonly VaultModel model;
    private readonly Action quit;
    private readonly Dictionary<(string Id, Guid? Value), Window> open = [];

    /// <param name="model">The app's model.</param>
    /// <param name="quit">Ends the app through the ordered shutdown (Application.Shutdown).</param>
    public AppWindows(VaultModel model, Action quit)
    {
        this.model = model ?? throw new ArgumentNullException(nameof(model));
        this.quit = quit ?? throw new ArgumentNullException(nameof(quit));
        OpenWindow = Open;
        DismissWindow = Dismiss;
    }

    public OpenWindowAction OpenWindow { get; }

    public DismissWindowAction DismissWindow { get; }

    /// <summary>Makes the content of a window. Replaced by tests, which must not build the real screens.</summary>
    internal Func<string, Guid?, FrameworkElement?> ContentFactory { get; set; } = CreateContent;

    /// <summary>
    /// Shows a window (when it is hidden) and puts it in front. Replaced by tests, which must not take the
    /// keyboard away from the person at the PC.
    /// </summary>
    internal Func<Window, bool> BringToFront { get; set; } = WindowActivation.BringToFront;

    /// <summary>Runs on every new window before it is shown. Tests use it to keep the window off the screen.</summary>
    internal Action<Window>? Configure { get; set; }

    /// <summary>The title of the main window: "Vault", or the test app's workspace title.</summary>
    public static string MainWindowTitle(bool isTestApp, bool usesDisposableStorage) =>
        !isTestApp ? "Vault" : usesDisposableStorage ? "Vault Test · Disposable workspace" : "Vault Test · Saved workspace";

    public void OpenSettings() => Open(WindowID.Settings, null);

    public void Activate()
    {
        // NSApp.activate(ignoringOtherApps:): the window the user last used comes forward.
        var window = Application.Current?.Windows.OfType<VaultWindow>().FirstOrDefault(candidate => candidate.IsActive)
            ?? open.Values.LastOrDefault();
        if (window is not null) _ = BringToFront(window);
        else _ = WindowActivation.ActivateApp();
    }

    public void Quit() => quit();

    public Window? Find(string id, Guid? value = null) => open.GetValueOrDefault(Key(id, value));

    private static (string Id, Guid? Value) Key(string id, Guid? value) =>
        (id, id == WindowID.Confirmations ? value : null);

    private void Open(string id, Guid? value)
    {
        var key = Key(id, value);
        if (open.TryGetValue(key, out var existing))
        {
            if (existing.WindowState == WindowState.Minimized) existing.WindowState = WindowState.Normal;
            _ = BringToFront(existing);
            return;
        }
        if (ContentFactory(id, key.Value) is not { } content) return;
        var window = new VaultWindow(model, this)
        {
            Title = id switch
            {
                WindowID.Main => MainWindowTitle(AppInfo.Current.IsTestApp, model.UsesDisposableStorage),
                WindowID.Confirmations => "Confirmations",
                _ => "Vault Settings",
            },
            // `.windowResizability(.contentSize)`: the content decides the size and its limits.
            SizeToContent = SizeToContent.WidthAndHeight,
            WindowStartupLocation = WindowStartupLocation.CenterScreen,
            Content = content,
        };
        open[key] = window;
        window.Closed += (_, _) =>
        {
            if (open.TryGetValue(key, out var current) && ReferenceEquals(current, window)) _ = open.Remove(key);
        };
        Configure?.Invoke(window);
        _ = BringToFront(window);
    }

    private void Dismiss(string id, Guid? value)
    {
        if (open.TryGetValue(Key(id, value), out var window)) window.Close();
    }

    private static FrameworkElement? CreateContent(string id, Guid? value) => id switch
    {
        WindowID.Main => new MainWindowView(),
        WindowID.Settings => new VaultSettingsView(),
        WindowID.Confirmations when value is { } accountID => new AccountConfirmationsWindow(accountID),
        _ => null,
    };
}

using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Vault.App.Design;
using Vault.App.Platform;
using Vault.App.Views;
using Vault.Core;

namespace Vault.App;

/// <summary>
/// The application: the Swift <c>VaultApp</c> scene list and <c>VaultAppDelegate</c>. It owns the order in
/// which things start and stop and nothing else; what the app does lives in <see cref="VaultModel"/>.
/// The order is specified in PORTING.md, "App architecture", "Start-up and shutdown": change both together.
/// </summary>
public partial class App : Application
{
    internal const string FailureTitle = "Vault";

    private SingleInstance? instance;
    private VaultModel? model;
    private AppWindows? windows;
    private TrayIcon? trayIcon;
    private bool started;
    private bool reporting;
    private bool stopped;

    // MARK: Start-up

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // 1. From here on no failure is silent (see "Unexpected failures" below).
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;

        try
        {
            if (!Start(AppInfo.Current)) return;
            started = true;
        }
        catch (Exception error) when (!IsFatal(error))
        {
            StartFailed(error);
        }
    }

    /// <returns>False when this copy handed over to a running one and is quitting.</returns>
    private bool Start(AppInfo app)
    {
        // 2. One copy only. A second copy asks the first to show its main window and quits here, before
        //    it reads a preference or touches the vault (Swift: VaultApp.init).
        if (SingleInstance.HandOffIfAlreadyRunning(app, out instance) is { } exitCode)
        {
            Shutdown(exitCode);
            return false;
        }

        // 3. Preferences (UserDefaults.standard). Outside the store folder: see PreferencesFile.
        UserDefaults.Standard.Attach(PreferencesFile(app));

        // 4. The design kit and the palette, before any window or view exists.
        AppTheme.Initialize(this, AppearanceOf(VaultPreferences.Load()));

        // 5. The model (Swift: @StateObject model = VaultModel.forApplication()). It opens nothing in the
        //    production app; the test app opens its own store here.
        var created = VaultModel.ForApplication();
        model = created;

        // 6. Put right a recovery that a crash interrupted, before anything can open or create the store
        //    folder. A failure is shown and leaves everything as it is; Unlock repeats the attempt.
        try
        {
            _ = created.RepairInterruptedExchange();
        }
        catch (VaultRecoveryError error)
        {
            created.ErrorMessage = error.Message;
        }

        // 7. Keep sandboxed processes out of the store folder (when it exists already). Not fatal here:
        //    the same call is made again before every helper and browser start, where a failure stops
        //    that start.
        try
        {
            created.ProtectDataFolder();
        }
        catch (Exception error) when (error is PlatformException or IOException or UnauthorizedAccessException)
        {
            Debug.WriteLine(error);
        }

        // 8. Windows (the Swift scenes). Quit goes through Shutdown, and so through OnExit.
        var appWindows = new AppWindows(created, () => Shutdown());
        windows = appWindows;
        created.Windows = appWindows;
        MainWindowRequest.Show = ShowMainWindow;

        // 9. The tray icon (MenuBarExtra("Vault") { PopoverView() }.menuBarExtraStyle(.window)).
        var popover = new PopoverView();
        VaultScope.Set(popover, created, appWindows);
        trayIcon = new TrayIcon(app.Name)
        {
            PopupContent = popover,
            ContextMenu = TrayMenu(),
        };

        // 10. <scheme>://main opens the main window (handlesExternalEvents(matching: ["main"])).
        _ = new UrlSchemeRegistration(app).Register();

        // 11. A later copy of Vault, and so also `start vault://main`, shows the main window of this one
        //     (applicationShouldHandleReopen).
        if (instance is { } primary)
        {
            primary.ActivationRequested += (_, _) => MainWindowRequest.Show();
            primary.Listen(Dispatcher);
        }

        // 12. Launching Vault opens the main window, not only the tray icon (the first scene). The same
        //     happens with <scheme>://main on the command line, so the arguments need no look here; the
        //     test app reads its own arguments in VaultModel.ForApplication.
        ShowMainWindow();
        return true;
    }

    /// <summary>
    /// <c>MainWindowRequest.show()</c>: raises the main window, restores it when minimised, and opens it
    /// again when it was closed.
    /// </summary>
    private void ShowMainWindow() => windows?.OpenWindow(WindowID.Main);

    /// <summary>
    /// The menu of a right click on the tray icon. A Windows convention; the Mac app has no such menu
    /// (its popover holds the same two commands).
    /// </summary>
    private ContextMenu TrayMenu()
    {
        var open = new MenuItem { Header = "Open Vault" };
        open.Click += (_, _) => ShowMainWindow();
        var quit = new MenuItem { Header = "Quit Vault" };
        quit.Click += (_, _) => Shutdown();
        var menu = new ContextMenu();
        _ = menu.Items.Add(open);
        _ = menu.Items.Add(new Separator());
        _ = menu.Items.Add(quit);
        return menu;
    }

    /// <summary>
    /// Where the preferences are kept: <c>%APPDATA%\Vault\preferences.json</c>, or <c>Vault Test</c> for the
    /// test app. Never inside the store folder: a recovery exchanges that folder as a whole (preferences
    /// would be lost, where the Mac keeps them), and writing a preference would create the folder while a
    /// half-finished recovery has it parked under another name.
    /// </summary>
    internal static string PreferencesFile(AppInfo app) =>
        PreferencesFile(app.IsTestApp, Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData, Environment.SpecialFolderOption.DoNotVerify));

    internal static string PreferencesFile(bool isTestApp, string applicationData)
    {
        // An account without a profile has no such folder; never fall back to a path relative to the current folder.
        if (applicationData.Length == 0) throw new DirectoryNotFoundException("This Windows account has no application data folder.");
        return Path.Combine(applicationData, isTestApp ? "Vault Test" : "Vault", "preferences.json");
    }

    internal static AppearanceMode AppearanceOf(VaultPreferences preferences) => preferences.Appearance switch
    {
        VaultPreferencesAppearance.Light => AppearanceMode.Light,
        VaultPreferencesAppearance.Dark => AppearanceMode.Dark,
        _ => AppearanceMode.System,
    };

    // MARK: Shutdown

    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        // Sign-out or shutdown of Windows. Never refused. Windows may end the process soon after, so
        // what is pending is saved now; OnExit follows when there is time.
        try
        {
            _ = model?.FlushAllHistory();
        }
        catch (Exception error) when (!IsFatal(error))
        {
            Debug.WriteLine(error);
        }
        base.OnSessionEnding(e);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        Stop();
        base.OnExit(e);
    }

    /// <summary>
    /// The one way Vault stops. Each step runs even when an earlier one failed. Account browsers are left
    /// running, as on the Mac.
    /// </summary>
    private void Stop()
    {
        if (stopped) return;
        stopped = true;
        MainWindowRequest.Show = () => { };
        // 1. The model: saves pending history, stops every service and erases the key.
        Attempt(() => model?.Dispose());
        // 2. The tray icon, so no dead icon stays in the taskbar.
        Attempt(() => trayIcon?.Dispose());
        // 3. Last: from now on a new copy of Vault may start.
        Attempt(() => instance?.Dispose());
    }

    private static void Attempt(Action step)
    {
        try
        {
            step();
        }
        catch (Exception error) when (!IsFatal(error))
        {
            Debug.WriteLine(error);
        }
    }

    // MARK: Unexpected failures
    //
    // Nothing here can lose or damage saved data: the store writes every file atomically and the model
    // replaces its document only after a successful save, so an exception leaves the vault as it was
    // before the action or as it is after it. What can be pending is history (saved a moment after an
    // edit); every path below saves it first.

    /// <summary>
    /// Vault cannot start. The user sees one message box with the reason and Vault quits. Nothing was
    /// opened for writing, or the model is disposed in the ordinary way.
    /// </summary>
    private void StartFailed(Exception error)
    {
        Debug.WriteLine(error);
        _ = ShowBox("Vault could not start.\n\n" + Describe(error), MessageBoxButton.OK);
        Shutdown(1);
    }

    /// <summary>
    /// An exception that no code handled, on the user-interface thread (also from a <see cref="VaultTask"/>,
    /// which sends its failures here). Vault keeps running: the user sees one message box with the reason
    /// and may quit from it.
    /// </summary>
    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        if (IsFatal(e.Exception)) return;
        e.Handled = true;
        if (!started)
        {
            StartFailed(e.Exception);
            return;
        }
        Report(e.Exception);
    }

    /// <summary>A failed task that nobody awaited. Treated like a failure on the user-interface thread.</summary>
    private void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        e.SetObserved();
        var error = e.Exception;
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Normal, new Action(() => Report(error)));
    }

    /// <summary>
    /// An exception on another thread, or one that must not be survived: Windows ends the process after
    /// this method. Pending history is saved, then the user sees one message box saying that Vault closes.
    /// </summary>
    private void OnDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        Debug.WriteLine(e.ExceptionObject);
        if (model is { } current && !stopped)
        {
            try
            {
                if (Dispatcher.CheckAccess()) _ = current.FlushAllHistory();
                else Dispatcher.Invoke(() => { _ = current.FlushAllHistory(); }, DispatcherPriority.Send, CancellationToken.None, TimeSpan.FromSeconds(2));
            }
            catch (Exception error) when (!IsFatal(error))
            {
                Debug.WriteLine(error);
            }
        }
        _ = ShowBox("Vault has to close because of an unexpected problem.\n\nYour saved accounts are not affected.", MessageBoxButton.OK);
    }

    private void Report(Exception error)
    {
        Debug.WriteLine(error);
        try
        {
            _ = model?.FlushAllHistory();
        }
        catch (Exception flush) when (!IsFatal(flush))
        {
            Debug.WriteLine(flush);
        }
        // One box at a time: a failure that repeats (a timer) must not stack boxes.
        if (reporting || stopped) return;
        reporting = true;
        var text = "Vault ran into a problem.\n\n" + Describe(error) + "\n\nYour saved accounts are not affected. Keep Vault open?";
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Normal, new Action(() =>
        {
            MessageBoxResult answer;
            try
            {
                answer = ShowBox(text, MessageBoxButton.YesNo);
            }
            finally
            {
                reporting = false;
            }
            if (answer == MessageBoxResult.No) Shutdown(1);
        }));
    }

    /// <summary>
    /// A plain Windows message box, not a sheet of the design kit: it must work before the kit is loaded,
    /// from any thread, and when the window it would sit on is what failed.
    /// </summary>
    private static MessageBoxResult ShowBox(string text, MessageBoxButton buttons)
    {
        try
        {
            return MessageBox.Show(text, FailureTitle, buttons, MessageBoxImage.Warning);
        }
        catch (Exception error) when (!IsFatal(error))
        {
            Debug.WriteLine(error);
            return MessageBoxResult.None;
        }
    }

    /// <summary>
    /// What the user reads about a failure. Exception messages never hold a secret (PORTING.md, "Secrets"),
    /// so the message is shown as it is. A part that is not ported yet names itself.
    /// </summary>
    internal static string Describe(Exception error)
    {
        while (error is AggregateException { InnerExceptions.Count: 1 } aggregate) error = aggregate.InnerExceptions[0];
        if (error is NotImplementedException)
        {
            return error.TargetSite is { DeclaringType: { } type } site
                ? $"This part of Vault is not finished yet ({type.Name}.{site.Name})."
                : "This part of Vault is not finished yet.";
        }
        return error.Message.Length > 0 ? error.Message : error.GetType().Name;
    }

    /// <summary>Failures after which the process must not go on. They are never caught.</summary>
    internal static bool IsFatal(Exception error) =>
        error is OutOfMemoryException or StackOverflowException or AccessViolationException or ThreadAbortException;
}

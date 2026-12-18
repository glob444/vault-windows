using System.Windows;
using System.Windows.Controls;
using Vault.App.Tests.Support;
using Vault.App.Views;
using Vault.Core;

namespace Vault.App.Tests.Views;

/// <summary>VaultView (the model in scope, sheets) and AppWindows (the app's windows).</summary>
[Collection(WpfCollection.Name)]
public sealed class VaultViewTests
{
    private static VaultDocument TwoAccounts() => new() { Accounts = [TestVault.Account("Main"), TestVault.Account("Second")] };

    [Fact]
    public void TheModelComesFromTheScopeAndTypingWritesToIt() => AppTest.Run(() =>
    {
        using var vault = new TestVault(TwoAccounts());
        var view = new ModelProbeView();
        ViewHarness.Run(() => view, vault.Model, host =>
        {
            Assert.Same(vault.Model, view.Model);
            Assert.Same(vault.Model.Windows, view.Windows);
            Assert.Same(view, ((FrameworkElement)view.Content).DataContext);
            Assert.Equal("2 of 2", host.Find<TextBlock>("ShownText").Text);

            host.Type("SearchBox", "sec");
            Assert.Equal("sec", vault.Model.SearchText);
            Assert.Equal("1 of 2", host.Find<TextBlock>("ShownText").Text);
        });
    });

    [Fact]
    public void SheetWhenFollowsItsFlagAndGivesTheSheetTheModel() => AppTest.Run(() =>
    {
        using var vault = new TestVault(TwoAccounts());
        var view = new ModelProbeView();
        view.EnableSheet();
        ViewHarness.Run(() => view, vault.Model, host =>
        {
            Assert.Equal(0, view.SheetsMade);

            view.ShowsSheet = true;
            host.Drain();
            Assert.Equal(1, view.SheetsMade);
            var content = Assert.IsType<ModelProbeView>(view.SheetContent);
            Assert.True(content.IsLoaded);
            Assert.NotSame(host.Window, Window.GetWindow(content));
            // A sheet is another window; the scope was copied into it.
            Assert.Same(vault.Model, content.Model);

            // A refresh while the sheet is up does not present it again.
            vault.Model.StatusMessage = "still one sheet";
            host.Drain();
            Assert.Equal(1, view.SheetsMade);

            // The flag goes down: the sheet closes, and that is not a dismissal by the user.
            view.ShowsSheet = false;
            host.Drain();
            Assert.Equal(0, view.Dismissals);

            view.ShowsSheet = true;
            host.Drain();
            Assert.Equal(2, view.SheetsMade);
            // The user closes it from inside (@Environment(\.dismiss)): the flag is put back.
            Assert.IsType<ModelProbeView>(view.SheetContent).CloseFromInside();
            host.Drain();
            Assert.Equal(1, view.Dismissals);
            Assert.False(view.ShowsSheet);
            Assert.Equal(2, view.SheetsMade);
        });
    });

    [Fact]
    public void TheMainWindowTitleNamesTheTestWorkspace()
    {
        Assert.Equal("Vault", AppWindows.MainWindowTitle(isTestApp: false, usesDisposableStorage: false));
        Assert.Equal("Vault Test · Saved workspace", AppWindows.MainWindowTitle(isTestApp: true, usesDisposableStorage: false));
        Assert.Equal("Vault Test · Disposable workspace", AppWindows.MainWindowTitle(isTestApp: true, usesDisposableStorage: true));
    }

    [Fact]
    public void AppWindowsOpensEachWindowOnceAndRaisesItAfterThat() => AppTest.Run(() =>
    {
        using var vault = new TestVault();
        var made = new List<(string Id, Guid? Value)>();
        var raised = new List<Window>();
        var quits = 0;
        var windows = new AppWindows(vault.Model, () => quits++)
        {
            // The frame of the main window is remembered here, not in the preferences other tests share.
            Defaults = new UserDefaults(),
            ContentFactory = (id, value) =>
            {
                made.Add((id, value));
                return new Border { Width = 120, Height = 80 };
            },
            // Off the screen and never activated: a test must not take the keyboard from the person at the PC.
            Configure = window =>
            {
                window.WindowStartupLocation = WindowStartupLocation.Manual;
                window.Left = -20_000;
                window.Top = -20_000;
                window.ShowInTaskbar = false;
                window.ShowActivated = false;
            },
            BringToFront = window =>
            {
                if (!window.IsVisible) window.Show();
                raised.Add(window);
                return true;
            },
        };
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        try
        {
            windows.OpenWindow(WindowID.Main);
            var main = windows.Find(WindowID.Main);
            Assert.NotNull(main);
            Assert.True(main.IsVisible);
            Assert.Equal("Vault", main.Title);
            Assert.Same(vault.Model, VaultScope.GetModel(main));
            Assert.Same(windows, VaultScope.GetWindows(main));

            // Open again: the same window, raised (MainWindowRequest.show()).
            main.WindowState = WindowState.Minimized;
            windows.OpenWindow(WindowID.Main);
            Assert.Same(main, windows.Find(WindowID.Main));
            Assert.Equal(WindowState.Normal, main.WindowState);
            Assert.Equal([(WindowID.Main, null)], made);
            Assert.Equal([main, main], raised);

            // One Confirmations window per account.
            windows.OpenWindow(WindowID.Confirmations, first);
            windows.OpenWindow(WindowID.Confirmations, second);
            windows.OpenWindow(WindowID.Confirmations, first);
            var confirmations = windows.Find(WindowID.Confirmations, first);
            Assert.NotNull(confirmations);
            Assert.Equal("Confirmations", confirmations.Title);
            Assert.NotSame(confirmations, windows.Find(WindowID.Confirmations, second));
            Assert.Equal(3, made.Count);

            windows.OpenSettings();
            Assert.Equal("Vault Settings", windows.Find(WindowID.Settings)?.Title);

            windows.DismissWindow(WindowID.Confirmations, first);
            Assert.Null(windows.Find(WindowID.Confirmations, first));
            Assert.NotNull(windows.Find(WindowID.Confirmations, second));

            // A window the user closed is made anew.
            main.Close();
            Assert.Null(windows.Find(WindowID.Main));
            windows.OpenWindow(WindowID.Main);
            Assert.NotSame(main, windows.Find(WindowID.Main));

            windows.Quit();
            Assert.Equal(1, quits);
        }
        finally
        {
            windows.DismissWindow(WindowID.Main);
            windows.DismissWindow(WindowID.Settings);
            windows.DismissWindow(WindowID.Confirmations, first);
            windows.DismissWindow(WindowID.Confirmations, second);
        }
    });
}

using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using Vault.App.Design;
using Vault.App.Platform;
using Vault.App.Tests.Support;
using Vault.Core;

namespace Vault.App.Tests.Model;

/// <summary>
/// What the model core does on Windows and the Swift tests cannot cover: unlocking through the Windows
/// prompt and the key store, erasing the key, the main window's width and its taskbar button, and the
/// places where Windows can refuse what macOS cannot (the clipboard, a path compared as text).
/// </summary>
[Collection(WpfCollection.Name)]
public sealed class VaultModelWindowsTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    /// <summary>An erased key refuses to show its bytes.</summary>
    private static void AssertErased(SymmetricKey key) =>
        _ = Assert.Throws<ObjectDisposedException>(() => { _ = key.Span.Length; });

    // MARK: Unlock

    /// <summary>
    /// A locked model over a saved vault, with a key store and a prompt of the test's own. The key store
    /// is <see cref="SavedKey"/>; like Credential Manager it hands out a new copy on every read.
    /// </summary>
    private sealed class LockedVault : IDisposable
    {
        private readonly TempDirectory root = new();

        public LockedVault(IUserPresence presence, ValueList<Account>? accounts = null)
        {
            Store = new VaultStore(Path.Combine(root.Path, "store"));
            Store.Save(new VaultDocument { Accounts = accounts ?? [new Account { DisplayName = "Main", Login = "main" }] }, SavedKey!);
            Model = new VaultModel(Store, null, null, Path.Combine(root.Path, "inbox"))
            {
                // Unlocking asks Steam for its clock: this network cannot send anything.
                SteamNetwork = new SteamNetwork(null, () => null),
                Unlocking = new VaultModel.UnlockAccess(
                    () => presence,
                    _ =>
                    {
                        Loads += 1;
                        return SavedKey is { } saved ? (new SymmetricKey(saved.Span), KeyProtection.LoginKeychain) : null;
                    },
                    _ =>
                    {
                        Creates += 1;
                        SavedKey?.Dispose();
                        SavedKey = SymmetricKey.Generate();
                        return (new SymmetricKey(SavedKey.Span), KeyProtection.LoginKeychain);
                    }),
            };
        }

        public VaultStore Store { get; }

        public VaultModel Model { get; }

        public SymmetricKey? SavedKey { get; set; } = SymmetricKey.Generate();

        public int Loads { get; private set; }

        public int Creates { get; private set; }

        public void Dispose()
        {
            try
            {
                Model.Dispose();
            }
            finally
            {
                SavedKey?.Dispose();
                root.Dispose();
            }
        }
    }

    /// <summary>A prompt that stays open until the test answers it.</summary>
    private sealed class PendingUserPresence : IUserPresence
    {
        private readonly List<TaskCompletionSource<UserPresenceResult>> prompts = [];

        public int Prompts => prompts.Count;

        public void Answer(UserPresenceResult result)
        {
            foreach (var prompt in prompts) _ = prompt.TrySetResult(result);
        }

        public Task<UserPresenceMethod> GetMethodAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(UserPresenceMethod.WindowsHello);

        public Task<UserPresenceResult> VerifyAsync(string reason, Window? owner = null, CancellationToken cancellationToken = default)
        {
            var prompt = new TaskCompletionSource<UserPresenceResult>();
            prompts.Add(prompt);
            return prompt.Task;
        }
    }

    [Fact]
    public void UnlockOnAnIsolatedModelDoesNothing() => AppTest.Run(() =>
    {
        using var vault = new TestVault(locked: true);
        Assert.Null(vault.Model.Unlocking);
        vault.Model.Unlock();
        AppTest.Drain();
        Assert.False(vault.Model.Unlocked);
        Assert.Null(vault.Model.ErrorMessage);
    });

    [Fact]
    public void UnlockAsksOnceAndOpensTheVaultWithTheStoredKey() => AppTest.Run(() =>
    {
        var presence = FixedUserPresence.Allow();
        using var vault = new LockedVault(presence);
        var model = vault.Model;

        model.Unlock();
        model.Unlock(); // a second request while the first prompt is open asks nothing
        StaTest.PumpUntil(() => model.Unlocked, Timeout, "the vault to open");

        Assert.Equal(new[] { "unlock Vault" }, presence.Reasons);
        Assert.Equal(new[] { "main" }, model.Accounts.Select(account => account.Login).ToArray());
        Assert.Equal(KeyProtection.LoginKeychain, model.KeyProtection);
        Assert.NotNull(model.History);
        Assert.Null(model.ErrorMessage);
        Assert.Equal(model.Accounts[0].Id, model.SelectedID);
        Assert.Equal(1, vault.Loads);
        Assert.Equal(0, vault.Creates);
        var key = Assert.IsType<SymmetricKey>(model.Key);
        Assert.NotSame(vault.SavedKey, key);
        Assert.True(key.Equals(vault.SavedKey));

        model.Unlock(); // open already: no prompt
        AppTest.Drain();
        _ = Assert.Single(presence.Reasons);

        model.Lock();
        Assert.False(model.Unlocked);
        Assert.Null(model.Key);
        Assert.Null(model.Document);
        AssertErased(key); // the key was erased, not only forgotten
        Assert.True(vault.SavedKey!.Span.Length == 32); // the stored key is another object and is untouched
    });

    [Fact]
    public void ACancelledPromptLeavesTheVaultLockedWithoutAMessage() => AppTest.Run(() =>
    {
        var presence = FixedUserPresence.Deny();
        using var vault = new LockedVault(presence);
        vault.Model.Unlock();
        AppTest.Drain();
        _ = Assert.Single(presence.Reasons);
        Assert.False(vault.Model.Unlocked);
        Assert.Null(vault.Model.ErrorMessage);
        Assert.Equal(0, vault.Loads); // the key store is only asked after the prompt succeeded

        vault.Model.Unlock(); // the prompt is closed, so the next request asks again
        AppTest.Drain();
        Assert.Equal(2, presence.Reasons.Count);
    });

    [Fact]
    public void AFailedPromptShowsItsMessageAndDoesNotReadTheKey() => AppTest.Run(() =>
    {
        var presence = FixedUserPresence.Deny(UserPresenceStatus.NotAvailable);
        using var vault = new LockedVault(presence);
        vault.Model.Unlock();
        AppTest.Drain();
        Assert.False(vault.Model.Unlocked);
        Assert.Equal(UserPresenceResult.NotAvailable.Message, vault.Model.ErrorMessage);
        Assert.Equal(0, vault.Loads);

        var silent = new FixedUserPresence(_ => UserPresenceResult.Failed(""));
        using var other = new LockedVault(silent);
        other.Model.Unlock();
        AppTest.Drain();
        Assert.Equal("Could not unlock", other.Model.ErrorMessage);
    });

    [Fact]
    public void AMissingKeyIsShownAsAnErrorAndUnlockingAgainWorksOnceTheKeyIsBack() => AppTest.Run(() =>
    {
        var presence = FixedUserPresence.Allow();
        using var vault = new LockedVault(presence);
        var model = vault.Model;
        var document = File.ReadAllBytes(vault.Store.DocumentURL);
        var key = vault.SavedKey;
        vault.SavedKey = null; // the key store answers "not found"

        model.Unlock();
        AppTest.Drain();
        Assert.False(model.Unlocked);
        Assert.Null(model.Key);
        Assert.Equal(VaultStorageError.MissingKey.Message, model.ErrorMessage);
        Assert.Equal(0, vault.Creates); // no new key, so the saved vault stays readable
        Assert.False(model.ShowingRecovery); // and no recovery or reset starts by itself
        Assert.False(model.RecoveryBusy);
        Assert.Equal(document, File.ReadAllBytes(vault.Store.DocumentURL));

        vault.SavedKey = key; // "not found" was temporary
        model.Unlock();
        StaTest.PumpUntil(() => model.Unlocked, Timeout, "the vault to open on the second try");
        Assert.Null(model.ErrorMessage);
        Assert.Equal(0, vault.Creates);
        Assert.Equal(document, File.ReadAllBytes(vault.Store.DocumentURL));
    });

    [Fact]
    public void AKeyThatDoesNotOpenTheVaultLeavesEverythingLocked() => AppTest.Run(() =>
    {
        var presence = FixedUserPresence.Allow();
        using var vault = new LockedVault(presence);
        var model = vault.Model;
        var right = vault.SavedKey;
        using var wrong = SymmetricKey.Generate();
        vault.SavedKey = wrong;

        model.Unlock();
        AppTest.Drain();
        Assert.False(model.Unlocked);
        Assert.NotNull(model.ErrorMessage);
        Assert.Null(model.Key);
        Assert.Null(model.KeyProtection);
        Assert.Null(model.Document);
        Assert.Null(model.History);
        Assert.Equal(0, vault.Creates);

        vault.SavedKey = right;
        model.Unlock();
        StaTest.PumpUntil(() => model.Unlocked, Timeout, "the vault to open with the right key");
        Assert.Null(model.ErrorMessage);
    });

    [Fact]
    public void ALockWhileThePromptIsOpenDiscardsItsAnswer() => AppTest.Run(() =>
    {
        var presence = new PendingUserPresence();
        using var vault = new LockedVault(presence);
        var model = vault.Model;

        model.Unlock();
        AppTest.Drain();
        Assert.Equal(1, presence.Prompts);
        model.Unlock(); // the same prompt is still open
        AppTest.Drain();
        Assert.Equal(1, presence.Prompts);

        model.Lock(); // the PC was locked, or Vault's own timer ran out
        presence.Answer(UserPresenceResult.Success);
        AppTest.Drain();
        Assert.False(model.Unlocked);
        Assert.Equal(0, vault.Loads);
        Assert.Null(model.ErrorMessage);

        model.Unlock(); // a new request after that prompt closed asks again
        AppTest.Drain();
        Assert.Equal(2, presence.Prompts);
        presence.Answer(UserPresenceResult.Success);
        StaTest.PumpUntil(() => model.Unlocked, Timeout, "the vault to open");
    });

    [Fact]
    public void OpeningTheMainWindowWhileLockedAsksToUnlock() => AppTest.Run(() =>
    {
        var presence = FixedUserPresence.Allow();
        using var vault = new LockedVault(presence);
        vault.Model.WindowDidAppear("settings");
        AppTest.Drain();
        Assert.Empty(presence.Reasons);
        vault.Model.WindowDidAppear();
        StaTest.PumpUntil(() => vault.Model.Unlocked, Timeout, "the vault to open");
        _ = Assert.Single(presence.Reasons);
    });

    // MARK: Lock and quit

    [Fact]
    public void LockErasesTheKeyAndForgetsTheVault() => AppTest.Run(() =>
    {
        using var vault = new TestVault(new VaultDocument { Accounts = [TestVault.Account("Main")] });
        var model = vault.Model;
        var key = Assert.IsType<SymmetricKey>(model.Key);
        model.Lock();
        Assert.False(model.Unlocked);
        Assert.Null(model.Key);
        Assert.Null(model.Document);
        Assert.Null(model.History);
        Assert.Empty(model.Accounts);
        AssertErased(key);
    });

    /// <summary>A request to Steam that stays open, and whose cancellation fails once.</summary>
    private sealed class StuckTransfer : IVaultTransfer
    {
        private readonly TaskCompletionSource<int> sent = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private bool failed;

        public bool Sending { get; private set; }

        public ReadOnlyMemory<byte> Body => default;

        public ReadOnlyMemory<byte> Headers => default;

        public int Status => 0;

        public Task<int> SendAsync(ReadOnlyMemory<byte> url, string method, ReadOnlyMemory<byte> headers, ReadOnlyMemory<byte>? body,
            string proxy, ReadOnlyMemory<byte> username, ReadOnlyMemory<byte> password, int timeoutMilliseconds, string? certificateAuthority)
        {
            Sending = true;
            return sent.Task;
        }

        public void Cancel()
        {
            _ = sent.TrySetCanceled();
            if (failed) return;
            failed = true;
            throw new InvalidOperationException("The transfer could not be cancelled.");
        }

        public void Dispose()
        {
        }
    }

    [Fact]
    public void LockFinishesEvenWhenOneOfItsStepsFails() => AppTest.Run(() =>
    {
        using var root = new TempDirectory();
        var store = new VaultStore(Path.Combine(root.Path, "store"));
        var key = SymmetricKey.Generate();
        var document = new VaultDocument { Accounts = [TestVault.Account("Main")] };
        store.Save(document, key);
        var transfer = new StuckTransfer();
        using var model = new VaultModel(store, key, document, Path.Combine(root.Path, "inbox"))
        {
            SteamNetwork = new SteamNetwork(null, () => transfer),
        };
        model.SteamNetwork.Configure(new ProxySettings());
        model.SyncSteamClock();
        StaTest.PumpUntil(() => transfer.Sending, Timeout, "the request to Steam to start");

        // Stopping the network is one of the middle steps of Lock.
        var error = Assert.Throws<InvalidOperationException>(model.Lock);
        Assert.Equal("The transfer could not be cancelled.", error.Message);
        // The steps after the failing one ran: nothing of the vault is left in memory.
        Assert.False(model.Unlocked);
        Assert.Null(model.Key);
        Assert.Null(model.Document);
        Assert.Null(model.History);
        AssertErased(key);
    });

    [Fact]
    public void DisposeErasesTheKey() => AppTest.Run(() =>
    {
        using var vault = new TestVault();
        var key = Assert.IsType<SymmetricKey>(vault.Model.Key);
        vault.Model.Dispose();
        Assert.Null(vault.Model.Key);
        AssertErased(key);
    });

#if DEBUG
    [Fact]
    public void ThePasswordlessTestSessionIsRefusedOutsideTheTestApp() => AppTest.Run(() =>
    {
        using var vault = new TestVault(locked: true);
        Assert.False(AppInfo.Current.IsTestApp);
        _ = Assert.Throws<InvalidOperationException>(() => vault.Model.StartTestSession());
        vault.Model.Unlock();
        AppTest.Drain();
        Assert.False(vault.Model.Unlocked);
    });
#endif

    // MARK: Main window

    /// <summary>
    /// A window as the app's main window is (a caption, resizable), far off the screen and never activated.
    /// With <paramref name="taskbar"/> it says it has a taskbar button; Windows shows none for a window
    /// that cannot be activated, so nothing appears on the taskbar of the person at the PC.
    /// </summary>
    private static Window Show(double width, bool taskbar = false)
    {
        var window = new Window
        {
            Left = -20_000,
            Top = -20_000,
            Width = width,
            Height = 500,
            ShowInTaskbar = taskbar,
            ShowActivated = false,
            Content = new Border(),
        };
        window.SourceInitialized += (_, _) =>
        {
            var handle = new WindowInteropHelper(window).Handle;
            _ = AppNative.SetWindowLongPtr(handle, AppNative.GwlExStyle, (nint)(AppNative.WindowExStyle(handle) | AppNative.WsExNoActivate));
        };
        window.Show();
        AppTest.Drain();
        return window;
    }

    private static double ContentWidth(Window window) => ((FrameworkElement)window.Content).ActualWidth;

    private static void AssertWidth(double expected, Window window)
    {
        AppTest.Drain();
        // A frame is a whole number of pixels: up to one unit off on a scaled display.
        Assert.InRange(ContentWidth(window), expected - 1, expected + 1);
    }

    private static void Close(Window window)
    {
        window.Close();
        AppTest.Drain();
    }

    private sealed class RecordingWindows : IAppWindows
    {
        public int Activations { get; private set; }

        public List<(string Id, Guid? Value)> Opened { get; } = [];

        public OpenWindowAction OpenWindow => (id, value) => Opened.Add((id, value));

        public DismissWindowAction DismissWindow { get; } = (_, _) => { };

        public void OpenSettings()
        {
        }

        public void Activate() => Activations += 1;

        public void Quit()
        {
        }

        public Window? Find(string id, Guid? value = null) => null;
    }

    [Fact]
    public void AttachRemembersTheWindowAndGivesItTheWidthOfThePaneState() => AppTest.Run(() =>
    {
        using var vault = new TestVault();
        var model = vault.Model;
        var compact = VaultModel.WindowWidth(expanded: false);
        var expanded = VaultModel.WindowWidth(expanded: true);
        Assert.Equal(992, expanded);
        Assert.True(compact < 700 && expanded > 700);

        // Compact is always the list width.
        model.ShowDetails = false;
        var window = Show(700);
        try
        {
            model.Attach(window);
            Assert.Same(window, model.MainWindow);
            Assert.Same(window, MainWindowRequest.Window);
            AssertWidth(compact, window);
            model.Attach(window); // the same window again changes nothing
            AssertWidth(compact, window);
        }
        finally
        {
            Close(window);
        }
        Assert.Null(model.MainWindow); // a closed window is no window
        Assert.Null(MainWindowRequest.Window);

        // Expanded may be any width from its minimum up.
        model.ShowDetails = true;
        var narrow = Show(700);
        try
        {
            model.Attach(narrow);
            AssertWidth(expanded, narrow);
        }
        finally
        {
            Close(narrow);
        }
        var wide = Show(1100);
        try
        {
            var before = ContentWidth(wide);
            model.Attach(wide);
            AssertWidth(before, wide);
        }
        finally
        {
            Close(wide);
        }
    });

    [Fact]
    public void AttachMakesTheWindowResizableAndTakesItsWidthFromTheModel() => AppTest.Run(() =>
    {
        using var vault = new TestVault();
        var window = new Window
        {
            Left = -20_000,
            Top = -20_000,
            ShowInTaskbar = false,
            ShowActivated = false,
            ResizeMode = ResizeMode.NoResize,
            SizeToContent = SizeToContent.WidthAndHeight,
            Content = new Border { Width = 300, Height = 200 },
        };
        try
        {
            vault.Model.Attach(window); // before the window is shown: nothing to measure yet, nothing fails
            Assert.Equal(ResizeMode.CanResize, window.ResizeMode);
            Assert.Equal(SizeToContent.Height, window.SizeToContent);
        }
        finally
        {
            Close(window);
        }
    });

    [Fact]
    public void ToggleDetailsWithoutAWindowSwitchesThePaneAtOnce() => AppTest.Run(() =>
    {
        using var vault = new TestVault();
        var model = vault.Model;
        Assert.True(model.ShowDetails);
        model.ToggleDetails();
        Assert.False(model.ShowDetails);
        Assert.Null(model.ResizeLockWidth);
        model.ToggleDetails();
        Assert.True(model.ShowDetails);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ToggleDetailsResizesTheWindowFirstAndThenSwitchesThePane(bool animated) => AppTest.Run(() =>
    {
        const string expandedWidthKey = "VaultExpandedWindowWidth";
        var animations = Motion.AnimationsEnabledProvider;
        Motion.AnimationsEnabledProvider = () => animated;
        using var vault = new TestVault();
        var model = vault.Model;
        var window = Show(1100);
        try
        {
            model.Attach(window);
            AppTest.Drain();
            var left = window.Left;
            var wide = ContentWidth(window);
            Assert.True(wide > VaultModel.WindowWidth(expanded: true));

            model.ToggleDetails();
            // The pane switches only when the window has its new width; until then the content is held.
            Assert.True(model.ShowDetails);
            Assert.Equal(wide, model.ResizeLockWidth);
            StaTest.PumpUntil(() => model.ResizeLockWidth is null, Timeout, "the window to reach the compact width");
            Assert.False(model.ShowDetails);
            AssertWidth(VaultModel.WindowWidth(expanded: false), window);
            Assert.Equal(wide, UserDefaults.Standard.Double(expandedWidthKey));

            // Expanding gives back the width the user had.
            model.ToggleDetails();
            Assert.False(model.ShowDetails);
            StaTest.PumpUntil(() => model.ResizeLockWidth is null, Timeout, "the window to reach the expanded width");
            Assert.True(model.ShowDetails);
            AssertWidth(wide, window);
            Assert.InRange(window.Left, left - 1, left + 1); // there was room: the window did not move
            Assert.Equal(WindowState.Normal, window.WindowState);
        }
        finally
        {
            Close(window);
            UserDefaults.Standard.RemoveObject(expandedWidthKey);
            Motion.AnimationsEnabledProvider = animations;
        }
    });

    [Fact]
    public void CollapsingTheLedgerGoesBackToTheAccountList() => AppTest.Run(() =>
    {
        using var vault = new TestVault(new VaultDocument { Accounts = [TestVault.Account("Main")] });
        var model = vault.Model;
        model.ShowList(new VaultModel.ListFilter.Customers());
        Assert.True(model.CustomersFilter);
        model.ToggleDetails();
        Assert.False(model.CustomersFilter);
        Assert.Equal(new VaultModel.ListFilter.Group(null), model.CurrentListFilter);
        Assert.False(model.ShowDetails);
    });

    // MARK: Keep Vault on the taskbar

    [Fact]
    public void WithKeepOnTheTaskbarClosingTheMainWindowLeavesItsButtonAndRestoringItOpensItAgain() => AppTest.Run(() =>
    {
        using var vault = new TestVault(preferences: new VaultPreferences { KeepInDock = true });
        var model = vault.Model;
        var windows = new RecordingWindows();
        model.Windows = windows;
        var window = Show(1100, taskbar: true);
        var closed = false;
        window.Closed += (_, _) => closed = true;
        try
        {
            model.Attach(window);
            model.WindowDidAppear();
            Assert.Equal(1, windows.Activations);

            window.Close();
            AppTest.Drain();
            Assert.False(closed);
            Assert.Equal(WindowState.Minimized, window.WindowState);
            Assert.Same(window, model.MainWindow);

            // Using the taskbar button is opening the main window.
            window.WindowState = WindowState.Normal;
            AppTest.Drain();
            Assert.Equal(2, windows.Activations);

            // The user's own minimise is an ordinary one.
            window.WindowState = WindowState.Minimized;
            AppTest.Drain();
            window.WindowState = WindowState.Normal;
            AppTest.Drain();
            Assert.Equal(2, windows.Activations);

            // Closed a second time, it is kept a second time.
            window.Close();
            AppTest.Drain();
            Assert.False(closed);
            Assert.Equal(WindowState.Minimized, window.WindowState);
        }
        finally
        {
            model.Dispose(); // as when the app quits: nothing keeps the window any more
            Close(window);
        }
        Assert.True(closed);
    });

    [Fact]
    public void SwitchingKeepOnTheTaskbarOffRemovesTheButtonOnceNoWindowIsOpen() => AppTest.Run(() =>
    {
        using var vault = new TestVault(preferences: new VaultPreferences { KeepInDock = true });
        var model = vault.Model;
        var window = Show(1100, taskbar: true);
        var closed = false;
        window.Closed += (_, _) => closed = true;
        try
        {
            model.Attach(window);
            model.WindowDidAppear();
            model.WindowDidAppear(WindowID.Settings);
            window.Close();
            AppTest.Drain();
            Assert.Equal(WindowState.Minimized, window.WindowState);

            // Settings is still open: Vault is in use and keeps its button.
            model.Preferences = model.Preferences with { KeepInDock = false };
            AppTest.Drain();
            Assert.False(closed);

            model.WindowDidDisappear(WindowID.Settings);
            AppTest.Drain();
            Assert.True(closed);
            Assert.Null(model.MainWindow);
        }
        finally
        {
            UserDefaults.Standard.RemoveObject("VaultPreferences");
            AppTheme.Apply(AppearanceMode.Light);
            if (!closed)
            {
                model.Dispose();
                Close(window);
            }
        }
    });

    [Fact]
    public void WithoutKeepOnTheTaskbarOrWithoutATaskbarButtonTheMainWindowCloses() => AppTest.Run(() =>
    {
        using (var vault = new TestVault())
        {
            Assert.False(vault.Model.Preferences.KeepInDock);
            var window = Show(1100, taskbar: true);
            vault.Model.Attach(window);
            Close(window);
            Assert.False(window.IsLoaded);
            Assert.Null(vault.Model.MainWindow);
        }
        using (var vault = new TestVault(preferences: new VaultPreferences { KeepInDock = true }))
        {
            var window = Show(1100); // a window that is not on the taskbar has no button to keep
            vault.Model.Attach(window);
            Close(window);
            Assert.False(window.IsLoaded);
            Assert.Null(vault.Model.MainWindow);
        }
    });

    // MARK: Windows where macOS cannot fail

    [Fact]
    public void ABusyClipboardIsReportedAndNothingSaysCopied() => AppTest.Run(() =>
    {
        var account = TestVault.Account("Main", guard: true);
        using var vault = new TestVault(new VaultDocument { Accounts = [account] });
        var model = vault.Model;
        model.CopyText("first");
        Assert.Equal("first", vault.Pasteboard.ReadString());
        Assert.Null(model.ErrorMessage);

        vault.Pasteboard.IsBusy = true;
        model.CopyText("second");
        Assert.Equal("Could not copy: another program is using the clipboard. Try again.", model.ErrorMessage);
        Assert.Equal("first", vault.Pasteboard.ReadString());

        model.ErrorMessage = null;
        model.Copy(account);
        Assert.Equal(account.Id, model.SelectedID);
        Assert.Null(model.CopiedID);
        Assert.NotNull(model.ErrorMessage);
    });

    [Fact]
    public void OpenConfirmationsSelectsTheAccountOpensItsWindowAndBringsVaultForward() => AppTest.Run(() =>
    {
        var first = TestVault.Account("First");
        var second = TestVault.Account("Second");
        using var vault = new TestVault(new VaultDocument { Accounts = [first, second] });
        var windows = new RecordingWindows();
        vault.Model.Windows = windows;
        vault.Model.OpenConfirmations(second.Id, windows.OpenWindow);
        Assert.Equal(second.Id, vault.Model.SelectedID);
        Assert.Equal(new (string, Guid?)[] { (WindowID.Confirmations, second.Id) }, windows.Opened.ToArray());
        Assert.Equal(1, windows.Activations);
    });

    [Fact]
    public void ABrowserProfileIsRecognisedByItsPathNotByItsSpelling()
    {
        using var temp = new TempDirectory();
        var profiles = Path.Combine(temp.Path, "Browser", "Profiles");
        _ = Directory.CreateDirectory(Path.Combine(profiles, "one"));
        var prefix = profiles + Path.DirectorySeparatorChar;

        Assert.True(VaultModel.NamesProfileBelow("--user-data-dir=" + Path.Combine(profiles, "one"), prefix));
        Assert.True(VaultModel.NamesProfileBelow("--user-data-dir=" + Path.Combine(profiles, "one").ToUpperInvariant(), prefix));
        Assert.True(VaultModel.NamesProfileBelow("--user-data-dir=" + Path.Combine(profiles, "one").Replace('\\', '/'), prefix));
        Assert.True(VaultModel.NamesProfileBelow("--user-data-dir=" + Path.Combine(profiles, "one") + "\\", prefix));
        Assert.True(VaultModel.NamesProfileBelow("--user-data-dir=" + Path.Combine(profiles, "..", "Profiles", "one"), prefix));

        Assert.False(VaultModel.NamesProfileBelow("--user-data-dir=" + profiles, prefix)); // the folder itself is no profile
        Assert.False(VaultModel.NamesProfileBelow("--user-data-dir=" + profiles + "-other\\one", prefix));
        Assert.False(VaultModel.NamesProfileBelow("--user-data-dir=" + Path.Combine(temp.Path, "Elsewhere", "one"), prefix));
        Assert.False(VaultModel.NamesProfileBelow("--user-data-dir=one", prefix));
        Assert.False(VaultModel.NamesProfileBelow("--user-data-dir=", prefix));
        Assert.False(VaultModel.NamesProfileBelow("--profile-directory=" + Path.Combine(profiles, "one"), prefix));
        Assert.False(VaultModel.NamesProfileBelow(Path.Combine(profiles, "one"), prefix));

        // No process of this user has a profile in a folder that was made a moment ago.
        VaultModel.ThrowIfBrowserUsesProfiles(prefix);
    }

    [Fact]
    public void SavingAnAttachmentReplacesTheFileInOneStepAndLeavesNoTemporaryFile()
    {
        using var temp = new TempDirectory();
        var target = temp.File("picture.png");
        VaultModel.WriteFileAtomically([1, 2, 3], target);
        Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(target));
        VaultModel.WriteFileAtomically([4, 5], target); // "Replace" was confirmed in the save panel
        Assert.Equal(new byte[] { 4, 5 }, File.ReadAllBytes(target));
        Assert.Equal(new[] { target }, Directory.GetFileSystemEntries(temp.Path));

        // A folder that is gone: the error is reported and nothing is left behind.
        var missing = Path.Combine(temp.Path, "gone", "picture.png");
        _ = Assert.ThrowsAny<Exception>(() => VaultModel.WriteFileAtomically([1], missing));
        Assert.Equal(new[] { target }, Directory.GetFileSystemEntries(temp.Path));
    }

    [Fact]
    public void AttachmentDataIsNullForAMissingOrUnreadableAttachmentAndWhenLocked() => AppTest.Run(() =>
    {
        using var vault = new TestVault();
        var model = vault.Model;
        var attachment = new Attachment { Filename = "note.txt", Label = "note", ByteCount = 3 };
        Assert.Null(model.AttachmentData(attachment)); // never saved

        model.Store.SaveAttachment([7, 8, 9], attachment.Id, model.Key!);
        Assert.Equal(new byte[] { 7, 8, 9 }, model.AttachmentData(attachment));

        model.Lock();
        Assert.Null(model.AttachmentData(attachment));
    });
}

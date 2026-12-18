using System.IO;
using System.Windows;
using System.Windows.Controls;
using Vault.App.Design;
using Vault.App.Tests.Support;
using Vault.App.Views;
using Vault.Core;
using Xunit;
using static Vault.App.Tests.Views.AccountScreens;

namespace Vault.App.Tests.Views;

[Collection(WpfCollection.Name)]
public sealed class AccountEditorTests
{
    private const double Width = 560;
    private const double Height = 1040;

    private static AccountEditor Editor(TestVault vault) => new() { Account = vault.Model.Selected };

    [Fact]
    public void NewEmptyAccountOffersSetupAndEditableFields() => AppTest.Run(() =>
    {
        var account = new Account { DisplayName = "New account", Login = "" };
        using var vault = VaultShowing(account);
        ViewHarness.RunInLightAndDark(() => Editor(vault), vault.Model, host =>
        {
            Assert.True(host.Find<Border>("NoGuardCard").IsVisible);
            Assert.False(host.Find<StackPanel>("GuardSection").IsVisible);
            Assert.True(host.Find<TextBox>("PasswordField").IsVisible);
            Assert.False(host.Find<TextBlock>("PasswordDots").IsVisible);
            Assert.False(host.Find<Button>("CopyPasswordButton").IsEnabled);
            Assert.False(host.Find<Button>("ShowPasswordButton").IsVisible);
            Assert.False(host.Find<StackPanel>("RevocationRow").IsVisible);
            // SteamGuardSetupButton: no valid login yet.
            Assert.False(host.Find<Button>("SetupButton").IsEnabled);
            Assert.Contains("No Steam Guard on this account.", Texts(host.View));
            Assert.Equal("New account", host.Find<TextBox>("NameField").Text);
            _ = host.SavePng(Pictures, "editor-new-empty");
        }, width: Width, height: 720);
    });

    [Fact]
    public void FullAccountShowsGuardAndHidesSecrets() => AppTest.Run(() =>
    {
        var account = FullAccount() with { WebSession = Session() };
        using var vault = VaultShowing(account);
        ViewHarness.RunInLightAndDark(() => Editor(vault), vault.Model, host =>
        {
            Assert.True(host.Find<StackPanel>("GuardSection").IsVisible);
            Assert.False(host.Find<Border>("NoGuardCard").IsVisible);
            Assert.Equal("Copy code", host.Find<Button>("CopyCodeButton").Content);
            // Signed in: the session line replaces the sign-in button.
            Assert.False(host.Find<Button>("SignInButton").IsVisible);
            Assert.StartsWith("Signed in to Steam · valid until ", host.Find<TextBlock>("SessionLineText").Text, StringComparison.Ordinal);
            Assert.True(host.Find<TextBlock>("PasswordDots").IsVisible);
            Assert.False(host.Find<TextBox>("PasswordField").IsVisible);
            Assert.Equal("•••••••", host.Find<TextBox>("RevocationText").Text);
            Assert.Equal("76561198000000001", host.Find<TextBox>("SteamIDField").Text);
            // The secret detail shows dots, the plain one its value.
            Assert.Equal("main.trader@example.com", FieldNamed(host.View, "Email").Text);
            Assert.Throws<InvalidOperationException>(() => FieldNamed(host.View, "CD key"));
            Assert.Contains("purchase receipt.pdf", Descendants(host.View).OfType<TrimmedText>().Select(text => text.Text));
            Assert.Contains("48 KB", Texts(host.View));
            Assert.StartsWith("Last edited ", host.Find<TextBlock>("LastEditedText").Text, StringComparison.Ordinal);
            Assert.Equal(["Phone number", "Email", "Recovery email", "CD key", "Wallet code", "Trade URL", "Steam API key", "Profile URL", "Proxy", "Birthday", "Custom"],
                ((AccountEditor)host.View).AddDetailItems.Items.OfType<MenuItem>().Select(item => ((TextBlock)item.Header).Text));
            _ = host.SavePng(Pictures, "editor-full-guard");
        }, width: Width, height: Height);
    });

    [Fact]
    public void TypingTheNameAndNotesSavesThemAsTyped() => AppTest.Run(() =>
    {
        var account = FullAccount();
        using var vault = VaultShowing(account);
        ViewHarness.Run(() => Editor(vault), vault.Model, host =>
        {
            var name = host.Find<TextBox>("NameField");
            Append(name, "!");
            Assert.Equal("Main trading account!", Saved(vault, account.Id).DisplayName);
            Assert.Equal(name.Text.Length, name.CaretIndex);
            Append(name, "?");
            Assert.Equal("Main trading account!?", Saved(vault, account.Id).DisplayName);
            Assert.Equal("Main trading account!?", name.Text);

            host.Type("NotesField", "Line one\nLine two");
            Assert.Equal("Line one\nLine two", Saved(vault, account.Id).Notes);
            Append(host.Find<TextBox>("NotesField"), "x");
            Assert.Equal("Line one\nLine twox", Saved(vault, account.Id).Notes);
            host.AssertQuietRefresh();
        }, width: Width, height: Height);
    });

    [Fact]
    public void TypingLoginPasswordAndSteamIDSavesThem() => AppTest.Run(() =>
    {
        var account = FullAccount();
        using var vault = VaultShowing(account);
        ViewHarness.Run(() => Editor(vault), vault.Model, host =>
        {
            host.Type("LoginField", "renamed_login");
            Assert.Equal("renamed_login", Saved(vault, account.Id).Login);
            host.Click("ShowPasswordButton");
            host.Type("PasswordField", "new-password");
            Assert.Equal("new-password", Saved(vault, account.Id).Password);
            host.Type("SteamIDField", "");
            Assert.Null(Saved(vault, account.Id).SteamID);
            host.Type("SteamIDField", "76561198000000002");
            Assert.Equal("76561198000000002", Saved(vault, account.Id).SteamID);
        }, width: Width, height: Height);
    });

    [Fact]
    public void ConflictingLoginIsExplainedAndNotSaved() => AppTest.Run(() =>
    {
        var account = FullAccount();
        var other = TestVault.Account("Second account", "second_login");
        using var vault = VaultShowing(account, other);
        ViewHarness.RunInLightAndDark(() => Editor(vault), vault.Model, host =>
        {
            Assert.False(host.Find<TextBlock>("ConflictLine").IsVisible);
            host.Type("LoginField", "second_login");
            Assert.Equal("Login already belongs to Second account. Changes are not saved until the login is unique.",
                host.Find<TextBlock>("ConflictLine").Text);
            Assert.True(host.Find<TextBlock>("ConflictLine").IsVisible);
            Assert.Equal("main_trader", Saved(vault, account.Id).Login);
            // Another edit while the login conflicts is not saved either (the whole account waits).
            host.Type("NotesField", "Edited while the login conflicts");
            Assert.Equal(account.Notes, Saved(vault, account.Id).Notes);
            _ = host.SavePng(Pictures, "editor-login-conflict");
            host.Type("LoginField", "main_trader");
            Assert.False(host.Find<TextBlock>("ConflictLine").IsVisible);
            Assert.Equal("Edited while the login conflicts", Saved(vault, account.Id).Notes);
            host.Type("NotesField", account.Notes);
            Assert.Equal(account.Notes, Saved(vault, account.Id).Notes);
        }, width: Width, height: Height);
    });

    [Fact]
    public void ShowAndCopyThePasswordAndRevocationCode() => AppTest.Run(() =>
    {
        var account = FullAccount();
        using var vault = VaultShowing(account);
        ViewHarness.Run(() => Editor(vault), vault.Model, host =>
        {
            Assert.Equal("Show", host.Find<Button>("ShowPasswordButton").Content);
            host.Click("ShowPasswordButton");
            Assert.True(host.Find<TextBox>("PasswordField").IsVisible);
            Assert.Equal("hunter2-correct", host.Find<TextBox>("PasswordField").Text);
            Assert.Equal("Hide", host.Find<Button>("ShowPasswordButton").Content);
            host.Click("ShowPasswordButton");
            Assert.True(host.Find<TextBlock>("PasswordDots").IsVisible);

            host.Click("CopyPasswordButton");
            Assert.Equal("hunter2-correct", vault.Pasteboard.ReadString());

            host.Click("ShowRevocationButton");
            Assert.Equal("R12345", host.Find<TextBox>("RevocationText").Text);
            host.Click("ShowRevocationButton");
            Assert.Equal("•••••••", host.Find<TextBox>("RevocationText").Text);
            host.Click("CopyRevocationButton");
            Assert.Equal("R12345", vault.Pasteboard.ReadString());
        }, width: Width, height: Height);
    });

    [Fact]
    public void PasswordStaysATextBoxWhileTyping() => AppTest.Run(() =>
    {
        var account = new Account { DisplayName = "Fresh", Login = "fresh_login" };
        using var vault = VaultShowing(account);
        ViewHarness.Run(() => Editor(vault), vault.Model, host =>
        {
            var password = host.Find<TextBox>("PasswordField");
            Append(password, "a");
            Append(password, "b");
            Assert.True(password.IsVisible);
            Assert.True(password.IsKeyboardFocusWithin);
            Assert.Equal("ab", password.Text);
            Assert.Equal(2, password.CaretIndex);
            // Leaving the field hides the password, as Swift shows dots once it is not empty.
            _ = host.Find<TextBox>("NotesField").Focus();
            host.Drain();
            Assert.True(host.Find<TextBlock>("PasswordDots").IsVisible);
            Assert.False(password.IsVisible);
        }, width: Width, height: Height);
    });

    [Fact]
    public void AddDetailAddsAPresetAndItSavesAsTyped() => AppTest.Run(() =>
    {
        var account = FullAccount();
        using var vault = VaultShowing(account);
        ViewHarness.Run(() => Editor(vault), vault.Model, host =>
        {
            var item = ((AccountEditor)host.View).AddDetailItems.Items.OfType<MenuItem>().First(menuItem => ((TextBlock)menuItem.Header).Text == "Steam API key");
            item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            host.Drain();
            var added = Saved(vault, account.Id).Fields[^1];
            Assert.Equal("Steam API key", added.Label);
            Assert.Equal(FieldKind.Secret, added.Kind);
            Assert.Equal("", added.Value);

            var box = FieldNamed(host.View, "Steam API key");
            Append(box, "K");
            Append(box, "E");
            Append(box, "Y");
            Assert.Equal("KEY", Saved(vault, account.Id).Fields[^1].Value);
            Assert.True(box.IsVisible);
            Assert.Equal(3, box.CaretIndex);

            // Remove it again with its minus button.
            host.Click(ButtonTitled(host.View, "Remove Steam API key"));
            Assert.DoesNotContain(Saved(vault, account.Id).Fields, field => field.Label == "Steam API key");
        }, width: Width, height: Height);
    });

    [Fact]
    public void SecretDetailRevealsAndCopies() => AppTest.Run(() =>
    {
        var account = FullAccount();
        using var vault = VaultShowing(account);
        ViewHarness.Run(() => Editor(vault), vault.Model, host =>
        {
            host.Click(ButtonTitled(host.View, "Show CD key"));
            var box = FieldNamed(host.View, "CD key");
            Assert.Equal("ABCDE-FGHIJ-KLMNO", box.Text);
            TypeInto(box, "ZZZZZ-FGHIJ-KLMNO");
            Assert.Equal("ZZZZZ-FGHIJ-KLMNO", Saved(vault, account.Id).Fields[1].Value);
            host.Click(ButtonTitled(host.View, "Copy CD key"));
            Assert.Equal("ZZZZZ-FGHIJ-KLMNO", vault.Pasteboard.ReadString());
            host.Click(ButtonTitled(host.View, "Hide CD key"));
            Assert.Throws<InvalidOperationException>(() => FieldNamed(host.View, "CD key"));
            host.Click(ButtonTitled(host.View, "Copy Email"));
            Assert.Equal("main.trader@example.com", vault.Pasteboard.ReadString());
        }, width: Width, height: Height);
    });

    [Fact]
    public void LongNameAndNotesWrapWithoutClipping() => AppTest.Run(() =>
    {
        var account = FullAccount("A very long account display name that keeps going well past the width of the column") with
        {
            Notes = string.Join("\n", Enumerable.Range(1, 6).Select(line =>
                $"Note line {line}: the seller asked to keep the original email for thirty days before any change of the password.")),
            Fields =
            [
                new Field { Label = "A remarkably long custom label", Value = "a value that is also long enough to reach the buttons of the row" },
            ],
            Attachments = [new Attachment { Filename = "a very long attachment file name that must be truncated in the middle of it.pdf", Label = "", ByteCount = 7_340_032 }],
        };
        using var vault = VaultShowing(account);
        ViewHarness.RunInLightAndDark(() => Editor(vault), vault.Model, host =>
        {
            Assert.Contains("7.3 MB", Texts(host.View));
            _ = host.SavePng(Pictures, "editor-long-text");
        }, width: Width, height: 1180);
    });

    [Fact]
    public void SigningInShowsTheBusyButton() => AppTest.Run(() =>
    {
        var account = FullAccount();
        using var vault = VaultShowing(account);
        vault.Model.SigningIn = vault.Model.SigningIn.Insert(account.Id);
        ViewHarness.RunInLightAndDark(() => Editor(vault), vault.Model, host =>
        {
            var signIn = host.Find<Button>("SignInButton");
            Assert.True(signIn.IsVisible);
            Assert.False(signIn.IsEnabled);
            Assert.Equal("Signing in…", AutomationName(signIn));
            _ = host.SavePng(Pictures, "editor-signing-in");
        }, width: Width, height: 560);
    });

    [Fact]
    public void ConfirmationErrorAndMissingPasswordHint() => AppTest.Run(() =>
    {
        var account = FullAccount();
        var noPassword = TestVault.Account("No password", "no_password", guard: true);
        using var vault = VaultShowing(account, noPassword);
        vault.Model.ConfirmationErrors = vault.Model.ConfirmationErrors.SetItem(account.Id, "Steam did not answer. Try again in a minute.");
        ViewHarness.RunInLightAndDark(() => Editor(vault), vault.Model, host =>
        {
            Assert.Equal("Steam did not answer. Try again in a minute.", host.Find<TextBlock>("ConfirmationErrorText").Text);
            Assert.True(host.Find<TextBlock>("ConfirmationErrorText").IsVisible);
            Assert.False(host.Find<TextBlock>("PasswordHintText").IsVisible);
            Assert.True(host.Find<Button>("SignInButton").IsEnabled);
            _ = host.SavePng(Pictures, "editor-confirmation-error");
        }, width: Width, height: 560);
        vault.Model.SelectedID = noPassword.Id;
        ViewHarness.Run(() => Editor(vault), vault.Model, host =>
        {
            Assert.True(host.Find<TextBlock>("PasswordHintText").IsVisible);
            Assert.False(host.Find<Button>("SignInButton").IsEnabled);
        }, width: Width, height: 560);
    });

    [Fact]
    public void CopyCodeCopiesAndSaysCopied() => AppTest.Run(() =>
    {
        var account = FullAccount();
        using var vault = VaultShowing(account);
        ViewHarness.Run(() => Editor(vault), vault.Model, host =>
        {
            var code = vault.Model.GuardClock.Code(account);
            Assert.NotNull(code);
            Assert.Equal(code, host.Find<TrimmedText>("CodeText").Text);
            host.Click("CopyCodeButton");
            Assert.Equal(account.Id, vault.Model.CopiedID);
            Assert.Equal("Copied", host.Find<Button>("CopyCodeButton").Content);
            Assert.Equal("Copied", host.Find<TextBlock>("TitleText").Text);
            Assert.Equal(code, vault.Pasteboard.ReadString());
            host.AssertQuietRefresh(vault.Model.GuardClock);
        }, width: Width, height: Height);
    });

    [Fact]
    public void DeleteAsksFirstAndCancelKeepsTheAccount() => AppTest.Run(() =>
    {
        var account = FullAccount();
        using var vault = VaultShowing(account);
        ViewHarness.Run(() => Editor(vault), vault.Model, host =>
        {
            host.Click("DeleteButton");
            var alert = OpenSheet(host.Window);
            Assert.Contains("Delete Main trading account?", Texts((DependencyObject)alert.Content));
            Assert.Contains("The account moves to Deleted and can be restored any time.", Texts((DependencyObject)alert.Content));
            _ = host.SavePng(Pictures, "editor-delete-alert", WholeSheet(alert));
            PressAlert(host, "Cancel");
            Assert.Single(vault.Model.Accounts);
        }, width: Width, height: Height);
    });

    [Fact]
    public void DeleteMovesTheAccountToDeleted() => AppTest.Run(() =>
    {
        var account = FullAccount();
        using var vault = VaultShowing(account);
        ViewHarness.Run(() => Editor(vault), vault.Model, host =>
        {
            host.Click("DeleteButton");
            PressAlert(host, "Delete");
            Assert.Empty(vault.Model.Accounts);
            Assert.Contains(vault.Model.DeletedEntries, entry => entry.AccountID == account.Id);
        }, width: Width, height: Height);
    });

    [Fact]
    public void LockingClosesTheDeleteQuestion() => AppTest.Run(() =>
    {
        var account = FullAccount();
        using var vault = VaultShowing(account);
        ViewHarness.Run(() => Editor(vault), vault.Model, host =>
        {
            host.Click("DeleteButton");
            _ = OpenSheet(host.Window);
            vault.Model.Lock();
            WaitFor(() => SheetHost.Current(host.Window) is null, "the alert to close on lock");
        }, width: Width, height: Height);
    });

    [Fact]
    public void ArchiveArchivesTheAccount() => AppTest.Run(() =>
    {
        var account = FullAccount();
        using var vault = VaultShowing(account);
        ViewHarness.Run(() => Editor(vault), vault.Model, host =>
        {
            Assert.Equal("Out of use or banned. Archived accounts are read-only until restored.", Ui.GetHelp(host.Find<Button>("ArchiveButton")));
            host.Click("ArchiveButton");
            Assert.True(Saved(vault, account.Id).Archived);
        }, width: Width, height: Height);
    });

    [Fact]
    public void PastedAndDroppedFilesBecomeAttachments() => AppTest.Run(() =>
    {
        var account = FullAccount();
        using var vault = VaultShowing(account);
        using var folder = new TempDirectory();
        var dropped = folder.File("dropped notes.txt");
        File.WriteAllText(dropped, "dropped");
        AccountEditor? editor = null;
        ViewHarness.RunInLightAndDark(() => editor = Editor(vault), vault.Model, host =>
        {
            var before = Saved(vault, account.Id).Attachments.Count;
            var pasteboard = new Vault.App.Platform.MemoryPasteboard();
            pasteboard.SetData(Png(), Vault.App.Platform.PasteboardImageFormat.Png);
            Assert.True(editor!.PasteAttach(pasteboard));
            host.Drain();
            Assert.Equal(before + 1, Saved(vault, account.Id).Attachments.Count);
            Assert.Contains(Descendants(host.View).OfType<ZoomablePicture>(), picture => picture.IsVisible && picture.Source is not null);

            var data = new DataObject(DataFormats.FileDrop, new[] { dropped });
            Assert.True(editor.AttachDropped(data));
            host.Drain();
            Assert.Contains(Saved(vault, account.Id).Attachments, att => att.Filename == "dropped notes.txt");
            _ = host.SavePng(Pictures, "editor-attachments");

            // Remove both again, so the dark run starts from the same account.
            foreach (var att in Saved(vault, account.Id).Attachments.Skip(before).ToList())
            {
                var row = Descendants(host.View).OfType<Button>().Where(button => button.IsVisible &&
                    System.Windows.Automation.AutomationProperties.GetName(button) == "Remove attachment").Last();
                host.Click(row);
            }
            Assert.Equal(before, Saved(vault, account.Id).Attachments.Count);
        }, width: Width, height: 1240);
    });

    [Fact]
    public void ByteCountsReadAsInFinder()
    {
        Assert.Equal("Zero KB", AccountEditor.ByteCountText(0));
        Assert.Equal("1 byte", AccountEditor.ByteCountText(1));
        Assert.Equal("999 bytes", AccountEditor.ByteCountText(999));
        Assert.Equal("1 KB", AccountEditor.ByteCountText(1_000));
        Assert.Equal("48 KB", AccountEditor.ByteCountText(48_213));
        Assert.Equal("1 MB", AccountEditor.ByteCountText(999_999));
        Assert.Equal("7.3 MB", AccountEditor.ByteCountText(7_340_032));
        Assert.Equal("1.23 GB", AccountEditor.ByteCountText(1_234_567_890));
    }

    [Fact]
    public void ImageAndIconFollowTheExtension()
    {
        Assert.True(AccountEditor.IsImage("shot.PNG"));
        Assert.True(AccountEditor.IsImage("photo.heic"));
        Assert.False(AccountEditor.IsImage("notes.txt"));
        Assert.Equal("photo", AccountEditor.SymbolFor("a.jpeg"));
        Assert.Equal("doc.richtext", AccountEditor.SymbolFor("Receipt.PDF"));
        Assert.Equal("doc", AccountEditor.SymbolFor("data.maFile"));
    }

    private static string AutomationName(FrameworkElement element) => System.Windows.Automation.AutomationProperties.GetName(element);
}

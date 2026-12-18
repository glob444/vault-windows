using System.Windows;
using System.Windows.Controls;
using Vault.App.Design;
using Vault.App.Tests.Support;
using Vault.App.Views;
using Vault.Core;
using Xunit;
using static Vault.App.Tests.Views.AccountScreens;
using Step = Vault.App.SteamGuardSetupService.Step;

namespace Vault.App.Tests.Views;

// Nothing here presses a button that reaches Steam or the browser (Add SDA, Open / reconnect signup, the page
// links): tests never contact the internet. Those buttons are checked for their state only.
[Collection(WpfCollection.Name)]
public sealed class SteamAccountCardsTests
{
    private const double Width = 520;

    private static Account Captured(bool archived = false, string? steamID = "76561198000000001") => FullAccount() with
    {
        SteamID = steamID,
        Archived = archived,
        Fields =
        [
            new Field { Label = "Trade URL", Value = "https://steamcommunity.com/tradeoffer/new/?partner=39734273&token=AbCdEf12" },
            new Field { Label = "Steam API key", Value = "0123456789ABCDEF0123456789ABCDEF", Kind = FieldKind.Secret },
            new Field { Label = "Email", Value = "not a Steam detail" },
        ],
        SteamDetailsSummary = "Saved Trade URL",
        SteamDetailsLastSavedAt = new DateTimeOffset(2026, 12, 1, 9, 30, 0, TimeSpan.Zero),
    };

    // MARK: SteamDetailsCard

    [Fact]
    public void DetailsCardListsSavedSteamDetails() => AppTest.Run(() =>
    {
        var account = Captured();
        using var vault = VaultShowing(account);
        vault.Model.BrowserCaptureNotices = vault.Model.BrowserCaptureNotices.SetItem(account.Id, new BrowserCaptureNotice("Saved Trade URL from the browser", Successful: true));
        ViewHarness.RunInLightAndDark(() => new SteamDetailsCard { AccountID = account.Id }, vault.Model, host =>
        {
            Assert.False(host.Find<TextBlock>("MatchWarning").IsVisible);
            Assert.False(host.Find<TextBlock>("NoSavedDetailsText").IsVisible);
            Assert.Equal("Saved Trade URL from the browser", host.Find<TextBlock>("NoticeText").Text);
            Assert.Equal($"Saved Trade URL · {AccountDateText.AbbreviatedShortTime(account.SteamDetailsLastSavedAt!.Value)}", host.Find<TextBlock>("SavedSummaryText").Text);
            var values = Descendants(host.Find<ItemsControl>("SavedFieldList")).OfType<TextBox>().Select(box => box.Text).ToList();
            Assert.Equal(["https://steamcommunity.com/tradeoffer/new/?partner=39734273&token=AbCdEf12", "••••••••"], values);
            Assert.Equal("Buy 1 backpack expander", ((SteamDetailsCard)host.View).ExpanderTitle);
            _ = host.SavePng(Pictures, "steam-details-card");
        }, width: Width);
    });

    [Fact]
    public void DetailsCardRevealsCopiesAndSetsOptions() => AppTest.Run(() =>
    {
        var account = Captured();
        using var vault = VaultShowing(account);
        ViewHarness.Run(() => new SteamDetailsCard { AccountID = account.Id }, vault.Model, host =>
        {
            host.Click(ButtonTitled(host.View, "Show Steam API key"));
            Assert.Contains("0123456789ABCDEF0123456789ABCDEF", Descendants(host.View).OfType<TextBox>().Select(box => box.Text));
            host.Click(ButtonTitled(host.View, "Copy Steam API key"));
            Assert.Equal("0123456789ABCDEF0123456789ABCDEF", vault.Pasteboard.ReadString());
            host.Click(ButtonTitled(host.View, "Hide Steam API key"));
            Assert.DoesNotContain("0123456789ABCDEF0123456789ABCDEF", Descendants(host.View).OfType<TextBox>().Select(box => box.Text));

            var toggle = host.Find<CheckBox>("UpdateExistingToggle");
            Assert.Equal("Fills missing details and keeps values you already saved.", Ui.GetHelp(toggle));
            host.Click(toggle);
            Assert.True(Saved(vault, account.Id).SteamDetailsOptions?.UpdateExisting);
            Assert.Equal("Updates saved details when the page shows a new value.", Ui.GetHelp(toggle));

            var card = (SteamDetailsCard)host.View;
            card.ExpanderQuantityValue = 3;
            host.Drain();
            Assert.Equal("Buy 3 backpack expanders", card.ExpanderTitle);
            Assert.Equal("× 3", card.ExpanderQuantityText);
            card.ExpanderQuantityValue = 40;
            Assert.Equal(10, card.ExpanderQuantity);
            host.AssertQuietRefresh();
        }, width: Width);
    });

    [Fact]
    public void DetailsCardWarnsWithoutAValidSteamIDAndDisablesLinksWhenArchived() => AppTest.Run(() =>
    {
        var account = Captured(archived: true, steamID: null) with { Fields = [], SteamDetailsSummary = null };
        using var vault = VaultShowing(account);
        ViewHarness.RunInLightAndDark(() => new SteamDetailsCard { AccountID = account.Id }, vault.Model, host =>
        {
            Assert.True(host.Find<TextBlock>("MatchWarning").IsVisible);
            Assert.True(host.Find<TextBlock>("NoSavedDetailsText").IsVisible);
            Assert.False(host.Find<FrameworkElement>("ApiKeyLink").IsEnabled);
            Assert.False(host.Find<TextBlock>("SavedSummaryText").IsVisible);
            _ = host.SavePng(Pictures, "steam-details-card-unmatched");
        }, width: Width);
    });

    [Fact]
    public void DetailsCardHidesRevealedSecretsOnLock() => AppTest.Run(() =>
    {
        var account = Captured();
        using var vault = VaultShowing(account);
        ViewHarness.Run(() => new SteamDetailsCard { AccountID = account.Id }, vault.Model, host =>
        {
            host.Click(ButtonTitled(host.View, "Show Steam API key"));
            var card = (SteamDetailsCard)host.View;
            Assert.Contains(card.SavedFields, row => row.Value.Revealed);
            vault.Model.Lock();
            host.Drain();
            Assert.DoesNotContain(card.SavedFields, row => row.Value.Revealed);
        }, width: Width);
    });

    // MARK: SteamRegistrationCard

    private static Account Signup(bool pending = true, bool verified = false) => new()
    {
        DisplayName = "New Steam account",
        Login = "",
        SteamRegistration = new SteamRegistration
        {
            Login = "fresh_signup",
            Password = "signup-pass-1",
            Email = "signup@example.com",
            Country = "TR",
            ParentalEmail = pending ? "" : "parent@example.com",
            Submitted = true,
            SavedAt = new DateTimeOffset(2026, 12, 17, 15, 4, 5, TimeSpan.Zero),
            FinishedAt = pending ? null : DateTimeOffset.UtcNow,
            Verified = verified,
        },
    };

    /// <summary>Tall enough for the whole pending card (the harness window is 400 high by default).</summary>
    private const int CardHeight = 520;

    [Fact]
    public void RegistrationCardShowsTheCapturedSignup() => AppTest.Run(() =>
    {
        var account = Signup();
        using var vault = VaultShowing(account);
        vault.Model.BrowserCaptureNotices = vault.Model.BrowserCaptureNotices.SetItem(account.Id,
            new BrowserCaptureNotice("Chrome closed before the signup finished.", Successful: false));
        ViewHarness.RunInLightAndDark(() => new SteamRegistrationCard { AccountID = account.Id }, vault.Model, host =>
        {
            Assert.Contains("Create Steam account", Texts(host.View));
            Assert.Equal("signup@example.com", host.Find<TextBox>("EmailValue").Text);
            Assert.Equal("TR", host.Find<TextBox>("CountryValue").Text);
            Assert.False(host.Find<FrameworkElement>("ParentalEmailRow").IsVisible);
            Assert.Equal("fresh_signup", host.Find<TextBox>("LoginValue").Text);
            Assert.Equal("••••••••", host.Find<TextBox>("PasswordValue").Text);
            Assert.Equal("Saved in encrypted Vault · " + AccountDateText.StandardTime(account.SteamRegistration!.SavedAt!.Value), host.Find<TextBlock>("SavedAtText").Text);
            Assert.True(host.Find<TextBlock>("SubmittedText").IsVisible);
            Assert.Equal("Chrome closed before the signup finished.", host.Find<TextBlock>("FailureText").Text);
            Assert.True(host.Find<Button>("KeepButton").IsEnabled);
            Assert.False(host.Find<TextBlock>("FinishedText").IsVisible);
            _ = host.SavePng(Pictures, "registration-pending");
        }, width: Width, height: CardHeight);
    });

    [Fact]
    public void RegistrationCardShowsAndCopiesThePassword() => AppTest.Run(() =>
    {
        var account = Signup();
        using var vault = VaultShowing(account);
        ViewHarness.Run(() => new SteamRegistrationCard { AccountID = account.Id }, vault.Model, host =>
        {
            host.Click("ShowDraftPasswordButton");
            Assert.Equal("signup-pass-1", host.Find<TextBox>("PasswordValue").Text);
            Assert.Equal("Hide", host.Find<Button>("ShowDraftPasswordButton").Content);
            host.Click("CopyDraftPasswordButton");
            Assert.Equal("signup-pass-1", vault.Pasteboard.ReadString());
            host.Click(ButtonTitled(host.View, "Copy email"));
            Assert.Equal("signup@example.com", vault.Pasteboard.ReadString());
            vault.Model.Lock();
            host.Drain();
            Assert.False(((SteamRegistrationCard)host.View).ShowPassword);
        }, width: Width);
    });

    [Fact]
    public void RegistrationCardWaitsForEntriesAndKeepReportsAConflict() => AppTest.Run(() =>
    {
        var account = new Account
        {
            DisplayName = "New Steam account",
            Login = "",
            SteamRegistration = new SteamRegistration { Login = "taken_login", Password = "pw" },
        };
        var other = TestVault.Account("Existing", "taken_login");
        using var vault = VaultShowing(account, other);
        ViewHarness.Run(() => new SteamRegistrationCard { AccountID = account.Id }, vault.Model, host =>
        {
            Assert.Equal("Waiting for entry", host.Find<TextBox>("EmailValue").Text);
            Assert.False(host.Find<TextBlock>("SavedAtText").IsVisible);
            host.Click("KeepButton");
            Assert.Equal("This login already exists in Vault. The signup draft was kept; existing accounts were not changed.", vault.Model.ErrorMessage);
            Assert.True(Saved(vault, account.Id).SteamRegistration!.Pending);
        }, width: Width);
        var empty = new Account { DisplayName = "Blank", Login = "", SteamRegistration = new SteamRegistration() };
        using var blank = VaultShowing(empty);
        ViewHarness.RunInLightAndDark(() => new SteamRegistrationCard { AccountID = empty.Id }, blank.Model, host =>
        {
            Assert.Equal("Waiting for entry", host.Find<TextBox>("PasswordValue").Text);
            Assert.False(host.Find<Button>("KeepButton").IsEnabled);
            Assert.False(host.Find<Button>("CopyDraftPasswordButton").IsEnabled);
            _ = host.SavePng(Pictures, "registration-waiting");
        }, width: Width, height: CardHeight);
    });

    [Fact]
    public void RegistrationCardFinishedStates() => AppTest.Run(() =>
    {
        var verified = Signup(pending: false, verified: true);
        var unverified = Signup(pending: false);
        using var vault = VaultShowing(verified, unverified);
        ViewHarness.RunInLightAndDark(() => new SteamRegistrationCard { AccountID = verified.Id }, vault.Model, host =>
        {
            Assert.Contains("Steam signup saved", Texts(host.View));
            Assert.Equal("Steam signed in with the matching account. Login, password, email, country and SteamID64 are saved below.",
                host.Find<TextBlock>("FinishedText").Text);
            Assert.False(host.Find<StackPanel>("PendingPanel").IsVisible);
            _ = host.SavePng(Pictures, "registration-verified");
        }, width: Width);
        ViewHarness.Run(() => new SteamRegistrationCard { AccountID = unverified.Id }, vault.Model, host =>
            Assert.Equal("Captured details are saved below. Steam signup has not been verified.", host.Find<TextBlock>("FinishedText").Text), width: Width);
    });

    [Fact]
    public void RegistrationCardIsEmptyWithoutADraft() => AppTest.Run(() =>
    {
        var account = TestVault.Account("No signup");
        using var vault = VaultShowing(account);
        ViewHarness.Run(() => new SteamRegistrationCard { AccountID = account.Id }, vault.Model, host =>
            Assert.False(host.Find<Border>("Card").IsVisible), width: Width);
    });

    // MARK: Buttons

    [Fact]
    public void GuardSetupButtonFollowsTheAccount() => AppTest.Run(() =>
    {
        var ready = new Account { DisplayName = "Ready", Login = "ready_login", Password = "pw" };
        var resume = ready with { Id = Guid.NewGuid(), Login = "resume_login", SteamGuardSetup = new SteamGuardSetupRecord() };
        var archived = ready with { Id = Guid.NewGuid(), Login = "archived_login", Archived = true };
        var guarded = ready with { Id = Guid.NewGuid(), Login = "guarded_login", GuardSecrets = TestVault.GuardSecrets() };
        var noPassword = ready with { Id = Guid.NewGuid(), Login = "nopass_login", Password = "" };
        using var vault = VaultShowing(ready, resume, archived, guarded, noPassword);
        void Check(Account account, bool enabled, string title) => ViewHarness.Run(() => new SteamGuardSetupButton { Account = account }, vault.Model, host =>
        {
            Assert.Equal(enabled, host.Find<Button>("SetupButton").IsEnabled);
            Assert.Equal(title, host.Find<Button>("SetupButton").Content);
        });
        Check(ready, true, "Add SDA / Steam Guard");
        Check(resume, true, "Resume SDA setup");
        Check(archived, false, "Add SDA / Steam Guard");
        Check(guarded, false, "Add SDA / Steam Guard");
        Check(noPassword, false, "Add SDA / Steam Guard");
        vault.Model.GuardSetupPresentation = new SteamGuardSetupPresentation(ready.Id);
        Check(ready, false, "Add SDA / Steam Guard");
        vault.Model.GuardSetupPresentation = null;
        ViewHarness.RunInLightAndDark(() => new SteamGuardSetupButton { Account = ready }, vault.Model, host =>
            _ = host.SavePng(Pictures, "guard-setup-button"));
    });

    [Fact]
    public void CreateSteamAccountButtonNeedsAnUnlockedVault() => AppTest.Run(() =>
    {
        using var vault = new TestVault();
        ViewHarness.RunInLightAndDark(() => new CreateSteamAccountButton(), vault.Model, host =>
        {
            Assert.True(host.Find<Button>("CreateButton").IsEnabled);
            _ = host.SavePng(Pictures, "create-steam-account-button");
        });
        using var locked = new TestVault(locked: true);
        ViewHarness.Run(() => new CreateSteamAccountButton(), locked.Model, host => Assert.False(host.Find<Button>("CreateButton").IsEnabled));
    });

    // MARK: SteamGuardSetupView

    private static SteamGuardSetupView SetupView(TestVault vault, Guid accountID, Step step, string recovery = "")
    {
        var service = vault.Model.GuardSetup;
        service.AccountName = "fresh_signup";
        service.Country = "TR";
        service.RecoveryCode = recovery;
        service.CurrentStep = step;
        service.Message = step switch
        {
            Step.Working => "Signing in to Steam…",
            Step.LoginCode => "Enter the code Steam sent to your email.",
            Step.Phone => "Steam needs a phone number on the account before it adds an authenticator.",
            Step.PhoneEmail => "Steam sent a confirmation link to your email. Open it, then continue.",
            Step.PhoneCode => "Enter the code Steam sent by SMS.",
            Step.Activation => "Save the revocation code, then enter the activation code Steam sent.",
            Step.Done => "Steam Guard is active on this account.",
            _ => "Steam refused the request. Nothing was changed.",
        };
        return new SteamGuardSetupView(service, accountID);
    }

    [Theory]
    [InlineData(Step.Working, "guard-setup-working")]
    [InlineData(Step.LoginCode, "guard-setup-login-code")]
    [InlineData(Step.Phone, "guard-setup-phone")]
    [InlineData(Step.PhoneEmail, "guard-setup-phone-email")]
    [InlineData(Step.Activation, "guard-setup-activation")]
    [InlineData(Step.Failed, "guard-setup-failed")]
    [InlineData(Step.Done, "guard-setup-done")]
    public void SetupSheetShowsEachStep(Step step, string picture) => AppTest.Run(() =>
    {
        var account = new Account { DisplayName = "Fresh", Login = "fresh_signup", Password = "pw" };
        using var vault = VaultShowing(account);
        var recovery = step is Step.Activation or Step.Done ? "R98765" : "";
        ViewHarness.RunInLightAndDark(() => SetupView(vault, account.Id, step, recovery), vault.Model, host =>
        {
            Assert.Equal(step == Step.Working, host.Find<FrameworkElement>("WorkingSpinner").IsVisible);
            Assert.Equal(step is Step.LoginCode or Step.PhoneCode, host.Find<StackPanel>("CodeStep").IsVisible);
            Assert.Equal(step == Step.Activation, host.Find<StackPanel>("ActivationStep").IsVisible);
            Assert.Equal(step == Step.Phone, host.Find<StackPanel>("PhoneStep").IsVisible);
            Assert.Equal(step == Step.PhoneEmail, host.Find<Button>("EmailConfirmedButton").IsVisible);
            Assert.Equal(step == Step.Failed, host.Find<StackPanel>("FailedStep").IsVisible);
            Assert.Equal(step == Step.Done, host.Find<StackPanel>("DoneLabel").IsVisible);
            Assert.Equal(recovery.Length != 0, host.Find<Border>("RecoveryPanel").IsVisible);
            Assert.Equal(step == Step.Done ? "Done" : "Close", host.Find<Button>("CloseButton").Content);
            Assert.True(host.Find<Button>("CloseButton").IsCancel);
            Assert.Equal("fresh_signup", host.Find<TextBlock>("AccountNameText").Text);
            _ = host.SavePng(Pictures, picture);
        });
    });

    [Fact]
    public void SetupSheetCodeFieldSubmitsAndClears() => AppTest.Run(() =>
    {
        var account = new Account { DisplayName = "Fresh", Login = "fresh_signup", Password = "pw" };
        using var vault = VaultShowing(account);
        ViewHarness.Run(() => SetupView(vault, account.Id, Step.LoginCode), vault.Model, host =>
        {
            Assert.False(host.Find<Button>("ContinueButton").IsEnabled);
            Assert.True(host.Find<Button>("ContinueButton").IsDefault);
            host.Type("CodeField", "  ");
            Assert.False(host.Find<Button>("ContinueButton").IsEnabled);
            host.Type("CodeField", "AB12C");
            Assert.True(host.Find<Button>("ContinueButton").IsEnabled);
            host.Click("ContinueButton");
            Assert.Equal("", host.Find<TextBox>("CodeField").Text);
        });
    });

    [Fact]
    public void SetupSheetPhoneNeedsNumberAndTwoLetterCountry() => AppTest.Run(() =>
    {
        var account = new Account { DisplayName = "Fresh", Login = "fresh_signup", Password = "pw" };
        using var vault = VaultShowing(account);
        ViewHarness.Run(() => SetupView(vault, account.Id, Step.Phone), vault.Model, host =>
        {
            // .onAppear { country = service.country }
            Assert.Equal("TR", host.Find<TextBox>("CountryField").Text);
            Assert.False(host.Find<Button>("AddPhoneButton").IsEnabled);
            host.Type("PhoneField", "+905551234567");
            Assert.True(host.Find<Button>("AddPhoneButton").IsEnabled);
            host.Type("CountryField", "TUR");
            Assert.False(host.Find<Button>("AddPhoneButton").IsEnabled);
            host.Type("CountryField", "US");
            Assert.True(host.Find<Button>("AddPhoneButton").IsEnabled);
        });
    });

    [Fact]
    public void SetupSheetRecoveryCodeHidesCopiesAndActivationWaitsForTheSavedCopy() => AppTest.Run(() =>
    {
        var account = new Account { DisplayName = "Fresh", Login = "fresh_signup", Password = "pw" };
        using var vault = VaultShowing(account);
        ViewHarness.Run(() => SetupView(vault, account.Id, Step.Activation, "R98765"), vault.Model, host =>
        {
            Assert.Equal("R98765", host.Find<TextBox>("RecoveryCodeText").Text);
            host.Click("RevealRecoveryButton");
            Assert.Equal("••••••••", host.Find<TextBox>("RecoveryCodeText").Text);
            host.Click("CopyRecoveryButton");
            Assert.Equal("R98765", vault.Pasteboard.ReadString());
            host.Type("RecoveryConfirmationField", "r98765");
            host.Type("ActivationCodeField", "12345");
            // The code was not saved and read back by the service, so Activate stays off.
            Assert.False(host.Find<Button>("ActivateButton").IsEnabled);
            Assert.Equal("Save maFile backup…", host.Find<Button>("SaveBackupButton").Content);
            // A new step clears the typed codes.
            vault.Model.GuardSetup.CurrentStep = Step.PhoneCode;
            host.Drain();
            Assert.Equal("", host.Find<TextBox>("CodeField").Text);
            Assert.Equal("", ((SteamGuardSetupView)host.View).RecoveryConfirmation);
        });
    });

    [Fact]
    public void SetupSheetCloseEndsTheSetup() => AppTest.Run(() =>
    {
        var account = new Account { DisplayName = "Fresh", Login = "fresh_signup", Password = "pw" };
        using var vault = VaultShowing(account);
        vault.Model.GuardSetupPresentation = new SteamGuardSetupPresentation(account.Id);
        ViewHarness.Run(() => SetupView(vault, account.Id, Step.Failed, "R98765"), vault.Model, host =>
        {
            host.Click("CloseButton");
            Assert.Null(vault.Model.GuardSetupPresentation);
            Assert.Equal("", vault.Model.GuardSetup.RecoveryCode);
        });
    });
}

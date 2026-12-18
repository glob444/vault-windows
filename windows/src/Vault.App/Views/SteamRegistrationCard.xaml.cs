using System.Windows;
using Vault.Core;

namespace Vault.App.Views;

// Port of `struct SteamRegistrationCard: View` in Sources/VaultApp/SteamRegistrationCard.swift.

/// <summary>The card of a Steam signup draft.</summary>
public partial class SteamRegistrationCard : VaultView
{
    public static readonly DependencyProperty AccountIDProperty = Parameter<SteamRegistrationCard, Guid>(nameof(AccountID), default(Guid));

    private const string WaitingForEntry = "Waiting for entry";

    private bool showPassword;

    public SteamRegistrationCard()
    {
        InitializeComponent();
        // .onChange(of: model.unlocked) { _, unlocked in if !unlocked { showPassword = false } }
        OnChange(() => Model.Unlocked, (_, unlocked) =>
        {
            if (!unlocked) ShowPassword = false;
        });
    }

    public Guid AccountID
    {
        get => (Guid)GetValue(AccountIDProperty);
        set => SetValue(AccountIDProperty, value);
    }

    /// <summary>Swift's <c>@State private var showPassword = false</c>.</summary>
    public bool ShowPassword
    {
        get => showPassword;
        set => SetState(ref showPassword, value);
    }

    public Account? Account => Model.Accounts.FirstOrDefault(account => account.Id == AccountID);

    public SteamRegistration? Draft => Account?.SteamRegistration;

    public bool HasDraft => Draft is not null;

    public bool Pending => Draft?.Pending == true;

    public string TitleText => Pending ? "Create Steam account" : "Steam signup saved";

    public string TitleSymbol => Pending ? "person.badge.plus" : "checkmark.circle.fill";

    public bool HasEmail => Draft?.Email.Length > 0;

    public string EmailShown => Shown(Draft?.Email);

    public bool HasCountry => Draft?.Country.Length > 0;

    public string CountryShown => Shown(Draft?.Country);

    public bool HasParentalEmail => Draft?.ParentalEmail.Length > 0;

    public bool HasLogin => Draft?.Login.Length > 0;

    public string LoginShown => Shown(Draft?.Login);

    public bool HasPassword => Draft?.Password.Length > 0;

    /// <summary>The password stays dots until shown; an empty draft password says where the password comes from.</summary>
    public string PasswordShown => Draft is not { } draft ? ""
        : draft.Password.Length == 0 ? (Account?.Password.Length == 0 ? WaitingForEntry : "Using Account information password")
        : ShowPassword ? draft.Password : "••••••••";

    public string ShowPasswordTitle => ShowPassword ? "Hide" : "Show";

    public string ShowPasswordLabel => ShowPassword ? "Hide password" : "Show password";

    /// <summary>Swift: <c>"Saved in encrypted Vault · \(date.formatted(date: .omitted, time: .standard))"</c>.</summary>
    public string? SavedAtLine => Draft?.SavedAt is { } date ? "Saved in encrypted Vault · " + AccountDateText.StandardTime(date) : null;

    /// <summary>A capture notice that did not succeed.</summary>
    public string? FailureNotice => Model.BrowserCaptureNotices.Get(AccountID) is { Successful: false } notice ? notice.Message : null;

    /// <summary>Swift: <c>.disabled(account.signupCredentials.login.isEmpty || account.signupCredentials.password.isEmpty)</c>.</summary>
    public bool CanKeep => Account?.SignupCredentials is { } credentials && credentials.Login.Length != 0 && credentials.Password.Length != 0;

    public string FinishedLine => Draft?.Verified == true
        ? "Steam signed in with the matching account. Login, password, email, country and SteamID64 are saved below."
        : "Captured details are saved below. Steam signup has not been verified.";

    private static string Shown(string? value) => string.IsNullOrEmpty(value) ? WaitingForEntry : value;

    private void CopyEmailClicked(object sender, RoutedEventArgs e) => Model.CopyText(Draft?.Email ?? "");

    private void CopyCountryClicked(object sender, RoutedEventArgs e) => Model.CopyText(Draft?.Country ?? "");

    private void CopyParentalEmailClicked(object sender, RoutedEventArgs e) => Model.CopyText(Draft?.ParentalEmail ?? "");

    private void CopyLoginClicked(object sender, RoutedEventArgs e) => Model.CopyText(Draft?.Login ?? "");

    private void CopyPasswordClicked(object sender, RoutedEventArgs e) => Model.CopyText(Draft?.Password ?? "");

    private void ShowPasswordClicked(object sender, RoutedEventArgs e) => ShowPassword = !ShowPassword;

    private void ResumeClicked(object sender, RoutedEventArgs e)
    {
        // Task { await model.browser.resumeSteamRegistration(accountID:) }: unstructured, so it outlives the card.
        var id = AccountID;
        _ = VaultTask.Run(cancellation => Model.Browser.ResumeSteamRegistrationAsync(id, cancellation));
    }

    private void StopClicked(object sender, RoutedEventArgs e) => Model.Browser.Close(AccountID);

    private void KeepClicked(object sender, RoutedEventArgs e)
    {
        try
        {
            Model.FinishSteamRegistration(AccountID);
        }
        catch (Exception error) when (error is AssistError or SteamWebError)
        {
            Model.ErrorMessage = error.Message;
        }
    }
}

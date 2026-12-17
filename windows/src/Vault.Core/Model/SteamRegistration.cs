using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Vault.Core;

// Port of Sources/VaultCore/SteamRegistration.swift.

/// <summary>
/// Signup values are encrypted with the account, including before Steam accepts
/// them. A draft is never mistaken for an existing, signed-in Steam account.
/// </summary>
public sealed record SteamRegistration
{
    [JsonPropertyName("login")] public string Login { get; init; } = "";
    [JsonPropertyName("password")] public string Password { get; init; } = "";
    [JsonPropertyName("email")] public string Email { get; init; } = "";
    [JsonPropertyName("country")] public string Country { get; init; } = "";
    [JsonPropertyName("parentalEmail")] public string ParentalEmail { get; init; } = "";
    [JsonPropertyName("submitted")] public bool Submitted { get; init; }
    [JsonPropertyName("savedAt")] public DateTimeOffset? SavedAt { get; init; }
    [JsonPropertyName("finishedAt")] public DateTimeOffset? FinishedAt { get; init; }
    [JsonPropertyName("verified")] public bool Verified { get; init; }

    [JsonIgnore] public bool Pending => FinishedAt is null;

    /// <summary>Never prints the password (a record's generated <c>ToString</c> would).</summary>
    public override string ToString() => "<SteamRegistration: redacted>";
}

/// <summary>Swift's <c>Decodable</c> input from the signup page: every key optional.</summary>
public sealed partial record SteamRegistrationInput
{
    [JsonPropertyName("login")] public string? Login { get; init; }
    [JsonPropertyName("password")] public string? Password { get; init; }
    [JsonPropertyName("email")] public string? Email { get; init; }
    [JsonPropertyName("country")] public string? Country { get; init; }
    [JsonPropertyName("parentalEmail")] public string? ParentalEmail { get; init; }
    [JsonPropertyName("submitted")] public bool? Submitted { get; init; }

    public SteamRegistration Applying(SteamRegistration previous)
    {
        if (!previous.Pending) throw AssistError.Denied;
        var draft = previous;
        // Explicit allowlist and bounds; no arbitrary page fields, tokens or HTML.
        foreach (var (value, limit) in new[] { (Login, 64), (Password, 256), (Email, 255), (Country, 2), (ParentalEmail, 255) })
        {
            if (value is not null && (value.Utf8Count() > limit || value.Contains('\0', StringComparison.Ordinal))) throw AssistError.Denied;
        }
        if (Country is { Length: > 0 } country && !CountryCode().IsMatch(country)) throw AssistError.Denied;
        if (Login is { } login) draft = draft with { Login = login };
        if (Password is { } password) draft = draft with { Password = password };
        if (Email is { } email) draft = draft with { Email = email };
        if (Country is { } code) draft = draft with { Country = code };
        if (ParentalEmail is { } parentalEmail) draft = draft with { ParentalEmail = parentalEmail };
        if (draft.Login != previous.Login || draft.Password != previous.Password) draft = draft with { Submitted = false };
        if (Submitted is { } submitted) draft = draft with { Submitted = submitted };
        if (draft.Submitted)
        {
            if (!BrowserPagePolicy.ValidAccountName(draft.Login) || draft.Login.CharacterCount() < 3
                || draft.Password.Length == 0 || draft.Email.Length == 0)
            {
                throw AssistError.Denied;
            }
        }
        return draft;
    }

    /// <summary>Never prints the password (a record's generated <c>ToString</c> would).</summary>
    public override string ToString() => "<SteamRegistrationInput: redacted>";

    // `\z` where Swift wrote `$`: see BrowserPagePolicy.
    [GeneratedRegex(@"^[A-Z]{2}\z", RegexOptions.CultureInvariant)]
    private static partial Regex CountryCode();
}

public sealed partial record Account
{
    /// <summary>
    /// Login and password that finishing signup or Steam Guard setup will use.
    /// Captured draft values win; a blank draft value falls back to what was typed
    /// into the account itself (for example after capture disconnected).
    /// </summary>
    [JsonIgnore]
    public (string Login, string Password) SignupCredentials
    {
        get
        {
            if (SteamRegistration is not { Pending: true } draft) return (Login, Password);
            return (draft.Login.Length == 0 ? Login : draft.Login, draft.Password.Length == 0 ? Password : draft.Password);
        }
    }
}

public static class SteamRegistrationPolicy
{
    public static readonly Uri Url = new("https://store.steampowered.com/join/", UriKind.Absolute);

    public static bool IsSignupPage(string value)
    {
        if (!BrowserPagePolicy.IsSteamPage(value) || SwiftURLComponents.Parse(value) is not { } url
            || url.Host != "store.steampowered.com" || url.Fragment is not null)
        {
            return false;
        }
        return url.Path is "/join" or "/join/" or "/join/completesignup" or "/join/completesignup/";
    }
}

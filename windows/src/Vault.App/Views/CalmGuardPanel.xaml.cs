using System.Windows;
using Vault.Core;

namespace Vault.App.Views;

// Port of `private struct CalmGuardPanel: View` in Sources/VaultApp/AccountEditor.swift.

/// <summary>
/// Calm Steam Guard code: normal-size code with a small ring. Observes only the clock, so the second hand never
/// re-renders the whole editor (see SteamGuardClock).
/// </summary>
internal sealed partial class CalmGuardPanel : VaultView
{
    public static readonly DependencyProperty AccountProperty = Parameter<CalmGuardPanel, Account>(nameof(Account));
    public static readonly DependencyProperty CopiedProperty = Parameter<CalmGuardPanel, bool>(nameof(Copied), false);

    public CalmGuardPanel()
    {
        Observe(() => Model.GuardClock);
        InitializeComponent();
    }

    public Account? Account
    {
        get => (Account?)GetValue(AccountProperty);
        set => SetValue(AccountProperty, value);
    }

    public bool Copied
    {
        get => (bool)GetValue(CopiedProperty);
        set => SetValue(CopiedProperty, value);
    }

    private SteamGuardClock Clock => Model.GuardClock;

    public string Title => Copied ? "Copied" : "Steam Guard code";

    public string Code => Account is { } account && Clock.Code(account) is { } code ? code : "—";

    public int Seconds => Clock.SecondsRemaining;

    public string SecondsText => Seconds.ToString(UserCulture.Current);

    /// <summary>.accessibilityLabel("\(clock.secondsRemaining) seconds left")</summary>
    public string SecondsLabel => string.Create(UserCulture.Current, $"{Seconds} seconds left");
}

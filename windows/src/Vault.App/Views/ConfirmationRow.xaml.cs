using System.Globalization;
using System.Windows;
using Vault.Core;

namespace Vault.App.Views;

// Port of `struct ConfirmationRow: View` in Sources/VaultApp/ConfirmationsView.swift (used only by ConfirmationsView).

/// <summary>One pending confirmation in the list: what it is, a way into its details, and its Accept and Deny buttons.</summary>
internal sealed partial class ConfirmationRow : VaultView
{
    public static readonly DependencyProperty ConfirmationProperty = Parameter<ConfirmationRow, Confirmation>(nameof(Confirmation));
    public static readonly DependencyProperty OpenDetailsProperty = Parameter<ConfirmationRow, Action<Confirmation>>(nameof(OpenDetails));
    public static readonly DependencyProperty ActProperty = Parameter<ConfirmationRow, Action<Confirmation, bool>>(nameof(Act));

    public ConfirmationRow()
    {
        InitializeComponent();
        SummaryRows = SyncedList(
            () => (Confirmation?.Summary ?? ValueList<string>.Empty).Select((text, index) => new SummaryLine(index, text)),
            line => line.Index);
        // Text(t, style: .relative) counts on by itself: the row follows the once-a-second Guard clock.
        Observe(() => Model.GuardClock);
        RespondAction = accept =>
        {
            // The confirmation this row shows when the button is pressed: exactly what the user saw.
            if (Confirmation is { } confirmation) Act?.Invoke(confirmation, accept);
        };
    }

    /// <summary>Swift's <c>conf</c>.</summary>
    public Confirmation? Confirmation
    {
        get => (Confirmation?)GetValue(ConfirmationProperty);
        set => SetValue(ConfirmationProperty, value);
    }

    /// <summary>Swift's <c>openDetails</c>, given the row's confirmation.</summary>
    public Action<Confirmation>? OpenDetails
    {
        get => (Action<Confirmation>?)GetValue(OpenDetailsProperty);
        set => SetValue(OpenDetailsProperty, value);
    }

    /// <summary>Swift's <c>action: (Bool) -> Void</c>, given the row's confirmation (true accepts).</summary>
    public Action<Confirmation, bool>? Act
    {
        get => (Action<Confirmation, bool>?)GetValue(ActProperty);
        set => SetValue(ActProperty, value);
    }

    public KeyedList<int, SummaryLine> SummaryRows { get; }

    /// <summary>The action bar's <c>action</c>, made once.</summary>
    public Action<bool> RespondAction { get; }

    /// <summary>No implicit network or CDN connections outside the Steam transport: a symbol, never Steam's icon.</summary>
    public string Symbol => Confirmation?.Kind switch
    {
        ConfirmationKind.MarketListing => "tag",
        ConfirmationKind.Trade => "arrow.left.arrow.right",
        _ => "checkmark.shield",
    };

    /// <summary><c>Text(t, style: .relative)</c>; null without a creation time.</summary>
    public string? Age => Confirmation?.CreationTime is { } time ? RelativeTime.Format(time, DateTimeOffset.UtcNow) : null;

    private void DetailsClicked(object sender, RoutedEventArgs e)
    {
        if (Confirmation is { } confirmation) OpenDetails?.Invoke(confirmation);
    }

    public sealed record SummaryLine(int Index, string Text);
}

/// <summary>
/// SwiftUI's <c>Text(date, style: .relative)</c> in English: the distance to now in its two largest units,
/// abbreviated ("2 hr, 5 min", "3 min, 10 sec", "1 day, 4 hr"), the same for past and future dates.
/// </summary>
internal static class RelativeTime
{
    private static readonly (long Seconds, string Unit)[] Units =
    [
        (365L * 86_400, "yr"),
        (7L * 86_400, "wk"),
        (86_400, "day"),
        (3_600, "hr"),
        (60, "min"),
        (1, "sec"),
    ];

    public static string Format(DateTimeOffset date, DateTimeOffset now)
    {
        var remaining = (long)Math.Abs(Math.Floor((now - date).TotalSeconds));
        var parts = new List<string>();
        foreach (var (seconds, unit) in Units)
        {
            if (parts.Count == 2) break;
            var count = remaining / seconds;
            remaining -= count * seconds;
            if (count == 0)
            {
                // Units after the largest one are consecutive: "1 hr, 0 min" is shown as "1 hr".
                if (parts.Count > 0) break;
                continue;
            }
            var name = unit == "day" && count != 1 ? "days" : unit;
            parts.Add(count.ToString(UserCulture.Current) + " " + name);
        }
        return parts.Count == 0 ? "0 sec" : string.Join(", ", parts);
    }
}

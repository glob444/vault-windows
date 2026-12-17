using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace Vault.App.Design;

/// <summary>SwiftUI's <c>ButtonRole</c>: none, <c>.cancel</c> or <c>.destructive</c>.</summary>
public enum AlertRole
{
    Normal,
    Cancel,
    Destructive,
}

/// <summary>One button of an alert or confirmation dialog. <see cref="Action"/> runs after the alert closes.</summary>
public sealed record AlertButton(string Title, AlertRole Role = AlertRole.Normal, Action? Action = null)
{
    /// <summary>The "Cancel" button macOS adds to a confirmation dialog that has none.</summary>
    public static AlertButton Cancel(Action? action = null) => new("Cancel", AlertRole.Cancel, action);

    public static AlertButton Destructive(string title, Action? action = null) => new(title, AlertRole.Destructive, action);
}

/// <summary>
/// <c>.alert</c>, <c>.confirmationDialog</c> and <c>NSAlert</c>, shown as sheets on the owner window
/// (<see cref="SheetHost"/>). Bold title, optional message, then the buttons in Windows order: the actions in
/// the order given, Cancel last (right). A dialog without a Cancel button gets one, as macOS adds it. Escape
/// and the Cancel button give the cancel result; Enter presses the default button, the first action that is
/// not destructive (a destructive action is never the default, so Enter cannot delete). The awaited result is
/// the button that was pressed; its <see cref="AlertButton.Action"/> has already run.
/// </summary>
public static class Alerts
{
    internal const double Width = 320;

    /// <summary>Shows an alert and returns the pressed button. Cancelling <paramref name="dismiss"/> closes it as the
    /// cancel button without running that button's action (Swift setting <c>isPresented</c> to false, e.g. on lock).</summary>
    public static async Task<AlertButton> Show(Window? owner, string title, string? message, IReadOnlyList<AlertButton> buttons, CancellationToken dismiss = default)
    {
        ArgumentNullException.ThrowIfNull(title);
        var arranged = Arrange(buttons ?? throw new ArgumentNullException(nameof(buttons)));
        var cancel = arranged.First(b => b.Role == AlertRole.Cancel);
        var view = Build(title, message, arranged);
        var sheet = SheetHost.Present(owner, view);
        await using var registration = dismiss.Register(() => sheet.Close(Dismissed.Instance)).ConfigureAwait(true);
        var result = await sheet.Result.ConfigureAwait(true);
        if (result is Dismissed) return cancel;
        var pressed = result as AlertButton ?? cancel;
        pressed.Action?.Invoke();
        return pressed;
    }

    /// <summary>Shows an alert and returns the pressed button.</summary>
    public static Task<AlertButton> Show(Window? owner, string title, string? message, params AlertButton[] buttons) =>
        Show(owner, title, message, (IReadOnlyList<AlertButton>)buttons);

    /// <summary>A confirmation with one action and Cancel. True when the action was chosen.</summary>
    public static async Task<bool> Confirm(Window? owner, string title, string? message, string actionTitle, bool destructive = false, CancellationToken dismiss = default)
    {
        var action = new AlertButton(actionTitle, destructive ? AlertRole.Destructive : AlertRole.Normal);
        var pressed = await Show(owner, title, message, [action, AlertButton.Cancel()], dismiss).ConfigureAwait(true);
        return ReferenceEquals(pressed, action);
    }

    /// <summary>NSAlert with a single OK (errors and notices).</summary>
    public static Task<AlertButton> ShowMessage(Window? owner, string title, string? message) =>
        Show(owner, title, message, [new AlertButton("OK")]);

    /// <summary>The buttons in display order: actions as given, then the one Cancel button (added when missing).</summary>
    internal static IReadOnlyList<AlertButton> Arrange(IReadOnlyList<AlertButton> buttons)
    {
        var actions = buttons.Where(b => b.Role != AlertRole.Cancel).ToList();
        var cancel = buttons.FirstOrDefault(b => b.Role == AlertRole.Cancel);
        // An NSAlert with one OK has no Cancel: OK is both default and the Escape button.
        if (cancel is null && actions.Count == 1 && buttons.Count == 1 && actions[0].Title == "OK")
            return [actions[0] with { Role = AlertRole.Cancel }];
        actions.Add(cancel ?? AlertButton.Cancel());
        return actions;
    }

    /// <summary>The button Enter presses: the first non-destructive action, or the lone OK; none when every action is destructive.</summary>
    internal static AlertButton? DefaultButton(IReadOnlyList<AlertButton> arranged) =>
        arranged.Count == 1 ? arranged[0] : arranged.FirstOrDefault(b => b.Role == AlertRole.Normal);

    /// <summary>The alert's content, built for <see cref="SheetHost"/>. Each button closes the sheet with itself.</summary>
    internal static FrameworkElement Build(string title, string? message, IReadOnlyList<AlertButton> arranged)
    {
        var root = new StackPanel { Width = Width, Margin = new Thickness(20) };
        AutomationProperties.SetName(root, title);
        var heading = new TextBlock
        {
            Text = title,
            TextWrapping = TextWrapping.Wrap,
            FontFamily = UiFonts.Ui,
            FontSize = 13,
            FontWeight = FontWeights.Bold,
        };
        _ = root.Children.Add(heading);
        if (!string.IsNullOrEmpty(message))
        {
            var body = new TextBlock
            {
                Text = message,
                TextWrapping = TextWrapping.Wrap,
                FontFamily = UiFonts.Ui,
                FontSize = 11,
                Margin = new Thickness(0, 6, 0, 0),
            };
            _ = root.Children.Add(body);
        }

        var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 20, 0, 0) };
        var defaultButton = DefaultButton(arranged);
        foreach (var spec in arranged)
        {
            var button = new Button
            {
                Content = spec.Title,
                MinWidth = 80,
                Margin = new Thickness(row.Children.Count == 0 ? 0 : 8, 0, 0, 0),
                IsDefault = ReferenceEquals(spec, defaultButton),
                IsCancel = spec.Role == AlertRole.Cancel,
                Tag = spec,
            };
            var style = spec.Role == AlertRole.Destructive ? "DestructiveButton"
                : button.IsDefault ? "ProminentButton"
                : "BorderedButton";
            button.SetResourceReference(FrameworkElement.StyleProperty, style);
            button.Click += (sender, _) => SheetHost.Close((Button)sender, ((Button)sender).Tag);
            _ = row.Children.Add(button);
        }
        _ = root.Children.Add(row);
        root.Loaded += (_, _) =>
        {
            // Focus the default button (or Cancel), as macOS does.
            var target = row.Children.OfType<Button>().FirstOrDefault(b => b.IsDefault) ?? row.Children.OfType<Button>().Last();
            _ = target.Focus();
        };
        return root;
    }

    /// <summary>The result of an alert closed through its dismiss token.</summary>
    private sealed class Dismissed
    {
        public static readonly Dismissed Instance = new();
    }
}

using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;

namespace Vault.App.Design;

/// <summary>SwiftUI <c>.controlSize(...)</c>. Inherited, like the Swift environment value.</summary>
public enum UiControlSize { Mini, Small, Regular, Large }

/// <summary>Lets the design gallery show a control as if hovered, pressed or focused. Never used by screens.</summary>
public enum ForcedState { None, Hover, Pressed, Focused }

/// <summary>
/// Attached properties that carry SwiftUI modifiers the WPF controls have no property for. Every kit
/// template reads them. Use them as <c>ui:Ui.ControlSize="Small"</c>, <c>ui:Ui.Help="..."</c> and so on.
/// </summary>
public static class Ui
{
    /// <summary><c>.controlSize(.small)</c>. Inherited by everything inside, as in SwiftUI.</summary>
    public static readonly DependencyProperty ControlSizeProperty = DependencyProperty.RegisterAttached(
        "ControlSize", typeof(UiControlSize), typeof(Ui),
        new FrameworkPropertyMetadata(UiControlSize.Regular, FrameworkPropertyMetadataOptions.Inherits | FrameworkPropertyMetadataOptions.AffectsMeasure));

    public static UiControlSize GetControlSize(DependencyObject element) => (UiControlSize)element.GetValue(ControlSizeProperty);
    public static void SetControlSize(DependencyObject element, UiControlSize value) => element.SetValue(ControlSizeProperty, value);

    /// <summary>The placeholder of <c>TextField("Placeholder", ...)</c>, shown while the box is empty.</summary>
    public static readonly DependencyProperty PlaceholderProperty = DependencyProperty.RegisterAttached(
        "Placeholder", typeof(string), typeof(Ui), new PropertyMetadata(null, OnPlaceholderChanged));

    public static string? GetPlaceholder(DependencyObject element) => (string?)element.GetValue(PlaceholderProperty);
    public static void SetPlaceholder(DependencyObject element, string? value) => element.SetValue(PlaceholderProperty, value);

    /// <summary>
    /// <c>.help("...")</c>: the tooltip, also shown on disabled controls (as the Mac does), and the
    /// UI Automation help text, so screen readers hear it too.
    /// </summary>
    public static readonly DependencyProperty HelpProperty = DependencyProperty.RegisterAttached(
        "Help", typeof(string), typeof(Ui), new PropertyMetadata(null, OnHelpChanged));

    public static string? GetHelp(DependencyObject element) => (string?)element.GetValue(HelpProperty);
    public static void SetHelp(DependencyObject element, string? value) => element.SetValue(HelpProperty, value);

    /// <summary>The grey second line of a settings row (<c>setting(title, detail:)</c>).</summary>
    public static readonly DependencyProperty DetailProperty = DependencyProperty.RegisterAttached(
        "Detail", typeof(string), typeof(Ui), new PropertyMetadata(null));

    public static string? GetDetail(DependencyObject element) => (string?)element.GetValue(DetailProperty);
    public static void SetDetail(DependencyObject element, string? value) => element.SetValue(DetailProperty, value);

    /// <summary>An SF Symbol name shown before the content (<c>Label(title, systemImage:)</c> in buttons, menu items and tabs).</summary>
    public static readonly DependencyProperty IconProperty = DependencyProperty.RegisterAttached(
        "Icon", typeof(string), typeof(Ui), new PropertyMetadata(null));

    public static string? GetIcon(DependencyObject element) => (string?)element.GetValue(IconProperty);
    public static void SetIcon(DependencyObject element, string? value) => element.SetValue(IconProperty, value);

    /// <summary>Selected state for row and chip chrome that is not a ListBoxItem (<c>Palette.selection</c> fill).</summary>
    public static readonly DependencyProperty IsSelectedProperty = DependencyProperty.RegisterAttached(
        "IsSelected", typeof(bool), typeof(Ui), new PropertyMetadata(false, OnIsSelectedChanged));

    public static bool GetIsSelected(DependencyObject element) => (bool)element.GetValue(IsSelectedProperty);
    public static void SetIsSelected(DependencyObject element, bool value) => element.SetValue(IsSelectedProperty, value);

    /// <summary>The green "copied" flash of an account row (<c>Color.green.opacity(0.16)</c>).</summary>
    public static readonly DependencyProperty IsFlashedProperty = DependencyProperty.RegisterAttached(
        "IsFlashed", typeof(bool), typeof(Ui), new PropertyMetadata(false));

    public static bool GetIsFlashed(DependencyObject element) => (bool)element.GetValue(IsFlashedProperty);
    public static void SetIsFlashed(DependencyObject element, bool value) => element.SetValue(IsFlashedProperty, value);

    /// <summary>Error state of an input: red outline. The message itself is a separate red Text, as in Swift.</summary>
    public static readonly DependencyProperty HasErrorProperty = DependencyProperty.RegisterAttached(
        "HasError", typeof(bool), typeof(Ui), new PropertyMetadata(false));

    public static bool GetHasError(DependencyObject element) => (bool)element.GetValue(HasErrorProperty);
    public static void SetHasError(DependencyObject element, bool value) => element.SetValue(HasErrorProperty, value);

    /// <summary>Corner radius for the kit's generic chrome templates (cards, rows) where it varies per use.</summary>
    public static readonly DependencyProperty CornerRadiusProperty = DependencyProperty.RegisterAttached(
        "CornerRadius", typeof(CornerRadius), typeof(Ui), new PropertyMetadata(new CornerRadius(6)));

    public static CornerRadius GetCornerRadius(DependencyObject element) => (CornerRadius)element.GetValue(CornerRadiusProperty);
    public static void SetCornerRadius(DependencyObject element, CornerRadius value) => element.SetValue(CornerRadiusProperty, value);

    /// <summary>Fill of a push button while hovered (the style's rest fill is its Background).</summary>
    public static readonly DependencyProperty HoverBackgroundProperty = DependencyProperty.RegisterAttached(
        "HoverBackground", typeof(Brush), typeof(Ui), new PropertyMetadata(null));

    public static Brush? GetHoverBackground(DependencyObject element) => (Brush?)element.GetValue(HoverBackgroundProperty);
    public static void SetHoverBackground(DependencyObject element, Brush? value) => element.SetValue(HoverBackgroundProperty, value);

    /// <summary>Fill of a push button while pressed.</summary>
    public static readonly DependencyProperty PressedBackgroundProperty = DependencyProperty.RegisterAttached(
        "PressedBackground", typeof(Brush), typeof(Ui), new PropertyMetadata(null));

    public static Brush? GetPressedBackground(DependencyObject element) => (Brush?)element.GetValue(PressedBackgroundProperty);
    public static void SetPressedBackground(DependencyObject element, Brush? value) => element.SetValue(PressedBackgroundProperty, value);

    /// <summary>Gallery only: draw the control as hovered, pressed or focused.</summary>
    public static readonly DependencyProperty ForceStateProperty = DependencyProperty.RegisterAttached(
        "ForceState", typeof(ForcedState), typeof(Ui), new PropertyMetadata(ForcedState.None));

    public static ForcedState GetForceState(DependencyObject element) => (ForcedState)element.GetValue(ForceStateProperty);
    public static void SetForceState(DependencyObject element, ForcedState value) => element.SetValue(ForceStateProperty, value);

    /// <summary>True while a TextBox or PasswordBox is empty; drives the placeholder. Maintained by the kit.</summary>
    public static readonly DependencyProperty IsEmptyProperty = DependencyProperty.RegisterAttached(
        "IsEmpty", typeof(bool), typeof(Ui), new PropertyMetadata(true));

    public static bool GetIsEmpty(DependencyObject element) => (bool)element.GetValue(IsEmptyProperty);
    private static void SetIsEmpty(DependencyObject element, bool value) => element.SetValue(IsEmptyProperty, value);

    /// <summary>
    /// A bindable password for <c>SecureField</c>: <c>ui:Ui.SecureText="{Binding Passphrase, Mode=TwoWay}"</c>
    /// on a PasswordBox. The Swift code holds the same text in a String state; nothing more is kept here.
    /// </summary>
    public static readonly DependencyProperty SecureTextProperty = DependencyProperty.RegisterAttached(
        "SecureText", typeof(string), typeof(Ui),
        new FrameworkPropertyMetadata("", FrameworkPropertyMetadataOptions.BindsTwoWayByDefault, OnSecureTextChanged));

    public static string GetSecureText(DependencyObject element) => (string)element.GetValue(SecureTextProperty);
    public static void SetSecureText(DependencyObject element, string value) => element.SetValue(SecureTextProperty, value);

    /// <summary>Clears a TextBox and pushes the empty text to its binding (the search field's clear button).</summary>
    public static RoutedUICommand ClearTextCommand { get; } = new("Clear", "ClearText", typeof(Ui));

    private static readonly DependencyProperty SyncingProperty = DependencyProperty.RegisterAttached(
        "Syncing", typeof(bool), typeof(Ui), new PropertyMetadata(false));

    private static void OnHelpChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var text = e.NewValue as string;
        if (string.IsNullOrEmpty(text))
        {
            d.ClearValue(FrameworkElement.ToolTipProperty);
            d.ClearValue(AutomationProperties.HelpTextProperty);
            return;
        }
        d.SetValue(FrameworkElement.ToolTipProperty, text);
        d.SetValue(ToolTipService.ShowOnDisabledProperty, true);
        d.SetValue(AutomationProperties.HelpTextProperty, text);
    }

    private static void OnIsSelectedChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        // Screen readers hear "selected" for chips, tabs and rows that are not list items (SwiftUI .isSelected trait).
        d.SetValue(AutomationProperties.ItemStatusProperty, (bool)e.NewValue ? "Selected" : "");
    }

    /// <summary>Runs the static constructor (class handlers). Called by <see cref="AppTheme.Initialize"/>.</summary>
    internal static void EnsureRegistered() { }

    static Ui()
    {
        // Class handlers instead of per-instance subscriptions: every TextBox and PasswordBox keeps IsEmpty
        // current, and a bound SecureText follows typing even when the binding started out equal to "".
        EventManager.RegisterClassHandler(typeof(TextBox), TextBoxBase.TextChangedEvent, new TextChangedEventHandler(OnTextBoxTextChanged), true);
        EventManager.RegisterClassHandler(typeof(PasswordBox), PasswordBox.PasswordChangedEvent, new RoutedEventHandler(OnPasswordChanged), true);
        EventManager.RegisterClassHandler(typeof(TextBox), FrameworkElement.LoadedEvent, new RoutedEventHandler(OnInputLoaded), true);
        EventManager.RegisterClassHandler(typeof(PasswordBox), FrameworkElement.LoadedEvent, new RoutedEventHandler(OnInputLoaded), true);
        CommandManager.RegisterClassCommandBinding(typeof(TextBox), new CommandBinding(ClearTextCommand, OnClearText));
    }

    private static void OnClearText(object sender, ExecutedRoutedEventArgs e)
    {
        var box = (TextBox)sender;
        box.Clear();
        box.GetBindingExpression(TextBox.TextProperty)?.UpdateSource();
        _ = box.Focus();
        e.Handled = true;
    }

    private static void OnPlaceholderChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        UpdateIsEmpty(d);
        // The automation name falls back to the placeholder, as VoiceOver reads a SwiftUI field's title.
        if (d is UIElement element && e.NewValue is string text && string.IsNullOrEmpty(AutomationProperties.GetName(element)))
            AutomationProperties.SetName(element, text);
    }

    private static void OnInputLoaded(object sender, RoutedEventArgs e) => UpdateIsEmpty((DependencyObject)sender);

    private static void UpdateIsEmpty(DependencyObject d)
    {
        switch (d)
        {
            case TextBox box: SetIsEmpty(box, string.IsNullOrEmpty(box.Text)); break;
            case PasswordBox password: SetIsEmpty(password, password.SecurePassword.Length == 0); break;
        }
    }

    private static void OnTextBoxTextChanged(object sender, TextChangedEventArgs e) => UpdateIsEmpty((DependencyObject)sender);

    private static void OnPasswordChanged(object sender, RoutedEventArgs e)
    {
        var box = (PasswordBox)sender;
        UpdateIsEmpty(box);
        if ((bool)box.GetValue(SyncingProperty)) return;
        if (box.ReadLocalValue(SecureTextProperty) == DependencyProperty.UnsetValue && !BindingOperations.IsDataBound(box, SecureTextProperty)) return;
        box.SetValue(SyncingProperty, true);
        try { SetSecureText(box, box.Password); }
        finally { box.SetValue(SyncingProperty, false); }
    }

    private static void OnSecureTextChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not PasswordBox box || (bool)box.GetValue(SyncingProperty)) return;
        var text = e.NewValue as string ?? "";
        if (box.Password == text) return;
        box.SetValue(SyncingProperty, true);
        try { box.Password = text; }
        finally { box.SetValue(SyncingProperty, false); }
        UpdateIsEmpty(box);
    }
}

/// <summary>
/// "Focus visible": the kit draws its focus ring only when focus arrived from the keyboard (Tab, arrows,
/// access keys), as Windows does, and hides it on the next mouse press. Text fields show their focused
/// outline whenever they have focus, as on the Mac.
/// </summary>
public static class FocusRing
{
    public static readonly DependencyProperty IsVisibleProperty = DependencyProperty.RegisterAttached(
        "IsVisible", typeof(bool), typeof(FocusRing), new PropertyMetadata(false));

    public static bool GetIsVisible(DependencyObject element) => (bool)element.GetValue(IsVisibleProperty);
    public static void SetIsVisible(DependencyObject element, bool value) => element.SetValue(IsVisibleProperty, value);

    private static bool registered;

    /// <summary>Installs the class handlers. Called by <see cref="AppTheme.Initialize"/>.</summary>
    public static void Register()
    {
        if (registered) return;
        registered = true;
        EventManager.RegisterClassHandler(typeof(UIElement), Keyboard.GotKeyboardFocusEvent, new KeyboardFocusChangedEventHandler(OnGotFocus), true);
        EventManager.RegisterClassHandler(typeof(UIElement), Keyboard.LostKeyboardFocusEvent, new KeyboardFocusChangedEventHandler(OnLostFocus), true);
        EventManager.RegisterClassHandler(typeof(UIElement), Mouse.PreviewMouseDownEvent, new MouseButtonEventHandler(OnMouseDown), true);
    }

    private static void OnGotFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (!ReferenceEquals(sender, e.NewFocus) || sender is not DependencyObject element) return;
        SetIsVisible(element, InputManager.Current.MostRecentInputDevice is KeyboardDevice);
    }

    private static void OnLostFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (ReferenceEquals(sender, e.OldFocus) && sender is DependencyObject element) element.ClearValue(IsVisibleProperty);
    }

    private static void OnMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (Keyboard.FocusedElement is DependencyObject focused && GetIsVisible(focused)) focused.ClearValue(IsVisibleProperty);
    }
}

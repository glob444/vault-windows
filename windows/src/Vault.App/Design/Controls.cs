using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;

namespace Vault.App.Design;

/// <summary>
/// SwiftUI <c>Stepper(label, value:, in:)</c>: the label, then the little up/down arrow pair. Up and Down
/// arrow keys step too. <see cref="RangeBase.SmallChange"/> is the step (1 by default); the value never
/// leaves Minimum…Maximum. Screen readers get the RangeValue pattern from RangeBase.
/// </summary>
[TemplatePart(Name = "PART_Up", Type = typeof(ButtonBase))]
[TemplatePart(Name = "PART_Down", Type = typeof(ButtonBase))]
public sealed class Stepper : RangeBase
{
    public static readonly DependencyProperty HeaderProperty = DependencyProperty.Register(
        nameof(Header), typeof(object), typeof(Stepper), new PropertyMetadata(null));

    private ButtonBase? up;
    private ButtonBase? down;

    static Stepper()
    {
        DefaultStyleKeyProperty.OverrideMetadata(typeof(Stepper), new FrameworkPropertyMetadata(typeof(Stepper)));
        SmallChangeProperty.OverrideMetadata(typeof(Stepper), new FrameworkPropertyMetadata(1.0));
        MaximumProperty.OverrideMetadata(typeof(Stepper), new FrameworkPropertyMetadata(double.MaxValue));
    }

    /// <summary>The label (hidden with <c>.labelsHidden()</c>: leave it null and set AutomationProperties.Name).</summary>
    public object? Header { get => GetValue(HeaderProperty); set => SetValue(HeaderProperty, value); }

    public override void OnApplyTemplate()
    {
        if (up is not null) up.Click -= OnUp;
        if (down is not null) down.Click -= OnDown;
        base.OnApplyTemplate();
        up = GetTemplateChild("PART_Up") as ButtonBase;
        down = GetTemplateChild("PART_Down") as ButtonBase;
        if (up is not null) up.Click += OnUp;
        if (down is not null) down.Click += OnDown;
        UpdateButtons();
    }

    /// <summary>One step up, stopping at Maximum.</summary>
    public void Increment() => Value = Math.Min(Maximum, Value + SmallChange);

    /// <summary>One step down, stopping at Minimum.</summary>
    public void Decrement() => Value = Math.Max(Minimum, Value - SmallChange);

    private void OnUp(object sender, RoutedEventArgs e) => Increment();

    private void OnDown(object sender, RoutedEventArgs e) => Decrement();

    protected override void OnValueChanged(double oldValue, double newValue)
    {
        base.OnValueChanged(oldValue, newValue);
        UpdateButtons();
    }

    protected override void OnMinimumChanged(double oldMinimum, double newMinimum)
    {
        base.OnMinimumChanged(oldMinimum, newMinimum);
        UpdateButtons();
    }

    protected override void OnMaximumChanged(double oldMaximum, double newMaximum)
    {
        base.OnMaximumChanged(oldMaximum, newMaximum);
        UpdateButtons();
    }

    private void UpdateButtons()
    {
        if (up is not null) up.IsEnabled = Value < Maximum;
        if (down is not null) down.IsEnabled = Value > Minimum;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Up: Increment(); e.Handled = true; break;
            case Key.Down: Decrement(); e.Handled = true; break;
            default: base.OnKeyDown(e); break;
        }
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new StepperAutomationPeer(this);

    private sealed class StepperAutomationPeer(Stepper owner) : RangeBaseAutomationPeer(owner)
    {
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Spinner;

        protected override string GetClassNameCore() => nameof(Stepper);

        protected override string GetNameCore()
        {
            var name = base.GetNameCore();
            return string.IsNullOrEmpty(name) && ((Stepper)Owner).Header is string header ? header : name;
        }
    }
}

/// <summary>
/// SwiftUI <c>Menu { items } label: { ... }</c>: a button that opens its <see cref="Menu"/> under itself.
/// <see cref="ShowsIndicator"/> false is <c>.menuIndicator(.hidden)</c>. Opens on click, Space, Enter, Alt+Down
/// and Down; screen readers get ExpandCollapse. The default look is <c>.menuStyle(.borderlessButton)</c>;
/// Style="{StaticResource ToolbarMenuButton}" is a toolbar item and PushMenuButton the bordered one.
/// </summary>
public sealed class MenuButton : Button
{
    public static readonly DependencyProperty MenuProperty = DependencyProperty.Register(
        nameof(Menu), typeof(ContextMenu), typeof(MenuButton), new PropertyMetadata(null, OnMenuChanged));

    public static readonly DependencyProperty ShowsIndicatorProperty = DependencyProperty.Register(
        nameof(ShowsIndicator), typeof(bool), typeof(MenuButton), new PropertyMetadata(true));

    private static readonly DependencyPropertyKey IsMenuOpenPropertyKey = DependencyProperty.RegisterReadOnly(
        nameof(IsMenuOpen), typeof(bool), typeof(MenuButton), new PropertyMetadata(false));

    public static readonly DependencyProperty IsMenuOpenProperty = IsMenuOpenPropertyKey.DependencyProperty;

    static MenuButton()
    {
        DefaultStyleKeyProperty.OverrideMetadata(typeof(MenuButton), new FrameworkPropertyMetadata(typeof(MenuButton)));
    }

    /// <summary>The menu's items. Its DataContext follows the button's.</summary>
    public ContextMenu? Menu { get => (ContextMenu?)GetValue(MenuProperty); set => SetValue(MenuProperty, value); }

    /// <summary>Shows the small chevron after the label (the default, as on the Mac).</summary>
    public bool ShowsIndicator { get => (bool)GetValue(ShowsIndicatorProperty); set => SetValue(ShowsIndicatorProperty, value); }

    /// <summary>True while the menu is open; the button looks pressed meanwhile.</summary>
    public bool IsMenuOpen => (bool)GetValue(IsMenuOpenProperty);

    private static void OnMenuChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var button = (MenuButton)d;
        if (e.OldValue is ContextMenu old)
        {
            old.Opened -= button.OnOpened;
            old.Closed -= button.OnClosed;
            BindingOperations.ClearBinding(old, DataContextProperty);
        }
        if (e.NewValue is ContextMenu menu)
        {
            menu.Opened += button.OnOpened;
            menu.Closed += button.OnClosed;
            // A context menu is its own root (it cannot be a logical child): give it the button's DataContext
            // so bindings inside the menu work.
            _ = menu.SetBinding(DataContextProperty, new Binding(nameof(DataContext)) { Source = button });
        }
    }

    private void OnOpened(object sender, RoutedEventArgs e) => SetValue(IsMenuOpenPropertyKey, true);

    private void OnClosed(object sender, RoutedEventArgs e)
    {
        SetValue(IsMenuOpenPropertyKey, false);
        Peer()?.RaisePropertyChangedEvent(ExpandCollapsePatternIdentifiers.ExpandCollapseStateProperty, ExpandCollapseState.Expanded, ExpandCollapseState.Collapsed);
    }

    private AutomationPeer? Peer() => UIElementAutomationPeer.FromElement(this);

    /// <summary>Opens the menu below the button.</summary>
    public void OpenMenu()
    {
        if (Menu is not { } menu || menu.Items.Count == 0) return;
        menu.PlacementTarget = this;
        menu.Placement = PlacementMode.Bottom;
        menu.IsOpen = true;
        Peer()?.RaisePropertyChangedEvent(ExpandCollapsePatternIdentifiers.ExpandCollapseStateProperty, ExpandCollapseState.Collapsed, ExpandCollapseState.Expanded);
    }

    /// <summary>Closes the menu.</summary>
    public void CloseMenu()
    {
        if (Menu is { } menu) menu.IsOpen = false;
    }

    protected override void OnClick()
    {
        base.OnClick();
        if (IsMenuOpen) CloseMenu();
        else OpenMenu();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Down || (e.Key == Key.System && e.SystemKey == Key.Down))
        {
            OpenMenu();
            e.Handled = true;
            return;
        }
        base.OnKeyDown(e);
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new MenuButtonAutomationPeer(this);

    private sealed class MenuButtonAutomationPeer(MenuButton owner) : ButtonAutomationPeer(owner), IExpandCollapseProvider
    {
        private MenuButton Button => (MenuButton)Owner;

        protected override string GetClassNameCore() => nameof(MenuButton);

        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.SplitButton;

        public override object GetPattern(PatternInterface patternInterface) =>
            patternInterface == PatternInterface.ExpandCollapse ? this : base.GetPattern(patternInterface);

        public ExpandCollapseState ExpandCollapseState => Button.IsMenuOpen ? ExpandCollapseState.Expanded : ExpandCollapseState.Collapsed;

        public void Expand() => Button.OpenMenu();

        public void Collapse() => Button.CloseMenu();
    }
}

/// <summary>
/// SwiftUI <c>ColorPicker("", selection:, supportsOpacity: false)</c>: a color well. Clicking it opens a
/// popover with the system colors, a hex field and "Other…" (the Windows color dialog). Bind
/// <see cref="SelectedColor"/> two-way; Swift stores group colors as hex, so screens usually bind through
/// <see cref="Converters.HexColor"/>.
/// </summary>
public sealed class ColorWell : Button
{
    public static readonly DependencyProperty SelectedColorProperty = DependencyProperty.Register(
        nameof(SelectedColor), typeof(Color), typeof(ColorWell),
        new FrameworkPropertyMetadata(Colors.Gray, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault, OnSelectedColorChanged));

    private static readonly DependencyPropertyKey SelectedBrushPropertyKey = DependencyProperty.RegisterReadOnly(
        nameof(SelectedBrush), typeof(Brush), typeof(ColorWell), new PropertyMetadata(Brushes.Gray));

    public static readonly DependencyProperty SelectedBrushProperty = SelectedBrushPropertyKey.DependencyProperty;

    /// <summary>The swatches: the macOS system colors in the order of the Mac color panel's "Apple" list.</summary>
    public static IReadOnlyList<Color> Swatches { get; } =
    [
        Color.FromRgb(0xFF, 0x3B, 0x30), Color.FromRgb(0xFF, 0x95, 0x00), Color.FromRgb(0xFF, 0xCC, 0x00),
        Color.FromRgb(0x28, 0xCD, 0x41), Color.FromRgb(0x00, 0xC7, 0xBE), Color.FromRgb(0x30, 0xB0, 0xC7),
        Color.FromRgb(0x32, 0xAD, 0xE6), Color.FromRgb(0x00, 0x7A, 0xFF), Color.FromRgb(0x58, 0x56, 0xD6),
        Color.FromRgb(0xAF, 0x52, 0xDE), Color.FromRgb(0xFF, 0x2D, 0x55), Color.FromRgb(0xA2, 0x84, 0x5E),
        Color.FromRgb(0x8E, 0x8E, 0x93), Color.FromRgb(0x1C, 0x1C, 0x1E),
    ];

    private Popover? popover;

    static ColorWell()
    {
        DefaultStyleKeyProperty.OverrideMetadata(typeof(ColorWell), new FrameworkPropertyMetadata(typeof(ColorWell)));
    }

    public ColorWell() => AutomationProperties.SetName(this, "Color");

    /// <summary>The chosen color (opaque).</summary>
    public Color SelectedColor { get => (Color)GetValue(SelectedColorProperty); set => SetValue(SelectedColorProperty, value); }

    /// <summary>The chosen color as a brush, for the template.</summary>
    public Brush SelectedBrush => (Brush)GetValue(SelectedBrushProperty);

    /// <summary>True while the popover is open.</summary>
    public bool IsOpen => popover?.IsOpen == true;

    private static void OnSelectedColorChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var well = (ColorWell)d;
        var color = (Color)e.NewValue;
        var brush = new SolidColorBrush(Color.FromRgb(color.R, color.G, color.B));
        brush.Freeze();
        well.SetValue(SelectedBrushPropertyKey, brush);
        AutomationProperties.SetItemStatus(well, ColorHex.Format(color));
    }

    protected override void OnClick()
    {
        base.OnClick();
        if (IsOpen) popover!.Close();
        else popover = Popover.Show(this, BuildPanel());
    }

    /// <summary>Picks a color, as a click on a swatch does, and closes the popover.</summary>
    public void Choose(Color color)
    {
        SelectedColor = Color.FromRgb(color.R, color.G, color.B);
        popover?.Close();
    }

    private StackPanel BuildPanel()
    {
        var grid = new UniformGrid { Columns = 7 };
        foreach (var color in Swatches)
        {
            var swatch = new Button { Width = 22, Height = 22, Margin = new Thickness(2), ToolTip = ColorHex.Format(color) };
            swatch.SetResourceReference(StyleProperty, "SwatchButton");
            swatch.Background = new SolidColorBrush(color);
            AutomationProperties.SetName(swatch, ColorHex.Format(color));
            swatch.Click += (_, _) => Choose(color);
            _ = grid.Children.Add(swatch);
        }
        var hex = new TextBox { Text = ColorHex.Format(SelectedColor), Width = 86, Margin = new Thickness(0, 0, 8, 0) };
        AutomationProperties.SetName(hex, "Hex color");
        hex.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter) return;
            e.Handled = true;
            Choose(ColorHex.Parse(hex.Text));
        };
        var other = new Button { Content = "Other…" };
        other.Click += (_, _) => ChooseWithSystemDialog();
        var bottom = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(2, 10, 2, 0) };
        _ = bottom.Children.Add(hex);
        _ = bottom.Children.Add(other);
        var panel = new StackPanel();
        _ = panel.Children.Add(grid);
        _ = panel.Children.Add(bottom);
        return panel;
    }

    private void ChooseWithSystemDialog()
    {
        popover?.Close();
        var current = SelectedColor;
        using var dialog = new System.Windows.Forms.ColorDialog
        {
            FullOpen = true,
            AnyColor = true,
            Color = System.Drawing.Color.FromArgb(current.R, current.G, current.B),
        };
        var owner = Window.GetWindow(this);
        var handle = owner is null ? 0 : new WindowInteropHelper(owner).Handle;
        var result = handle == 0 ? dialog.ShowDialog() : dialog.ShowDialog(new Win32Owner(handle));
        if (result == System.Windows.Forms.DialogResult.OK)
            SelectedColor = Color.FromRgb(dialog.Color.R, dialog.Color.G, dialog.Color.B);
    }

    private sealed class Win32Owner(nint handle) : System.Windows.Forms.IWin32Window
    {
        public nint Handle { get; } = handle;
    }

    /// <summary>The well's text for automation: "Color, #RRGGBB".</summary>
    public override string ToString() => string.Create(CultureInfo.InvariantCulture, $"Color {ColorHex.Format(SelectedColor)}");
}

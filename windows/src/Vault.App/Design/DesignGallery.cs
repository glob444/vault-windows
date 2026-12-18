using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;

namespace Vault.App.Design;

/// <summary>
/// A window that shows every style of the design kit in every state, for checking the kit by eye in
/// light, dark and high contrast. Not part of the product UI; open it from a debug command or a test
/// (<c>new DesignGallery().Show()</c>).
/// </summary>
public sealed class DesignGallery : Window
{
    public DesignGallery()
    {
        Title = "Vault design gallery";
        Width = 1180;
        Height = 860;
        AppTheme.Attach(this);
        var switcher = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(20, 12, 20, 0) };
        foreach (var mode in new[] { AppearanceMode.System, AppearanceMode.Light, AppearanceMode.Dark })
        {
            var button = new Button { Content = mode.ToString(), Margin = new Thickness(0, 0, 8, 0) };
            button.Click += (_, _) => AppTheme.Apply(mode);
            _ = switcher.Children.Add(button);
        }
        var root = new DockPanel();
        DockPanel.SetDock(switcher, Dock.Top);
        _ = root.Children.Add(switcher);
        _ = root.Children.Add(new ScrollViewer { Content = new DesignGalleryView() });
        Content = root;
    }
}

/// <summary>The gallery's content, separate from the window so tests can lay it out and render it.</summary>
public sealed class DesignGalleryView : StackPanel
{
    public const double ContentWidth = 1140;

    public DesignGalleryView()
    {
        Width = ContentWidth;
        Margin = new Thickness(0);
        SetResourceReference(BackgroundProperty, "WindowBackgroundBrush");
        SetResourceReference(System.Windows.Documents.TextElement.ForegroundProperty, "LabelPrimaryBrush");
        UiFonts.ApplyWindowDefaults(this);
        foreach (var section in DesignGallerySections.All()) _ = Children.Add(section);
    }
}

/// <summary>Builds the gallery's sections and labelled rows.</summary>
internal static partial class DesignGallerySections
{
    public static IEnumerable<UIElement> All()
    {
        yield return Section("Typography", Typography());
        yield return Section("Palette", Palette());
        yield return Section("Symbols", Symbols());
        yield return Section("Buttons", Buttons());
        foreach (var section in More()) yield return section;
    }

    // MARK: - Building blocks

    internal static FrameworkElement Section(string title, UIElement body)
    {
        var panel = new StackPanel { Margin = new Thickness(20, 16, 20, 8) };
        var heading = new TextBlock { Text = title, Margin = new Thickness(0, 0, 0, 10) };
        heading.SetResourceReference(FrameworkElement.StyleProperty, "Ui18Semibold");
        _ = panel.Children.Add(heading);
        _ = panel.Children.Add(body);
        return panel;
    }

    internal static FrameworkElement Row(string label, params UIElement[] items)
    {
        var row = new DockPanel { Margin = new Thickness(0, 0, 0, 10), LastChildFill = true };
        var caption = new TextBlock { Text = label, Width = 170, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.NoWrap, TextTrimming = TextTrimming.CharacterEllipsis };
        caption.SetResourceReference(FrameworkElement.StyleProperty, "Ui11");
        caption.SetResourceReference(TextBlock.ForegroundProperty, "LabelSecondaryBrush");
        DockPanel.SetDock(caption, Dock.Left);
        _ = row.Children.Add(caption);
        var wrap = new WrapPanel { VerticalAlignment = VerticalAlignment.Center };
        foreach (var item in items)
        {
            if (item is FrameworkElement element && element.Margin == default) element.Margin = new Thickness(0, 2, 12, 2);
            _ = wrap.Children.Add(item);
        }
        _ = row.Children.Add(wrap);
        return row;
    }

    internal static StackPanel Stack(params UIElement[] children)
    {
        var stack = new StackPanel();
        foreach (var child in children) _ = stack.Children.Add(child);
        return stack;
    }

    internal static TextBlock Text(string text, string style = "Ui13", string? brush = null)
    {
        var block = new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center };
        block.SetResourceReference(FrameworkElement.StyleProperty, style);
        if (brush is not null) block.SetResourceReference(TextBlock.ForegroundProperty, brush);
        return block;
    }

    /// <summary>The same control in each state: normal, hover, pressed, focused, disabled.</summary>
    internal static UIElement[] States(Func<Control> make)
    {
        var states = new List<UIElement>();
        foreach (var state in new[] { ForcedState.None, ForcedState.Hover, ForcedState.Pressed, ForcedState.Focused })
        {
            var control = make();
            Ui.SetForceState(control, state);
            states.Add(control);
        }
        var disabled = make();
        disabled.IsEnabled = false;
        states.Add(disabled);
        return [.. states];
    }

    internal static T Styled<T>(T element, string style) where T : FrameworkElement
    {
        element.SetResourceReference(FrameworkElement.StyleProperty, style);
        return element;
    }

    // MARK: - Sections

    private static UIElement Typography()
    {
        var stack = new StackPanel();
        foreach (var style in new[] { "Ui28Semibold", "Ui23Bold", "Ui20Bold", "Ui16Semibold", "Ui14Semibold", "Ui13Semibold", "Ui13", "Ui12Medium", "Ui12", "Ui11_5Medium", "Ui11", "Ui10", "Mono22Semibold", "Mono12_5", "Headline", "Caption" })
        {
            _ = stack.Children.Add(Row(style, Text("Vault keeps Steam accounts 0123456789", style)));
        }
        _ = stack.Children.Add(Row("Secondary / tertiary",
            Text("Secondary label", "Ui12", "LabelSecondaryBrush"),
            Text("Tertiary label", "Ui12", "LabelTertiaryBrush"),
            Text("Link color", "Ui12", "LinkBrush")));
        return stack;
    }

    private static UIElement Palette()
    {
        var wrap = new WrapPanel();
        foreach (var key in AppTheme.PaletteKeys())
        {
            var swatch = new Border { Width = 26, Height = 26, CornerRadius = new CornerRadius(6), BorderThickness = new Thickness(1) };
            swatch.SetResourceReference(Border.BackgroundProperty, key + "Brush");
            swatch.SetResourceReference(Border.BorderBrushProperty, "HairlineBrush");
            var label = Text(key, "Ui10", "LabelSecondaryBrush");
            label.Margin = new Thickness(6, 0, 0, 0);
            label.Width = 104;
            label.TextTrimming = TextTrimming.CharacterEllipsis;
            label.TextWrapping = TextWrapping.NoWrap;
            var item = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 6, 6) };
            _ = item.Children.Add(swatch);
            _ = item.Children.Add(label);
            _ = wrap.Children.Add(item);
        }
        return wrap;
    }

    private static UIElement Symbols()
    {
        var wrap = new WrapPanel();
        foreach (var name in SymbolTable.Names)
        {
            var cell = new StackPanel { Width = 136, Margin = new Thickness(0, 0, 4, 8), Orientation = Orientation.Horizontal };
            var icon = new SymbolIcon { Symbol = name, FontSize = 16, Margin = new Thickness(0, 0, 6, 0) };
            var bold = new SymbolIcon { Symbol = name, FontSize = 11, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 6, 0) };
            _ = cell.Children.Add(icon);
            _ = cell.Children.Add(bold);
            var label = Text(name, "Ui9Semibold", "LabelSecondaryBrush");
            label.TextWrapping = TextWrapping.Wrap;
            label.Width = 88;
            _ = cell.Children.Add(label);
            _ = wrap.Children.Add(cell);
        }
        return wrap;
    }

    private static UIElement Buttons()
    {
        static Control Push() => new Button { Content = "Cancel" };
        static Control Default() => new Button { Content = "Save", IsDefault = true };
        static Control Keyed(string style, object? content, string? icon = null)
        {
            var button = new Button { Content = content };
            if (icon is not null) Ui.SetIcon(button, icon);
            if (content is null) AutomationProperties.SetName(button, icon ?? style);
            return Styled(button, style);
        }
        var stack = new StackPanel();
        _ = stack.Children.Add(Row("Push (.bordered)", States(Push)));
        _ = stack.Children.Add(Row("Default (Return)", States(Default)));
        _ = stack.Children.Add(Row("Prominent", States(() => Keyed("ProminentButton", "Apply changes"))));
        _ = stack.Children.Add(Row("Push, sizes", SizedButton(UiControlSize.Mini), SizedButton(UiControlSize.Small), SizedButton(UiControlSize.Regular), SizedButton(UiControlSize.Large)));
        _ = stack.Children.Add(Row("Destructive", States(() => Keyed("DestructiveButton", "Delete"))));
        _ = stack.Children.Add(Row("Plain", States(() => Keyed("PlainButton", "Plain button", "star"))));
        _ = stack.Children.Add(Row("Borderless", States(() => Keyed("BorderlessButton", null, "plus.magnifyingglass"))));
        _ = stack.Children.Add(Row("Link", States(() => Keyed("LinkButton", "Open in File Explorer"))));
        _ = stack.Children.Add(Row("Quiet", States(() => Keyed("QuietButton", "Copy", "doc.on.doc"))));
        _ = stack.Children.Add(Row("Quiet prominent", States(() => Keyed("QuietProminentButton", "Sign in"))));
        _ = stack.Children.Add(Row("Footer link", States(() => Keyed("FooterLinkButton", "Settings", "gearshape"))));
        _ = stack.Children.Add(Row("Confirmation", States(() => Keyed("ConfirmationPrimaryButton", "Confirm"))));
        _ = stack.Children.Add(Row("", States(() => Keyed("ConfirmationSecondaryButton", "Cancel trade"))));
        _ = stack.Children.Add(Row("Toolbar", States(() => Keyed("ToolbarButton", null, "sidebar.left"))));
        _ = stack.Children.Add(Row("Icon", States(() => Keyed("IconButton", null, "doc.on.doc"))));
        _ = stack.Children.Add(Row("Chip", States(() => Keyed("ChipButton", "All"))));
        var selectedChip = Keyed("ChipButton", "Favorites");
        Ui.SetIsSelected(selectedChip, true);
        var selectedRow = Keyed("RowButton", "Selected row");
        selectedRow.Width = 180;
        Ui.SetIsSelected(selectedRow, true);
        _ = stack.Children.Add(Row("Selected", selectedChip, selectedRow));
        _ = stack.Children.Add(Row("Row", States(() => { var row = Keyed("RowButton", "Account row"); row.Width = 180; row.Height = 32; return row; })));
        return stack;
    }

    private static Button SizedButton(UiControlSize size)
    {
        // Centered, so the row does not stretch the small sizes to the large one's height.
        var button = new Button { Content = size.ToString(), VerticalAlignment = VerticalAlignment.Center };
        Ui.SetControlSize(button, size);
        return button;
    }
}

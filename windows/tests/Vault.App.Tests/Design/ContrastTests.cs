using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Shapes;
using Vault.App.Design;
using Vault.App.Tests.Support;

namespace Vault.App.Tests.Design;

/// <summary>
/// Legibility of the kit, without screenshots. Every control style is laid out in every state it defines
/// (normal, hover, pressed, focused, and its selected / checked / flagged variants; the states are driven
/// through <see cref="Ui.ForceState"/> and the templates' own trigger properties), on each surface the app puts
/// controls on. Then every <see cref="TextBlock"/>, <see cref="SymbolIcon"/> and text field in the visual tree is
/// measured: its effective foreground (with every opacity on the way) against the effective color behind it
/// (every fill under it composited, semi-transparent ones over what lies beneath, down to the surface; gradients
/// at their worst stop). Text needs WCAG 4.5:1 (3:1 when 18 px or larger and bold), icons and the outlines that
/// carry meaning (focus rings, field outlines, error outlines, checkbox and radio outlines) 3:1; a filled glyph
/// drawn under an outline glyph (the favorite star) is judged by its outline. Disabled states are exempt, but
/// must stay visibly different from the enabled ones (compared on the control whose state was set, not on its
/// sibling list items).
/// <para>
/// Hover and pressed cannot be produced without a pointer, so <see cref="EveryPointerTriggerHasAForcedTwin"/>
/// makes sure every IsMouseOver / IsPressed / IsHighlighted / IsDropDownOpen / IsMenuOpen / keyboard-focus
/// trigger has a ForceState twin that sets the same values: what is measured here is what the pointer shows.
/// Pairings that live where no test can lay them out (tooltips and toasts in popups and adorners) are in
/// <see cref="Table"/>. <see cref="EveryStyleThatColorsTextIsCovered"/> fails when a new style appears that
/// neither the samples nor the table cover.
/// </para>
/// </summary>
[Collection(WpfCollection.Name)]
public sealed class ContrastTests
{
    private const double TextMinimum = 4.5;
    private const double LargeTextMinimum = 3.0;
    private const double GraphicMinimum = 3.0;
    /// <summary>A disabled state must differ from the enabled one by at least this contrast (text or fill), or
    /// lose a fifth of its text contrast.</summary>
    private const double DisabledDistinct = 1.25;

    /// <summary>The surfaces the app puts controls on.</summary>
    public enum Surface
    {
        /// <summary>Window background: sheets, alerts, the Settings sections.</summary>
        Window,
        /// <summary>controlBackgroundColor: the details pane and the Settings window.</summary>
        Control,
        /// <summary>The sidebar.</summary>
        Sidebar,
        /// <summary>Palette.card on the details pane: the account editor's cards.</summary>
        Card,
    }

    [Theory]
    [InlineData(AppearanceMode.Light)]
    [InlineData(AppearanceMode.Dark)]
    public void EveryTextAndIconOnEveryControlIsLegible(AppearanceMode mode) => StaTest.Run(() =>
    {
        AppTheme.Apply(mode);
        try
        {
            var failures = new Failures();
            var measured = new Failures();
            foreach (var sample in Samples()) CheckSample(sample, failures, measured);
            // The failures, then every reading at its worst background, for review next to the gallery renders.
            var folder = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "vault-snap", "uikit-gallery");
            _ = System.IO.Directory.CreateDirectory(folder);
            System.IO.File.WriteAllLines(System.IO.Path.Combine(folder, $"contrast-{mode.ToString().ToLowerInvariant()}.txt"),
                [$"{failures.Count} failures", .. failures.Lines, "", $"{measured.Count} readings (worst background)", .. measured.Lines]);
            Assert.True(failures.Count == 0, $"{failures.Count} contrast failures ({mode}):\n" + string.Join("\n", failures.Lines.Take(200)));
        }
        finally
        {
            AppTheme.Apply(AppearanceMode.Light);
        }
    });

    [Theory]
    [InlineData(AppearanceMode.Light)]
    [InlineData(AppearanceMode.Dark)]
    public void TablePairingsAreLegible(AppearanceMode mode) => StaTest.Run(() =>
    {
        AppTheme.Apply(mode);
        try
        {
            var failures = new List<string>();
            foreach (var (name, foreground, background, minimum) in Table)
            {
                var window = Rgb.From(Find("WindowBackgroundBrush"));
                var behind = Rgb.Over(Find(background), window);
                var ink = Rgb.Over(Find(foreground), behind);
                var ratio = Rgb.Contrast(ink, behind);
                if (ratio < minimum) failures.Add($"{name}: {foreground} {ink} on {background} {behind} = {ratio:0.00} (needs {minimum:0.#})");
            }
            Assert.True(failures.Count == 0, string.Join("\n", failures));
        }
        finally
        {
            AppTheme.Apply(AppearanceMode.Light);
        }
    });

    [Fact]
    public void EveryStyleThatColorsTextIsCovered() => StaTest.Run(() =>
    {
        var covered = new HashSet<string>(Samples().SelectMany(s => s.Covers), StringComparer.Ordinal);
        foreach (var row in Table) _ = covered.Add(row.Name);
        var missing = KitStyles()
            .Where(s => typeof(Control).IsAssignableFrom(s.Style.TargetType) || SetsForeground(s.Style))
            .Select(s => s.Name)
            .Where(name => !covered.Contains(name) && !NoText.ContainsKey(name))
            .Order(StringComparer.Ordinal)
            .ToList();
        Assert.True(missing.Count == 0, "Styles the contrast test does not cover (add a sample, a table row or a NoText reason): " + string.Join(", ", missing));
    });

    [Fact]
    public void EveryPointerTriggerHasAForcedTwin() => StaTest.Run(() =>
    {
        var failures = new List<string>();
        foreach (var (name, style) in KitStyles())
        {
            if (NoText.ContainsKey(name)) continue;
            var triggers = TriggersOf(style).ToList();
            foreach (var trigger in triggers)
            {
                var conditions = Conditions(trigger);
                if (conditions.Any(c => c.SourceName is not null)) continue;
                foreach (var condition in conditions)
                {
                    if (ForcedFor(condition) is not ForcedState forced) continue;
                    var others = conditions.Where(c => !ReferenceEquals(c, condition)).Select(Describe).ToHashSet(StringComparer.Ordinal);
                    var wanted = SettersOf(trigger);
                    var twin = triggers.Any(t =>
                    {
                        var theirs = Conditions(t);
                        var forcedHere = theirs.Any(c => c.Property == Ui.ForceStateProperty && Equals(c.Value, forced));
                        var rest = theirs.Where(c => c.Property != Ui.ForceStateProperty).Select(Describe);
                        return forcedHere && rest.All(others.Contains) && wanted.IsSubsetOf(SettersOf(t));
                    });
                    if (!twin) failures.Add($"{name}: {string.Join(" & ", conditions.Select(Describe))} has no ForceState={forced} twin setting {string.Join(", ", wanted)}");
                }
            }
        }
        Assert.True(failures.Count == 0, string.Join("\n", failures));
    });

    // MARK: - Samples

    /// <summary>One control, the styles it stands for, its variants (each measured in every state) and the
    /// outlines in its template that carry meaning.</summary>
    private sealed record Sample(string[] Covers, Func<FrameworkElement> Make)
    {
        public (string Name, Action<FrameworkElement> Apply)[] Variants { get; init; } = [("", _ => { })];
        /// <summary>The element the states are applied to (a list item rather than its list).</summary>
        public Func<FrameworkElement, FrameworkElement>? Target { get; init; }
        public string[] Outlines { get; init; } = [];
        public bool StatesApply { get; init; } = true;
    }

    private static readonly (string Name, ForcedState Force, bool Disabled)[] States =
    [
        ("normal", ForcedState.None, false),
        ("hover", ForcedState.Hover, false),
        ("pressed", ForcedState.Pressed, false),
        ("focused", ForcedState.Focused, false),
        ("disabled", ForcedState.None, true),
    ];

    private static IEnumerable<Sample> Samples()
    {
        static FrameworkElement Btn(string? style, string? text = "Label", string? icon = "star")
        {
            var button = new Button { Content = text };
            if (icon is not null) Ui.SetIcon(button, icon);
            if (style is not null) button.SetResourceReference(FrameworkElement.StyleProperty, style);
            return button;
        }
        static FrameworkElement Styled(FrameworkElement element, string style)
        {
            element.SetResourceReference(FrameworkElement.StyleProperty, style);
            return element;
        }
        static (string, Action<FrameworkElement>) Variant(string name, Action<FrameworkElement> apply) => (name, apply);
        static (string, Action<FrameworkElement>) Selected() => ("selected", e => Ui.SetIsSelected(e, true));
        static (string, Action<FrameworkElement>) Sized(UiControlSize size) => (size.ToString(), e => Ui.SetControlSize(e, size));
        static FrameworkElement ItemOf(FrameworkElement list) => (FrameworkElement)((ItemsControl)list).Items[1]!;
        static ListBox Strip(string style, params string[] items)
        {
            var list = new ListBox();
            foreach (var item in items) _ = list.Items.Add(new ListBoxItem { Content = item });
            return (ListBox)Styled(list, style);
        }
        static FrameworkElement InMenu(FrameworkElement item)
        {
            var surface = new ContentControl { Content = new StackPanel { Width = 220, Children = { item } }, Focusable = false };
            surface.SetResourceReference(Control.TemplateProperty, "MenuSurface");
            return surface;
        }
        static FrameworkElement MenuItemOf(FrameworkElement surface) => (FrameworkElement)((StackPanel)((ContentControl)surface).Content).Children[0];
        static (string, Action<FrameworkElement>)[] Fields(bool error = true)
        {
            var variants = new List<(string, Action<FrameworkElement>)>
            {
                Variant("text", e => SetText(e, "main_account")),
                Variant("placeholder", e => Ui.SetPlaceholder(e, "Login name")),
            };
            if (error) variants.Add(Variant("error", e => { SetText(e, "not a port"); Ui.SetHasError(e, true); }));
            return [.. variants];
        }

        // Buttons
        yield return new Sample(["Button", "PushButton", "BorderedButton"], () => Btn(null))
        { Variants = [("", _ => { }), Sized(UiControlSize.Mini), Sized(UiControlSize.Small), Sized(UiControlSize.Large)] };
        yield return new Sample(["Button.IsDefault"], () => { var b = (Button)Btn(null); b.IsDefault = true; return b; });
        foreach (var style in new[] { "ProminentButton", "DestructiveButton", "PlainButton", "LinkButton", "QuietButton", "QuietProminentButton", "FooterLinkButton", "ConfirmationPrimaryButton", "ConfirmationSecondaryButton" })
            yield return new Sample([style], () => Btn(style));
        yield return new Sample(["BorderlessButton"], () => Btn("BorderlessButton", null, "plus.magnifyingglass"));
        foreach (var style in new[] { "ToolbarButton", "IconButton" })
            yield return new Sample([style], () => Btn(style, null, "sidebar.left")) { Variants = [("", _ => { }), Selected()] };
        yield return new Sample(["RowButton"], () => { var b = Btn("RowButton", "Account row", null); b.Width = 180; b.Height = 32; return b; })
        { Variants = [("", _ => { }), Selected(), Variant("copied", e => Ui.SetIsFlashed(e, true))] };
        yield return new Sample(["ChipButton"], () => Btn("ChipButton", "Favorites", null)) { Variants = [("", _ => { }), Selected()] };

        // Text input
        yield return new Sample(["TextBox", "RoundedTextBox"], () => new TextBox { Width = 170 }) { Variants = Fields(), Outlines = ["Chrome"] };
        yield return new Sample(["InsetTextBox"], () => Styled(new TextBox { Width = 170 }, "InsetTextBox")) { Variants = Fields(), Outlines = ["Chrome"] };
        yield return new Sample(["PlainTextBox"], () => Styled(new TextBox { Width = 170 }, "PlainTextBox")) { Variants = Fields() };
        yield return new Sample(["SearchField"], () => Styled(new TextBox { Width = 200 }, "SearchField"))
        { Variants = [Variant("empty", _ => { }), Variant("text", e => SetText(e, "steam"))] };
        yield return new Sample(["PasswordBox", "RoundedPasswordBox"], () => new PasswordBox { Width = 170 }) { Variants = Fields(error: false), Outlines = ["Chrome"] };
        yield return new Sample(["InsetPasswordBox"], () => Styled(new PasswordBox { Width = 170 }, "InsetPasswordBox")) { Variants = Fields(error: false), Outlines = ["Chrome"] };
        yield return new Sample(["PlainPasswordBox"], () => Styled(new PasswordBox { Width = 170 }, "PlainPasswordBox")) { Variants = Fields(error: false) };
        yield return new Sample(["MultilineTextBox"], () => Styled(new TextBox { Width = 240, Height = 56 }, "MultilineTextBox")) { Variants = Fields(error: false) };
        yield return new Sample(["SelectableText"], () => Styled(new TextBox { Text = "76561198000000000" }, "SelectableText"));

        // Toggles and pickers
        yield return new Sample(["CheckBox", "Checkbox"], () => new CheckBox { Content = "Remember" })
        {
            Variants = [Variant("off", _ => { }), Variant("on", e => ((CheckBox)e).IsChecked = true), Variant("mixed", e => { ((CheckBox)e).IsThreeState = true; ((CheckBox)e).IsChecked = null; })],
            Outlines = ["Box"],
        };
        yield return new Sample(["Switch"], () => Styled(new CheckBox { Content = "Launch at login" }, "Switch"))
        { Variants = [Variant("off", _ => { }), Variant("on", e => ((CheckBox)e).IsChecked = true)] };
        yield return new Sample(["RadioButton", "Radio"], () => new RadioButton { Content = "Direct", GroupName = Guid.NewGuid().ToString() })
        { Variants = [Variant("off", _ => { }), Variant("on", e => ((RadioButton)e).IsChecked = true)], Outlines = ["Circle"] };
        yield return new Sample(["Segmented", "SegmentItem"], () => Strip("Segmented", "System", "Light", "Dark"))
        {
            Target = ItemOf,
            Variants = [Variant("unselected", e => ((ListBox)e).SelectedIndex = 0), Variant("selected", e => ((ListBox)e).SelectedIndex = 1),
                Variant("list focused", e => { ((ListBox)e).SelectedIndex = 1; Ui.SetForceState(e, ForcedState.Focused); })],
        };
        yield return new Sample(["Stepper", "StepperArrow"], () => new Stepper { Header = "Port 8080", Minimum = 1, Maximum = 65535, Value = 8080 })
        {
            Variants = [("", _ => { }),
                Variant("up pressed", e => { _ = ((Control)e).ApplyTemplate(); Ui.SetForceState((DependencyObject)((Control)e).Template.FindName("PART_Up", (Control)e), ForcedState.Pressed); })],
        };
        yield return new Sample(["ColorWell"], () => new ColorWell { SelectedColor = ColorHex.Parse("#0A84FF") });

        // Menus and pop-up buttons
        yield return new Sample(["MenuItem", "ContextMenu"], () => InMenu(new MenuItem { Header = "Copy password", InputGestureText = "Ctrl+C" }))
        {
            Target = MenuItemOf,
            Variants = [("", _ => { }),
                Variant("checked", e => { var m = (MenuItem)MenuItemOf(e); m.IsCheckable = true; m.IsChecked = true; }),
                Variant("icon", e => Ui.SetIcon(MenuItemOf(e), "doc.on.doc")),
                Variant("submenu", e => _ = ((MenuItem)MenuItemOf(e)).Items.Add(new MenuItem { Header = "Farm" }))],
        };
        yield return new Sample(["ComboBox", "PopupButton"], () => new ComboBox { ItemsSource = new[] { "Every minute", "Every 5 minutes" }, SelectedIndex = 0, Width = 160 });
        yield return new Sample(["PopupItem"], () => InMenu(Styled(new ComboBoxItem { Content = "Every 5 minutes" }, "PopupItem")))
        { Target = MenuItemOf, Variants = [("", _ => { }), Variant("selected", e => ((ComboBoxItem)MenuItemOf(e)).IsSelected = true)] };
        yield return new Sample(["MenuButton"], () => new MenuButton { Content = "More", Menu = new ContextMenu() });
        yield return new Sample(["ToolbarMenuButton"], () => { var m = new MenuButton { Menu = new ContextMenu() }; Ui.SetIcon(m, "ellipsis.circle"); return Styled(m, "ToolbarMenuButton"); });
        yield return new Sample(["PushMenuButton"], () => Styled(new MenuButton { Content = "Add", Menu = new ContextMenu() }, "PushMenuButton"));

        // Lists, tabs and chips
        yield return new Sample(["ListBox", "List", "ListBoxItem", "Row"], () => Strip("List", "Main", "Trading", "Farm"))
        { Target = ItemOf, Variants = [("", _ => { }), Variant("selected", e => ((ListBox)e).SelectedIndex = 1), Variant("copied", e => Ui.SetIsFlashed(ItemOf(e), true))] };
        foreach (var (list, item) in new[] { ("PillTabs", "PillTab"), ("ChipList", "Chip"), ("SidebarNav", "SidebarNavItem") })
        {
            yield return new Sample([list, item], () =>
            {
                var strip = Strip(list, "General", "Security", "Network");
                foreach (ListBoxItem i in strip.Items) Ui.SetIcon(i, "gearshape");
                return strip;
            })
            { Target = ItemOf, Variants = [Variant("unselected", e => ((ListBox)e).SelectedIndex = 0), Variant("selected", e => ((ListBox)e).SelectedIndex = 1)] };
        }

        // Containers, rows and badges (no pointer states of their own)
        yield return new Sample(["SettingsSection"], () => Styled(new HeaderedContentControl { Header = "Security", Content = new TextBlock { Text = "Require Windows Hello", Margin = new Thickness(14) }, Width = 320 }, "SettingsSection")) { StatesApply = false };
        yield return new Sample(["SettingRow"], () => { var r = Styled(new HeaderedContentControl { Header = "Lock after", Content = new TextBlock { Text = "5 minutes" } }, "SettingRow"); Ui.SetDetail(r, "Vault locks itself."); return r; }) { StatesApply = false };
        yield return new Sample(["FormRow"], () => Styled(new HeaderedContentControl { Header = "Display name", Content = new TextBox { Text = "Main" } }, "FormRow")) { StatesApply = false };
        yield return new Sample(["DetailRow"], () => Styled(new HeaderedContentControl { Header = "Login", Content = new TextBlock { Text = "main_account" } }, "DetailRow")) { StatesApply = false };
        yield return new Sample(["StatusText"], () => Styled(new TextBlock { Text = "Browser running for Main" }, "StatusText")) { StatesApply = false };
        yield return new Sample(["ErrorText"], () => Styled(new TextBlock { Text = "The password is wrong." }, "ErrorText")) { StatesApply = false };
        yield return new Sample(["AmberBadge"], () => Styled(new ContentControl { Content = 3 }, "AmberBadge")) { StatesApply = false };
        yield return new Sample(["PendingBadge"], () => Styled(new ContentControl { Content = 12 }, "PendingBadge")) { StatesApply = false };
        yield return new Sample(["YellowCapsule"], () => { var c = Styled(new ContentControl { Content = "6d" }, "YellowCapsule"); Ui.SetIcon(c, "hourglass"); return c; })
        { StatesApply = false, Variants = [("", _ => { }), Sized(UiControlSize.Large)] };
        yield return new Sample(["CapsuleTag"], () => { var c = Styled(new ContentControl { Content = "Archived" }, "CapsuleTag"); Ui.SetIcon(c, "archivebox"); return c; }) { StatesApply = false };
        yield return new Sample(["DisclosureChevron"], () => Styled(new ToggleButton(), "DisclosureChevron"))
        { Variants = [Variant("collapsed", _ => { }), Variant("expanded", e => ((ToggleButton)e).IsChecked = true)] };

        // Kit buttons
        yield return new Sample(["ConfirmationsPill"], () => new ConfirmationsPill { AccountName = "Main" })
        {
            Variants = [Variant("count", e => ((ConfirmationsPill)e).Count = 2),
                Variant("count revealed", e => { ((ConfirmationsPill)e).Count = 2; ((ConfirmationsPill)e).IsRevealed = true; }),
                Variant("revealed", e => ((ConfirmationsPill)e).IsRevealed = true)],
        };
        yield return new Sample(["ConfirmationsButton"], () => new ConfirmationsButton { AccountName = "Main" })
        { Variants = [Variant("no count", _ => { }), Variant("count", e => ((ConfirmationsButton)e).Count = 3)] };
        yield return new Sample(["FavoriteButton"], () => new FavoriteButton())
        { Variants = [Variant("off", _ => { }), Variant("on", e => ((FavoriteButton)e).IsFavorite = true)] };

        // An alert as a sheet shows it: title, message, a destructive and a cancel button.
        yield return new Sample(["Alert"], () => Alerts.Build("Delete Main?", "The account moves to Deleted and can be restored any time.",
            Alerts.Arrange([AlertButton.Destructive("Delete"), AlertButton.Cancel()]))) { StatesApply = false };
    }

    /// <summary>Pairings no test can lay out: (what, foreground key, background key, minimum ratio). The background
    /// is composited over the window background.</summary>
    private static readonly (string Name, string Foreground, string Background, double Minimum)[] Table =
    [
        ("ToolTip", "LabelPrimaryBrush", "TooltipBackgroundBrush", TextMinimum),           // lives in a popup
        ("Toast", "LabelPrimaryBrush", "PopoverBackgroundBrush", TextMinimum),             // an adorner over the window
        ("Popover", "LabelPrimaryBrush", "PopoverBackgroundBrush", TextMinimum),           // a popup; screens fill it
        ("Popover secondary", "LabelSecondaryBrush", "PopoverBackgroundBrush", TextMinimum),
        ("Menu gesture", "LabelSecondaryBrush", "MenuBackgroundBrush", TextMinimum),
        // Status text in the screens (.foregroundStyle(.green) and .orange on a Text).
        ("Green text on window", "GreenTextBrush", "WindowBackgroundBrush", TextMinimum),
        ("Green text on control background", "GreenTextBrush", "ControlBackgroundBrush", TextMinimum),
        ("Green text on card", "GreenTextBrush", "CardBrush", TextMinimum),
        ("Green text on popover", "GreenTextBrush", "PopoverBackgroundBrush", TextMinimum),
        ("Green text on blue tint", "GreenTextBrush", "BlueTintBrush", TextMinimum),
        ("Green text on soft blue", "GreenTextBrush", "BlueSoftBrush", TextMinimum),
        ("Green text on its own tint", "GreenTextBrush", "GreenSoftBrush", TextMinimum),
        ("Orange text on window", "AmberTextBrush", "WindowBackgroundBrush", TextMinimum),
        ("Orange text on control background", "AmberTextBrush", "ControlBackgroundBrush", TextMinimum),
        ("Orange text on card", "AmberTextBrush", "CardBrush", TextMinimum),
        ("Orange text on popover", "AmberTextBrush", "PopoverBackgroundBrush", TextMinimum),
        ("Orange text on blue tint", "AmberTextBrush", "BlueTintBrush", TextMinimum),
        ("Orange text on soft blue", "AmberTextBrush", "BlueSoftBrush", TextMinimum),
        ("Orange text on its own tint", "AmberTextBrush", "OrangeSoftBrush", TextMinimum),
    ];

    /// <summary>Kit styles that color no text or icon a user has to read, and why.</summary>
    private static readonly Dictionary<string, string> NoText = new(StringComparer.Ordinal)
    {
        ["ScrollPage"] = "scroll bar page area",
        ["ScrollThumbVertical"] = "scroll bar thumb",
        ["ScrollThumbHorizontal"] = "scroll bar thumb",
        ["ScrollBar"] = "scroll bar",
        ["ScrollViewer"] = "scroll container",
        ["TextHost"] = "text field host, measured through its field",
        ["MenuScrollViewer"] = "menu scroll container",
        ["PopupToggle"] = "invisible click target of the pop-up button",
        ["SwatchButton"] = "a color swatch in the color well's picker",
        ["FilledButtonBase"] = "base style, measured through the styles based on it",
        ["ConfirmationButtonBase"] = "base style, measured through the styles based on it",
        ["TextInputBase"] = "base style, measured through the styles based on it",
        ["CapsuleBase"] = "base style, measured through the styles based on it",
        ["Separator"] = "a line",
        ["Divider"] = "a line",
        ["VerticalDivider"] = "a line",
        ["MenuItem.SeparatorStyleKey"] = "a line",
        ["ProgressBar"] = "a bar",
        ["CapsuleProgress"] = "a bar",
    };

    // MARK: - Measuring

    private sealed record Reading(string What, Rgb Ink, Rgb Behind, double Ratio, double Minimum)
    {
        /// <summary>Whether the element belongs to the control whose state was set (lists also hold siblings).</summary>
        public bool InTarget { get; init; }
    }

    /// <summary>Failures, one line per style, state and element, naming the surfaces it fails on and the worst one.</summary>
    private sealed class Failures
    {
        private readonly Dictionary<string, (List<Surface> Surfaces, string Detail, double Ratio)> byKey = new(StringComparer.Ordinal);

        public int Count => byKey.Count;

        public IEnumerable<string> Lines => byKey.Select(p => $"{p.Key} [{string.Join(", ", p.Value.Surfaces)}]: {p.Value.Detail}");

        public void Add(string key, Surface surface, string detail, double ratio = 0)
        {
            if (!byKey.TryGetValue(key, out var entry))
            {
                byKey[key] = ([surface], detail, ratio);
                return;
            }
            entry.Surfaces.Add(surface);
            if (ratio < entry.Ratio) byKey[key] = (entry.Surfaces, detail, ratio);
        }
    }

    private static void CheckSample(Sample sample, Failures failures, Failures measured)
    {
        var mode = AppTheme.Current;
        foreach (var (variantName, apply) in sample.Variants)
        {
            Dictionary<Surface, Dictionary<string, Reading>>? enabled = null;
            foreach (var (stateName, force, disabled) in sample.StatesApply ? States : States[..1])
            {
                var control = sample.Make();
                var card = new Border { Child = control, Padding = new Thickness(6) };
                var host = new Border { Child = card, Padding = new Thickness(6) };
                UiFonts.ApplyWindowDefaults(host);
                host.SetResourceReference(TextElement.ForegroundProperty, "LabelPrimaryBrush");
                apply(control);
                var target = sample.Target?.Invoke(control) ?? control;
                if (force != ForcedState.None) Ui.SetForceState(target, force);
                if (disabled) target.IsEnabled = false;
                host.Measure(new Size(420, double.PositiveInfinity));
                host.Arrange(new Rect(host.DesiredSize));
                host.UpdateLayout();

                var label = $"{mode} · {string.Join("/", sample.Covers.Take(1))}{(variantName.Length > 0 ? " " + variantName : "")} · {stateName}";
                var bySurface = new Dictionary<Surface, Dictionary<string, Reading>>();
                foreach (var surface in Enum.GetValues<Surface>())
                {
                    host.SetResourceReference(Border.BackgroundProperty, surface switch
                    {
                        Surface.Window => "WindowBackgroundBrush",
                        Surface.Sidebar => "SidebarBackgroundBrush",
                        _ => "ControlBackgroundBrush",
                    });
                    if (surface == Surface.Card) card.SetResourceReference(Border.BackgroundProperty, "CardBrush");
                    else card.ClearValue(Border.BackgroundProperty);

                    List<Reading> readings;
                    try
                    {
                        readings = Measure(host, sample.Outlines, target);
                    }
                    catch (InvalidOperationException error)
                    {
                        failures.Add(label, surface, error.Message);
                        continue;
                    }
                    var byWhat = new Dictionary<string, Reading>(StringComparer.Ordinal);
                    foreach (var reading in readings) byWhat.TryAdd(reading.What, reading);
                    bySurface[surface] = byWhat;
                    if (!disabled)
                    {
                        foreach (var r in readings)
                            measured.Add($"{label} · {r.What}", surface, $"{r.Ink} on {r.Behind} = {r.Ratio:0.00} (needs {r.Minimum:0.#})", r.Ratio);
                        foreach (var r in readings.Where(r => r.Ratio < r.Minimum))
                            failures.Add($"{label} · {r.What}", surface, $"{r.Ink} on {r.Behind} = {r.Ratio:0.00} (needs {r.Minimum:0.#})", r.Ratio);
                    }
                    else if (enabled is not null && enabled.TryGetValue(surface, out var before))
                    {
                        foreach (var (what, now) in byWhat)
                        {
                            if (!now.InTarget || what.StartsWith("outline", StringComparison.Ordinal) || !before.TryGetValue(what, out var was)) continue;
                            var distinct = Rgb.Contrast(was.Ink, now.Ink) >= DisabledDistinct || Rgb.Contrast(was.Behind, now.Behind) >= DisabledDistinct
                                || now.Ratio <= was.Ratio * 0.8;
                            if (!distinct) failures.Add($"{label} · {what}", surface, $"disabled {now.Ink} on {now.Behind} looks like enabled {was.Ink} on {was.Behind}");
                        }
                    }
                }
                if (stateName == "normal") enabled = bySurface;
            }
        }
    }

    /// <summary>Every legible thing in <paramref name="root"/>: text, icons, text in fields, and the named outlines.</summary>
    private static List<Reading> Measure(FrameworkElement root, string[] outlines, FrameworkElement target)
    {
        var readings = new List<Reading>();
        foreach (var element in Descendants(root))
        {
            if (!IsShown(element, root)) continue;
            var count = readings.Count;
            switch (element)
            {
                case TextBlock text when !string.IsNullOrWhiteSpace(text.Text):
                    readings.Add(Read(root, text, text.Foreground, $"text \"{Short(text.Text)}\"",
                        text.FontSize >= 18 && text.FontWeight.ToOpenTypeWeight() >= FontWeights.Bold.ToOpenTypeWeight() ? LargeTextMinimum : TextMinimum));
                    break;
                case SymbolIcon icon when !string.IsNullOrEmpty(icon.Symbol) && !HasOutline(icon, root):
                    readings.Add(Read(root, icon, icon.Foreground, $"icon {icon.Symbol}", GraphicMinimum));
                    break;
                case TextBox box when box.Text.Length > 0 && box.Template?.FindName("PART_ContentHost", box) is FrameworkElement content:
                    readings.Add(Read(root, content, box.Foreground, $"field text \"{Short(box.Text)}\"", TextMinimum));
                    break;
                case PasswordBox box when box.SecurePassword.Length > 0 && box.Template?.FindName("PART_ContentHost", box) is FrameworkElement content:
                    readings.Add(Read(root, content, box.Foreground, "password dots", TextMinimum));
                    break;
                case Border border when (border.Name == "Ring" || outlines.Contains(border.Name)) && border.BorderThickness.Left > 0 && border.BorderBrush is not null:
                    if (Rgb.Alpha(border.BorderBrush) > 0)
                        readings.Add(Read(root, border, border.BorderBrush, $"outline {border.Name}", GraphicMinimum, new Point(border.BorderThickness.Left / 2, border.ActualHeight / 2)));
                    break;
                case Shape shape when (shape.Name == "Ring" || outlines.Contains(shape.Name)) && shape.StrokeThickness > 0 && shape.Stroke is not null:
                    if (Rgb.Alpha(shape.Stroke) > 0)
                        readings.Add(Read(root, shape, shape.Stroke, $"outline {shape.Name}", GraphicMinimum, new Point(shape.StrokeThickness / 2, shape.ActualHeight / 2)));
                    break;
            }
            if (readings.Count > count && (element == target || element.IsDescendantOf(target)))
                readings[^1] = readings[^1] with { InTarget = true };
        }
        return readings;
    }

    /// <summary>
    /// A filled glyph drawn under an outline glyph named after it ("Star" under "StarOutline"): the outline
    /// carries the shape, so the fill is judged by its outline (which is measured) and not by itself.
    /// </summary>
    private static bool HasOutline(SymbolIcon icon, FrameworkElement root) =>
        icon.Parent is Panel panel && panel.Children.OfType<SymbolIcon>().Any(o => o.Name == icon.Name + "Outline" && IsShown(o, root));

    private static Reading Read(FrameworkElement root, FrameworkElement target, Brush? ink, string what, double minimum, Point? at = null)
    {
        if (ink is null) throw new InvalidOperationException($"{what} has no foreground");
        var local = at ?? new Point(target.ActualWidth / 2, target.ActualHeight / 2);
        var point = target.TransformToAncestor(root).Transform(local);
        Reading? worst = null;
        foreach (var (behind, color) in Compositor.Run(root, target, point, ink))
        {
            var ratio = Rgb.Contrast(color, behind);
            if (worst is null || ratio < worst.Ratio) worst = new Reading(what, color, behind, ratio, minimum);
        }
        return worst!;
    }

    /// <summary>
    /// Paints the tree in render order up to <c>target</c> at one point, as WPF does: each element's own fill,
    /// then its children, inside the opacity of every ancestor. Returns the color behind the target and the
    /// color of its ink there, once for each combination of gradient stops met on the way.
    /// </summary>
    private sealed class Compositor
    {
        private readonly Visual root;
        private readonly Visual target;
        private readonly Point point;
        private readonly Brush ink;
        private readonly Dictionary<GradientBrush, int> stops = [];
        private readonly List<GradientBrush> gradients = [];
        private Rgb behind;
        private Rgb inked;

        private Compositor(Visual root, Visual target, Point point, Brush ink)
        {
            this.root = root;
            this.target = target;
            this.point = point;
            this.ink = ink;
        }

        public static List<(Rgb Behind, Rgb Ink)> Run(Visual root, Visual target, Point point, Brush ink)
        {
            var compositor = new Compositor(root, target, point, ink);
            var results = new List<(Rgb, Rgb)>();
            for (var round = 0; round < 256; round++)
            {
                var start = Rgb.Black;
                if (!compositor.Paint(root, ref start)) throw new InvalidOperationException("the target is not in the tree");
                results.Add((compositor.behind, compositor.inked));
                // Next combination of gradient stops (an odometer over every gradient seen so far).
                var advanced = false;
                foreach (var gradient in compositor.gradients)
                {
                    var next = compositor.stops.GetValueOrDefault(gradient) + 1;
                    if (next < gradient.GradientStops.Count) { compositor.stops[gradient] = next; advanced = true; break; }
                    compositor.stops[gradient] = 0;
                }
                if (!advanced) break;
            }
            return results;
        }

        private bool Paint(Visual node, ref Rgb color)
        {
            if (node is UIElement element && element.Visibility != Visibility.Visible) return false;
            var opacity = node is UIElement e ? e.Opacity : 1.0;
            var start = color;
            if (ReferenceEquals(node, target))
            {
                if (node is TextBlock { Background: Brush own }) color = Over(own, color);
                behind = color;
                inked = Rgb.Lerp(color, Over(ink, color), opacity);
                return true;
            }
            PaintOwn(node, ref color);
            for (var i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
            {
                if (VisualTreeHelper.GetChild(node, i) is not Visual child || !Paint(child, ref color)) continue;
                behind = Rgb.Lerp(start, behind, opacity);
                inked = Rgb.Lerp(start, inked, opacity);
                return true;
            }
            color = Rgb.Lerp(start, color, opacity);
            return false;
        }

        private void PaintOwn(Visual node, ref Rgb color)
        {
            if (node is not FrameworkElement element || element.ActualWidth <= 0 || element.ActualHeight <= 0) return;
            var bounds = ReferenceEquals(node, root) ? new Rect(element.RenderSize) : node.TransformToAncestor(root).TransformBounds(new Rect(element.RenderSize));
            if (!bounds.Contains(point)) return;
            switch (node)
            {
                case Border border:
                    var t = border.BorderThickness;
                    var inner = new Rect(bounds.X + t.Left, bounds.Y + t.Top, Math.Max(0, bounds.Width - t.Left - t.Right), Math.Max(0, bounds.Height - t.Top - t.Bottom));
                    if (inner.Contains(point)) { if (border.Background is not null) color = Over(border.Background, color); }
                    else if (border.BorderBrush is not null) color = Over(border.BorderBrush, color);
                    break;
                case Panel { Background: Brush fill }:
                    color = Over(fill, color);
                    break;
                case TextBlock { Background: Brush fill }:
                    color = Over(fill, color);
                    break;
                case Ellipse ellipse when ellipse.Fill is not null:
                    var dx = (point.X - bounds.X - bounds.Width / 2) / (bounds.Width / 2);
                    var dy = (point.Y - bounds.Y - bounds.Height / 2) / (bounds.Height / 2);
                    if (dx * dx + dy * dy <= 1) color = Over(ellipse.Fill, color);
                    break;
                case Shape shape when shape.Fill is not null:
                    color = Over(shape.Fill, color);
                    break;
                case SwitchVisual or TileBase or Spinner or CountdownRing or Image or MediaElement:
                    throw new InvalidOperationException($"a {node.GetType().Name} is drawn behind {Describe(target)}; its colors cannot be composited, add the pairing to the table");
            }
        }

        private Rgb Over(Brush brush, Rgb under)
        {
            switch (brush)
            {
                case SolidColorBrush solid:
                    return Rgb.Over(solid.Color, solid.Opacity, under);
                case GradientBrush gradient when gradient.GradientStops.Count > 0:
                    if (!gradients.Contains(gradient)) gradients.Add(gradient);
                    return Rgb.Over(gradient.GradientStops[stops.GetValueOrDefault(gradient)].Color, gradient.Opacity, under);
                default:
                    throw new InvalidOperationException($"a {brush.GetType().Name} is painted behind {Describe(target)}; add the pairing to the table");
            }
        }

        private static string Describe(Visual visual) => visual is FrameworkElement { Name.Length: > 0 } named ? $"{visual.GetType().Name} {named.Name}" : visual.GetType().Name;
    }

    /// <summary>An opaque color with channels in 0…255, blended the way WPF blends (in sRGB, not linear).</summary>
    private readonly record struct Rgb(double R, double G, double B)
    {
        public static Rgb Black => new(0, 0, 0);

        public static Rgb From(Brush brush) => Over(brush, Black);

        public static Rgb Over(Brush brush, Rgb under) => brush is SolidColorBrush solid
            ? Over(solid.Color, solid.Opacity, under)
            : throw new InvalidOperationException($"{brush.GetType().Name} in the table");

        public static Rgb Over(Color color, double opacity, Rgb under)
        {
            var a = color.A / 255.0 * opacity;
            return new Rgb(under.R + (color.R - under.R) * a, under.G + (color.G - under.G) * a, under.B + (color.B - under.B) * a);
        }

        public static Rgb Lerp(Rgb from, Rgb to, double amount) =>
            new(from.R + (to.R - from.R) * amount, from.G + (to.G - from.G) * amount, from.B + (to.B - from.B) * amount);

        public static double Alpha(Brush brush) => brush is SolidColorBrush solid ? solid.Color.A * solid.Opacity : 1;

        /// <summary>WCAG 2 relative luminance.</summary>
        public double Luminance()
        {
            static double Channel(double c)
            {
                c /= 255;
                return c <= 0.04045 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
            }
            return 0.2126 * Channel(R) + 0.7152 * Channel(G) + 0.0722 * Channel(B);
        }

        public static double Contrast(Rgb a, Rgb b)
        {
            var (x, y) = (a.Luminance(), b.Luminance());
            return (Math.Max(x, y) + 0.05) / (Math.Min(x, y) + 0.05);
        }

        public override string ToString() => string.Create(CultureInfo.InvariantCulture,
            $"#{(int)Math.Round(R):X2}{(int)Math.Round(G):X2}{(int)Math.Round(B):X2}");
    }

    // MARK: - Tree and style helpers

    private static IEnumerable<FrameworkElement> Descendants(DependencyObject parent)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is FrameworkElement element) yield return element;
            foreach (var nested in Descendants(child)) yield return nested;
        }
    }

    private static bool IsShown(FrameworkElement element, FrameworkElement root)
    {
        if (element.ActualWidth <= 0 || element.ActualHeight <= 0) return false;
        for (DependencyObject? node = element; node is not null && !ReferenceEquals(node, root); node = VisualTreeHelper.GetParent(node))
        {
            if (node is UIElement ui && (ui.Visibility != Visibility.Visible || ui.Opacity <= 0)) return false;
        }
        return true;
    }

    private static void SetText(FrameworkElement field, string text)
    {
        if (field is TextBox box) box.Text = text;
        else ((PasswordBox)field).Password = text;
    }

    private static string Short(string text) => text.Length <= 24 ? text : text[..24] + "…";

    private static Brush Find(string key) => (Brush)Application.Current.FindResource(key);

    /// <summary>Every style the kit defines, by key (a type key is named after the type).</summary>
    private static List<(string Name, Style Style)> KitStyles()
    {
        var found = new Dictionary<string, Style>(StringComparer.Ordinal);
        void Walk(ResourceDictionary dictionary)
        {
            foreach (var merged in dictionary.MergedDictionaries) Walk(merged);
            foreach (var key in dictionary.Keys)
            {
                if (dictionary[key] is not Style style) continue;
                var name = key switch
                {
                    string text => text,
                    Type type => type.Name,
                    _ when ReferenceEquals(key, MenuItem.SeparatorStyleKey) => "MenuItem.SeparatorStyleKey",
                    _ => key.ToString() ?? "?",
                };
                found.TryAdd(name, style);
            }
        }
        Walk(new ResourceDictionary { Source = AppTheme.DesignKitUri });
        return [.. found.Select(p => (p.Key, p.Value))];
    }

    private static bool SetsForeground(Style style) =>
        style.Setters.OfType<Setter>().Any(s => s.Property == Control.ForegroundProperty || s.Property == TextBlock.ForegroundProperty || s.Property == TextElement.ForegroundProperty);

    /// <summary>The triggers of a style, its base styles, and every template they set.</summary>
    private static IEnumerable<TriggerBase> TriggersOf(Style style)
    {
        var templates = new List<FrameworkTemplate>();
        for (var s = style; s is not null; s = s.BasedOn)
        {
            foreach (var trigger in s.Triggers) yield return trigger;
            templates.AddRange(s.Setters.OfType<Setter>().Select(x => x.Value).OfType<FrameworkTemplate>());
            templates.AddRange(s.Triggers.SelectMany(SetterList).OfType<Setter>().Select(x => x.Value).OfType<FrameworkTemplate>());
        }
        foreach (var template in templates.Distinct().OfType<ControlTemplate>())
            foreach (var trigger in template.Triggers) yield return trigger;
    }

    private static List<Condition> Conditions(TriggerBase trigger) => trigger switch
    {
        Trigger t => [new Condition(t.Property, t.Value) { SourceName = t.SourceName }],
        MultiTrigger m => [.. m.Conditions],
        _ => [],
    };

    private static HashSet<string> SettersOf(TriggerBase trigger)
    {
        return SetterList(trigger).OfType<Setter>().Select(s => $"{s.TargetName ?? "self"}.{s.Property.Name}={ValueText(s.Value)}").ToHashSet(StringComparer.Ordinal);
    }

    private static IEnumerable<SetterBase> SetterList(TriggerBase trigger) => trigger switch
    {
        Trigger t => t.Setters,
        MultiTrigger m => m.Setters,
        _ => Enumerable.Empty<SetterBase>(),
    };

    private static string ValueText(object? value) => value switch
    {
        DynamicResourceExtension d => "{" + d.ResourceKey + "}",
        StaticResourceExtension s => "{" + s.ResourceKey + "}",
        System.Windows.Data.Binding b => "{Binding " + b.Path?.Path + "}",
        null => "null",
        _ when value.GetType().GetProperty("ResourceKey") is { } key => "{" + key.GetValue(value) + "}",
        _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? "?",
    };

    private static string Describe(Condition condition) => $"{condition.Property?.Name}={ValueText(condition.Value)}";

    /// <summary>The forced state that stands in for a condition the pointer or the keyboard produces.</summary>
    private static ForcedState? ForcedFor(Condition condition)
    {
        if (condition.Property is null || !Equals(condition.Value, true)) return null;
        if (condition.Property == UIElement.IsMouseOverProperty || condition.Property == MenuItem.IsHighlightedProperty
            || condition.Property == ComboBoxItem.IsHighlightedProperty) return ForcedState.Hover;
        if (condition.Property == ButtonBase.IsPressedProperty || condition.Property == ComboBox.IsDropDownOpenProperty
            || condition.Property == MenuButton.IsMenuOpenProperty) return ForcedState.Pressed;
        if (condition.Property == UIElement.IsKeyboardFocusWithinProperty || condition.Property == FocusRing.IsVisibleProperty) return ForcedState.Focused;
        return null;
    }
}

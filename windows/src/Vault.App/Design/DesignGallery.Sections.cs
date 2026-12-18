using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;

namespace Vault.App.Design;

/// <summary>The gallery sections for inputs, toggles, menus, lists, containers, the kit tiles and buttons, notices and the viewer.</summary>
internal static partial class DesignGallerySections
{
    internal static IEnumerable<UIElement> More()
    {
        yield return Section("Text input", Inputs());
        yield return Section("Toggles and pickers", Toggles());
        yield return Section("Menus and pop-up buttons", Menus());
        yield return Section("Lists, tabs and chips", Lists());
        yield return Section("Containers, rows and badges", Containers());
        yield return Section("Kit tiles and buttons", Kit());
        yield return Section("Progress, countdown and truncation", Visuals());
        yield return Section("Alerts and notices", Notices());
        yield return Section("Picture viewer", Viewer());
    }

    private static T With<T>(T element, Action<T> setup) where T : DependencyObject
    {
        setup(element);
        return element;
    }

    private static UIElement Inputs()
    {
        var stack = new StackPanel();
        _ = stack.Children.Add(Row("Rounded field", States(() => new TextBox { Text = "main_account", Width = 170 })));
        _ = stack.Children.Add(Row("Placeholder, error",
            With(new TextBox { Width = 170 }, t => Ui.SetPlaceholder(t, "Login name")),
            With(new TextBox { Width = 170, Text = "not a port" }, t => Ui.SetHasError(t, true))));
        _ = stack.Children.Add(Row("Inset field", States(() => Styled(new TextBox { Text = "Inset", Width = 170 }, "InsetTextBox"))));
        _ = stack.Children.Add(Row("Plain field", States(() => Styled(new TextBox { Text = "Plain title", Width = 170 }, "PlainTextBox"))));
        _ = stack.Children.Add(Row("Search field",
            Styled(new TextBox { Width = 200 }, "SearchField"),
            Styled(new TextBox { Width = 200, Text = "steam" }, "SearchField"),
            With(Styled(new TextBox { Width = 200, Text = "focused" }, "SearchField"), t => Ui.SetForceState(t, ForcedState.Focused))));
        _ = stack.Children.Add(Row("Password", States(() => new PasswordBox { Password = "hunter22", Width = 170 })));
        _ = stack.Children.Add(Row("Multiline, selectable",
            Styled(new TextBox { Text = "Notes about this account.\nA second line.", Width = 240, Height = 56 }, "MultilineTextBox"),
            Styled(new TextBox { Text = "76561198000000000 (select me)" }, "SelectableText")));
        return stack;
    }

    private static UIElement Toggles()
    {
        var stack = new StackPanel();
        _ = stack.Children.Add(Row("Checkbox", States(() => new CheckBox { Content = "Remember" })));
        _ = stack.Children.Add(Row("Checked, mixed",
            new CheckBox { Content = "Checked", IsChecked = true },
            new CheckBox { Content = "Mixed", IsThreeState = true, IsChecked = null },
            new CheckBox { Content = "Disabled on", IsChecked = true, IsEnabled = false },
            With(new CheckBox { Content = "Small", IsChecked = true }, c => Ui.SetControlSize(c, UiControlSize.Small))));
        _ = stack.Children.Add(Row("Switch", States(() => Styled(new CheckBox { Content = "Launch at login" }, "Switch"))));
        _ = stack.Children.Add(Row("Switch on, sizes",
            Styled(new CheckBox { Content = "On", IsChecked = true }, "Switch"),
            With(Styled(new CheckBox { Content = "Small", IsChecked = true }, "Switch"), c => Ui.SetControlSize(c, UiControlSize.Small)),
            With(Styled(new CheckBox { Content = "Mini", IsChecked = true }, "Switch"), c => Ui.SetControlSize(c, UiControlSize.Mini)),
            Styled(new CheckBox { Content = "Disabled", IsChecked = true, IsEnabled = false }, "Switch")));
        _ = stack.Children.Add(Row("Radio", new RadioButton { Content = "Direct", IsChecked = true, GroupName = "g" }, new RadioButton { Content = "Proxy", GroupName = "g" },
            With(new RadioButton { Content = "Focused", GroupName = "g2" }, r => Ui.SetForceState(r, ForcedState.Focused)),
            new RadioButton { Content = "Disabled", GroupName = "g3", IsEnabled = false }));
        var segmented = Styled(new ListBox { ItemsSource = new[] { "System", "Light", "Dark" }, SelectedIndex = 1, Width = 220 }, "Segmented");
        _ = stack.Children.Add(Row("Segmented", segmented, Styled(new ListBox { ItemsSource = new[] { "On", "Off" }, SelectedIndex = 0, Width = 120, IsEnabled = false }, "Segmented")));
        _ = stack.Children.Add(Row("Stepper", new Stepper { Header = "Port 8080", Minimum = 1, Maximum = 65535, Value = 8080 }, new Stepper { Header = "Disabled", IsEnabled = false }));
        _ = stack.Children.Add(Row("Color well", new ColorWell { SelectedColor = ColorHex.Parse("#0A84FF") }, new ColorWell { SelectedColor = ColorHex.Parse("#FF9F0A"), IsEnabled = false }));
        return stack;
    }

    private static UIElement Menus()
    {
        var items = new StackPanel { Width = 220 };
        _ = items.Children.Add(new MenuItem { Header = "Copy password", InputGestureText = "Ctrl+C" });
        _ = items.Children.Add(With(new MenuItem { Header = "Open browser", InputGestureText = "Ctrl+B" }, m => Ui.SetForceState(m, ForcedState.Hover)));
        _ = items.Children.Add(new MenuItem { Header = "Favorite", IsCheckable = true, IsChecked = true });
        _ = items.Children.Add(With(new Separator(), x => x.SetResourceReference(FrameworkElement.StyleProperty, MenuItem.SeparatorStyleKey)));
        _ = items.Children.Add(With(new MenuItem { Header = "Move to group" }, m => _ = m.Items.Add(new MenuItem { Header = "Farm" })));
        _ = items.Children.Add(new MenuItem { Header = "Delete…", IsEnabled = false });
        var surface = new ContentControl { Content = items, Focusable = false };
        surface.SetResourceReference(Control.TemplateProperty, "MenuSurface");

        var stack = new StackPanel();
        _ = stack.Children.Add(Row("Menu (inline)", surface));
        _ = stack.Children.Add(Row("Pop-up button", States(() => new ComboBox { ItemsSource = new[] { "Every minute", "Every 5 minutes" }, SelectedIndex = 0, Width = 160 })));
        _ = stack.Children.Add(Row("Menu buttons",
            new MenuButton { Content = "More", Menu = new ContextMenu() },
            With(new MenuButton { Menu = new ContextMenu() }, m => { _ = Styled(m, "ToolbarMenuButton"); Ui.SetIcon(m, "ellipsis.circle"); AutomationProperties.SetName(m, "More"); }),
            Styled(new MenuButton { Content = "Add", Menu = new ContextMenu() }, "PushMenuButton"),
            new MenuButton { Content = "Disabled", Menu = new ContextMenu(), IsEnabled = false }));
        return stack;
    }

    private static UIElement Lists()
    {
        var list = new ListBox { Width = 260, Height = 172 };
        foreach (var name in new[] { "Main", "Trading", "Farm 01 (hover)", "Farm 02 (focused)", "Farm 03 (copied)", "Farm 04" })
            _ = list.Items.Add(new ListBoxItem { Content = name, Height = 26, Margin = new Thickness(0, 0, 0, 2) });
        list.SelectedIndex = 1;
        Ui.SetForceState((ListBoxItem)list.Items[2], ForcedState.Hover);
        Ui.SetForceState((ListBoxItem)list.Items[3], ForcedState.Focused);
        Ui.SetIsFlashed((ListBoxItem)list.Items[4], true);
        var nav = Styled(new ListBox { Width = 180, SelectedIndex = 0 }, "SidebarNav");
        foreach (var (title, icon) in new[] { ("General", "gearshape"), ("Security", "lock.shield"), ("Network", "globe") })
            _ = nav.Items.Add(With(new ListBoxItem { Content = title }, i => Ui.SetIcon(i, icon)));
        nav.SelectedIndex = 0;

        var stack = new StackPanel();
        _ = stack.Children.Add(Row("List rows", list, nav));
        _ = stack.Children.Add(Row("Pill tabs", Styled(new ListBox { ItemsSource = new[] { "Account", "Utilities", "Network", "History" }, SelectedIndex = 0 }, "PillTabs")));
        _ = stack.Children.Add(Row("Chips", Styled(new ListBox { ItemsSource = new[] { "All", "Favorites", "Main", "Farm", "Trading", "Archived" }, SelectedIndex = 1, Width = 420 }, "ChipList")));
        return stack;
    }

    private static UIElement Containers()
    {
        var section = Styled(new HeaderedContentControl { Header = "Security", Width = 420 }, "SettingsSection");
        var rows = new StackPanel();
        _ = rows.Children.Add(Styled(new HeaderedContentControl { Header = "Require Windows Hello", Content = Styled(new CheckBox { IsChecked = true }, "Switch") }, "SettingRow"));
        _ = rows.Children.Add(new Separator());
        _ = rows.Children.Add(With(Styled(new HeaderedContentControl { Header = "Lock after", Content = new ComboBox { ItemsSource = new[] { "5 minutes" }, SelectedIndex = 0 } }, "SettingRow"),
            r => Ui.SetDetail(r, "Vault locks itself when you have not used it for this long.")));
        section.Content = rows;

        var card = Styled(new Border { Width = 360 }, "Card");
        var details = new StackPanel();
        _ = details.Children.Add(Styled(new HeaderedContentControl { Header = "Login", Content = Styled(new TextBox { Text = "main_account" }, "SelectableText") }, "DetailRow"));
        _ = details.Children.Add(Styled(new Rectangle(), "Hairline"));
        _ = details.Children.Add(Styled(new HeaderedContentControl { Header = "A very long label that truncates", Content = Text("Value", "Ui12") }, "DetailRow"));
        card.Child = details;

        var form = new StackPanel { Width = 360 };
        Grid.SetIsSharedSizeScope(form, true);
        _ = form.Children.Add(Styled(new HeaderedContentControl { Header = "Display name", Content = new TextBox() }, "FormRow"));
        _ = form.Children.Add(Styled(new HeaderedContentControl { Header = "Password", Content = new PasswordBox() }, "FormRow"));
        _ = form.Children.Add(Styled(new HeaderedContentControl { Header = "Group", Content = new ComboBox { ItemsSource = new[] { "No group" }, SelectedIndex = 0, HorizontalAlignment = HorizontalAlignment.Left } }, "FormRow"));

        var stack = new StackPanel();
        _ = stack.Children.Add(Row("Form (.columns)", form));
        _ = stack.Children.Add(Row("Settings section", section, Styled(new Border { Width = 200, Height = 80, Padding = new Thickness(12), Child = Text("Outlined card", "Ui12", "LabelSecondaryBrush") }, "OutlinedCard")));
        _ = stack.Children.Add(Row("Card with detail rows", card));
        _ = stack.Children.Add(Row("Badges",
            Styled(new ContentControl { Content = 3 }, "AmberBadge"),
            Styled(new ContentControl { Content = 12 }, "PendingBadge"),
            With(Styled(new ContentControl { Content = "6d" }, "YellowCapsule"), c => Ui.SetIcon(c, "hourglass")),
            With(Styled(new ContentControl { Content = "Trade hold · 6d left · ends Dec 23, 2026" }, "YellowCapsule"), c => { Ui.SetIcon(c, "hourglass"); Ui.SetControlSize(c, UiControlSize.Large); }),
            With(Styled(new ContentControl { Content = "Archived" }, "CapsuleTag"), c => Ui.SetIcon(c, "archivebox"))));
        _ = stack.Children.Add(Row("Usage bar", new ProgressBar { Width = 260, Value = 62 }, new ProgressBar { Width = 120, Value = 100 }));
        _ = stack.Children.Add(Row("Disclosure", States(() => Styled(new ToggleButton(), "DisclosureChevron")).Append(Styled(new ToggleButton { IsChecked = true }, "DisclosureChevron")).ToArray()));
        _ = stack.Children.Add(Row("Dividers", Styled(new Separator { Width = 200 }, "Divider"), Styled(new Separator { Height = 24 }, "VerticalDivider")));
        return stack;
    }

    private static UIElement Kit()
    {
        var logo = CloverLogo();
        var stack = new StackPanel();
        _ = stack.Children.Add(Row("Group tile",
            new GroupTile { Size = 18, Letter = GroupTile.LetterFor("Main"), Fill = new SolidColorBrush(ColorHex.Parse("#0A84FF")) },
            new GroupTile { Size = 18, Letter = GroupTile.LetterFor("farm"), Fill = new SolidColorBrush(ColorHex.Parse("#30D158")) },
            new GroupTile { Size = 18 },
            new GroupTile { Size = 18, Logo = logo },
            new GroupTile { Size = 18, Letter = "M", Fill = new SolidColorBrush(ColorHex.Parse("#FF375F")), IsDimmed = true },
            new GroupTile { Size = 18, Logo = logo, IsDimmed = true },
            new GroupTile { Size = 44, Logo = logo },
            new GroupTile { Size = 44, Letter = "T", Fill = new SolidColorBrush(ColorHex.Parse("#BF5AF2")) }));
        _ = stack.Children.Add(Row("Avatar, logo tile",
            new AvatarTile { Size = 36, Initials = "MA", Fill = new SolidColorBrush(ColorHex.Parse("#0A84FF")) },
            new AvatarTile { Size = 36, Initials = "F1" },
            new AvatarTile { Size = 36, Initials = "OL", Fill = new SolidColorBrush(ColorHex.Parse("#0A84FF")), IsArchived = true },
            new AccountLogoTile { Size = 28, Initials = "MA", Fill = new SolidColorBrush(ColorHex.Parse("#FF9F0A")) },
            new AccountLogoTile { Size = 28, Logo = logo },
            new AccountLogoTile { Size = 28, Logo = logo, IsArchived = true },
            new AccountLogoTile { Size = 44, Initials = "TR", Fill = new SolidColorBrush(ColorHex.Parse("#64D2FF")) }));
        _ = stack.Children.Add(Row("Confirmations pill",
            new ConfirmationsPill { Count = 2, AccountName = "Main" },
            With(new ConfirmationsPill { Count = 2, AccountName = "Main" }, p => Ui.SetForceState(p, ForcedState.Hover)),
            new ConfirmationsPill { Count = 2, IsRevealed = true, AccountName = "Main" },
            new ConfirmationsPill { Count = 0, IsRevealed = true, AccountName = "Main" },
            With(new ConfirmationsPill { Count = 0, IsRevealed = true, AccountName = "Main" }, p => Ui.SetForceState(p, ForcedState.Hover)),
            new ConfirmationsPill { Count = 2, IsRevealed = true, IsEnabled = false }));
        _ = stack.Children.Add(Row("Confirmations button", new ConfirmationsButton { Count = 3, AccountName = "Main" }, new ConfirmationsButton { AccountName = "Main" },
            With(new ConfirmationsButton { Count = 1 }, b => Ui.SetForceState(b, ForcedState.Focused)), new ConfirmationsButton { Count = 1, IsEnabled = false }));
        _ = stack.Children.Add(Row("Favorite", new FavoriteButton(), new FavoriteButton { IsFavorite = true },
            With(new FavoriteButton { IsFavorite = true }, b => Ui.SetForceState(b, ForcedState.Focused)), new FavoriteButton { IsEnabled = false }));
        return stack;
    }

    private static UIElement Visuals()
    {
        var stack = new StackPanel();
        _ = stack.Children.Add(Row("Spinner", new Spinner(), With(new Spinner(), s => Ui.SetControlSize(s, UiControlSize.Small)), With(new Spinner(), s => Ui.SetControlSize(s, UiControlSize.Mini))));
        _ = stack.Children.Add(Row("Countdown ring", new CountdownRing { Seconds = 22 }, new CountdownRing { Seconds = 12 }, new CountdownRing { Seconds = 3 }));
        _ = stack.Children.Add(Row("Truncation",
            new TrimmedText { Text = "a_really_long_login_name_that_does_not_fit", Width = 150 },
            new TrimmedText { Text = "a_really_long_login_name_that_does_not_fit", Width = 150, Truncation = TruncationMode.Middle },
            new TrimmedText { Text = "a_really_long_login_name_that_does_not_fit", Width = 150, Truncation = TruncationMode.Head },
            new TrimmedText { Text = "Shrinks before it truncates", Width = 150, MinimumScaleFactor = 0.7 }));
        return stack;
    }

    private static UIElement Notices()
    {
        var alert = new Border { CornerRadius = new CornerRadius(10), BorderThickness = new Thickness(1) };
        alert.SetResourceReference(Border.BackgroundProperty, "WindowBackgroundBrush");
        alert.SetResourceReference(Border.BorderBrushProperty, "MenuStrokeBrush");
        alert.Child = Alerts.Build("Delete Main?", "The account moves to Deleted and can be restored any time.",
            Alerts.Arrange([AlertButton.Destructive("Delete"), AlertButton.Cancel()]));
        var confirm = new Border { CornerRadius = new CornerRadius(10), BorderThickness = new Thickness(1) };
        confirm.SetResourceReference(Border.BackgroundProperty, "WindowBackgroundBrush");
        confirm.SetResourceReference(Border.BorderBrushProperty, "MenuStrokeBrush");
        confirm.Child = Alerts.Build("Move to a group with engine access?", "Main will join Farm. The Manager can use accounts in this group.",
            Alerts.Arrange([new AlertButton("Move"), AlertButton.Cancel()]));

        var stack = new StackPanel();
        _ = stack.Children.Add(Row("Alert (sheet content)", alert, confirm));
        _ = stack.Children.Add(Row("Status line", Styled(new TextBlock { Text = "Browser running for Main", Width = 220 }, "StatusText")));
        _ = stack.Children.Add(Row("Error", Styled(new TextBlock { Text = "The password is wrong. Try again.", Width = 220 }, "ErrorText")));
        return stack;
    }

    private static UIElement Viewer()
    {
        var picture = SamplePicture();
        var sheet = new Border { CornerRadius = new CornerRadius(10), BorderThickness = new Thickness(1), ClipToBounds = true };
        sheet.SetResourceReference(Border.BackgroundProperty, "WindowBackgroundBrush");
        sheet.SetResourceReference(Border.BorderBrushProperty, "MenuStrokeBrush");
        sheet.Child = new ImageViewerSheet(picture, "Screenshot.png", new Size(520, 360));
        var stack = new StackPanel();
        _ = stack.Children.Add(Row("Thumbnail", new ZoomablePicture { Source = picture, Title = "Screenshot.png", MaxPictureHeight = 120 }));
        _ = stack.Children.Add(Row("Viewer sheet", sheet));
        return stack;
    }

    /// <summary>A small vector logo (a four-leaf shape) standing in for a group's SVG.</summary>
    private static DrawingImage CloverLogo()
    {
        var leaves = Geometry.Parse("M12,12 C6,12 4,6 8,4 C10,3 12,5 12,8 C12,5 14,3 16,4 C20,6 18,12 12,12 Z M12,12 C12,18 6,20 4,16 C3,14 5,12 8,12 C5,12 3,10 4,8 C6,4 12,6 12,12 Z M12,12 C18,12 20,18 16,20 C14,21 12,19 12,16 C12,19 10,21 8,20 C4,18 6,12 12,12 Z M12,12 C12,6 18,4 20,8 C21,10 19,12 16,12 C19,12 21,14 20,16 C18,20 12,18 12,12 Z");
        var drawing = new GeometryDrawing(new SolidColorBrush(Color.FromRgb(0x30, 0xB0, 0x50)), null, leaves);
        var image = new DrawingImage(drawing);
        image.Freeze();
        return image;
    }

    /// <summary>A 640 × 400 gradient with a grid, standing in for a screenshot.</summary>
    private static BitmapSource SamplePicture()
    {
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            var gradient = new LinearGradientBrush(Color.FromRgb(0x1E, 0x3A, 0x5F), Color.FromRgb(0x6A, 0x9F, 0xD8), 30);
            dc.DrawRectangle(gradient, null, new Rect(0, 0, 640, 400));
            var line = new Pen(new SolidColorBrush(Color.FromArgb(0x40, 0xFF, 0xFF, 0xFF)), 1);
            for (var x = 0; x <= 640; x += 40) dc.DrawLine(line, new Point(x, 0), new Point(x, 400));
            for (var y = 0; y <= 400; y += 40) dc.DrawLine(line, new Point(0, y), new Point(640, y));
            dc.DrawEllipse(Brushes.White, null, new Point(320, 200), 60, 60);
        }
        var bitmap = new RenderTargetBitmap(640, 400, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        bitmap.Freeze();
        return bitmap;
    }
}

# Vault design kit (WPF)

Everything visual that is not a screen: palettes, fonts, text styles, control templates, symbols,
presentation (sheets, alerts, popovers, file dialogs, toasts), drag reordering, MVVM base classes and the
picture viewer. Screens use these and nothing else for look and feel. Open `new DesignGallery().Show()` to
see every style in every state, in both themes (it is also rendered to PNG by the tests).

All code lives in the `Vault.App.Design` namespace. In XAML:

```xml
xmlns:ui="clr-namespace:Vault.App.Design"
```

Use the prefix `ui`, never `d` (that one is the Blend designer namespace).

## Setup

`App.xaml` merges nothing: `AppTheme.Initialize` merges `Design/DesignKit.xaml` itself, so the app and the
tests load the kit the same way (see "App architecture" in `windows\PORTING.md`).

```csharp
// App.OnStartup, before the first window:
AppTheme.Initialize(this, AppTheme.ParseAppearance(preferences.Appearance)); // "system" | "light" | "dark"
// When the Appearance setting changes:
AppTheme.Apply(preferences.Appearance);
```

`AppTheme.Initialize` adds the palette, follows the Windows app mode and high contrast live, gives every
window the kit background, text color, font and text rendering, and sets the dark title bar through DWM.
A window created before `Initialize` (or never loaded) can call `AppTheme.Attach(window)`.

## Files

| File | What it holds |
|---|---|
| `DesignKit.xaml` | The one dictionary App.xaml merges: typography, metrics and every style dictionary below. |
| `Themes/Light.xaml`, `Themes/Dark.xaml` | The palettes: for each name `NameColor` and `NameBrush`, plus the `PopupShadow`, `ButtonShadow`, `KnobShadow` effects. High contrast is built in code from the system colors (`AppTheme.BuildHighContrast`). |
| `AppTheme.cs` | Palette switching, Windows theme and high-contrast following, dark title bar. |
| `UiFonts.cs`, `Typography.xaml`, `Fonts/` | Inter (bundled), the mono family, the named text styles, `ui:UiFonts.Font` spec. |
| `Metrics.xaml` | Corner radii, padding and spacing, animation durations. |
| `SymbolTable.cs`, `SymbolIcon.cs` | Every SF Symbol the app uses, drawn from Segoe Fluent Icons / MDL2 or vector paths. |
| `Styles/Buttons.xaml` | Every button style. |
| `Styles/Inputs.xaml` | Text fields, password fields, search field, multiline, selectable text. |
| `Styles/Toggles.xaml` | Checkbox, switch, radio, segmented picker, stepper, color well. |
| `Styles/Menus.xaml` | Context menus, menu items, tooltips, pop-up buttons (ComboBox), menu buttons. |
| `Styles/Lists.xaml` | Overlay scroll bars, list rows, pill tabs, chips, the settings page list. |
| `Styles/Containers.xaml` | Cards, settings sections and rows, form rows, detail rows, dividers, badges, progress bar, disclosure chevron, status and error text. |
| `Styles/Kit.xaml`, `KitButtons.cs`, `Tiles.cs` | DesignKit.swift: ConfirmationsPill, ConfirmationsButton, FavoriteButton, GroupTile, Avatar, AccountLogoTile. |
| `Controls.cs`, `Visuals.cs` | Stepper, MenuButton, ColorWell; switch drawing, spinner, countdown ring, `TrimmedText`. |
| `Ui.cs` | Attached properties: `ControlSize`, `Placeholder`, `Help`, `Detail`, `Icon`, `IsSelected`, `IsFlashed`, `HasError`, `CornerRadius`, `HoverBackground`, `PressedBackground`, `SecureText`, `ForceState`; `FocusRing`. |
| `ScrollAssist.cs` | Overlay scroll bar fading, pinned section headers, sideways wheel. |
| `Motion.cs` | `.snappy` timings and `Motion.To`, `ui:Motion.Rotation`. |
| `Sheets.cs`, `Alerts.cs`, `Popover.cs`, `Toast.cs`, `FileDialogs.cs` | Presentation. |
| `DragReorder.cs` | SidebarDrag.swift. |
| `Mvvm.cs`, `Converters.cs` | `ObservableObject`, `RelayCommand`, `AsyncRelayCommand`, `Debouncer`; value converters. |
| `ZoomableImageViewer.cs` | ZoomableImageViewer.swift: `ImageZoom`, `ImageZoomController`, `ZoomingImageScrollView`, `ImageViewerSheet`, `ZoomablePicture`. |
| `DesignGallery*.cs` | The gallery window. |

## Mapping: SwiftUI and AppKit to WPF

### Text and fonts

| Swift | WPF |
|---|---|
| `Text("…").font(.ui(12, .medium))` | `<TextBlock Text="…" Style="{StaticResource Ui12Medium}" />`. Every size and weight the app uses has a style: `Ui9Semibold` … `Ui28Semibold`; `_5` stands for a half point (`Ui11_5Medium`). |
| `.font(.mono(12.5))` | `Style="{StaticResource Mono12_5}"` (`Mono11`, `Mono17`, `Mono22Semibold`, `Mono32Bold`, `MonoBody`, `MonoTitle3`) |
| `.font(.headline)`, `.caption`, `.body` | `Headline`, `Caption`, `Body` |
| a size with no style | `ui:UiFonts.Font="ui 12.5 Semibold"` or `"mono 13 Tabular"` |
| `.foregroundStyle(.secondary)` / `.tertiary` | `Foreground="{DynamicResource LabelSecondaryBrush}"` / `LabelTertiaryBrush` |
| `.foregroundStyle(.red)`, `Palette.amber` … | `RedBrush`, `AmberBrush`, `GreenBrush`, `OrangeBrush`, `YellowBrush`, `TealBrush`, `BlueBrush`, `GrayBrush`, `AccentBrush` for icons, dots, bars and tints |
| red or amber **text** (`.foregroundStyle(.red)` on a `Text`, an amber count) | `RedTextBrush`, `AmberTextBrush`: readable shades that reach 4.5:1 on the window, sidebar and card backgrounds and on amber tints (`RedBrush` and `AmberBrush` text do not) |
| green or orange **text** (`.foregroundStyle(.green)` or `.orange` on a `Text`: "Copied", "Steam Guard active", notices) | `GreenTextBrush` for green, `AmberTextBrush` for orange: readable shades that reach 4.5:1 on the window, card and tinted backgrounds (`GreenBrush` and `OrangeBrush` stay for icons, dots and fills) |
| white text on a blue or red fill | `AccentFillBrush` (`AccentFillHoverBrush`, `AccentFillPressedBrush`) and `RedFillBrush` under `LabelOnAccentBrush`: white on `AccentBrush` or `RedBrush` is under 4.5:1 |
| `.monospacedDigit()` | `Typography.NumeralAlignment="Tabular"` (or `Tabular` in a font spec) |
| `.tracking(0.4)` | `<ui:TrimmedText Text="…" Tracking="0.4" />` |
| `.lineLimit(1).truncationMode(.tail)` | `TextTrimming="CharacterEllipsis" TextWrapping="NoWrap"` |
| `.truncationMode(.middle)` / `.head` | `<ui:TrimmedText Text="{Binding Login}" Truncation="Middle" />` |
| `.minimumScaleFactor(0.7)` | `<ui:TrimmedText MinimumScaleFactor="0.7" … />` |
| `.textSelection(.enabled)` | `<TextBox Style="{StaticResource SelectableText}" Text="{Binding Value, Mode=OneWay}" />` |
| `.multilineTextAlignment(.center)` | `TextAlignment="Center" TextWrapping="Wrap"` |
| `Label("Archived", systemImage: "archivebox")` | a button or capsule with `ui:Ui.Icon="archivebox"`, or a horizontal StackPanel of `ui:SymbolIcon` and `TextBlock` with spacing |

### Symbols

| Swift | WPF |
|---|---|
| `Image(systemName: "lock.shield")` | `<ui:SymbolIcon Symbol="lock.shield" />` (size and weight inherit from the font: `FontSize="13" FontWeight="Medium"`, or `Size="13"`) |
| `.font(.system(size: 9, weight: .bold))` on an image | `<ui:SymbolIcon Symbol="chevron.right" FontSize="9" FontWeight="Bold" />` |
| `.foregroundStyle(.tertiary)` on an image | `Foreground="{DynamicResource LabelTertiaryBrush}"` |
| an icon-only button | `<Button Style="{StaticResource IconButton}" ui:Ui.Icon="doc.on.doc" AutomationProperties.Name="Copy" ui:Ui.Help="Copy" />` |

`SymbolIcon` rejects a name that is not in `SymbolTable.cs`; a test fails if the Swift app uses a symbol the
table lacks. Add new symbols to the table, never draw them by hand in a screen.

### Buttons

| Swift | WPF |
|---|---|
| `Button("Cancel")` (`.bordered`, the default) | `<Button Content="Cancel" />` (implicit `PushButton`) |
| `.keyboardShortcut(.defaultAction)` | `IsDefault="True"` (the implicit style makes it prominent, as macOS does) |
| `.keyboardShortcut(.cancelAction)` | `IsCancel="True"` |
| `.buttonStyle(.borderedProminent)` | `Style="{StaticResource ProminentButton}"` |
| `.bordered` with `role: .destructive` | `Style="{StaticResource DestructiveButton}"` (the app's own destructive look: `DestructiveTextBrush` on `DestructiveFillBrush`) |
| `.buttonStyle(.plain)` | `Style="{StaticResource PlainButton}"` |
| `.buttonStyle(.borderless)` | `Style="{StaticResource BorderlessButton}"` |
| `.buttonStyle(.link)` | `Style="{StaticResource LinkButton}"` |
| `QuietButtonStyle()` / `(prominent: true)` | `QuietButton` / `QuietProminentButton` |
| `FooterLinkButtonStyle()` | `FooterLinkButton` |
| `ConfirmationButtonStyle(primary:)` | `ConfirmationPrimaryButton` / `ConfirmationSecondaryButton` |
| toolbar icon buttons | `ToolbarButton` (`ui:Ui.IsSelected` for the toggled state) |
| a whole row as a button with RowHighlight | `RowButton` (`ui:Ui.IsSelected`, `ui:Ui.IsFlashed` for the "copied" flash) |
| group chips as buttons | `ChipButton` |
| `.controlSize(.small)` / `.mini` / `.large` | `ui:Ui.ControlSize="Small"` (inherits to every control inside) |
| `.disabled(x)` | `IsEnabled="{Binding …, Converter={x:Static ui:Converters.Not}}"` or a command's CanExecute |
| `.help("…")` | `ui:Ui.Help="…"` (tooltip, also on disabled controls, and the UIA help text) |
| `.keyboardShortcut("n", modifiers: .command)` | a `KeyBinding` on the window: `<KeyBinding Key="N" Modifiers="Control" Command="{Binding AddCommand}" />`; ⌘ becomes Ctrl, ⌥⌘D becomes Ctrl+Shift+D |

```xml
<Button Style="{StaticResource QuietButton}" ui:Ui.Icon="doc.on.doc" Content="Copy"
        Command="{Binding CopyCommand}" ui:Ui.Help="Copy the code" />
```

### Text input

| Swift | WPF |
|---|---|
| `TextField("Login", text: $login)` with `.roundedBorder` | `<TextBox Text="{Binding Login, UpdateSourceTrigger=PropertyChanged}" ui:Ui.Placeholder="Login" />` |
| `.textFieldStyle(.plain)` | `Style="{StaticResource PlainTextBox}"` |
| the inset fields (radius 7, padding 7) | `InsetTextBox`, `InsetPasswordBox` |
| `SecureField` | `<PasswordBox ui:Ui.SecureText="{Binding Password, Mode=TwoWay}" ui:Ui.Placeholder="Password" />` |
| the search field | `<TextBox Style="{StaticResource SearchField}" Text="{Binding Query, UpdateSourceTrigger=PropertyChanged}" />` (magnifying glass, clear button, "Search" placeholder) |
| `TextEditor` | `MultilineTextBox` |
| invalid input (red outline) | `ui:Ui.HasError="True"` (Validation errors show the same) |
| `.onSubmit { }` | `<TextBox.InputBindings><KeyBinding Key="Enter" Command="{Binding SubmitCommand}" /></TextBox.InputBindings>` |
| `@FocusState` / `.focused($x)` | `FocusManager.FocusedElement="{Binding ElementName=Name}"` on the container, or `element.Focus()` from a `Loaded` handler |

### Toggles and pickers

| Swift | WPF |
|---|---|
| `Toggle(…).toggleStyle(.switch)` | `<CheckBox Style="{StaticResource Switch}" Content="Launch at login" IsChecked="{Binding LaunchAtLogin}" />` |
| `Toggle(…).toggleStyle(.checkbox)` | `<CheckBox Content="…" />` (implicit) |
| `Picker(…).pickerStyle(.segmented)` | `<ListBox Style="{StaticResource Segmented}" ItemsSource="{Binding Modes}" SelectedItem="{Binding Mode}" />` |
| `Picker` (menu, the macOS default) | `<ComboBox ItemsSource="…" SelectedItem="…" />` (implicit pop-up button) |
| `Picker(…).pickerStyle(.inline)` inside a `Menu` | checkable `MenuItem`s (`IsCheckable="True" IsChecked="{Binding …}"`), one per option |
| `RadioGroup` style choices | `<RadioButton GroupName="…" />` |
| `Stepper` | `<ui:Stepper Header="{Binding PortText}" Value="{Binding Port}" Minimum="1" Maximum="65535" />` |
| `ColorPicker` | `<ui:ColorWell SelectedColor="{Binding Color, Converter={x:Static ui:Converters.HexColor}}" />` |

### Menus

| Swift | WPF |
|---|---|
| `.contextMenu { Button(…) }` | `<FrameworkElement.ContextMenu><ContextMenu><MenuItem Header="Copy password" Command="…" /></ContextMenu></FrameworkElement.ContextMenu>` |
| `Menu { … } label: { Text("More") }` | `<ui:MenuButton Content="More"><ui:MenuButton.Menu><ContextMenu>…</ContextMenu></ui:MenuButton.Menu></ui:MenuButton>` |
| `.menuStyle(.borderlessButton).menuIndicator(.hidden)` with an icon | `<ui:MenuButton Style="{StaticResource ToolbarMenuButton}" ui:Ui.Icon="arrow.up.arrow.down" ShowsIndicator="False" AutomationProperties.Name="Sort accounts" />` |
| a bordered menu button | `Style="{StaticResource PushMenuButton}"` |
| `Divider()` in a menu | `<Separator />` |
| `Button("Delete", role: .destructive)` in a menu | `<MenuItem Header="Delete…" />` (macOS menus show destructive items normally) |

### Layout

| Swift | WPF |
|---|---|
| `VStack(alignment: .leading, spacing: 8)` | `<StackPanel>` with `Margin="0,0,0,8"` on every child but the last |
| `HStack(spacing: 6)` | `<StackPanel Orientation="Horizontal">` with `Margin="0,0,6,0"` on every child but the last |
| `HStack { a; Spacer(); b }` | `<DockPanel LastChildFill="True">` with `b` docked Right, or a `Grid` with columns `*` and `Auto` |
| `Spacer(minLength: 4)` | a `*` grid column with `MinWidth="4"` |
| `ZStack` | `<Grid>` (children overlap; later ones on top) |
| `.overlay(alignment: .top) { … }` | a later child in the same `Grid` with `VerticalAlignment="Top"` |
| `.background { … }` | an earlier child in the same `Grid` |
| `.padding(14)` / `.padding(.horizontal, 8)` | `Padding="14"` on a Border or Control, or `Margin` on the child / `Padding="8,0"` |
| `.frame(width: 104)` / `.frame(height: 24)` | `Width="104"` / `Height="24"` |
| `.frame(maxWidth: .infinity, alignment: .leading)` | `HorizontalAlignment="Stretch"` on the element and `HorizontalContentAlignment="Left"` / a `TextBlock` with `HorizontalAlignment="Stretch"` |
| `.frame(minHeight: 18)` | `MinHeight="18"` |
| `.fixedSize()` | `HorizontalAlignment="Left"` (or Center/Right) so the element takes its own width; `TextWrapping="NoWrap"` |
| `.fixedSize(horizontal: false, vertical: true)` | `TextWrapping="Wrap"` |
| `LazyVStack` in a `ScrollView` | `<ListBox>` or `<ItemsControl>` with `VirtualizingStackPanel` (the `List` style turns it on) |
| `LazyVStack(pinnedViews: .sectionHeaders)` | headers with `ui:ScrollAssist.IsPinnedHeader="True"` |
| `LazyVGrid(columns: [.flexible(), .flexible()], spacing: 12)` | `<UniformGrid Columns="2">` with `Margin="0,0,12,12"` on the items |
| `GeometryReader` | bind to `ActualWidth` / handle `SizeChanged` |
| `ScrollView` | `<ScrollViewer>` (implicit: overlay scroll bars that show while scrolling, on hover, or always if Windows says so) |
| `.scrollIndicators(.never)` | `VerticalScrollBarVisibility="Hidden"` |
| `Divider()` | `<Separator />` (implicit; `Style="{StaticResource VerticalDivider}"` in an HStack) |
| `Hairline()` | `<Rectangle Style="{StaticResource Hairline}" />` |
| `.clipShape(RoundedRectangle(cornerRadius: 6))` | `Border CornerRadius="6"` with a `Clip` (see `ZoomablePicture`), or `ui:Ui.CornerRadius` on kit controls |
| `.opacity(0.6)` | `Opacity="0.6"` |
| `.rotationEffect(.degrees(x ? 90 : 0))` | `ui:Motion.Rotation="90"` from a trigger (animated) |
| `.contentShape(Rectangle())` | `Background="Transparent"` so the whole area takes clicks |
| `withAnimation(.snappy(duration: 0.22))` | `Motion.To(element, property, value)` (0.22 s, `Motion.SnappyFast` 0.18 s); respects Windows' animation setting |

SwiftUI default spacing is 8 between stack children and 16 padding (`.padding()`); the resources
`SpacingDefault` (8) and the Thickness keys in `Metrics.xaml` (`SheetPadding` 20, `CardRowPadding`,
`SettingRowPadding`, `DetailsContentPadding`) hold the values the Swift code uses. Radii are in
`Metrics.xaml` too (`RadiusControl` 5 … `RadiusSheet` 10).

### Containers, rows and badges

| Swift | WPF |
|---|---|
| `section(title) { … }` (Settings) | `<HeaderedContentControl Style="{StaticResource SettingsSection}" Header="Security"><StackPanel>…</StackPanel></HeaderedContentControl>` |
| `setting(title, detail:) { control }` | `<HeaderedContentControl Style="{StaticResource SettingRow}" Header="Lock after" ui:Ui.Detail="…"><ComboBox … /></HeaderedContentControl>` |
| `Form { … }.formStyle(.columns)` | a `StackPanel Grid.IsSharedSizeScope="True"` of `<HeaderedContentControl Style="{StaticResource FormRow}" Header="Display name"><TextBox … /></HeaderedContentControl>` |
| `DetailRow(label) { … }` | `<HeaderedContentControl Style="{StaticResource DetailRow}" Header="Login">…</HeaderedContentControl>` |
| card backgrounds (`Palette.card`, radius 10) | `<Border Style="{StaticResource Card}">` / `OutlinedCard` |
| `AmberBadge(count:)` | `<ContentControl Style="{StaticResource AmberBadge}" Content="{Binding Pending}" />` |
| `PendingBadge(count:)` | `<ContentControl Style="{StaticResource PendingBadge}" Content="{Binding Pending}" />` |
| `TradeHoldBadge` (detailed) | `<ContentControl Style="{StaticResource YellowCapsule}" ui:Ui.Icon="hourglass" Content="{Binding Short}" />` (`ui:Ui.ControlSize="Large"`) |
| the "Archived" capsule | `<ContentControl Style="{StaticResource CapsuleTag}" ui:Ui.Icon="archivebox" Content="Archived" />` |
| the capsule usage bar | `<ProgressBar Value="{Binding Occupied}" Maximum="{Binding Slots}" />` (implicit) |
| `ProgressView()` with `.controlSize(.small)` | `<ui:Spinner ui:Ui.ControlSize="Small" />` |
| the Steam Guard ring | `<ui:CountdownRing Seconds="{Binding SecondsLeft}" />` |
| the sidebar chevron | `<ToggleButton Style="{StaticResource DisclosureChevron}" IsChecked="{Binding IsExpanded}" />` |
| `model.statusMessage` / `errorMessage` lines | `<TextBlock Style="{StaticResource StatusText}" />` / `ErrorText` |

### Lists and tabs

| Swift | WPF |
|---|---|
| account rows with `RowHighlight` | `<ListBox ItemsSource="{Binding Accounts}" SelectedItem="{Binding Selected}" />` (implicit row style: radius 8, hover and selection fills) |
| `DetailsTabBar` | `<ListBox Style="{StaticResource PillTabs}" ItemsSource="{Binding Tabs}" SelectedItem="{Binding Tab}" />` |
| `GroupChips` | `<ListBox Style="{StaticResource ChipList}" … />` |
| the Settings page list | `<ListBox Style="{StaticResource SidebarNav}">` with `ui:Ui.Icon` on each item |

### Kit tiles and buttons (DesignKit.swift, Views.swift)

The kit versions take plain values; the screen reads them from the model.

```xml
<ui:GroupTile Size="18" Letter="{Binding GroupName, Converter=…}" Fill="{Binding ColorHex, Converter={x:Static ui:Converters.HexBrush}}"
              Logo="{Binding LogoImage}" IsDimmed="{Binding IsLocked}" />
<ui:AvatarTile Size="36" Initials="{Binding Initials}" Fill="{Binding GroupColor}" IsArchived="{Binding Archived}" />
<ui:AccountLogoTile Size="28" Initials="…" Fill="…" Logo="…" IsArchived="…" />
<ui:ConfirmationsPill Count="{Binding Pending}" IsRevealed="{Binding IsHoveredOrSelected}" IsArchived="{Binding Archived}"
                      AccountName="{Binding DisplayName}" Command="{Binding OpenConfirmationsCommand}" IsEnabled="{Binding Unlocked}" />
<ui:ConfirmationsButton Count="{Binding Pending}" AccountName="{Binding DisplayName}" Command="…" />
<ui:FavoriteButton IsFavorite="{Binding IsFavorite}" Command="{Binding ToggleFavoriteCommand}" />
```

`GroupTile.LetterFor(name)` is Swift's first-letter rule (`"–"` for no group). Without `Fill` the tiles use
the ungrouped gray.

### Presentation

| Swift | WPF |
|---|---|
| `.sheet(isPresented:) { AddAccountSheet() }` | `var result = await SheetHost.Present(this, new AddAccountSheet()).Result;` |
| `@Environment(\.dismiss)` / `dismiss()` in a sheet | `SheetHost.Close(this, result)` from the sheet's content |
| `.confirmationDialog(title, …) { Button("Delete", role: .destructive) { … } } message: { … }` | `await Alerts.Show(owner, title, message, AlertButton.Destructive("Delete", Delete), AlertButton.Cancel())` |
| a yes/no confirmation | `if (await Alerts.Confirm(owner, "Clear change history?", message, "Clear change history", destructive: true)) …` |
| `.onChange(of: unlocked) { confirm = false }` | pass a `CancellationToken` as `dismiss` and cancel it on lock |
| `NSAlert` with OK | `await Alerts.ShowMessage(owner, "Account browser", error)` |
| `.popover(isPresented:)` | `var popover = Popover.Show(anchorButton, content);` (closes on outside click and Escape) |
| `NSOpenPanel` | `FileDialogs.Open(owner, new OpenFileOptions { Title = "Import", Message = "…", OkLabel = "Import", CanChooseDirectories = true, AllowsMultipleSelection = true })` |
| `NSSavePanel` | `FileDialogs.Save(owner, new SaveFileOptions { FileName = "Main.maFile", Message = "…" })` |
| `allowedContentTypes: [.svg]` | `Types = [FileType.Svg]` (`Application`, `VaultArchive`, `MaFile`, or `new FileType("Name", "ext")`) |
| a transient confirmation with no status line | `Toast.Show(window, "Copied")` |

Sheets are attached to the top of the owner window, which is dimmed and takes no input meanwhile; one sheet
per window, later ones wait. Escape and Enter reach the sheet's `IsCancel` and `IsDefault` buttons. Alerts
put the buttons in Windows order (actions, then Cancel on the right); a destructive action is never the
default button.

### Drag to reorder (SidebarDrag.swift)

```xml
<ListBox ui:DragReorder.Controller="{Binding Drag}" …>
  <!-- in the row template -->
  <Grid ui:DragReorder.DragItem="{Binding Id}" ui:DragReorder.DropKey="{Binding Key}"
        ui:DragReorder.DropTarget="{Binding}" />
```

The view model owns a `DragReorder` and sets `Resolve` to the SidebarDropDelegate rules (a
`DropQuery` in, a `DropResolution` with the indicator and the action out). The kit draws the insertion
lines and sets `ui:DragReorder.IsDropInto` on a header that would receive the drop. `DragReorder.LiveMove`
is the Groups editor's live reorder.

### Picture viewer

```xml
<ui:ZoomablePicture Source="{Binding Thumbnail}" Title="{Binding FileName}" MaxPictureHeight="180" />
```

Click opens `ImageViewerSheet` (Ctrl+= Ctrl+− Ctrl+0 Ctrl+9, Ctrl or Alt with the wheel, pinch, drag,
double-click; Enter is Done, Escape closes).

## Binding rules

- In the app, observable classes derive from `ModelObject` (see "App architecture" in `windows\PORTING.md`,
  which overrides this list where they differ). The kit's own `ObservableObject` works the same way: properties are set with `SetProperty(ref field, value)`;
  `@Published` becomes such a property, `didSet` the overload with a callback.
- Buttons bind to commands: `RelayCommand` for synchronous work, `AsyncRelayCommand` for anything that
  awaits (it cannot run twice at once, disables its buttons while running, exposes `IsRunning` for a
  spinner and never swallows an exception: it goes to `onError` or to the dispatcher).
- Text fields that filter or save as you type use `UpdateSourceTrigger=PropertyChanged` and a `Debouncer`
  in the view model, never a timer in the view.
- Passwords bind through `ui:Ui.SecureText`, never through a plain `TextBox`.
- Colors stored as hex strings bind through `Converters.HexBrush` / `HexColor` (Swift's `Color(hex:)` rules).
- Visibility: `Converters.Visible` (true → Visible), `Collapsed`, `VisibleIfPresent`, `VisibleIfEmpty`,
  `VisibleIfPositive`; `Not` for inverted booleans.
- One-way bindings for read-only text (`Mode=OneWay` on `SelectableText`, whose Text would otherwise be two-way).

## Screen rules

- Colors and brushes: `{DynamicResource NameBrush}` only, so theme switches repaint live. Never a hex
  color, `Brushes.X`, or `{StaticResource}` for a palette entry. In code: `SetResourceReference`.
- Fonts: a named text style or `ui:UiFonts.Font`; never a `FontFamily` by name. Never define an implicit
  `TextBlock` style (it would restyle every template).
- Icons: `ui:SymbolIcon` and `ui:Ui.Icon` with SF Symbol names from the table.
- Names: `x:Name` in PascalCase after what the element is for (`LoginField`, `SaveButton`, `AccountList`);
  only name what code-behind or tests need.
- Accessibility: every icon-only button gets `AutomationProperties.Name` (the Swift `accessibilityLabel`,
  or its `.help` text). Decorative icons stay unnamed: an unnamed `SymbolIcon` and the kit tiles are not
  exposed as controls, which is what `.accessibilityHidden(true)` does.
- Keyboard: every action reachable by keyboard; default and cancel buttons set; shortcuts as `KeyBinding`s
  with ⌘ → Ctrl.
- Never block the UI thread: file, network and vault work runs in `AsyncRelayCommand`s or `Task.Run`;
  modal file dialogs are the only waits.
- Selectable values (logins, codes, ids) use `SelectableText`; it is not a tab stop, like macOS text.
- Strings are the Swift strings, with ⌘ → Ctrl, Mac → PC, Finder → File Explorer, menu bar → system tray.
- Look at the screen in both themes (`DesignGallery`'s switcher works for any window: `AppTheme.Apply`).

## Deviations from the Mac app

- The accent is the fixed Mac blue (#007AFF light, #0A84FF dark), not the Windows accent color.
- Alerts are sheets with Windows button order. An alert with only OK also closes with Escape.
- Sheets cannot be closed with Alt+F4 (as Cmd+W does nothing on a macOS sheet).
- Popovers have no arrow.
- Scroll bars overlay the content like macOS; they show while scrolling, on hover, or always when Windows'
  "Always show scrollbars" is on.
- Pictures: 100 % is one image pixel per screen pixel (`ImageZoom.NaturalSize`); Preview uses the image's
  DPI, so a 72-dpi picture opens smaller here on a high-DPI screen than on a Retina Mac.
- The wheel zooms with Ctrl or Alt (⌘ or ⌥ on the Mac), e^(notches × 0.1) per notch.
- Push buttons get a light hover fill, which macOS does not have, so a pointer over a button is visible.
- Contrast: every text and icon on every control reaches WCAG 4.5:1 (3:1 for icons, outlines and focus
  rings) in every state and both themes; `ContrastTests` checks it. Where the Mac colors fall short the kit
  differs: secondary text is 60 % (macOS 50–55 %), tertiary 40–48 %, placeholders use the secondary color,
  field, checkbox and radio outlines are darker, the focus ring is opaque, white text sits on `AccentFill`
  (a deeper blue than the accent), the destructive button is the red-tinted `ConfirmationButtonStyle(primary:
  false)` look rather than red text on grey, and the yellow favorite star has a darker outline in light mode.
  Pressed states darken the fill instead of fading the title.
- File dialogs that accept files or folders show a "Use this folder" button.

using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using Microsoft.Win32;

namespace Vault.App.Design;

/// <summary>
/// The appearance preference, with the raw values of the Swift <c>VaultPreferences.Appearance</c>
/// ("system", "light", "dark"). <see cref="AppTheme.Apply(string)"/> takes the raw value directly.
/// </summary>
public enum AppearanceMode { System, Light, Dark }

/// <summary>The palette in use. High contrast wins over the appearance preference, as Windows expects.</summary>
public enum ThemeVariant { Light, Dark, HighContrast }

/// <summary>
/// Loads the design kit into the application and swaps the light, dark and high-contrast palettes at
/// run time. On the Mac, <c>NSApplication.appearance</c> is nil (follow the system), aqua or darkAqua;
/// here the same three choices pick a palette dictionary, follow the Windows app mode
/// ("Choose your app mode") when set to System, and react when the user changes it in Windows
/// Settings while Vault runs. Every brush is used through DynamicResource, so a switch repaints
/// everything at once. Windows also get the dark title bar that matches the palette.
/// </summary>
public static class AppTheme
{
    /// <summary>The kit's resources (typography, metrics, control styles). The palette is merged separately.</summary>
    public static readonly Uri DesignKitUri = new("pack://application:,,,/Vault;component/Design/DesignKit.xaml", UriKind.Absolute);
    public static readonly Uri LightPaletteUri = new("pack://application:,,,/Vault;component/Design/Themes/Light.xaml", UriKind.Absolute);
    public static readonly Uri DarkPaletteUri = new("pack://application:,,,/Vault;component/Design/Themes/Dark.xaml", UriKind.Absolute);

    /// <summary>The key every palette dictionary carries; its value is the variant's name.</summary>
    public const string VariantKey = "Vault.Theme.Variant";

    private static bool initialized;
    private static ResourceDictionary? lightPalette;
    private static ResourceDictionary? darkPalette;

    /// <summary>The preference last passed to <see cref="Apply(AppearanceMode)"/>.</summary>
    public static AppearanceMode Mode { get; private set; } = AppearanceMode.System;

    /// <summary>The palette in use.</summary>
    public static ThemeVariant Current { get; private set; } = ThemeVariant.Light;

    /// <summary>True when the dark palette is in use.</summary>
    public static bool IsDark => Current == ThemeVariant.Dark;

    /// <summary>Raised on the UI thread after the palette changed.</summary>
    public static event EventHandler? Changed;

    /// <summary>Whether Windows asks apps for dark mode. Replaced by tests; reads the registry by default.</summary>
    internal static Func<bool> SystemUsesDarkTheme { get; set; } = ReadSystemUsesDarkTheme;

    /// <summary>Whether high contrast is on. Replaced by tests; asks WPF by default.</summary>
    internal static Func<bool> HighContrastEnabled { get; set; } = () => SystemParameters.HighContrast;

    /// <summary>
    /// Merges the design kit and the palette into <paramref name="application"/>'s resources and starts
    /// following system changes. Call once from <c>App.OnStartup</c> (or the App constructor), before the
    /// first window is created. Safe to call again.
    /// </summary>
    public static void Initialize(Application application, AppearanceMode mode = AppearanceMode.System)
    {
        ArgumentNullException.ThrowIfNull(application);
        var merged = application.Resources.MergedDictionaries;
        if (!merged.Any(d => d.Source == DesignKitUri))
            merged.Add(new ResourceDictionary { Source = DesignKitUri });
        if (!initialized)
        {
            initialized = true;
            FocusRing.Register();
            Ui.EnsureRegistered();
            ScrollAssist.Register();
            EventManager.RegisterClassHandler(typeof(Window), FrameworkElement.LoadedEvent, new RoutedEventHandler(OnWindowLoaded));
            SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
            SystemParameters.StaticPropertyChanged += OnSystemParameterChanged;
            application.Exit += (_, _) =>
            {
                SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
                SystemParameters.StaticPropertyChanged -= OnSystemParameterChanged;
            };
        }
        Apply(mode);
    }

    /// <summary>Applies the Swift raw value of <c>VaultPreferences.Appearance</c>. Anything unknown means System.</summary>
    public static void Apply(string? appearanceRawValue) => Apply(ParseAppearance(appearanceRawValue));

    /// <summary>Swaps the palette for <paramref name="mode"/>. Must run on the UI thread.</summary>
    public static void Apply(AppearanceMode mode)
    {
        Mode = mode;
        Refresh();
    }

    /// <summary>"system", "light" or "dark" (Swift raw values) to the mode; anything else is System.</summary>
    public static AppearanceMode ParseAppearance(string? rawValue) => rawValue switch
    {
        "light" => AppearanceMode.Light,
        "dark" => AppearanceMode.Dark,
        _ => AppearanceMode.System,
    };

    /// <summary>Which palette a preference shows, given the Windows settings.</summary>
    public static ThemeVariant Resolve(AppearanceMode mode, bool systemDark, bool highContrast)
    {
        if (highContrast) return ThemeVariant.HighContrast;
        return mode switch
        {
            AppearanceMode.Light => ThemeVariant.Light,
            AppearanceMode.Dark => ThemeVariant.Dark,
            _ => systemDark ? ThemeVariant.Dark : ThemeVariant.Light,
        };
    }

    /// <summary>Re-reads the Windows settings and applies the resulting palette if it changed.</summary>
    public static void Refresh()
    {
        var variant = Resolve(Mode, SystemUsesDarkTheme(), HighContrastEnabled());
        var application = Application.Current;
        var changed = variant != Current;
        Current = variant;
        if (application is not null) InstallPalette(application.Resources, variant);
        UpdateAllWindows();
        if (changed || variant == ThemeVariant.HighContrast) Changed?.Invoke(null, EventArgs.Empty);
    }

    /// <summary>Replaces the palette dictionary in <paramref name="resources"/>, or adds it first.</summary>
    internal static void InstallPalette(ResourceDictionary resources, ThemeVariant variant)
    {
        var palette = PaletteFor(variant);
        var merged = resources.MergedDictionaries;
        for (var i = 0; i < merged.Count; i++)
        {
            if (!merged[i].Contains(VariantKey)) continue;
            if (!ReferenceEquals(merged[i], palette)) merged[i] = palette;
            return;
        }
        // First in the list, so a dictionary merged later (a screen's own) can still override a brush.
        merged.Insert(0, palette);
    }

    /// <summary>The palette dictionary for a variant. Light and dark are loaded once; high contrast is rebuilt
    /// each time, because its colors are the user's current system colors.</summary>
    public static ResourceDictionary PaletteFor(ThemeVariant variant) => variant switch
    {
        ThemeVariant.Light => lightPalette ??= new ResourceDictionary { Source = LightPaletteUri },
        ThemeVariant.Dark => darkPalette ??= new ResourceDictionary { Source = DarkPaletteUri },
        _ => BuildHighContrast(),
    };

    /// <summary>
    /// The high-contrast palette: the same keys, built from the user's high-contrast system colors. Tints
    /// and fills that only shade a surface become transparent; outlines become visible text-colored lines;
    /// selection and accent use the system highlight, as Windows' own controls do.
    /// </summary>
    public static ResourceDictionary BuildHighContrast()
    {
        var dictionary = new ResourceDictionary { [VariantKey] = nameof(ThemeVariant.HighContrast) };
        foreach (var key in PaletteKeys())
        {
            var color = HighContrastColor(key);
            dictionary[key + "Color"] = color;
            var brush = new SolidColorBrush(color);
            brush.Freeze();
            dictionary[key + "Brush"] = brush;
        }
        foreach (var effect in new[] { "PopupShadow", "ButtonShadow", "KnobShadow" })
        {
            var none = new DropShadowEffect { Opacity = 0, BlurRadius = 0, ShadowDepth = 0 };
            none.Freeze();
            dictionary[effect] = none;
        }
        return dictionary;
    }

    /// <summary>The color names every palette defines (without the Color/Brush suffix), read from the light palette.</summary>
    public static IReadOnlyList<string> PaletteKeys()
    {
        var light = PaletteFor(ThemeVariant.Light);
        return light.Keys.OfType<string>()
            .Where(k => k.EndsWith("Brush", StringComparison.Ordinal))
            .Select(k => k[..^"Brush".Length])
            .OrderBy(k => k, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>The system color a palette entry takes in high contrast.</summary>
    internal static Color HighContrastColor(string key) => key switch
    {
        "LabelPrimary" or "LabelSecondary" or "LabelTertiary" or "LabelOnYellow" => SystemColors.WindowTextColor,
        "LabelDisabled" => SystemColors.GrayTextColor,
        "LabelOnAccent" => SystemColors.HighlightTextColor,
        "WindowBackground" or "ControlBackground" or "SidebarBackground" or "PopoverBackground"
            or "MenuBackground" or "TooltipBackground" or "CheckFill" or "SegmentTrack" => SystemColors.WindowColor,
        "ButtonFill" or "ButtonFillHover" or "ButtonFillPressed" or "DestructiveFill" or "DestructiveFillHover"
            or "DestructiveFillPressed" => SystemColors.ControlColor,
        "Selection" or "Hover" or "Card" or "QuietFill" or "QuietFillHover" or "QuietFillStrong" or "SubtleFill" or "AccentSoft"
            or "AccentFaint" or "AccentSoftStrong" or "AmberFill" or "AmberFillSoft" or "AmberFillStrong"
            or "RedSoft" or "OrangeSoft" or "GreenSoft" or "YellowSoft" or "TealSoft" or "TealFaint" or "BlueSoft"
            or "BlueTint" or "BlueFaint" or "GraySoft" or "LogoTileFill" or "SheetDim" or "ScrollTrackHover"
            or "ProminentStroke" or "SwitchTrackOff" => Colors.Transparent,
        "Hairline" or "Separator" or "CardStroke" or "CardStrokeStrong" or "CardStrokeMedium" or "InputStroke"
            or "FieldStroke" or "ButtonStroke" or "CheckStroke" or "MenuStroke" or "RedStroke" or "BlueStroke"
            or "AccentStroke" or "ScrollThumb" or "SwitchKnob" => SystemColors.WindowTextColor,
        "Accent" or "AccentHover" or "AccentPressed" or "AccentFill" or "AccentFillHover" or "AccentFillPressed" or "RedFill" or "MenuHighlight" or "TextSelection" or "FocusRing"
            or "SegmentSelected" or "GrayTile" or "GrayTileArchived" or "SelectionStroke" or "ScrollThumbHover" => SystemColors.HighlightColor,
        "Link" or "LinkPressed" or "HoverStroke" => SystemColors.HotTrackColor,
        "Amber" or "Red" or "Orange" or "Yellow" or "Green" or "Teal" or "Blue" or "Gray" or "DestructiveText" or "RedText" or "AmberText" or "GreenText"
            or "YellowStroke" => SystemColors.WindowTextColor,
        _ => throw new ArgumentOutOfRangeException(nameof(key), key, "No high-contrast color for this palette entry."),
    };

    /// <summary>
    /// Gives a window the kit's defaults: background, text color and font, layout rounding and text
    /// settings for crisp text at any scaling, and the title bar that matches the palette. Windows
    /// derived from <see cref="VaultWindow"/> do this themselves.
    /// </summary>
    public static void Attach(Window window)
    {
        ArgumentNullException.ThrowIfNull(window);
        window.SetResourceReference(Control.BackgroundProperty, "WindowBackgroundBrush");
        window.SetResourceReference(Control.ForegroundProperty, "LabelPrimaryBrush");
        UiFonts.ApplyWindowDefaults(window);
        if (new WindowInteropHelper(window).Handle != 0) UpdateTitleBar(window);
        else window.SourceInitialized += (_, _) => UpdateTitleBar(window);
    }

    private static void OnWindowLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is Window window) UpdateTitleBar(window);
    }

    private static void UpdateAllWindows()
    {
        var application = Application.Current;
        if (application is null) return;
        foreach (Window window in application.Windows) UpdateTitleBar(window);
    }

    /// <summary>Dark title bar for the dark palette, light otherwise (high contrast is drawn by Windows itself).</summary>
    internal static void UpdateTitleBar(Window window)
    {
        var handle = new WindowInteropHelper(window).Handle;
        if (handle == 0) return;
        if (Native.SetWindowAttribute(handle, Native.DwmUseImmersiveDarkMode, Current == ThemeVariant.Dark ? 1 : 0))
            Native.RefreshFrame(handle);
    }

    private static void OnUserPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
    {
        // The app mode switch arrives as General (WM_SETTINGCHANGE "ImmersiveColorSet"); colors and
        // accessibility cover high contrast. The event can come on the SystemEvents thread.
        if (e.Category is not (UserPreferenceCategory.General or UserPreferenceCategory.Color or UserPreferenceCategory.Accessibility)) return;
        RefreshOnUiThread();
    }

    private static void OnSystemParameterChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SystemParameters.HighContrast)) RefreshOnUiThread();
    }

    private static void RefreshOnUiThread()
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.HasShutdownStarted) return;
        _ = dispatcher.BeginInvoke(() =>
        {
            var next = Resolve(Mode, SystemUsesDarkTheme(), HighContrastEnabled());
            // High contrast colors can change without the variant changing, so rebuild it every time.
            if (next != Current || next == ThemeVariant.HighContrast) Refresh();
        });
    }

    private static bool ReadSystemUsesDarkTheme()
    {
        using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
        // Missing value (older Windows, or never set): light, which is the Windows default.
        return key?.GetValue("AppsUseLightTheme") is int value && value == 0;
    }
}

using System.Runtime.InteropServices;

namespace Vault.App.Design;

/// <summary>The few Win32 calls the design kit needs: DWM window attributes and system metrics.</summary>
internal static partial class Native
{
    // DWMWA_USE_IMMERSIVE_DARK_MODE is 20 from Windows 10 20H1 (build 19041, the app's minimum) on;
    // the older value 19 is never needed here.
    internal const int DwmUseImmersiveDarkMode = 20;
    internal const int DwmWindowCornerPreference = 33;
    internal const int DwmCornerRound = 2;
    internal const int DwmCornerRoundSmall = 3;

    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpFrameChanged = 0x0020;

    [LibraryImport("dwmapi.dll")]
    private static partial int DwmSetWindowAttribute(nint hwnd, int attribute, ref int value, int size);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetWindowPos(nint hwnd, nint insertAfter, int x, int y, int cx, int cy, uint flags);

    [LibraryImport("user32.dll")]
    private static partial int GetSystemMetrics(int index);

    [LibraryImport("user32.dll")]
    internal static partial uint GetDoubleClickTime();

    [LibraryImport("user32.dll", EntryPoint = "EnableWindow")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool EnableWindowNative(nint hwnd, [MarshalAs(UnmanagedType.Bool)] bool enable);

    /// <summary>Enables or disables mouse and keyboard input to a window (what a modal dialog does to its owner).</summary>
    internal static void EnableWindow(nint hwnd, bool enable)
    {
        if (hwnd != 0) _ = EnableWindowNative(hwnd, enable);
    }

    /// <summary>Sets a DWORD window attribute. Returns false where the attribute is not supported (older Windows).</summary>
    internal static bool SetWindowAttribute(nint hwnd, int attribute, int value)
    {
        if (hwnd == 0) return false;
        return DwmSetWindowAttribute(hwnd, attribute, ref value, sizeof(int)) == 0;
    }

    /// <summary>Makes Windows redraw the non-client area (title bar) after a DWM attribute change.</summary>
    internal static void RefreshFrame(nint hwnd)
    {
        if (hwnd == 0) return;
        _ = SetWindowPos(hwnd, 0, 0, 0, 0, 0, SwpNoSize | SwpNoMove | SwpNoZOrder | SwpNoActivate | SwpFrameChanged);
    }

    /// <summary>The rectangle around the first click inside which a second click counts as a double-click, in pixels.</summary>
    internal static (int Width, int Height) DoubleClickSize() => (GetSystemMetrics(36), GetSystemMetrics(37));
}

using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Vault.App.Platform;

// Every Win32 declaration of the app's platform layer lives here. (The core layer has its own in
// Vault.Core/Platform/PlatformNative.cs; they are internal to that assembly and cannot be used from
// here, so the few that both need are declared twice.) Structs hold only blittable fields and are
// passed by pointer; nothing here is public.

/// <summary>Memory from <c>CoTaskMemAlloc</c> that may hold a secret: erased, then freed.</summary>
internal sealed unsafe class SafeCoTaskMemSecret : SafeHandleZeroOrMinusOneIsInvalid
{
    private readonly uint length;

    public SafeCoTaskMemSecret(nint memory, uint length) : base(ownsHandle: true)
    {
        this.length = length;
        SetHandle(memory);
    }

    public uint Length => length;

    /// <summary>For tests: called with the memory after it was erased and before it is given back.</summary>
    internal static Action<nint, uint>? ErasedForTests { get; set; }

    protected override bool ReleaseHandle()
    {
        new Span<byte>((void*)handle, checked((int)length)).Clear();
        ErasedForTests?.Invoke(handle, length);
        Marshal.FreeCoTaskMem(handle);
        return true;
    }
}

/// <summary>A handle from <c>LsaConnectUntrusted</c>.</summary>
internal sealed class SafeLsaHandle : SafeHandleZeroOrMinusOneIsInvalid
{
    public SafeLsaHandle() : base(ownsHandle: true) { }

    protected override bool ReleaseHandle() => AppNative.LsaDeregisterLogonProcess(handle) == 0;
}

/// <summary>A hook from <c>SetWinEventHook</c>. Must be released on the thread that set it.</summary>
internal sealed class SafeWinEventHook : SafeHandleZeroOrMinusOneIsInvalid
{
    public SafeWinEventHook() : base(ownsHandle: true) { }

    protected override bool ReleaseHandle() => AppNative.UnhookWinEvent(handle);
}

/// <summary>Memory from <c>GlobalAlloc</c> that this process still owns.</summary>
internal sealed class SafeGlobalMemory : SafeHandleZeroOrMinusOneIsInvalid
{
    public SafeGlobalMemory() : base(ownsHandle: true) { }

    protected override bool ReleaseHandle() => AppNative.GlobalFree(handle) == 0;

    /// <summary>Gives the block up after the system took ownership (a successful <c>SetClipboardData</c>).</summary>
    public void Relinquish() => SetHandleAsInvalid();
}

internal static unsafe partial class AppNative
{
    // ---- Messages and styles ----------------------------------------------------------------

    internal const int WmDestroy = 0x0002;
    internal const int WmActivate = 0x0006;
    internal const int WmQueryEndSession = 0x0011;
    internal const int WmEndSession = 0x0016;
    internal const int WmSettingChange = 0x001A;
    internal const int WmMouseActivate = 0x0021;
    internal const int WmContextMenu = 0x007B;
    internal const int WmDisplayChange = 0x007E;
    internal const int WmLButtonDown = 0x0201;
    internal const int WmLButtonUp = 0x0202;
    internal const int WmPowerBroadcast = 0x0218;
    internal const int WmDpiChanged = 0x02E0;
    internal const int WmWtsSessionChange = 0x02B1;
    internal const int WmUser = 0x0400;
    internal const int WmApp = 0x8000;

    internal const int MaNoActivate = 3;

    internal const int GwlStyle = -16;
    internal const int GwlExStyle = -20;
    internal const uint GwOwner = 4;

    internal const long WsPopup = 0x80000000;
    internal const long WsVisible = 0x10000000;
    internal const long WsMinimize = 0x20000000;
    internal const long WsDisabled = 0x08000000;
    internal const long WsExTopmost = 0x00000008;
    internal const long WsExToolWindow = 0x00000080;
    internal const long WsExNoActivate = 0x08000000;

    internal const uint SwpNoSize = 0x0001;
    internal const uint SwpNoMove = 0x0002;
    internal const uint SwpNoZOrder = 0x0004;
    internal const uint SwpNoActivate = 0x0010;
    internal const uint SwpNoOwnerZOrder = 0x0200;
    internal const nint HwndTopmost = -1;
    internal const nint HwndNoTopmost = -2;

    internal const int SwRestore = 9;
    internal const int SwShowNoActivate = 4;

    internal const uint AsfwAny = 0xFFFFFFFF;

    // ---- Structures ---------------------------------------------------------------------------

    [StructLayout(LayoutKind.Sequential)]
    internal struct Rect
    {
        public int Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Point
    {
        public int X, Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct MonitorInfo
    {
        public uint Size;
        public Rect Monitor;
        public Rect Work;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct NotifyIconData
    {
        public uint Size;
        public nint Window;
        public uint Id;
        public uint Flags;
        public uint CallbackMessage;
        public nint Icon;
        public fixed char Tip[128];
        public uint State;
        public uint StateMask;
        public fixed char Info[256];
        public uint VersionOrTimeout;
        public fixed char InfoTitle[64];
        public uint InfoFlags;
        public Guid GuidItem;
        public nint BalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct NotifyIconIdentifier
    {
        public uint Size;
        public nint Window;
        public uint Id;
        public Guid GuidItem;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct ShellExecuteInfo
    {
        public uint Size;
        public uint Mask;
        public nint Window;
        public char* Verb;
        public char* File;
        public char* Parameters;
        public char* Directory;
        public int Show;
        public nint InstApp;
        public nint IdList;
        public char* Class;
        public nint ClassKey;
        public uint HotKey;
        public nint IconOrMonitor;
        public nint Process;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct CredUiInfo
    {
        public uint Size;
        public nint Parent;
        public char* MessageText;
        public char* CaptionText;
        public nint Banner;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct LsaString
    {
        public ushort Length;
        public ushort MaximumLength;
        public byte* Buffer;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct TokenSource
    {
        public fixed byte SourceName[8];
        public long SourceIdentifier;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct QuotaLimits
    {
        public nuint PagedPoolLimit;
        public nuint NonPagedPoolLimit;
        public nuint MinimumWorkingSetSize;
        public nuint MaximumWorkingSetSize;
        public nuint PagefileLimit;
        public long TimeLimit;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct PowerBroadcastSetting
    {
        public Guid PowerSetting;
        public uint DataLength;
        public byte Data;
    }

    // ---- user32: windows ----------------------------------------------------------------------

    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)]
    internal static partial uint RegisterWindowMessageW(string name);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool GetWindowRect(nint window, out Rect rect);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool SetWindowPos(nint window, nint insertAfter, int x, int y, int cx, int cy, uint flags);

    [LibraryImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    internal static partial nint GetWindowLongPtr(nint window, int index);

    [LibraryImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)]
    internal static partial nint SetWindowLongPtr(nint window, int index, nint value);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool IsWindow(nint window);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool IsIconic(nint window);

    [LibraryImport("user32.dll")]
    internal static partial nint GetWindow(nint window, uint command);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool SetForegroundWindow(nint window);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool AllowSetForegroundWindow(uint processId);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool ShowWindow(nint window, int command);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool GetCursorPos(out Point point);

    [LibraryImport("user32.dll")]
    internal static partial nint SendMessageW(nint window, uint message, nint wParam, nint lParam);

    [LibraryImport("user32.dll")]
    internal static partial int SetWindowRgn(nint window, nint region, [MarshalAs(UnmanagedType.Bool)] bool redraw);

    [LibraryImport("gdi32.dll")]
    internal static partial nint CreateRoundRectRgn(int left, int top, int right, int bottom, int ellipseWidth, int ellipseHeight);

    [LibraryImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool DeleteObject(nint handle);

    // ---- user32 / shcore: monitors and scaling --------------------------------------------------

    internal const uint MonitorDefaultToNearest = 2;
    internal const uint MonitorDefaultToPrimary = 1;
    internal const uint MonitorInfoPrimary = 1;

    [LibraryImport("user32.dll")]
    internal static partial nint MonitorFromRect(Rect* rect, uint flags);

    [LibraryImport("user32.dll")]
    internal static partial nint MonitorFromPoint(Point point, uint flags);

    [LibraryImport("user32.dll")]
    internal static partial nint MonitorFromWindow(nint window, uint flags);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool GetMonitorInfoW(nint monitor, MonitorInfo* info);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool EnumDisplayMonitors(nint deviceContext, nint clip, delegate* unmanaged[Stdcall]<nint, nint, Rect*, nint, int> callback, nint data);

    [LibraryImport("shcore.dll")]
    internal static partial int GetDpiForMonitor(nint monitor, int dpiType, out uint dpiX, out uint dpiY);

    [LibraryImport("user32.dll")]
    internal static partial uint GetDpiForWindow(nint window);

    [LibraryImport("user32.dll")]
    internal static partial int GetSystemMetricsForDpi(int index, uint dpi);

    // ---- dwmapi ---------------------------------------------------------------------------------

    internal const int DwmwaExtendedFrameBounds = 9;
    internal const int DwmwaCloaked = 14;

    [LibraryImport("dwmapi.dll")]
    internal static partial int DwmGetWindowAttribute(nint window, int attribute, void* value, int size);

    // ---- user32: accessibility events -------------------------------------------------------------

    internal const uint EventSystemForeground = 0x0003;
    internal const uint EventSystemMinimizeStart = 0x0016;
    internal const uint EventSystemMinimizeEnd = 0x0017;
    internal const uint EventObjectDestroy = 0x8001;
    internal const uint EventObjectShow = 0x8002;
    internal const uint EventObjectHide = 0x8003;
    internal const uint EventObjectStateChange = 0x800A;
    internal const uint EventObjectLocationChange = 0x800B;
    internal const uint EventObjectCloaked = 0x8017;
    internal const uint EventObjectUncloaked = 0x8018;
    internal const uint WinEventOutOfContext = 0;

    [LibraryImport("user32.dll")]
    internal static partial SafeWinEventHook SetWinEventHook(uint eventMin, uint eventMax, nint module,
        delegate* unmanaged[Stdcall]<nint, uint, nint, int, int, uint, uint, void> callback, uint processId, uint threadId, uint flags);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool UnhookWinEvent(nint hook);

    // ---- user32 / kernel32: clipboard ---------------------------------------------------------------

    internal const uint CfBitmap = 2;
    internal const uint CfTiff = 6;
    internal const uint CfDib = 8;
    internal const uint CfUnicodeText = 13;
    internal const uint CfHDrop = 15;
    internal const uint CfDibV5 = 17;
    internal const uint GmemMoveable = 0x0002;
    internal const uint GmemZeroInit = 0x0040;

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool OpenClipboard(nint newOwner);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool CloseClipboard();

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool EmptyClipboard();

    [LibraryImport("user32.dll", SetLastError = true)]
    internal static partial nint SetClipboardData(uint format, SafeGlobalMemory memory);

    [LibraryImport("user32.dll", SetLastError = true)]
    internal static partial nint GetClipboardData(uint format);

    [LibraryImport("user32.dll", SetLastError = true)]
    internal static partial uint EnumClipboardFormats(uint format);

    [LibraryImport("user32.dll")]
    internal static partial nint GetClipboardOwner();

    [LibraryImport("user32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    internal static partial uint RegisterClipboardFormatW(string name);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    internal static partial SafeGlobalMemory GlobalAlloc(uint flags, nuint bytes);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    internal static partial nint GlobalFree(nint memory);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    internal static partial void* GlobalLock(nint memory);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool GlobalUnlock(nint memory);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    internal static partial nuint GlobalSize(nint memory);

    [LibraryImport("shell32.dll")]
    internal static partial uint DragQueryFileW(nint drop, uint index, char* file, uint length);

    // ---- kernel32: time ---------------------------------------------------------------------------------

    [LibraryImport("kernelbase.dll")]
    internal static partial void QueryInterruptTime(out ulong interruptTime);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool QueryUnbiasedInterruptTime(out ulong unbiasedTime);

    // ---- wtsapi32 / user32: session and power -------------------------------------------------------------

    internal const uint NotifyForThisSession = 0;
    internal const int WtsConsoleConnect = 1;
    internal const int WtsConsoleDisconnect = 2;
    internal const int WtsRemoteConnect = 3;
    internal const int WtsRemoteDisconnect = 4;
    internal const int WtsSessionLock = 7;
    internal const int WtsSessionUnlock = 8;

    internal const int PbtApmSuspend = 0x0004;
    internal const int PbtApmResumeSuspend = 0x0007;
    internal const int PbtApmResumeAutomatic = 0x0012;
    internal const int PbtPowerSettingChange = 0x8013;
    internal const uint DeviceNotifyWindowHandle = 0;

    /// <summary>GUID_SESSION_DISPLAY_STATUS: the display of this session is off (0), on (1) or dimmed (2).</summary>
    internal static readonly Guid SessionDisplayStatus = new("2B84C20E-AD23-4DDF-93DB-05FFBD7EFCA5");

    [LibraryImport("wtsapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool WTSRegisterSessionNotification(nint window, uint flags);

    [LibraryImport("wtsapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool WTSUnRegisterSessionNotification(nint window);

    [LibraryImport("user32.dll", SetLastError = true)]
    internal static partial nint RegisterPowerSettingNotification(nint recipient, Guid* powerSetting, uint flags);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool UnregisterPowerSettingNotification(nint handle);

    [LibraryImport("user32.dll", SetLastError = true)]
    internal static partial nint RegisterSuspendResumeNotification(nint recipient, uint flags);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool UnregisterSuspendResumeNotification(nint handle);

    // ---- shell32: tray, opening things ----------------------------------------------------------------------

    internal const uint NimAdd = 0;
    internal const uint NimModify = 1;
    internal const uint NimDelete = 2;
    internal const uint NimSetVersion = 4;
    internal const uint NifMessage = 0x01;
    internal const uint NifIcon = 0x02;
    internal const uint NifTip = 0x04;
    internal const uint NifShowTip = 0x80;
    internal const uint NotifyIconVersion4 = 4;
    internal const int NinSelect = WmUser;
    internal const int NinKeySelect = WmUser + 1;

    [LibraryImport("shell32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool Shell_NotifyIconW(uint message, NotifyIconData* data);

    [LibraryImport("shell32.dll")]
    internal static partial int Shell_NotifyIconGetRect(NotifyIconIdentifier* identifier, out Rect location);

    internal const uint SeeMaskAsyncOk = 0x00100000;
    internal const uint SeeMaskFlagNoUi = 0x00000400;
    internal const uint SeeMaskNoZoneChecks = 0x00800000;

    [LibraryImport("shell32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool ShellExecuteExW(ShellExecuteInfo* info);

    [LibraryImport("shell32.dll", StringMarshalling = StringMarshalling.Utf16)]
    internal static partial nint ILCreateFromPathW(string path);

    [LibraryImport("shell32.dll")]
    internal static partial void ILFree(nint idList);

    [LibraryImport("shell32.dll")]
    internal static partial int SHOpenFolderAndSelectItems(nint folder, uint count, nint* items, uint flags);

    // ---- credui / secur32 / advapi32: the Windows password prompt ------------------------------------------------

    internal const uint CredUiWinEnumerateCurrentUser = 0x200;
    internal const uint ErrorSuccess = 0;
    internal const uint ErrorCancelled = 1223;
    internal const uint ErrorLogonFailure = 1326;

    internal const int SecurityLogonInteractive = 2;
    internal const int SecurityLogonNetwork = 3;

    internal const uint StatusLogonFailure = 0xC000006D;
    internal const uint StatusAccountRestriction = 0xC000006E;
    internal const uint StatusWrongPassword = 0xC000006A;
    internal const uint StatusNoSuchUser = 0xC0000064;
    internal const uint StatusAccountLockedOut = 0xC0000234;
    internal const uint StatusLogonTypeNotGranted = 0xC000015B;
    internal const uint StatusPasswordExpired = 0xC0000071;
    internal const uint StatusPasswordMustChange = 0xC0000224;
    internal const uint StatusAccountDisabled = 0xC0000072;
    internal const uint StatusAccountExpired = 0xC0000193;
    internal const uint StatusInvalidLogonHours = 0xC000006F;
    internal const uint StatusInvalidWorkstation = 0xC0000070;

    [LibraryImport("credui.dll")]
    internal static partial uint CredUIPromptForWindowsCredentialsW(CredUiInfo* info, uint authError, ref uint authPackage,
        void* inAuthBuffer, uint inAuthBufferSize, out nint outAuthBuffer, out uint outAuthBufferSize, int* save, uint flags);

    [LibraryImport("credui.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool CredPackAuthenticationBufferW(uint flags, string userName, string password, byte* packedCredentials, ref uint packedCredentialsSize);

    [LibraryImport("secur32.dll")]
    internal static partial uint LsaConnectUntrusted(out SafeLsaHandle handle);

    [LibraryImport("secur32.dll")]
    internal static partial uint LsaDeregisterLogonProcess(nint handle);

    [LibraryImport("secur32.dll")]
    internal static partial uint LsaLookupAuthenticationPackage(SafeLsaHandle handle, LsaString* packageName, out uint authenticationPackage);

    [LibraryImport("secur32.dll")]
    internal static partial uint LsaLogonUser(SafeLsaHandle handle, LsaString* originName, int logonType, uint authenticationPackage,
        void* authenticationInformation, uint authenticationInformationLength, nint localGroups, TokenSource* sourceContext,
        out nint profileBuffer, out uint profileBufferLength, out long logonId, out nint token, out QuotaLimits quotas, out uint subStatus);

    [LibraryImport("secur32.dll")]
    internal static partial uint LsaFreeReturnBuffer(nint buffer);

    [LibraryImport("advapi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool AllocateLocallyUniqueId(out long luid);

    [LibraryImport("advapi32.dll")]
    internal static partial uint LsaNtStatusToWinError(uint status);

    // ---- Declarations the core layer has too ----------------------------------------------------------------------
    // Vault.Core keeps its Win32 layer internal and does not show it to this assembly, so the few calls
    // the app layer shares with it are declared again here.

    internal const int TokenUser = 1;
    internal const uint WmClose = 0x0010;

    [StructLayout(LayoutKind.Sequential)]
    internal struct LastInputInfo
    {
        public uint Size;
        public uint Time;
    }

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool GetTokenInformation(SafeHandle token, int informationClass, void* information, uint informationLength, out uint returnLength);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool EnumWindows(delegate* unmanaged[Stdcall]<nint, nint, int> callback, nint parameter);

    [LibraryImport("user32.dll")]
    internal static partial uint GetWindowThreadProcessId(nint window, out uint processId);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool IsWindowVisible(nint window);

    [LibraryImport("user32.dll")]
    internal static partial int GetClassNameW(nint window, char* className, int maxCount);

    [LibraryImport("user32.dll")]
    internal static partial nint GetForegroundWindow();

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool PostMessageW(nint window, uint message, nint wParam, nint lParam);

    [LibraryImport("user32.dll")]
    internal static partial uint GetClipboardSequenceNumber();

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool GetLastInputInfo(LastInputInfo* info);

    [LibraryImport("kernel32.dll")]
    internal static partial uint GetCurrentProcessId();

    [LibraryImport("kernel32.dll")]
    internal static partial uint GetCurrentThreadId();

    // ---- Helpers ------------------------------------------------------------------------------------------------

    internal static int LowWord(nint value) => unchecked((short)(value.ToInt64() & 0xFFFF));

    internal static int HighWord(nint value) => unchecked((short)((value.ToInt64() >> 16) & 0xFFFF));

    internal static long WindowStyle(nint window) => GetWindowLongPtr(window, GwlStyle).ToInt64();

    internal static long WindowExStyle(nint window) => GetWindowLongPtr(window, GwlExStyle).ToInt64();

    /// <summary>The exception for a failed call, with the error code the call left behind.</summary>
    internal static Vault.Core.PlatformException LastError(string operation) => new(operation, Marshal.GetLastPInvokeError());
}

/// <summary>The Windows account this process runs in. It does not change while the app runs.</summary>
internal static class CurrentUser
{
    private static readonly Lazy<string> sid = new(() =>
    {
        using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
        return identity.User?.Value ?? throw new Vault.Core.PlatformException("GetTokenInformation", 1168);
    });

    /// <summary>The security identifier in its text form (<c>S-1-5-21-...</c>).</summary>
    public static string Sid => sid.Value;
}

using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;

namespace Vault.Core;

/// <summary>
/// A Windows call failed. This is the platform layer's replacement for Swift's <c>POSIXError</c>:
/// <see cref="Win32Exception.NativeErrorCode"/> is the Win32 error code (<c>GetLastError</c>),
/// and <see cref="Operation"/> names the call that failed. The message never contains a path,
/// a command line or any other caller data.
/// </summary>
public sealed class PlatformException : Win32Exception
{
    /// <summary>The Windows function (or platform-layer step) that failed, for example <c>CreateHardLink</c>.</summary>
    public string Operation { get; }

    public PlatformException(string operation, int win32Error)
        : base(win32Error, Describe(operation, win32Error))
    {
        Operation = operation;
    }

    /// <summary>Call directly after a failed P/Invoke that was declared with <c>SetLastError = true</c>.</summary>
    internal static PlatformException FromLastError(string operation) => new(operation, Marshal.GetLastPInvokeError());

    /// <summary>ENOENT: the file, a folder on the way to it, or the named item does not exist.</summary>
    public bool IsNotFound => NativeErrorCode is PlatformNative.ErrorFileNotFound or PlatformNative.ErrorPathNotFound or PlatformNative.ErrorNotFound;

    /// <summary>EEXIST: the target already exists.</summary>
    public bool IsAlreadyExists => NativeErrorCode is PlatformNative.ErrorFileExists or PlatformNative.ErrorAlreadyExists;

    /// <summary>EACCES / EPERM.</summary>
    public bool IsAccessDenied => NativeErrorCode == PlatformNative.ErrorAccessDenied;

    /// <summary>Another handle to the file is open in a way that forbids this operation. POSIX has no equivalent.</summary>
    public bool IsSharingViolation => NativeErrorCode is PlatformNative.ErrorSharingViolation or PlatformNative.ErrorLockViolation;

    /// <summary>EXDEV: source and target are on different volumes.</summary>
    public bool IsNotSameVolume => NativeErrorCode == PlatformNative.ErrorNotSameDevice;

    private static string Describe(string operation, int win32Error)
    {
        var system = new Win32Exception(win32Error).Message;
        return string.Create(CultureInfo.InvariantCulture, $"{system} ({operation}, Windows error {win32Error})");
    }
}

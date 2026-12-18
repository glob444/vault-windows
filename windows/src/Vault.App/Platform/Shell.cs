using System.IO;
using Microsoft.Win32;

namespace Vault.App.Platform;

/// <summary>What the shell is asked to do; tests replace the launcher and look at these.</summary>
internal interface IShellLauncher
{
    /// <summary>Opens a document, folder or address with the program Windows has for it (<c>ShellExecuteEx</c>).</summary>
    bool Open(string target);

    /// <summary>Opens the containing folder in File Explorer with the item selected.</summary>
    bool Select(string path);
}

/// <summary>
/// The parts of <c>NSWorkspace</c> the app uses: the default browser, File Explorer and Windows Settings.
/// No call throws, shows a message box or blocks the calling thread: the work runs on a background
/// thread and the task says whether Windows accepted the request.
/// </summary>
public static class Shell
{
    internal static IShellLauncher Launcher { get; set; } = new SystemShellLauncher();

    /// <summary>
    /// True for an address <see cref="OpenInDefaultBrowserAsync"/> accepts: absolute, <c>https</c>, with a
    /// host. The Swift app only ever opens https Steam profile links; anything else is refused so that a
    /// stored value can never start a program or open a local file.
    /// </summary>
    public static bool IsWebAddress(Uri? url) =>
        url is { IsAbsoluteUri: true }
        && string.Equals(url.Scheme, Uri.UriSchemeHttps, StringComparison.Ordinal)
        && url.Host.Length > 0
        && BrowserArgument(url) is not null;

    /// <summary><c>NSWorkspace.shared.open(url)</c> for a web address: opens it in the user's default browser.</summary>
    /// <returns>False when the address is refused (see <see cref="IsWebAddress"/>) or Windows has no browser for it.</returns>
    public static Task<bool> OpenInDefaultBrowserAsync(Uri url)
    {
        ArgumentNullException.ThrowIfNull(url);
        if (!IsWebAddress(url) || BrowserArgument(url) is not { } address) return Task.FromResult(false);
        var launcher = Launcher;
        return StaWorker.RunAsync(() => launcher.Open(address));
    }

    /// <summary>
    /// <c>NSWorkspace.shared.open(folderURL)</c> and <c>selectFile(nil, inFileViewerRootedAtPath:)</c>: shows
    /// the folder in File Explorer. Only an existing folder is opened; a file is never opened or run.
    /// </summary>
    public static Task<bool> OpenFolderAsync(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (FolderArgument(path) is not { } folder) return Task.FromResult(false);
        var launcher = Launcher;
        return StaWorker.RunAsync(() => launcher.Open(folder));
    }

    /// <summary>
    /// <c>NSWorkspace.shared.activateFileViewerSelecting([url])</c>: opens the folder that holds the file
    /// (or folder) and selects it. False when it does not exist.
    /// </summary>
    public static Task<bool> RevealInFileExplorerAsync(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (RevealArgument(path) is not { } item) return Task.FromResult(false);
        var launcher = Launcher;
        return StaWorker.RunAsync(() => launcher.Select(item));
    }

    /// <summary>
    /// <c>SMAppService.openSystemSettingsLoginItems()</c>: opens Windows Settings &gt; Apps &gt; Startup, where the
    /// user switches Vault's start with Windows on and off.
    /// </summary>
    public static Task<bool> OpenStartupAppsSettingsAsync()
    {
        var launcher = Launcher;
        return StaWorker.RunAsync(() => launcher.Open("ms-settings:startupapps"));
    }

    /// <summary>
    /// <c>NSWorkspace.shared.urlForApplication(withBundleIdentifier:)</c>: the full path of an installed
    /// program that registered itself with Windows under its executable name ("chrome.exe"), for the
    /// current user first, then for all users. Null when it is not registered or the file is gone.
    /// </summary>
    public static string? FindApplication(string executableName)
    {
        using var user = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Default);
        using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        using var machine32 = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry32);
        return FindApplication(executableName, [user, machine, machine32]);
    }

    internal static string? FindApplication(string executableName, IReadOnlyList<RegistryKey> roots)
    {
        ArgumentException.ThrowIfNullOrEmpty(executableName);
        // A name, never a path: it becomes a registry key name.
        if (executableName.AsSpan().IndexOfAny('\\', '/') >= 0) return null;
        foreach (var root in roots)
        {
            string? registered;
            try
            {
                using var key = root.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\App Paths\" + executableName);
                registered = key?.GetValue(null, null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
            }
            catch (Exception error) when (error is System.Security.SecurityException or UnauthorizedAccessException or IOException)
            {
                continue; // This root cannot be read; the next one may have it.
            }
            var path = registered?.Trim().Trim('"');
            if (!string.IsNullOrEmpty(path) && Path.IsPathFullyQualified(path) && File.Exists(path)) return path;
        }
        return null;
    }

    /// <summary>The exact text handed to Windows for a web address, or null when it must not be opened.</summary>
    internal static string? BrowserArgument(Uri url)
    {
        if (!url.IsAbsoluteUri || !string.Equals(url.Scheme, Uri.UriSchemeHttps, StringComparison.Ordinal) || url.Host.Length == 0) return null;
        // The escaped form: no spaces or quotes can reach the browser's command line.
        var text = url.AbsoluteUri;
        if (!text.StartsWith("https://", StringComparison.Ordinal) || text.Length > 2048) return null;
        foreach (var character in text)
        {
            if (character is '"' or '<' or '>' || char.IsWhiteSpace(character) || char.IsControl(character)) return null;
        }
        return text;
    }

    /// <summary>The folder with a closing backslash, which Windows can only read as a folder; null when it is not one.</summary>
    internal static string? FolderArgument(string path)
    {
        if (path.Length == 0 || !Path.IsPathFullyQualified(path)) return null;
        string full;
        try
        {
            full = Path.GetFullPath(path);
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
        if (!Directory.Exists(full)) return null;
        return Path.TrimEndingDirectorySeparator(full) + Path.DirectorySeparatorChar;
    }

    internal static string? RevealArgument(string path)
    {
        if (path.Length == 0 || !Path.IsPathFullyQualified(path)) return null;
        string full;
        try
        {
            full = Path.GetFullPath(path);
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
        return File.Exists(full) || Directory.Exists(full) ? Path.TrimEndingDirectorySeparator(full) : null;
    }
}

internal sealed unsafe class SystemShellLauncher : IShellLauncher
{
    private const int ShowNormal = 1;

    public bool Open(string target)
    {
        fixed (char* file = target)
        {
            var info = new AppNative.ShellExecuteInfo
            {
                Size = (uint)sizeof(AppNative.ShellExecuteInfo),
                // No message box from the shell when it fails, and no waiting for the started program.
                Mask = AppNative.SeeMaskFlagNoUi | AppNative.SeeMaskAsyncOk,
                File = file,
                Show = ShowNormal,
            };
            return AppNative.ShellExecuteExW(&info);
        }
    }

    public bool Select(string path)
    {
        var item = AppNative.ILCreateFromPathW(path);
        if (item == 0) return false;
        try
        {
            return AppNative.SHOpenFolderAndSelectItems(item, 0, null, 0) >= 0;
        }
        finally
        {
            AppNative.ILFree(item);
        }
    }
}

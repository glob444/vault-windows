using System.IO;
using System.Security;
using Microsoft.Win32;

namespace Vault.App.Platform;

/// <summary>
/// The app's URL scheme (<c>CFBundleURLTypes</c> in Info.plist: <c>vault://main</c>, <c>vault-test://main</c>).
/// macOS registers the scheme of an installed app by itself; on Windows the program writes it under the
/// current user's <c>Software\Classes</c>. After that, opening <c>vault://main</c> (from Run, a browser, a
/// script) starts <c>Vault.exe "vault://main"</c>, which, as any second start, hands over to the running copy
/// and shows its main window (see <see cref="SingleInstance"/>).
/// </summary>
/// <remarks>
/// Registering is the app's choice, not something this class does on its own; the Swift app itself never
/// relies on the scheme being registered (it addresses its own copy by location). No administrator rights
/// are needed. All calls are quick and may run on the user-interface thread.
/// </remarks>
public sealed class UrlSchemeRegistration
{
    private readonly RegistryKey root;
    private readonly string scheme;
    private readonly string? executablePath;

    /// <summary>The scheme of the running app for the signed-in user; throws when Info.json names none.</summary>
    public UrlSchemeRegistration(AppInfo app)
        : this(Registry.CurrentUser, (app ?? throw new ArgumentNullException(nameof(app))).UrlScheme
            ?? throw new InvalidOperationException("Info.json names no URL scheme."), Environment.ProcessPath)
    {
    }

    /// <param name="root">Stands in for <c>HKEY_CURRENT_USER</c> (tests pass a throw-away key); not closed by this object.</param>
    /// <param name="scheme">The scheme without "://": letters, digits, "+", "-", "."; starting with a letter.</param>
    /// <param name="executablePath">The full path of the program to start.</param>
    public UrlSchemeRegistration(RegistryKey root, string scheme, string? executablePath)
    {
        ArgumentNullException.ThrowIfNull(root);
        if (!IsValidScheme(scheme)) throw new ArgumentException("Not a URL scheme.", nameof(scheme));
        this.root = root;
        this.scheme = scheme.ToLowerInvariant();
        this.executablePath = string.IsNullOrEmpty(executablePath) || !Path.IsPathFullyQualified(executablePath) ? null : Path.GetFullPath(executablePath);
    }

    private string KeyPath => @"Software\Classes\" + scheme;

    /// <summary>True when the scheme starts this program. Never throws.</summary>
    public bool IsRegistered
    {
        get
        {
            if (executablePath is null) return false;
            try
            {
                using var key = root.OpenSubKey(KeyPath);
                if (key?.GetValue("URL Protocol") is null) return false;
                using var command = root.OpenSubKey(KeyPath + @"\shell\open\command");
                return command?.GetValue(null, null, RegistryValueOptions.DoNotExpandEnvironmentNames) is string text
                    && LaunchAtLogin.ExecutableOf(text) is { } registered
                    && string.Equals(registered, executablePath, StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception error) when (IsRegistryFailure(error))
            {
                return false;
            }
        }
    }

    /// <summary>Makes the scheme start this program with the address as its only argument. Writing it twice changes nothing.</summary>
    /// <returns>False when the program path is unknown or Windows refused the write.</returns>
    public bool Register()
    {
        if (executablePath is null) return false;
        try
        {
            using var key = root.CreateSubKey(KeyPath, writable: true);
            key.SetValue(null, "URL:" + scheme, RegistryValueKind.String);
            key.SetValue("URL Protocol", "", RegistryValueKind.String);
            using var command = key.CreateSubKey(@"shell\open\command", writable: true);
            command.SetValue(null, CommandFor(executablePath), RegistryValueKind.String);
            return true;
        }
        catch (Exception error) when (IsRegistryFailure(error))
        {
            return false;
        }
    }

    /// <summary>Removes the scheme if it starts this program; another copy's registration is left alone.</summary>
    public bool Unregister()
    {
        if (!IsRegistered) return false;
        try
        {
            root.DeleteSubKeyTree(KeyPath, throwOnMissingSubKey: false);
            return true;
        }
        catch (Exception error) when (IsRegistryFailure(error))
        {
            return false;
        }
    }

    /// <summary>
    /// True when the command line of this start asks for the main window through the scheme
    /// (<c>handlesExternalEvents(matching: ["main"])</c>): an argument "&lt;scheme&gt;://main".
    /// </summary>
    public static bool IsMainWindowRequest(IEnumerable<string> arguments, string? scheme)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        if (string.IsNullOrEmpty(scheme)) return false;
        var prefix = scheme + "://main";
        foreach (var argument in arguments)
        {
            if (!argument.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
            // Exactly "main", optionally followed by "/", "?" or "#" and more.
            if (argument.Length == prefix.Length || argument[prefix.Length] is '/' or '?' or '#') return true;
        }
        return false;
    }

    /// <summary>The address is passed as one quoted argument; the program path is quoted too.</summary>
    internal static string CommandFor(string executablePath) => "\"" + executablePath + "\" \"%1\"";

    internal static bool IsValidScheme(string? scheme)
    {
        if (string.IsNullOrEmpty(scheme) || !char.IsAsciiLetter(scheme[0]) || scheme.Length > 64) return false;
        foreach (var character in scheme)
        {
            if (!char.IsAsciiLetterOrDigit(character) && character is not ('+' or '-' or '.')) return false;
        }
        return true;
    }

    private static bool IsRegistryFailure(Exception error) =>
        error is SecurityException or UnauthorizedAccessException or IOException or ObjectDisposedException;
}

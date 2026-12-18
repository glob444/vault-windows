using System.IO;
using System.Security;
using Microsoft.Win32;

namespace Vault.App.Platform;

/// <summary>The states of <c>SMAppService.mainApp.status</c>.</summary>
public enum LaunchAtLoginStatus
{
    /// <summary><c>.notRegistered</c>: Vault does not start with Windows.</summary>
    NotRegistered,

    /// <summary><c>.enabled</c>: Vault starts when this user signs in.</summary>
    Enabled,

    /// <summary>
    /// <c>.requiresApproval</c>: Vault is registered, but the user switched it off in Windows
    /// (Settings &gt; Apps &gt; Startup, or Task Manager). Only the user can switch it back on there.
    /// </summary>
    RequiresApproval,

    /// <summary><c>.notFound</c>: the registration cannot be read or written, or the program does not know its own path.</summary>
    NotFound,
}

/// <summary>Thrown by <see cref="LaunchAtLogin.Register"/> and <see cref="LaunchAtLogin.Unregister"/>; the message is shown under the switch.</summary>
public sealed class LaunchAtLoginException : Exception
{
    public LaunchAtLoginException(string message, Exception? inner = null) : base(message, inner) { }
}

/// <summary>
/// "Launch at login": the counterpart of <c>SMAppService.mainApp</c>. Vault is registered in the current
/// user's <c>Run</c> key with the quoted path of the running executable; whether the user has switched
/// the entry off is read from <c>Explorer\StartupApproved\Run</c>, where Windows Settings and Task Manager
/// store that choice.
/// </summary>
/// <remarks>
/// All calls are quick registry reads and writes and may run on the user-interface thread. Calling
/// <see cref="Register"/> or <see cref="Unregister"/> twice changes nothing the second time. When Vault
/// is moved to another folder the old entry no longer counts (<see cref="LaunchAtLoginStatus.NotRegistered"/>);
/// switching it on again rewrites the entry for the new place.
/// </remarks>
public sealed class LaunchAtLogin
{
    internal const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    internal const string ApprovedKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";

    private readonly RegistryKey root;
    private readonly string valueName;
    private readonly string? executablePath;

    /// <summary>The registration of the running program for the signed-in user. Vault and Vault Test have separate entries.</summary>
    public LaunchAtLogin(AppInfo app) : this(Registry.CurrentUser, (app ?? throw new ArgumentNullException(nameof(app))).Name, Environment.ProcessPath) { }

    /// <summary>
    /// For tests and tools: the same logic under another registry key.
    /// </summary>
    /// <param name="root">Stands in for <c>HKEY_CURRENT_USER</c>; it is not closed by this object.</param>
    /// <param name="valueName">The name of the entry ("Vault", "Vault Test").</param>
    /// <param name="executablePath">The full path of the program to start; null when unknown.</param>
    public LaunchAtLogin(RegistryKey root, string valueName, string? executablePath)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentException.ThrowIfNullOrEmpty(valueName);
        this.root = root;
        this.valueName = valueName;
        this.executablePath = string.IsNullOrEmpty(executablePath) || !Path.IsPathFullyQualified(executablePath) ? null : Path.GetFullPath(executablePath);
    }

    /// <summary><c>SMAppService.mainApp.status</c>. Never throws.</summary>
    public LaunchAtLoginStatus Status
    {
        get
        {
            if (executablePath is null) return LaunchAtLoginStatus.NotFound;
            try
            {
                string? command;
                using (var run = root.OpenSubKey(RunKey))
                {
                    command = run?.GetValue(valueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
                }
                if (command is null || !PointsHere(command)) return LaunchAtLoginStatus.NotRegistered;
                using var approved = root.OpenSubKey(ApprovedKey);
                return IsSwitchedOff(approved?.GetValue(valueName) as byte[]) ? LaunchAtLoginStatus.RequiresApproval : LaunchAtLoginStatus.Enabled;
            }
            catch (Exception error) when (IsRegistryFailure(error))
            {
                return LaunchAtLoginStatus.NotFound;
            }
        }
    }

    /// <summary>
    /// <c>SMAppService.mainApp.register()</c>: writes the entry. It does not undo the user's own "off" in
    /// Windows Settings; <see cref="Status"/> is then <see cref="LaunchAtLoginStatus.RequiresApproval"/>,
    /// as on the Mac.
    /// </summary>
    /// <exception cref="LaunchAtLoginException">The entry could not be written.</exception>
    public void Register()
    {
        if (executablePath is null) throw new LaunchAtLoginException("Vault could not find its own program file.");
        try
        {
            using var run = root.CreateSubKey(RunKey, writable: true);
            run.SetValue(valueName, CommandFor(executablePath), RegistryValueKind.String);
        }
        catch (Exception error) when (IsRegistryFailure(error))
        {
            throw new LaunchAtLoginException("Windows did not let Vault add itself to the startup apps: " + error.Message, error);
        }
    }

    /// <summary>
    /// <c>SMAppService.mainApp.unregister()</c>: removes the entry, and with it the user's on/off choice
    /// for it, so that registering again later starts enabled.
    /// </summary>
    /// <exception cref="LaunchAtLoginException">The entry could not be removed.</exception>
    public void Unregister()
    {
        try
        {
            using (var run = root.OpenSubKey(RunKey, writable: true))
            {
                run?.DeleteValue(valueName, throwOnMissingValue: false);
            }
            using var approved = root.OpenSubKey(ApprovedKey, writable: true);
            approved?.DeleteValue(valueName, throwOnMissingValue: false);
        }
        catch (Exception error) when (IsRegistryFailure(error))
        {
            throw new LaunchAtLoginException("Windows did not let Vault remove itself from the startup apps: " + error.Message, error);
        }
    }

    /// <summary>The line under the switch (<c>loginDescription</c> in SettingsView.swift, in Windows words).</summary>
    public static string Describe(LaunchAtLoginStatus status) => status switch
    {
        LaunchAtLoginStatus.Enabled => "Enabled for this Windows user.",
        LaunchAtLoginStatus.RequiresApproval => "Waiting to be switched on in Windows Settings > Apps > Startup.",
        LaunchAtLoginStatus.NotFound => "Launch service unavailable for this app.",
        LaunchAtLoginStatus.NotRegistered => "Off",
        _ => "Status unavailable",
    };

    /// <summary>The value written to the Run key: the path in quotes, so spaces in it cannot split it.</summary>
    internal static string CommandFor(string executablePath) => "\"" + executablePath + "\"";

    /// <summary>The program a Run command starts: the quoted part, or the text up to the first space.</summary>
    internal static string? ExecutableOf(string command)
    {
        var text = command.Trim();
        if (text.Length == 0) return null;
        if (text[0] == '"')
        {
            var end = text.AsSpan(1).IndexOf('"');
            return end > 0 ? text.Substring(1, end) : null;
        }
        var space = text.AsSpan().IndexOf(' ');
        return space < 0 ? text : text[..space];
    }

    /// <summary>
    /// Windows stores "switched off by the user" as an odd first byte (03, 07) and "on" as an even one
    /// (02, 06); no value means on.
    /// </summary>
    internal static bool IsSwitchedOff(byte[]? approved) => approved is { Length: > 0 } && (approved[0] & 1) != 0;

    private bool PointsHere(string command) =>
        ExecutableOf(command) is { } registered && string.Equals(registered, executablePath, StringComparison.OrdinalIgnoreCase);

    private static bool IsRegistryFailure(Exception error) =>
        error is SecurityException or UnauthorizedAccessException or IOException or ObjectDisposedException;
}

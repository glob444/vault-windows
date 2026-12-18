using System.Security.Cryptography;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Vault.Core;

namespace Vault.BrowserBridge;

// Port of Sources/VaultBrowserBridge/main.swift.
//
// Chromium starts a fresh helper for sendNativeMessage. This executable has no
// vault/Credential Manager access: it only relays one request over the running app's pipe.
//
// What is different on Windows, and why:
// - The Mac helper lies in the profile folder and finds binding.json next to itself. Here one helper serves
//   every profile (see BrowserNativeMessaging.cs), so it asks Windows which Chrome started it and reads that
//   Chrome's --user-data-dir. Chrome starts a host through the command interpreter (the program the ComSpec
//   variable names, normally cmd.exe), so Chrome is the grandparent, or the parent should Chrome ever start
//   a host directly.
// - "Owned by the user, mode 0600" is: owned by the user, an access list that names the user alone, and no
//   link anywhere from the profile folder down to the file.
// - alarm(8) is a timer that ends the process with exit code 142 (128 + SIGALRM, what a shell reports on the
//   Mac). Every other way out is exit code 0, as on the Mac.
// - Nothing is ever written but the one answer frame on standard output: no log, no text on standard error.
internal static partial class Program
{
    private static readonly string[] Actions =
    [
        "context", "overlayPoll", "overlayResult", "captureReceipts", "login", "guardCode", "prepareLogin", "autoLogin",
        "prepareSignup", "signupContext", "signupCapture", "signupComplete",
    ];

    private static int Main(string[] arguments)
    {
        using var alarm = new Timer(static _ => Environment.Exit(142), null, TimeSpan.FromSeconds(8), Timeout.InfiniteTimeSpan);
        using var output = Console.OpenStandardOutput();
        try
        {
            var response = Relay(arguments);
            try { Write(output, response); }
            finally { CryptographicOperations.ZeroMemory(response); }
        }
        // Swift's `catch`: whatever went wrong, Chrome gets the one answer below and never a reason.
        catch (Exception)
        {
            try { Write(output, "{\"ok\":false,\"error\":\"Unlock Vault and reopen this account’s browser from Vault to connect.\"}"u8); }
            catch (Exception error) when (error is IOException or ObjectDisposedException or NotSupportedException or UnauthorizedAccessException) { }
        }
        return 0;
    }

    private static void Write(Stream output, ReadOnlySpan<byte> message)
    {
        var frame = BrowserNativeFrame.Encode(message);
        try
        {
            output.Write(frame);
            output.Flush();
        }
        finally { CryptographicOperations.ZeroMemory(frame); }
    }

    /// <summary>Everything between Chrome's request and Vault's answer. Throws on any doubt.</summary>
    private static byte[] Relay(string[] arguments)
    {
        var configurationURL = BrowserNativeInstallation.ConfigurationPath(Profile());
        // Not a link, and nothing on the way from the profile folder to the file is one either.
        if (PlatformFiles.GetKind(configurationURL) != PathKind.File
            || PlatformFiles.FindReparsePoint(configurationURL, Path.GetDirectoryName(Path.GetDirectoryName(Path.GetDirectoryName(configurationURL)))) is not null
            || !PlatformFiles.IsOwnedByCurrentUser(configurationURL)
            || !PlatformFiles.IsRestrictedToCurrentUser(configurationURL)
            || new FileInfo(configurationURL).Length >= 4096)
        {
            throw AssistError.Denied;
        }
        var data = BrowserFiles.Read(configurationURL);
        string socketPath, token, extensionOrigin;
        try
        {
            // The file may have been replaced since its size was read.
            if (data.Length >= 4096) throw AssistError.Denied;
            // JSONDecoder: an object with these three keys, each a string.
            if (VaultJson.ParseObject(data) is not { } configuration
                || SteamJSONBridge.AsString(configuration["socketPath"]) is not { } path
                || SteamJSONBridge.AsString(configuration["token"]) is not { } secret
                || SteamJSONBridge.AsString(configuration["extensionOrigin"]) is not { } origin)
            {
                throw AssistError.Denied;
            }
            (socketPath, token, extensionOrigin) = (path, secret, origin);
        }
        finally { CryptographicOperations.ZeroMemory(data); }
        if (arguments.Length < 1 || arguments[0] != extensionOrigin + "/" || !ExtensionOrigin().IsMatch(extensionOrigin) || !PipePath().IsMatch(socketPath))
        {
            throw AssistError.Denied;
        }
        using var input = Console.OpenStandardInput();
        var message = BrowserNativeFrame.Read(input);
        if (message.Length > 8192 || VaultJson.Parse(message) is not JsonObject request
            || SteamJSONBridge.AsString(request["action"]) is not { } action || !Actions.Contains(action, StringComparer.Ordinal))
        {
            throw AssistError.Denied;
        }
        var envelope = VaultJson.Serialize(new JsonObject { ["token"] = token, ["request"] = request });
        var frame = BrowserNativeFrame.Encode(envelope);
        try
        {
            using var socket = BrowserNativeFrame.Connect(socketPath);
            socket.Write(frame);
            return BrowserNativeFrame.Read(socket);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(envelope);
            CryptographicOperations.ZeroMemory(frame);
        }
    }

    /// <summary>
    /// The profile folder of the Chrome that started this helper: the <c>--user-data-dir</c> of the parent, or of
    /// the grandparent when the parent is the command interpreter Chrome starts hosts through. Chrome's helper
    /// processes (<c>--type=</c>) never start a host and are refused.
    /// </summary>
    private static string Profile()
    {
        var parent = ProcessCatalog.Parent(ProcessCatalog.Current(), ProcessDetails.CommandLine) ?? throw AssistError.Denied;
        var browser = parent;
        if (IsCommandInterpreter(parent.ExecutableName))
        {
            browser = ProcessCatalog.Parent(parent, ProcessDetails.CommandLine) ?? throw AssistError.Denied;
        }
        if (browser.Arguments() is not { } launch) throw AssistError.Denied;
        // Read the command line as Chrome reads its own: switches end at a bare "--", and of a switch given
        // twice the last one counts.
        string? profile = null;
        foreach (var argument in launch.Skip(1))
        {
            if (argument == "--") break;
            if (argument.StartsWith("--type=", StringComparison.Ordinal)) throw AssistError.Denied;
            if (argument.StartsWith(UserDataSwitch, StringComparison.Ordinal)) profile = argument[UserDataSwitch.Length..];
        }
        if (profile is null || !Path.IsPathFullyQualified(profile)) throw AssistError.Denied;
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(profile));
    }

    /// <summary>
    /// Chrome runs a host as <c>%ComSpec% /d /c host arguments</c>, and the host inherits that variable from
    /// Chrome through the interpreter. So the interpreter is the program the variable names here, or cmd.exe.
    /// </summary>
    private static bool IsCommandInterpreter(string program)
    {
        if (string.Equals(program, "cmd.exe", StringComparison.OrdinalIgnoreCase)) return true;
        var named = Environment.GetEnvironmentVariable("ComSpec");
        if (string.IsNullOrEmpty(named)) return false;
        string name;
        try { name = Path.GetFileName(named.Trim('"')); }
        catch (ArgumentException) { return false; }
        return name.Length > 0 && string.Equals(program, name, StringComparison.OrdinalIgnoreCase);
    }

    private const string UserDataSwitch = "--user-data-dir=";

    [GeneratedRegex(@"^chrome-extension://[a-p]{32}\z", RegexOptions.CultureInvariant)]
    private static partial Regex ExtensionOrigin();

    // The name BrowserNativeServer gives its pipe.
    [GeneratedRegex(@"^\\\\\.\\pipe\\vault-native-[0-9a-f]{32}\z", RegexOptions.CultureInvariant)]
    private static partial Regex PipePath();
}

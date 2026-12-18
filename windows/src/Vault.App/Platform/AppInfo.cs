using System.IO;
using System.Text.Json.Nodes;
using Vault.Core;

namespace Vault.App.Platform;

/// <summary>
/// What <c>Bundle.main</c> answers on macOS: where the program is installed and what its <c>Info.plist</c>
/// says. On Windows the folder of <c>Vault.exe</c> plays the part of <c>Vault.app/Contents</c>, and
/// <c>Info.json</c> in it is <c>Info.plist</c> key for key (see windows/scripts/README.md).
/// </summary>
public sealed class AppInfo
{
    /// <summary>The bundle identifier of the test app (<c>Vault Test.exe</c>).</summary>
    public const string TestBundleIdentifier = "local.vault.testing";

    private static readonly Lazy<AppInfo> current = new(() => Load(DefaultFolder()), LazyThreadSafetyMode.ExecutionAndPublication);

    private readonly JsonObject info;

    private AppInfo(string executableFolder, JsonObject info)
    {
        ExecutableFolder = executableFolder;
        this.info = info;
    }

    /// <summary>The running program (<c>Bundle.main</c>). Read once.</summary>
    public static AppInfo Current => current.Value;

    /// <summary>
    /// Reads <c>Info.json</c> from the folder. A missing or unreadable file gives an <see cref="AppInfo"/>
    /// whose values are null, which is what <c>Bundle.main</c> gives a program that is not in an app bundle.
    /// </summary>
    public static AppInfo Load(string executableFolder)
    {
        ArgumentException.ThrowIfNullOrEmpty(executableFolder);
        var folder = Path.GetFullPath(executableFolder);
        JsonObject? parsed = null;
        try
        {
            var file = Path.Combine(folder, "Info.json");
            if (File.Exists(file)) parsed = VaultJson.ParseObject(File.ReadAllBytes(file));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // As a program outside a bundle: no identifier, default name and version.
            parsed = null;
        }
        return new AppInfo(folder, parsed ?? []);
    }

    /// <summary>The folder that holds the executable (<c>Bundle.main.bundleURL/Contents</c>).</summary>
    public string ExecutableFolder { get; }

    /// <summary><c>Bundle.main.resourceURL</c>: <c>&lt;folder of Vault.exe&gt;\Resources</c>.</summary>
    public string ResourcesFolder => Path.Combine(ExecutableFolder, "Resources");

    /// <summary>A file or folder inside <see cref="ResourcesFolder"/> (<c>resourceURL.appendingPathComponent</c>).</summary>
    public string Resource(params string[] components) => Path.Combine([ResourcesFolder, .. components]);

    /// <summary>
    /// A program installed next to the executable, e.g. <c>Helper("VaultBrowserBridge")</c> for
    /// <c>Bundle.main.executableURL</c>'s sibling. ".exe" is added when the name has no extension.
    /// </summary>
    public string Helper(string name)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        return Path.Combine(ExecutableFolder, Path.HasExtension(name) ? name : name + ".exe");
    }

    /// <summary><c>Bundle.main.bundleIdentifier</c>: "local.vault", "local.vault.testing", or null without Info.json.</summary>
    public string? BundleIdentifier => InfoString("CFBundleIdentifier");

    /// <summary>True for the test app: <c>Bundle.main.bundleIdentifier == "local.vault.testing"</c>.</summary>
    public bool IsTestApp => string.Equals(BundleIdentifier, TestBundleIdentifier, StringComparison.Ordinal);

    /// <summary>The name shown to the user: <c>CFBundleName</c>, "Vault" without Info.json.</summary>
    public string Name => InfoString("CFBundleName") is { Length: > 0 } name ? name : "Vault";

    /// <summary><c>CFBundleShortVersionString</c>, or null. The settings screen shows <c>ShortVersion ?? "0.1.0"</c>, as Swift does.</summary>
    public string? ShortVersion => InfoString("CFBundleShortVersionString");

    /// <summary><c>CFBundleVersion</c> (the build number), or null.</summary>
    public string? BuildVersion => InfoString("CFBundleVersion");

    /// <summary>The first URL scheme of <c>CFBundleURLTypes</c>: "vault" or "vault-test"; null without Info.json.</summary>
    public string? UrlScheme =>
        info["CFBundleURLTypes"] is JsonArray { Count: > 0 } types
        && types[0] is JsonObject first
        && first["CFBundleURLSchemes"] is JsonArray { Count: > 0 } schemes
        && schemes[0] is JsonValue scheme && scheme.TryGetValue<string>(out var text) ? text : null;

    /// <summary><c>MainWindowRequest.url</c>: <c>vault://main</c>, or null without a scheme.</summary>
    public string? MainWindowUrl => UrlScheme is { Length: > 0 } scheme ? scheme + "://main" : null;

    /// <summary><c>Bundle.main.object(forInfoDictionaryKey:) as? String</c>.</summary>
    public string? InfoString(string key) => info[key] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    /// <summary><c>Bundle.main.object(forInfoDictionaryKey:)</c> for values that are not strings; a copy, so the caller may change it.</summary>
    public JsonNode? InfoValue(string key) => info[key]?.DeepClone();

    private static string DefaultFolder()
    {
        var path = Environment.ProcessPath;
        var folder = path is null ? null : Path.GetDirectoryName(path);
        return string.IsNullOrEmpty(folder) ? AppContext.BaseDirectory : folder;
    }
}

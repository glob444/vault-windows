using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Vault.App.Design;
using Vault.App.Platform;
using Vault.App.Tests.Support;
using Vault.App.Views;
using Vault.Core;
using PlatformShell = Vault.App.Platform.Shell;

namespace Vault.App.Tests.Views;

/// <summary>What the tests of the Settings window, its panes and the export, recovery and SDA sheets share.</summary>
internal static class SettingsTestSupport
{
    /// <summary>The picture folder of this package: %TEMP%\vault-snap\app-settings-renders.</summary>
    public const string Pictures = "app-settings-renders";

    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);

    /// <summary>
    /// Saves a picture once the kit's animations (a switch sliding to its state) have finished, so the picture
    /// shows the state the view is in rather than a frame of the way there.
    /// </summary>
    public static string Snap(ViewHost host, string name)
    {
        var until = DateTime.UtcNow.AddMilliseconds(450);
        StaTest.PumpUntil(() => DateTime.UtcNow >= until, Timeout, "the animations to settle");
        return host.SavePng(Pictures, name);
    }

    /// <summary>Pumps the dispatcher until <paramref name="condition"/> holds.</summary>
    public static void WaitFor(Func<bool> condition, string what) => StaTest.PumpUntil(condition, Timeout, what);

    /// <summary>Every element under <paramref name="root"/>, visual and logical (a sheet or an alert window included).</summary>
    public static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        var seen = new HashSet<DependencyObject>();
        var stack = new Stack<DependencyObject>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var current = stack.Pop();
            if (!seen.Add(current)) continue;
            yield return current;
            if (current is Visual or System.Windows.Media.Media3D.Visual3D)
            {
                for (var i = VisualTreeHelper.GetChildrenCount(current) - 1; i >= 0; i--) stack.Push(VisualTreeHelper.GetChild(current, i));
            }
            foreach (var child in LogicalTreeHelper.GetChildren(current).OfType<DependencyObject>()) stack.Push(child);
        }
    }

    /// <summary>The element named <paramref name="name"/> under <paramref name="root"/>.</summary>
    public static T FindIn<T>(DependencyObject root, string name)
        where T : FrameworkElement =>
        Descendants(root).OfType<T>().FirstOrDefault(element => element.Name == name)
        ?? throw new InvalidOperationException($"No {typeof(T).Name} named '{name}'.");

    /// <summary>The button whose content is the text <paramref name="title"/> under <paramref name="root"/>.</summary>
    public static Button ButtonTitled(DependencyObject root, string title) =>
        Descendants(root).OfType<Button>().FirstOrDefault(button => button.Content as string == title)
        ?? throw new InvalidOperationException($"No button titled '{title}'.");

    /// <summary>Types into a password box as the user does (the kit's SecureText follows PasswordChanged).</summary>
    public static void TypeSecret(ViewHost host, string name, string text)
    {
        var box = host.Find<PasswordBox>(name);
        if (!box.IsVisible || !box.IsEnabled) throw new InvalidOperationException($"'{name}' cannot be typed into.");
        box.Password = text;
        host.Drain();
    }

    public static void TypeSecret(PasswordBox box, string text)
    {
        box.Password = text;
        StaTest.Flush();
    }

    /// <summary>Picks the item at <paramref name="index"/> of a combo box or segmented list as a click on it does.</summary>
    public static void Pick(ViewHost host, string name, int index)
    {
        var selector = host.Find<System.Windows.Controls.Primitives.Selector>(name);
        if (!selector.IsVisible || !selector.IsEnabled) throw new InvalidOperationException($"'{name}' cannot be used.");
        selector.SelectedIndex = index;
        host.Drain();
    }

    public static string TextOf(ViewHost host, string name) => host.Find<FrameworkElement>(name) switch
    {
        TextBlock block => block.Text,
        TextBox box => box.Text,
        TrimmedText trimmed => trimmed.Text,
        var other => throw new InvalidOperationException($"'{name}' is a {other.GetType().Name}."),
    };

    public static bool Shows(ViewHost host, string name) => host.TryFind<FrameworkElement>(name) is { IsVisible: true };

    /// <summary>
    /// A Cargo service on folders of the test: the handoff folders under <paramref name="folder"/>, the
    /// recipient key from <paramref name="recipient"/> and a Steam sign-in that always fails (no network).
    /// </summary>
    public static CargoGrantService Cargo(VaultModel model, string folder, Func<byte[]>? recipient = null) =>
        new(model, allowsTestDestination: false,
            handoffs: destination => new CargoHandoff(Path.Combine(folder, destination.DisplayName() + " Handoff")),
            readRecipient: _ => recipient is null ? throw new FileNotFoundException("No Cargo key in this test.") : recipient(),
            login: (_, _, _, _) => Task.FromException<CargoGrantTokens>(new InvalidOperationException("No Steam sign-in in tests.")));

    /// <summary>A Cargo recipient public key file, as Cargo publishes it.</summary>
    public static byte[] RecipientKeyFile() => new CargoPublicKey(CargoPublicKeyRole.Recipient, RandomNumberGenerator.GetBytes(32)).Encoded();

    /// <summary>A pairing as it is after "Create signing key", optionally with Cargo's key pinned.</summary>
    public static CargoPairing Pairing(bool pinned)
    {
        if (!pinned) return new CargoPairing { SigningPrivateKey = CargoHandoff.NewSigningPrivateKey() };
        var cargoKey = new CargoPublicKey(RecipientKeyFile(), CargoPublicKeyRole.Recipient);
        return new CargoPairing
        {
            SigningPrivateKey = CargoHandoff.NewSigningPrivateKey(),
            CargoPublicKey = cargoKey.PublicKey,
            CargoFingerprint = cargoKey.Fingerprint,
        };
    }

    /// <summary>
    /// Proxy locations without network: <paramref name="known"/> are in the cache file as found earlier, and
    /// every new check fails at once (the relay cannot be made).
    /// </summary>
    public static ProxyLocationService OfflineLocations(VaultModel model, params ProxyEndpoint[] known)
    {
        var file = Path.Combine(model.Store.Directory, "Browser", "Proxy Locations.json");
        if (known.Length != 0)
        {
            var locale = BrowserLocale.Create("DE", "Europe/Berlin") ?? throw new InvalidOperationException("No test locale.");
            new ProxyLocationCache(file).Save(known.ToDictionary(BrowserLocale.RouteKey, _ => locale));
        }
        return new ProxyLocationService(file)
        {
            MakeRelay = _ => throw ProxyError.BrowserRelay,
            Lookup = (_, _) => Task.FromResult<BrowserLocale?>(null),
        };
    }

    public static ProxyEndpoint Endpoint(string host = "proxy.example.net", string port = "1080") =>
        new() { Kind = ProxyEndpointKind.Socks5, Host = host, Port = port, Username = "relay", Password = "relay-pass" };

    /// <summary>An account with everything Cargo needs (login, password, SteamID, Guard secrets with a device ID).</summary>
    public static Account SteamAccount(string name, long steamID, CargoGrant? grant = null) => TestVault.Account(name, guard: true) with
    {
        Password = "pw-" + name,
        SteamID = steamID.ToString(System.Globalization.CultureInfo.InvariantCulture),
        GuardSecrets = TestVault.GuardSecrets() with { DeviceID = "android:00000000-0000-0000-0000-000000000001" },
        CargoGrant = grant,
    };

    /// <summary>An encrypted SDA store with one maFile, in <paramref name="folder"/>.</summary>
    public static SDAStore EncryptedSDAStore(string folder, string passkey)
    {
        _ = Directory.CreateDirectory(folder);
        const string maFile = """
            {"shared_secret":"AAECAwQFBgcICQoLDA0ODxAREhMU","serial_number":"1234567890","revocation_code":"R12345",
             "uri":"otpauth://totp/Steam:harbor01?secret=AAAA&issuer=Steam","server_time":1700000000,
             "account_name":"harbor01","token_gid":"abc","identity_secret":"FBQTEhEQDw4NDAsKCQgHBgUEAwIBAA=",
             "secret_1":"x","status":1,"device_id":"android:ca748b58-133d-73d0-adcd-109baa02c0fa","fully_enrolled":true,
             "Session":{"SteamID":76561198000000001}}
            """;
        var salt = RandomNumberGenerator.GetBytes(SDACrypto.SaltLength);
        var iv = RandomNumberGenerator.GetBytes(SDACrypto.IvLength);
        var entry = new SDAManifest.Entry("76561198000000001.maFile", steamID: "76561198000000001") with
        {
            EncryptionSalt = Convert.ToBase64String(salt),
            EncryptionIV = Convert.ToBase64String(iv),
        };
        var ciphertext = SDACrypto.Encrypt(Encoding.UTF8.GetBytes(maFile), passkey, salt, iv);
        File.WriteAllBytes(Path.Join(folder, entry.Filename), Encoding.UTF8.GetBytes(Convert.ToBase64String(ciphertext)));
        File.WriteAllBytes(Path.Join(folder, "manifest.json"), VaultJson.Encode(new SDAManifest(true, [entry])));
        return new SDAStore(folder);
    }

    /// <summary>Records what the views ask File Explorer and Windows Settings to open, instead of opening it.</summary>
    public sealed class RecordingLauncher : IShellLauncher, IDisposable
    {
        private readonly IShellLauncher previous = PlatformShell.Launcher;

        public RecordingLauncher() => PlatformShell.Launcher = this;

        public List<string> Opened { get; } = [];

        public List<string> Selected { get; } = [];

        public bool Open(string target)
        {
            lock (Opened) Opened.Add(target);
            return true;
        }

        public bool Select(string path)
        {
            lock (Selected) Selected.Add(path);
            return true;
        }

        public void Dispose() => PlatformShell.Launcher = previous;
    }
}

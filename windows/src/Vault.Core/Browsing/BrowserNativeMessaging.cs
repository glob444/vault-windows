using System.Buffers.Binary;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Microsoft.Win32;

namespace Vault.Core;

// Port of Sources/VaultCore/BrowserNativeMessaging.swift.
//
// What is different on Windows, and why:
// - Chrome on macOS looks for a native messaging host in the profile folder, so the Mac installs a copy of the
//   bridge, its manifest and its configuration there. Chrome on Windows looks in the registry of the user:
//   one key per host name, whose value is the path of one manifest. So here the bridge is not copied; one
//   manifest (in Vault's data folder) names the installed VaultBrowserBridge.exe, the registry names the
//   manifest, and only the configuration (binding.json) stays per profile. The bridge finds its profile
//   through the Chrome process that started it.
// - Chrome, Chromium and Chrome for Testing read HKCU\Software\Google\Chrome\NativeMessagingHosts; Chromium and
//   Chrome for Testing read HKCU\Software\Chromium\NativeMessagingHosts first. Nothing reads
//   "Software\Google\Chrome for Testing" (tried with Chrome for Testing 159). Both keys that are read are
//   written.
// - The private channel is a named pipe, not a Unix socket: BrowserNativeConfiguration.SocketPath holds the
//   pipe's full name (\\.\pipe\vault-native-...). The JSON key is still "socketPath".
// - A pipe has no receive or send timeout of its own; the stream returned by Connect applies Swift's four
//   seconds to every read and write.

/// <summary>
/// A separate capability from read-only capture. The account is taken from the
/// issued grant, never from the currently selected row or a browser-supplied ID.
/// <para>Swift relies on its callers running on the main actor. Here a lock makes every call atomic as well.</para>
/// </summary>
public sealed class BrowserCredentialGrants
{
    public const double Lifetime = 8 * 3600;

    private readonly record struct Grant(Guid AccountID, double Expires);

    private readonly Lock gate = new();
    private Dictionary<string, Grant> grants = new(StringComparer.Ordinal);
    private readonly byte[] pepper = AssistTokenSupport.Random();
    private readonly Func<double> now;

    /// <param name="now">Seconds on a monotonic clock; system uptime when null.</param>
    public BrowserCredentialGrants(Func<double>? now = null) => this.now = now ?? AssistTokenSupport.SystemUptime;

    private string Digest(string token) => Convert.ToHexString(HMACSHA256.HashData(pepper, Encoding.UTF8.GetBytes(token)));

    public string Issue(Guid accountID, double lifetime = Lifetime)
    {
        lock (gate)
        {
            grants = grants.Where(pair => pair.Value.Expires > now() && pair.Value.AccountID != accountID)
                .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
            if (grants.Count >= 512) throw AssistError.Unavailable;
            var token = Convert.ToBase64String(AssistTokenSupport.Random());
            grants[Digest(token)] = new Grant(accountID, now() + lifetime);
            return token;
        }
    }

    public Guid AccountID(string token)
    {
        ArgumentNullException.ThrowIfNull(token);
        lock (gate)
        {
            if (token.CharacterCount() != 44 || !grants.TryGetValue(Digest(token), out var grant) || !(grant.Expires > now())) throw AssistError.Denied;
            return grant.AccountID;
        }
    }

    public void Consume(string token, Guid accountID)
    {
        lock (gate)
        {
            if (AccountID(token) != accountID) throw AssistError.Denied;
            _ = grants.Remove(Digest(token));
        }
    }

    public void Revoke(Guid accountID)
    {
        lock (gate)
        {
            grants = grants.Where(pair => pair.Value.AccountID != accountID).ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
        }
    }

    public void RevokeAll()
    {
        lock (gate) grants.Clear();
    }
}

public sealed record BrowserNativeConfiguration
{
    public const string HostName = "local.vault.browser";

    /// <summary>The full name of Vault's private pipe, <c>\\.\pipe\vault-native-...</c>.</summary>
    [JsonPropertyName("socketPath")] public required string SocketPath { get; init; }
    [JsonPropertyName("token")] public required string Token { get; init; }
    [JsonPropertyName("extensionOrigin")] public required string ExtensionOrigin { get; init; }
}

public static class BrowserNativeInstallation
{
    /// <summary>The folder inside a profile that holds its <see cref="ConfigurationName"/>.</summary>
    public const string DirectoryName = "NativeMessagingHosts";
    public const string ConfigurationName = "binding.json";

    /// <summary>
    /// The keys below the user's registry root where Chrome looks for native messaging hosts. See the top of this file.
    /// </summary>
    internal static readonly IReadOnlyList<string> RegistryBases = [@"Software\Google\Chrome", @"Software\Chromium"];

    /// <summary>A value Vault puts in every host key it creates. A host key without it is somebody else's.</summary>
    internal const string OwnedValue = "VaultOwned";
    /// <summary>The keys above a host key that did not exist before Vault registered, so removal can take them away again.</summary>
    internal const string CreatedValue = "VaultCreatedKeys";

    /// <summary>The manifest Chrome reads, in Vault's data folder.</summary>
    public static string ManifestPath(string manifestDirectory) => Path.Combine(manifestDirectory, BrowserNativeConfiguration.HostName + ".json");

    /// <summary>Where the bridge started by <paramref name="profile"/>'s Chrome finds its configuration.</summary>
    public static string ConfigurationPath(string profile) => Path.Combine(profile, DirectoryName, ConfigurationName);

    /// <summary>
    /// Writes the profile's configuration, the manifest and the registration for the current user. Safe to
    /// repeat. Throws <see cref="AssistError.Unavailable"/> when the bridge is missing or when another
    /// program's registration holds Vault's host name.
    /// </summary>
    /// <param name="profile">The Chrome profile folder (<c>--user-data-dir</c>).</param>
    /// <param name="helperSource">The full path of the installed <c>VaultBrowserBridge.exe</c>. It is used where it is, not copied.</param>
    /// <param name="configuration">The pipe, token and extension this profile's bridge may use.</param>
    /// <param name="manifestDirectory">A folder in Vault's data folder for the manifest.</param>
    /// <param name="trustedRoot">As in <see cref="AccountBrowser.CreateProfile"/>: the folder above the profile that needs no link check.</param>
    public static void Install(string profile, string helperSource, BrowserNativeConfiguration configuration, string manifestDirectory,
        string? trustedRoot = null) =>
        Install(profile, helperSource, configuration, manifestDirectory, trustedRoot, Registry.CurrentUser, RegistryBases);

    internal static void Install(string profile, string helperSource, BrowserNativeConfiguration configuration, string manifestDirectory,
        string? trustedRoot, RegistryKey root, IReadOnlyList<string> bases)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        if (!Path.IsPathFullyQualified(helperSource) || !Path.IsPathFullyQualified(manifestDirectory)
            || PlatformFiles.GetKind(helperSource) != PathKind.File)
        {
            throw AssistError.Unavailable;
        }
        var path = ManifestPath(Path.GetFullPath(manifestDirectory));
        Refuse(root, bases, path);
        var directory = Path.Combine(profile, DirectoryName);
        AccountBrowser.CreateProfile(directory, trustedRoot);
        // The bridge refuses a configuration that anybody but the user may open, so the file is created that way.
        BrowserFiles.WriteAtomically(Path.Combine(directory, ConfigurationName), VaultJson.Encode(configuration), currentUserOnly: true);
        var manifest = new JsonObject
        {
            ["name"] = BrowserNativeConfiguration.HostName,
            ["description"] = "Vault account password manager",
            ["path"] = Path.GetFullPath(helperSource),
            ["type"] = "stdio",
            ["allowed_origins"] = new JsonArray(configuration.ExtensionOrigin + "/"),
        };
        _ = Directory.CreateDirectory(Path.GetFullPath(manifestDirectory));
        var data = VaultJson.Serialize(manifest, sortedKeys: true);
        // Every profile writes the same manifest; a Chrome that is reading it is left alone.
        if (!Holds(path, data)) BrowserFiles.WriteAtomically(path, data);
        Register(root, bases, path);
    }

    /// <summary>
    /// Takes away the registration and the manifest: everything <see cref="Install(string, string, BrowserNativeConfiguration, string, string?)"/>
    /// left outside the profile folders. Safe to repeat, and safe when nothing was installed. A registration
    /// Vault did not write is left as it is.
    /// </summary>
    public static void Remove(string manifestDirectory) => Remove(manifestDirectory, Registry.CurrentUser, RegistryBases);

    internal static void Remove(string manifestDirectory, RegistryKey root, IReadOnlyList<string> bases)
    {
        Unregister(root, bases);
        try { File.Delete(ManifestPath(Path.GetFullPath(manifestDirectory))); }
        catch (DirectoryNotFoundException) { }
    }

    private static bool Holds(string path, ReadOnlySpan<byte> data)
    {
        try { return BrowserFiles.Read(path).AsSpan().SequenceEqual(data); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
    }

    private static string HostKey(string @base) => @base + @"\" + DirectoryName + @"\" + BrowserNativeConfiguration.HostName;

    private static bool IsVaults(RegistryKey host) => host.GetValue(OwnedValue) is not null;

    private static bool Names(RegistryKey host, string manifest) =>
        host.GetValue("") is string value && string.Equals(value, manifest, StringComparison.OrdinalIgnoreCase);

    /// <summary>Throws before anything is written when a host key that is not Vault's names another manifest.</summary>
    private static void Refuse(RegistryKey root, IReadOnlyList<string> bases, string manifest)
    {
        foreach (var @base in bases)
        {
            using var host = root.OpenSubKey(HostKey(@base));
            if (host is not null && !IsVaults(host) && !Names(host, manifest)) throw AssistError.Unavailable;
        }
    }

    private static void Register(RegistryKey root, IReadOnlyList<string> bases, string manifest)
    {
        foreach (var @base in bases)
        {
            var name = HostKey(@base);
            using (var existing = root.OpenSubKey(name, writable: true))
            {
                if (existing is not null)
                {
                    // Somebody else's key that already names this manifest works and is not Vault's to change.
                    if (IsVaults(existing) && !Names(existing, manifest)) existing.SetValue("", manifest, RegistryValueKind.String);
                    continue;
                }
            }
            // Remember which keys on the way did not exist, deepest last.
            List<string> created = [];
            var parts = name.Split('\\');
            for (var count = 1; count < parts.Length; count++)
            {
                var ancestor = string.Join('\\', parts, 0, count);
                using var key = root.OpenSubKey(ancestor);
                if (key is null) created.Add(ancestor);
            }
            using var host = root.CreateSubKey(name, writable: true);
            // Another Vault may have created it in this very moment; its list of created keys is the true one.
            if (IsVaults(host))
            {
                if (!Names(host, manifest)) host.SetValue("", manifest, RegistryValueKind.String);
                continue;
            }
            host.SetValue(OwnedValue, 1, RegistryValueKind.DWord);
            host.SetValue(CreatedValue, created.ToArray(), RegistryValueKind.MultiString);
            host.SetValue("", manifest, RegistryValueKind.String);
        }
    }

    private static void Unregister(RegistryKey root, IReadOnlyList<string> bases)
    {
        // First every host key of Vault's, then the keys Vault created above them: two host keys can share one.
        HashSet<string> created = new(StringComparer.OrdinalIgnoreCase);
        foreach (var @base in bases)
        {
            var name = HostKey(@base);
            using (var host = root.OpenSubKey(name, writable: true))
            {
                if (host is null || !IsVaults(host)) continue;
                // A key somebody put below Vault's own is not Vault's to delete: only Vault's values go.
                if (host.SubKeyCount > 0)
                {
                    host.DeleteValue("", throwOnMissingValue: false);
                    host.DeleteValue(CreatedValue, throwOnMissingValue: false);
                    host.DeleteValue(OwnedValue, throwOnMissingValue: false);
                    continue;
                }
                // The list is read from the registry, so it is believed only for keys on the way to this host key.
                foreach (var ancestor in host.GetValue(CreatedValue) as string[] ?? [])
                {
                    if (ancestor.Length > 0 && name.StartsWith(ancestor + @"\", StringComparison.OrdinalIgnoreCase)) _ = created.Add(ancestor);
                }
            }
            root.DeleteSubKey(name, throwOnMissingSubKey: false);
        }
        // Deepest first, and only a key with nothing in it.
        foreach (var ancestor in created.OrderByDescending(key => key.Length))
        {
            using (var key = root.OpenSubKey(ancestor))
            {
                if (key is null || key.SubKeyCount > 0 || key.ValueCount > 0) continue;
            }
            try { root.DeleteSubKey(ancestor, throwOnMissingSubKey: false); }
            // Something was put into it in between: it stays.
            catch (InvalidOperationException) { }
        }
    }
}

/// <summary>
/// Bounded, little-endian frames are used both on Chromium's stdio pipe and on
/// Vault's private pipe. No secrets are put in URLs, argv, logs, or HTTP.
/// </summary>
public static class BrowserNativeFrame
{
    public const int MaximumBytes = 65_536;

    /// <summary>What every pipe of Vault's is called, before the random part.</summary>
    public const string PipePrefix = @"\\.\pipe\";

    /// <summary>Swift's <c>SO_RCVTIMEO</c> and <c>SO_SNDTIMEO</c>: how long one read or one write on the private pipe may take.</summary>
    public const double TransferTimeout = 4;

    public static byte[] Encode(ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty || data.Length > MaximumBytes) throw AssistError.Denied;
        var frame = new byte[4 + data.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(frame, (uint)data.Length);
        data.CopyTo(frame.AsSpan(4));
        return frame;
    }

    /// <summary>The message, or null while more bytes are needed.</summary>
    public static byte[]? Decode(ReadOnlySpan<byte> data)
    {
        if (data.Length > MaximumBytes + 4) throw AssistError.Denied;
        if (data.Length < 4) return null;
        var length = BinaryPrimitives.ReadUInt32LittleEndian(data);
        if (length == 0 || length > MaximumBytes || data.Length > length + 4) throw AssistError.Denied;
        return data.Length == length + 4 ? data[4..].ToArray() : null;
    }

    /// <summary>Reads exactly one frame. For the bridge's standard input and for a stream from <see cref="Connect"/>.</summary>
    public static byte[] Read(Stream handle)
    {
        ArgumentNullException.ThrowIfNull(handle);
        var buffer = new byte[4];
        var count = 0;
        while (true)
        {
            var remaining = Remaining(ref buffer, count);
            var read = handle.Read(buffer, count, remaining);
            if (read <= 0) throw AssistError.Unavailable;
            count += read;
            if (Decode(buffer.AsSpan(0, count)) is { } message) return message;
        }
    }

    public static async Task<byte[]> ReadAsync(Stream handle, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(handle);
        var buffer = new byte[4];
        var count = 0;
        while (true)
        {
            var remaining = Remaining(ref buffer, count);
            var read = await handle.ReadAsync(buffer.AsMemory(count, remaining), cancellationToken).ConfigureAwait(false);
            if (read <= 0) throw AssistError.Unavailable;
            count += read;
            if (Decode(buffer.AsSpan(0, count)) is { } message) return message;
        }
    }

    /// <summary>How many bytes the frame still lacks: the rest of the length, then the rest of the message. Makes room for them.</summary>
    private static int Remaining(ref byte[] buffer, int count)
    {
        if (count < 4) return 4 - count;
        var length = BinaryPrimitives.ReadUInt32LittleEndian(buffer);
        if (length == 0 || length > MaximumBytes) throw AssistError.Denied;
        var size = (int)length + 4;
        if (buffer.Length < size) Array.Resize(ref buffer, size);
        return size - count;
    }

    /// <summary>
    /// Connects to Vault's private pipe. Throws <see cref="AssistError.Unavailable"/> when nothing listens
    /// there and <see cref="AssistError.Denied"/> when the pipe belongs to another user or the name is no pipe's.
    /// </summary>
    public static Stream Connect(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (!path.StartsWith(PipePrefix, StringComparison.Ordinal) || path.Length == PipePrefix.Length
            || path.AsSpan(PipePrefix.Length).ContainsAny('\\', '/', '\0'))
        {
            throw AssistError.Denied;
        }
        var name = path[PipePrefix.Length..];
        // connect() on the Mac fails at once when Vault is not listening. A pipe client would instead keep
        // trying for the whole timeout, so first look whether the pipe is there at all; looking does not connect.
        if (!Exists(name)) throw AssistError.Unavailable;
        // Vault only has to know who is calling; it must not be able to act as the caller.
        var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly,
            TokenImpersonationLevel.Identification, HandleInheritability.None);
        try
        {
            // All instances may be busy for a moment while Vault opens the next one.
            pipe.Connect(TimeSpan.FromSeconds(TransferTimeout));
            return new TimedPipe(pipe, TimeSpan.FromSeconds(TransferTimeout));
        }
        // The pipe's owner is not the current user.
        catch (UnauthorizedAccessException)
        {
            pipe.Dispose();
            throw AssistError.Denied;
        }
        catch (Exception error) when (error is TimeoutException or IOException)
        {
            pipe.Dispose();
            throw AssistError.Unavailable;
        }
        catch
        {
            pipe.Dispose();
            throw;
        }
    }

    private static bool Exists(string name)
    {
        try
        {
            foreach (var pipe in Directory.EnumerateFiles(PipePrefix))
            {
                if (pipe.AsSpan(pipe.LastIndexOf('\\') + 1).Equals(name, StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }
        // The list could not be read: let the connection attempt decide.
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException) { return true; }
    }

    /// <summary>
    /// A connected pipe whose every read and write fails after <paramref name="timeout"/>, as a socket with
    /// <c>SO_RCVTIMEO</c> and <c>SO_SNDTIMEO</c> does. The synchronous calls wait on a thread: they are for the
    /// bridge, which has nothing else to do, not for a thread that draws a window.
    /// </summary>
    private sealed class TimedPipe(NamedPipeClientStream pipe, TimeSpan timeout) : Stream
    {
        public override bool CanRead => true;
        public override bool CanWrite => true;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Flush() { }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(timeout);
            try { return await pipe.ReadAsync(buffer, limit.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { throw new IOException("The pipe did not answer in time."); }
        }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(timeout);
            try { await pipe.WriteAsync(buffer, limit.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { throw new IOException("The pipe did not take the data in time."); }
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override int Read(byte[] buffer, int offset, int count) =>
            Task.Run(() => ReadAsync(buffer.AsMemory(offset, count)).AsTask()).GetAwaiter().GetResult();

        public override void Write(byte[] buffer, int offset, int count) =>
            Task.Run(() => WriteAsync(buffer.AsMemory(offset, count)).AsTask()).GetAwaiter().GetResult();

        protected override void Dispose(bool disposing)
        {
            if (disposing) pipe.Dispose();
            base.Dispose(disposing);
        }
    }
}

using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using Vault.Core;

namespace Vault.Core.Tests;

/// <summary>
/// Process-wide measurements (handle counts) must not run next to tests that start processes.
/// xUnit runs a collection that disables parallelization by itself.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class PlatformSerialCollection
{
    public const string Name = "Platform serial";
}

/// <summary>Helpers shared by the platform tests. Internal to this folder.</summary>
internal static partial class PlatformTestSupport
{
    /// <summary>
    /// The upper bound for anything a test waits for. Generous on purpose: a test never passes or
    /// fails because something was quick or slow, only because an event did or did not happen.
    /// </summary>
    public static readonly TimeSpan Limit = TimeSpan.FromSeconds(90);

    /// <summary>
    /// The Node the product ships: the pinned private runtime (<c>.build\tf2-runtime\node.exe</c>, Node 24), so that
    /// every claim tested here holds for the program Vault really confines. It is opened to restricted children
    /// once, as NodeHelperProcess does before each start. A missing runtime fails the tests instead of letting
    /// another Node stand in.
    /// </summary>
    public static string Node { get; } = FindRuntime();

    public static string Cmd { get; } = Path.Combine(Environment.SystemDirectory, "cmd.exe");

    public static string PowerShell { get; } = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");

    /// <summary>The least a Windows program needs. Nothing of the test's own environment besides.</summary>
    public static Dictionary<string, string> SystemEnvironment() => ChildEnvironment.FromCurrent(ChildEnvironment.SystemNames);

    public static Dictionary<string, string> DesktopEnvironment() => ChildEnvironment.FromCurrent(ChildEnvironment.DesktopNames);

    private static string FindRuntime()
    {
        var path = Path.Combine(RepoPaths.Root, ".build", "tf2-runtime", "node.exe");
        if (!File.Exists(path))
            throw new InvalidOperationException($"The private Node runtime is missing ({path}). Run windows\\scripts\\prepare-tf2.ps1 first.");
        PlatformFiles.AllowRestrictedAccess(path);
        return path;
    }

    /// <summary>
    /// The switches Node needs to start a script under a restricted token: without them it looks
    /// at every folder above the script (to resolve links), and those are closed to it.
    /// </summary>
    public static readonly IReadOnlyList<string> NodeSwitches = ["--preserve-symlinks", "--preserve-symlinks-main"];

    /// <summary>
    /// Starts Node on a script written into <paramref name="folder"/>, with the default (strictest)
    /// confinement unless configured otherwise. The folder is opened for reading to restricted
    /// children, as Vault does with the folder of its helper.
    /// </summary>
    public static SandboxedProcess StartNode(TempDirectory folder, string script, IReadOnlyList<string>? arguments = null,
        Func<SandboxedProcessOptions, SandboxedProcessOptions>? configure = null)
    {
        var path = folder.File("script-" + Guid.NewGuid().ToString("N") + ".cjs");
        File.WriteAllText(path, script, new UTF8Encoding(false));
        PlatformFiles.AllowRestrictedAccess(folder.Path);
        var options = new SandboxedProcessOptions
        {
            Executable = Node,
            Arguments = [.. NodeSwitches, path, .. arguments ?? []],
            WorkingDirectory = folder.Path,
            Environment = SystemEnvironment(),
        };
        return SandboxedProcess.Start(configure is null ? options : configure(options));
    }

    /// <summary>Starts Windows PowerShell on a script written into <paramref name="folder"/>, unconfined unless configured.</summary>
    public static SandboxedProcess StartPowerShell(TempDirectory folder, string script, IReadOnlyList<string>? arguments = null,
        Func<SandboxedProcessOptions, SandboxedProcessOptions>? configure = null)
    {
        var path = folder.File("script-" + Guid.NewGuid().ToString("N") + ".ps1");
        // Windows PowerShell reads a script without a byte order mark in the system code page.
        File.WriteAllText(path, script, new UTF8Encoding(true));
        var options = new SandboxedProcessOptions
        {
            Executable = PowerShell,
            Arguments = ["-NoLogo", "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", path, .. arguments ?? []],
            WorkingDirectory = folder.Path,
            Environment = DesktopEnvironment(),
            LowIntegrity = false,
            RestrictedToken = false,
            SingleProcess = false,
            UserInterface = UserInterfaceRestriction.None,
        };
        return SandboxedProcess.Start(configure is null ? options : configure(options));
    }

    public static async Task<byte[]> ReadToEndAsync(Stream stream)
    {
        using var collected = new MemoryStream();
        var buffer = new byte[16384];
        while (true)
        {
            var read = await stream.ReadAsync(buffer).AsTask().WaitAsync(Limit);
            if (read == 0) return collected.ToArray();
            collected.Write(buffer, 0, read);
        }
    }

    public static async Task<string> ReadTextToEndAsync(Stream stream) => Encoding.UTF8.GetString(await ReadToEndAsync(stream));

    /// <summary>Reads one line (without its line break), or null at the end of the stream.</summary>
    public static async Task<string?> ReadLineAsync(Stream stream)
    {
        var line = new List<byte>();
        var one = new byte[1];
        while (true)
        {
            var read = await stream.ReadAsync(one).AsTask().WaitAsync(Limit);
            if (read == 0) return line.Count == 0 ? null : Encoding.UTF8.GetString(line.ToArray());
            if (one[0] == (byte)'\n') return Encoding.UTF8.GetString(line.ToArray()).TrimEnd('\r');
            line.Add(one[0]);
        }
    }

    /// <summary>Reads lines until one starts with <paramref name="prefix"/> and returns it; fails at the end of the stream.</summary>
    public static async Task<string> ReadUntilAsync(Stream stream, string prefix)
    {
        var seen = new List<string>();
        while (true)
        {
            var line = await ReadLineAsync(stream);
            if (line is null) throw new Xunit.Sdk.XunitException("The child ended before printing '" + prefix + "'. It printed: " + string.Join(" | ", seen));
            if (line.StartsWith(prefix, StringComparison.Ordinal)) return line;
            seen.Add(line);
        }
    }

    public static async Task<int> ExitCodeAsync(SandboxedProcess process) => await process.Exited.WaitAsync(Limit);

    /// <summary>A junction (a folder link any user may create) at <paramref name="link"/> that points to <paramref name="target"/>.</summary>
    public static async Task CreateJunctionAsync(string link, string target)
    {
        using var process = SandboxedProcess.Start(new SandboxedProcessOptions
        {
            Executable = Cmd,
            // mklink is built into cmd; these two paths hold no character cmd treats specially.
            Arguments = ["/d", "/c", "mklink", "/J", link, target],
            WorkingDirectory = Path.GetDirectoryName(link)!,
            Environment = SystemEnvironment(),
            LowIntegrity = false,
            RestrictedToken = false,
            UserInterface = UserInterfaceRestriction.None,
        });
        var output = ReadTextToEndAsync(process.StandardOutput);
        var errors = ReadTextToEndAsync(process.StandardError!);
        var code = await ExitCodeAsync(process);
        Assert.True(code == 0, "mklink failed: " + await output + await errors);
        Assert.Equal(PathKind.ReparsePoint, PlatformFiles.GetKind(link));
    }

    /// <summary>Removes a junction without touching what it points to.</summary>
    public static void RemoveJunction(string link)
    {
        if (PlatformFiles.GetKind(link) == PathKind.ReparsePoint) Directory.Delete(link);
    }
}

/// <summary>What a process's token says about itself, read through plain Win32 for the confinement tests.</summary>
/// <summary>Removal of the credentials the tests put into the user's real Credential Manager.</summary>
internal static partial class PlatformTestSupport
{
    /// <summary>
    /// Removes a test's credential and proves it gone. <see cref="CredentialStore.Delete"/> already watches the
    /// credential stay away for its confirmation window; the enumeration afterwards is a second, different look.
    /// Windows was measured to lose deletions while several processes use Credential Manager, so the removal is
    /// repeated, and a credential that cannot be removed fails the test: nothing may be left in the user's store.
    /// </summary>
    public static void RemoveCredential(string target)
    {
        PlatformException? last = null;
        for (var attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                _ = CredentialStore.Delete(target);
                if (CredentialStore.FindTargets(target).Count == 0) return;
            }
            catch (PlatformException error) { last = error; }
        }
        Assert.Fail($"The test credential '{target}' could not be removed from Credential Manager" + (last is null ? "." : $" ({last.Message})."));
    }
}

internal sealed record PlatformTokenReader(SecurityIdentifier User, bool UserIsDenyOnly, IReadOnlyList<SecurityIdentifier> EnabledGroups,
    SecurityIdentifier? LogonSession, IReadOnlyList<SecurityIdentifier> RestrictingSids, IReadOnlyList<SecurityIdentifier> DefaultAccessList,
    uint IntegrityLevel, IReadOnlyList<string> Privileges)
{
    private const int TokenPrivileges = 3, TokenRestrictedSids = 11;
    private const uint GroupEnabled = 0x4, GroupUseForDenyOnly = 0x10;

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern unsafe bool LookupPrivilegeNameW(string? system, long* luid, char* name, ref uint length);

    public static unsafe PlatformTokenReader Read(int processId)
    {
        using var process = PlatformNative.OpenProcess(PlatformNative.ProcessQueryLimitedInformation, false, (uint)processId);
        Assert.False(process.IsInvalid);
        Assert.True(PlatformNative.OpenProcessToken(process, PlatformNative.TokenQuery, out var token), "The child's token could not be opened.");
        using (token)
        {
            byte[] Information(int kind)
            {
                _ = PlatformNative.GetTokenInformation(token, kind, null, 0, out var needed);
                var buffer = new byte[Math.Max(needed, 8)];
                fixed (byte* raw = buffer) Assert.True(PlatformNative.GetTokenInformation(token, kind, raw, (uint)buffer.Length, out _), "GetTokenInformation " + kind);
                return buffer;
            }

            // TOKEN_GROUPS: a count, then (aligned) that many SID_AND_ATTRIBUTES.
            List<(SecurityIdentifier Sid, uint Attributes)> Sids(int kind)
            {
                var list = new List<(SecurityIdentifier, uint)>();
                fixed (byte* raw = Information(kind))
                {
                    var entries = (PlatformNative.SidAndAttributes*)(raw + sizeof(nint));
                    for (var i = 0u; i < *(uint*)raw; i++) list.Add((new SecurityIdentifier(entries[i].Sid), entries[i].Attributes));
                }
                return list;
            }

            SecurityIdentifier user;
            uint userAttributes, integrity;
            fixed (byte* raw = Information(PlatformNative.TokenUser))
            {
                var entry = (PlatformNative.SidAndAttributes*)raw;
                user = new SecurityIdentifier(entry->Sid);
                userAttributes = entry->Attributes;
            }
            fixed (byte* raw = Information(PlatformNative.TokenIntegrityLevel))
            {
                var sid = (byte*)((PlatformNative.SidAndAttributes*)raw)->Sid;
                integrity = *(uint*)(sid + 8 + 4 * (sid[1] - 1));
            }
            var groups = Sids(PlatformNative.TokenGroups);
            var access = new List<SecurityIdentifier>();
            fixed (byte* raw = Information(PlatformNative.TokenDefaultDacl))
            {
                // TOKEN_DEFAULT_DACL: one pointer to an ACL (8 bytes of header, then the entries).
                var list = *(byte**)raw;
                Assert.True(list != null, "The token has no default access list.");
                var entry = list + 8;
                for (var i = 0; i < *(ushort*)(list + 4); i++)
                {
                    Assert.Equal(0, entry[0]); // ACCESS_ALLOWED_ACE: header (4), mask (4), then the identity
                    Assert.Equal(0x10000000u, *(uint*)(entry + 4)); // GENERIC_ALL
                    access.Add(new SecurityIdentifier((nint)(entry + 8)));
                    entry += *(ushort*)(entry + 2);
                }
            }
            var privileges = new List<string>();
            fixed (byte* raw = Information(TokenPrivileges))
            {
                // TOKEN_PRIVILEGES: a count, then LUID_AND_ATTRIBUTES of 12 bytes each.
                var name = stackalloc char[128];
                for (var i = 0u; i < *(uint*)raw; i++)
                {
                    var length = 128u;
                    Assert.True(LookupPrivilegeNameW(null, (long*)(raw + 4 + 12 * i), name, ref length));
                    privileges.Add(new string(name, 0, (int)length));
                }
            }
            return new PlatformTokenReader(user, (userAttributes & GroupUseForDenyOnly) != 0,
                [.. groups.Where(group => (group.Attributes & GroupEnabled) != 0 && (group.Attributes & GroupUseForDenyOnly) == 0).Select(group => group.Sid)],
                groups.Where(group => (group.Attributes & PlatformNative.SeGroupLogonId) == PlatformNative.SeGroupLogonId).Select(group => group.Sid).FirstOrDefault(),
                [.. Sids(TokenRestrictedSids).Select(entry => entry.Sid)], access, integrity, privileges);
        }
    }
}

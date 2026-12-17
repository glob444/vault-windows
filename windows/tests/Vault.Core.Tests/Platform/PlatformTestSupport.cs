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
internal static class PlatformTestSupport
{
    /// <summary>
    /// The upper bound for anything a test waits for. Generous on purpose: a test never passes or
    /// fails because something was quick or slow, only because an event did or did not happen.
    /// </summary>
    public static readonly TimeSpan Limit = TimeSpan.FromSeconds(90);

    public static string Node { get; } = FindOnPath("node.exe");

    public static string Cmd { get; } = Path.Combine(Environment.SystemDirectory, "cmd.exe");

    public static string PowerShell { get; } = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");

    /// <summary>The least a Windows program needs. Nothing of the test's own environment besides.</summary>
    public static Dictionary<string, string> SystemEnvironment() => ChildEnvironment.FromCurrent(ChildEnvironment.SystemNames);

    public static Dictionary<string, string> DesktopEnvironment() => ChildEnvironment.FromCurrent(ChildEnvironment.DesktopNames);

    private static string FindOnPath(string file)
    {
        foreach (var folder in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            string candidate;
            try { candidate = Path.Combine(folder.Trim().Trim('"'), file); }
            catch (ArgumentException) { continue; }
            if (File.Exists(candidate)) return Path.GetFullPath(candidate);
        }
        throw new InvalidOperationException(file + " was not found on the PATH; the platform tests need it.");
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

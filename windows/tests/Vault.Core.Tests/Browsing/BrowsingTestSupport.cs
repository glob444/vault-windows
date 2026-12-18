using System.Diagnostics;
using System.Globalization;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32;

namespace Vault.Core.Tests;

/// <summary>
/// Tests that start programs, list processes and measure how long closing takes run one after another, and not
/// while the rest of the suite keeps every processor busy.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class BrowsingProcessCollection
{
    public const string Name = "Browsing processes";
}

/// <summary>A test that needs the built native messaging host. Skipped, with the reason, when it is not there.</summary>
public sealed class BrowsingBridgeFactAttribute : FactAttribute
{
    public BrowsingBridgeFactAttribute()
    {
        if (BrowsingTestSupport.Bridge is null) Skip = "VaultBrowserBridge.exe is not built (build windows/src/Vault.BrowserBridge, or set VAULT_TEST_BRIDGE).";
    }
}

/// <summary>A test that drives the pinned Chrome for Testing. Skipped, with the reason, when it is not installed.</summary>
public sealed class BrowsingChromeFactAttribute : FactAttribute
{
    public BrowsingChromeFactAttribute()
    {
        if (BrowsingTestSupport.Chrome is null) Skip = "Chrome for Testing is not installed (windows/scripts/get-chrome-for-testing.ps1, or set VAULT_TEST_CHROME).";
    }
}

internal static class BrowsingTestSupport
{
    /// <summary>How long a test waits for something that normally takes a moment. A wait that reaches it fails the test.</summary>
    public static readonly TimeSpan Limit = TimeSpan.FromSeconds(90);

    public static string PowerShell { get; } = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
    public static string Cmd { get; } = Path.Combine(Environment.SystemDirectory, "cmd.exe");

    /// <summary>The .NET the tests run on. A bridge that was built, not published, needs to be told where it is.</summary>
    public static string DotnetRoot { get; } = Path.GetFullPath(Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", ".."));

    /// <summary>
    /// The checkout the tests belong to. The build script tests a copy that leaves out what it does not build
    /// (Chrome for Testing, for one) and names the real checkout in VAULT_LIVE_ROOT.
    /// </summary>
    public static string LiveRoot { get; } = Environment.GetEnvironmentVariable("VAULT_LIVE_ROOT") is { Length: > 0 } live && Directory.Exists(live) ? live : RepoPaths.Root;

    /// <summary>The pinned Chrome for Testing, or null: VAULT_TEST_CHROME (what test.ps1 sets), else the newest one in .build.</summary>
    public static string? Chrome { get; } = FindChrome();

    /// <summary>The built native messaging host, or null: VAULT_TEST_BRIDGE, else the build output next to the sources.</summary>
    public static string? Bridge { get; } = FindBridge();

    private static string? FindChrome()
    {
        if (Environment.GetEnvironmentVariable("VAULT_TEST_CHROME") is { Length: > 0 } named) return File.Exists(named) ? Path.GetFullPath(named) : null;
        foreach (var root in new[] { LiveRoot, RepoPaths.Root }.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var folder = Path.Combine(root, ".build", "chrome-for-testing");
            if (!Directory.Exists(folder)) continue;
            var found = Directory.GetDirectories(folder)
                .Select(version => (Version: System.Version.TryParse(Path.GetFileName(version), out var parsed) ? parsed : new Version(0, 0),
                    Path: Path.Combine(version, "chrome-win64", "chrome.exe")))
                .Where(candidate => File.Exists(candidate.Path)).OrderByDescending(candidate => candidate.Version).Select(candidate => candidate.Path).FirstOrDefault();
            if (found is not null) return found;
        }
        return null;
    }

    private static string? FindBridge()
    {
        if (Environment.GetEnvironmentVariable("VAULT_TEST_BRIDGE") is { Length: > 0 } named) return File.Exists(named) ? Path.GetFullPath(named) : null;
        var output = Path.Combine(RepoPaths.Root, "windows", "src", "Vault.BrowserBridge", "bin");
        // The newest build wins: the one made together with these tests.
        return new[] { "Debug", "Release" }.Select(configuration => Path.Combine(output, configuration, "net10.0-windows", "VaultBrowserBridge.exe"))
            .Where(File.Exists).OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault();
    }

    /// <summary>A key under HKCU\Software\Vault Tests that stands in for the user's registry root. Deleted with everything in it on disposal.</summary>
    public sealed class RegistryRoot : IDisposable
    {
        private const string Parent = @"Software\Vault Tests";
        private readonly string name = "browsing-" + Guid.NewGuid().ToString("N");

        public RegistryRoot() => Key = Registry.CurrentUser.CreateSubKey(Parent + @"\" + name, writable: true);

        public RegistryKey Key { get; }

        public void Dispose()
        {
            Key.Dispose();
            Registry.CurrentUser.DeleteSubKeyTree(Parent + @"\" + name, throwOnMissingSubKey: false);
            // The parent goes too once the last test's key is gone. Another test may be adding one right now: then it stays.
            try
            {
                using var parent = Registry.CurrentUser.OpenSubKey(Parent);
                if (parent is { SubKeyCount: 0, ValueCount: 0 }) Registry.CurrentUser.DeleteSubKey(Parent, throwOnMissingSubKey: false);
            }
            catch (InvalidOperationException) { }
        }
    }

    /// <summary>Everything below a key, as text, to compare two states of the registry.</summary>
    public static string Dump(RegistryKey key)
    {
        var text = new StringBuilder();
        void Walk(RegistryKey current, string path)
        {
            foreach (var name in current.GetValueNames().Order(StringComparer.Ordinal))
            {
                var value = current.GetValue(name);
                var shown = value is string[] list ? "[" + string.Join("|", list) + "]" : Convert.ToString(value, CultureInfo.InvariantCulture);
                _ = text.Append(path).Append(" @").Append(name).Append(" = ").Append(current.GetValueKind(name)).Append(' ').Append(shown).Append('\n');
            }
            foreach (var name in current.GetSubKeyNames().Order(StringComparer.Ordinal))
            {
                using var child = current.OpenSubKey(name)!;
                _ = text.Append(path).Append('\\').Append(name).Append('\n');
                Walk(child, path + "\\" + name);
            }
        }
        Walk(key, "");
        return text.ToString();
    }

    /// <summary>
    /// Makes <paramref name="link"/> a junction to the folder <paramref name="target"/>. A junction needs no privilege.
    /// Disposing the result takes the junction away again (the link, not what it names). The test must do that
    /// itself: .NET's delete of a whole folder takes a junction in it for a mounted volume, fails there, and
    /// leaves the folders above it in the temporary folder.
    /// </summary>
    public static async Task<IDisposable> CreateJunctionAsync(string link, string target)
    {
        using var process = Process.Start(new ProcessStartInfo(Cmd)
        {
            ArgumentList = { "/d", "/c", "mklink", "/J", link, target },
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        })!;
        var output = process.StandardOutput.ReadToEndAsync();
        var errors = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync().WaitAsync(Limit);
        Assert.True(process.ExitCode == 0, "mklink failed: " + await output + await errors);
        return new Junction(link);
    }

    private sealed class Junction(string link) : IDisposable
    {
        public void Dispose()
        {
            // Without "recursive" this removes the link alone.
            try { Directory.Delete(link); }
            catch (DirectoryNotFoundException) { }
        }
    }

    /// <summary>Waits until the processes are gone and fails the test when one is still there at the limit.</summary>
    public static async Task AssertGoneAsync(IEnumerable<BrowserProcessInfo> processes)
    {
        var left = await ProcessControl.WaitForExitAsync(processes.Select(process => process.Identity), Limit);
        Assert.Empty(left);
    }
}

/// <summary>
/// A program that stands in for a browser: Windows PowerShell running a script, started the way Vault starts
/// Chrome and with <c>--user-data-dir</c> on its command line. It talks to the test through a pipe, so a test
/// never has to guess when the stand-in is ready.
/// </summary>
internal sealed class BrowsingStandIn : IAsyncDisposable
{
    /// <summary>
    /// The browser stand-in. It starts one helper process (ping), reports <c>READY helper-pid</c> and then, by
    /// VAULT_STANDIN_MODE: "plain" has no window at all; "leave" has a hidden window, agrees to end its session,
    /// stops its helper and exits, as Chrome does; "stuck" has a hidden window that refuses.
    /// </summary>
    public const string BrowserScript = """
        $ErrorActionPreference = 'Stop'
        $pipe = New-Object System.IO.Pipes.NamedPipeClientStream('.', $env:VAULT_STANDIN_PIPE, [System.IO.Pipes.PipeDirection]::Out)
        $pipe.Connect(60000)
        $say = New-Object System.IO.StreamWriter($pipe)
        $say.AutoFlush = $true
        $start = New-Object System.Diagnostics.ProcessStartInfo
        $start.FileName = Join-Path $env:SystemRoot 'System32\ping.exe'
        $start.Arguments = '-n 600 127.0.0.1'
        $start.UseShellExecute = $false
        $start.CreateNoWindow = $true
        $helper = [System.Diagnostics.Process]::Start($start)
        if ($env:VAULT_STANDIN_MODE -eq 'plain') {
            $say.WriteLine("READY $($helper.Id)")
            $helper.WaitForExit()
            exit 0
        }
        Add-Type -AssemblyName System.Windows.Forms
        Add-Type -ReferencedAssemblies System.Windows.Forms -TypeDefinition @'
        using System;
        using System.Windows.Forms;
        public class VaultStandInWindow : NativeWindow {
          public bool Refuse;
          public VaultStandInWindow() { CreateParams p = new CreateParams(); p.Caption = "Vault browsing test window"; CreateHandle(p); }
          protected override void WndProc(ref Message m) {
            if (m.Msg == 0x11) { m.Result = (IntPtr)(Refuse ? 0 : 1); return; } // WM_QUERYENDSESSION
            if (m.Msg == 0x16) { m.Result = IntPtr.Zero; if (m.WParam != IntPtr.Zero) { Application.ExitThread(); } return; } // WM_ENDSESSION
            base.WndProc(ref m);
          }
        }
        '@
        $window = New-Object VaultStandInWindow
        $window.Refuse = ($env:VAULT_STANDIN_MODE -eq 'stuck')
        $say.WriteLine("READY $($helper.Id)")
        [System.Windows.Forms.Application]::Run()
        $helper.Kill()
        exit 0
        """;

    /// <summary>
    /// Stands in for the Chrome that starts a native messaging host: it runs VAULT_STANDIN_BRIDGE with
    /// VAULT_STANDIN_ARGUMENTS (through cmd.exe, as Chrome does, when VAULT_STANDIN_SHELL is 1; through the
    /// program VAULT_STANDIN_INTERPRETER names instead when that is set), writes the bytes
    /// of the file VAULT_STANDIN_INPUT to its standard input, closes it (unless VAULT_STANDIN_HOLD is 1), stores
    /// what the host writes in VAULT_STANDIN_OUTPUT and VAULT_STANDIN_ERROR and reports <c>EXIT code</c>.
    /// </summary>
    public const string HostStarterScript = """
        $ErrorActionPreference = 'Stop'
        $pipe = New-Object System.IO.Pipes.NamedPipeClientStream('.', $env:VAULT_STANDIN_PIPE, [System.IO.Pipes.PipeDirection]::Out)
        $pipe.Connect(60000)
        $say = New-Object System.IO.StreamWriter($pipe)
        $say.AutoFlush = $true
        $start = New-Object System.Diagnostics.ProcessStartInfo
        if ($env:VAULT_STANDIN_SHELL -eq '1') {
            $start.FileName = $env:VAULT_STANDIN_INTERPRETER
            if (-not $start.FileName) { $start.FileName = Join-Path $env:SystemRoot 'System32\cmd.exe' }
            $start.Arguments = '/d /s /c ""' + $env:VAULT_STANDIN_BRIDGE + '" ' + $env:VAULT_STANDIN_ARGUMENTS + '"'
        } else {
            $start.FileName = $env:VAULT_STANDIN_BRIDGE
            $start.Arguments = $env:VAULT_STANDIN_ARGUMENTS
        }
        $start.UseShellExecute = $false
        $start.CreateNoWindow = $true
        $start.RedirectStandardInput = $true
        $start.RedirectStandardOutput = $true
        $start.RedirectStandardError = $true
        $process = [System.Diagnostics.Process]::Start($start)
        $errors = $process.StandardError.ReadToEndAsync()
        $bytes = [System.IO.File]::ReadAllBytes($env:VAULT_STANDIN_INPUT)
        try {
            $process.StandardInput.BaseStream.Write($bytes, 0, $bytes.Length)
            $process.StandardInput.BaseStream.Flush()
            if ($env:VAULT_STANDIN_HOLD -ne '1') { $process.StandardInput.BaseStream.Close() }
        } catch [System.IO.IOException] { }
        $memory = New-Object System.IO.MemoryStream
        $process.StandardOutput.BaseStream.CopyTo($memory)
        $process.WaitForExit()
        [System.IO.File]::WriteAllBytes($env:VAULT_STANDIN_OUTPUT, $memory.ToArray())
        [System.IO.File]::WriteAllText($env:VAULT_STANDIN_ERROR, $errors.Result)
        $say.WriteLine("EXIT $($process.ExitCode)")
        exit 0
        """;

    private readonly NamedPipeServerStream pipe;
    private readonly StreamReader reader;

    private BrowsingStandIn(NamedPipeServerStream pipe, int pid, string profile)
    {
        this.pipe = pipe;
        reader = new StreamReader(pipe, Encoding.UTF8);
        Pid = pid;
        Profile = profile;
    }

    public int Pid { get; }
    public string Profile { get; }

    /// <summary>Starts PowerShell on <paramref name="script"/> with <paramref name="switches"/> after it, and waits until the script has connected.</summary>
    public static async Task<BrowsingStandIn> StartAsync(TempDirectory folder, string script, string profile, IReadOnlyDictionary<string, string>? environment = null,
        IReadOnlyList<string>? switches = null)
    {
        var path = folder.File("standin-" + Guid.NewGuid().ToString("N") + ".ps1");
        await File.WriteAllTextAsync(path, script, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        var name = "vault-test-standin-" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        var pipe = new NamedPipeServerStream(name, PipeDirection.In, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly | PipeOptions.FirstPipeInstance);
        try
        {
            Dictionary<string, string> variables = new(StringComparer.OrdinalIgnoreCase) { ["VAULT_STANDIN_PIPE"] = name, ["DOTNET_ROOT"] = BrowsingTestSupport.DotnetRoot };
            foreach (var (key, value) in environment ?? new Dictionary<string, string>()) variables[key] = value;
            var pid = AccountBrowser.Launch(BrowsingTestSupport.PowerShell,
                ["-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", path, .. switches ?? ["--user-data-dir=" + profile]], variables);
            await pipe.WaitForConnectionAsync().WaitAsync(BrowsingTestSupport.Limit);
            return new BrowsingStandIn(pipe, pid, profile);
        }
        catch
        {
            await pipe.DisposeAsync();
            throw;
        }
    }

    /// <summary>The next line the script reports. Fails the test when none comes in time or the script ended.</summary>
    public async Task<string> ReadLineAsync(TimeSpan? limit = null)
    {
        var line = await reader.ReadLineAsync().WaitAsync(limit ?? BrowsingTestSupport.Limit);
        return line ?? throw new InvalidOperationException("The stand-in ended without the expected report.");
    }

    /// <summary>The number after <paramref name="word"/> in the next line, e.g. <c>READY 1234</c>.</summary>
    public async Task<int> ReadNumberAsync(string word, TimeSpan? limit = null)
    {
        var line = await ReadLineAsync(limit);
        Assert.StartsWith(word + " ", line, StringComparison.Ordinal);
        return int.Parse(line.AsSpan(word.Length + 1), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
    }

    /// <summary>Stops the stand-in and everything it started, whatever state the test left it in.</summary>
    public async ValueTask DisposeAsync()
    {
        reader.Dispose();
        await pipe.DisposeAsync();
        List<BrowserProcessInfo> family = [];
        var all = AccountBrowser.Processes();
        if (all.FirstOrDefault(process => process.Pid == Pid) is { } root)
        {
            HashSet<int> selected = [Pid];
            var changed = true;
            while (changed)
            {
                changed = false;
                foreach (var process in all)
                {
                    if (selected.Contains(process.ParentPID) && selected.Add(process.Pid)) changed = true;
                }
            }
            // Only a process that is not older than the stand-in is its descendant.
            family = [.. all.Where(process => selected.Contains(process.Pid) && process.StartTime >= root.StartTime)];
        }
        foreach (var process in Enumerable.Reverse(family)) _ = ProcessControl.Terminate(process.Identity);
        _ = await ProcessControl.WaitForExitAsync(family.Select(process => process.Identity), BrowsingTestSupport.Limit);
    }
}

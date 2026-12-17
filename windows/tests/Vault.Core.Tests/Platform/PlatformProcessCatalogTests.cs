using Vault.Core;
using static Vault.Core.Tests.PlatformTestSupport;

namespace Vault.Core.Tests;

public sealed class PlatformProcessCatalogTests
{
    private const string StayAlive = "process.stdout.write('ready\\n'); setInterval(() => {}, 1000);";

    [Fact]
    public async Task ListShowsAChildWithItsParentNameStartTimePathAndExactCommandLine()
    {
        using var folder = new TempDirectory();
        string[] arguments = ["--user-data-dir=C:\\some folder\\", "", "quote\"inside", "trailing\\\\", "ünï 日本 😀", "a b\tc"];
        using var process = StartNode(folder, StayAlive, arguments);
        Assert.Equal("ready", await ReadLineAsync(process.StandardOutput));

        var all = ProcessCatalog.List(ProcessDetails.All);
        var entry = Assert.Single(all, item => item.ProcessId == process.ProcessId);
        Assert.Equal("node.exe", entry.ExecutableName, ignoreCase: true);
        Assert.Equal(Environment.ProcessId, entry.ParentProcessId);
        Assert.Equal(Environment.ProcessId, entry.ClaimedParentProcessId);
        Assert.Equal(process.Identity.StartTime, entry.StartTime);
        Assert.Equal(process.Identity, entry.Identity);
        Assert.Equal(PlatformFiles.ResolveFinalPath(Node), PlatformFiles.ResolveFinalPath(entry.ExecutablePath!), ignoreCase: true);
        var seen = entry.Arguments();
        Assert.NotNull(seen);
        Assert.Equal(Node, seen[0]);
        Assert.Equal(NodeSwitches, seen.Skip(1).Take(NodeSwitches.Count));
        Assert.Equal(arguments, seen.Skip(2 + NodeSwitches.Count)); // after the switches comes the script
        Assert.Equal(seen, ProcessCatalog.Arguments(process.ProcessId));
        Assert.Equal(entry.CommandLine, ProcessCatalog.CommandLine(process.ProcessId));
        Assert.Equal(entry.ExecutablePath, ProcessCatalog.ExecutablePath(process.ProcessId));

        // The same process, asked for by itself.
        var found = ProcessCatalog.Find(process.ProcessId, ProcessDetails.All);
        Assert.Equal(entry, found);
        Assert.Equal(entry, ProcessCatalog.Find(process.Identity, ProcessDetails.All));
        var bare = ProcessCatalog.Find(process.Identity);
        Assert.NotNull(bare);
        Assert.Null(bare.ExecutablePath);
        Assert.Null(bare.CommandLine);
        Assert.Null(bare.Arguments());
        Assert.Equal("node.exe", bare.ExecutableName, ignoreCase: true);

        // The list is consistent in itself.
        Assert.Equal(all.Count, all.Select(item => item.ProcessId).Distinct().Count());
        var byId = all.ToDictionary(item => item.ProcessId);
        foreach (var item in all)
        {
            Assert.True(item.ProcessId > 0);
            Assert.NotEmpty(item.ExecutableName);
            if (item.ParentProcessId == 0) continue;
            Assert.Equal(item.ClaimedParentProcessId, item.ParentProcessId);
            Assert.True(byId[item.ParentProcessId].StartTime <= item.StartTime);
        }
        var self = Assert.Single(all, item => item.ProcessId == Environment.ProcessId);
        Assert.Equal(Environment.ProcessPath, self.ExecutablePath, ignoreCase: true);
        Assert.All(ProcessCatalog.List(), item => { Assert.Null(item.ExecutablePath); Assert.Null(item.CommandLine); });
    }

    [Fact]
    public async Task AProcessThatHasExitedIsAbsentEvenWhileItsIdIsStillTaken()
    {
        using var folder = new TempDirectory();
        using var process = StartNode(folder, StayAlive);
        Assert.Equal("ready", await ReadLineAsync(process.StandardOutput));
        Assert.True(ProcessCatalog.IsRunning(process.Identity));
        process.Kill();
        _ = await ExitCodeAsync(process);

        // "process" still holds a handle, so Windows keeps the id reserved for the dead child:
        // these answers are about that child and nobody else.
        Assert.False(ProcessCatalog.IsRunning(process.Identity));
        Assert.Null(ProcessCatalog.Identify(process.ProcessId));
        Assert.Null(ProcessCatalog.Find(process.ProcessId, ProcessDetails.All));
        Assert.Null(ProcessCatalog.Find(process.Identity));
        Assert.Null(ProcessCatalog.CommandLine(process.ProcessId));
        Assert.Null(ProcessCatalog.Arguments(process.ProcessId));
        Assert.Null(ProcessCatalog.ExecutablePath(process.ProcessId));
        Assert.DoesNotContain(ProcessCatalog.List(), item => item.ProcessId == process.ProcessId);
    }

    [Fact]
    public async Task AnIdentityWithAnotherStartTimeNamesNobody()
    {
        using var folder = new TempDirectory();
        using var process = StartNode(folder, StayAlive);
        Assert.Equal("ready", await ReadLineAsync(process.StandardOutput));
        foreach (var offset in new[] { TimeSpan.FromTicks(1), TimeSpan.FromTicks(-1), TimeSpan.FromHours(1) })
        {
            var impostor = process.Identity with { StartTime = process.Identity.StartTime + offset };
            Assert.False(ProcessCatalog.IsRunning(impostor));
            Assert.Null(ProcessCatalog.Find(impostor));
        }
        // Windows ignores the two lowest bits of a process id: id + 1 would open the same process.
        // Here such an id names nobody, so nothing can be done to a process through a wrong id.
        foreach (var bump in new[] { 1, 2, 3 })
        {
            var neighbour = process.Identity with { ProcessId = process.ProcessId + bump };
            Assert.Null(ProcessCatalog.Find(neighbour.ProcessId, ProcessDetails.All));
            Assert.Null(ProcessCatalog.Identify(neighbour.ProcessId));
            Assert.Null(ProcessCatalog.CommandLine(neighbour.ProcessId));
            Assert.Null(ProcessCatalog.ExecutablePath(neighbour.ProcessId));
            Assert.False(ProcessCatalog.IsRunning(neighbour));
            Assert.Equal(TerminateOutcome.NotRunning, ProcessControl.Terminate(neighbour));
            Assert.Empty(ProcessControl.TopLevelWindows(neighbour));
            Assert.Empty(await ProcessControl.WaitForExitAsync([neighbour], Limit));
        }
        Assert.True(process.IsRunning);
        Assert.True(ProcessCatalog.IsRunning(process.Identity));
        Assert.Equal(process.Identity, ProcessCatalog.Identify(process.ProcessId));
    }

    [Fact]
    public void ProcessesThatDoNotExistOrBelongToSomeoneElseAreNullNeverAnException()
    {
        foreach (var id in new[] { 0, -1, int.MinValue, int.MaxValue, 3 }) // ids are multiples of 4
        {
            Assert.Null(ProcessCatalog.Find(id, ProcessDetails.All));
            Assert.Null(ProcessCatalog.Identify(id));
            Assert.Null(ProcessCatalog.CommandLine(id));
            Assert.Null(ProcessCatalog.Arguments(id));
            Assert.Null(ProcessCatalog.ExecutablePath(id));
            Assert.False(ProcessCatalog.IsRunning(new ProcessIdentity(id, DateTimeOffset.UtcNow)));
        }
        // The System process and the session's logon process belong to Windows, not to the user.
        var foreign = new List<int> { 4 };
        foreach (var name in new[] { "winlogon", "csrss", "services", "lsass" })
        {
            foreach (var other in System.Diagnostics.Process.GetProcessesByName(name))
            {
                using (other) foreign.Add(other.Id);
            }
        }
        var listed = ProcessCatalog.List(ProcessDetails.All).Select(item => item.ProcessId).ToHashSet();
        foreach (var id in foreign)
        {
            Assert.Null(ProcessCatalog.Find(id, ProcessDetails.All));
            Assert.DoesNotContain(id, listed);
            // Readable or not depends on the rights of whoever runs the tests; throwing is never right.
            _ = ProcessCatalog.CommandLine(id);
            _ = ProcessCatalog.Arguments(id);
            _ = ProcessCatalog.ExecutablePath(id);
            _ = ProcessCatalog.Identify(id);
        }
    }

    [Fact]
    public void CurrentDescribesTheTestProcessAndItsParentsAreOlder()
    {
        var current = ProcessCatalog.Current(ProcessDetails.All);
        Assert.Equal(Environment.ProcessId, current.ProcessId);
        Assert.Equal(Environment.ProcessPath, current.ExecutablePath, ignoreCase: true);
        Assert.Equal(Path.GetFileName(Environment.ProcessPath), current.ExecutableName, ignoreCase: true);
        // The runtime hides its own switches from the program; what the program sees is the tail.
        var raw = current.Arguments();
        Assert.NotNull(raw);
        var own = Environment.GetCommandLineArgs().Skip(1).ToArray();
        Assert.Equal(own, raw.Skip(raw.Count - own.Length));
        using (var self = System.Diagnostics.Process.GetCurrentProcess())
        {
            Assert.Equal(new DateTimeOffset(self.StartTime.ToUniversalTime()), current.StartTime);
        }
        Assert.Equal(current.Identity, ProcessCatalog.Identify(Environment.ProcessId));
        Assert.Null(ProcessCatalog.Current().CommandLine);

        // Walking up never loops and never goes to a younger process.
        var entry = current;
        for (var depth = 0; depth < 64; depth++)
        {
            var parent = ProcessCatalog.Parent(entry, ProcessDetails.ExecutablePath);
            if (parent is null) return;
            Assert.Equal(entry.ClaimedParentProcessId, parent.ProcessId);
            Assert.True(parent.StartTime <= entry.StartTime);
            Assert.NotEqual(entry.ProcessId, parent.ProcessId);
            entry = parent;
        }
        Assert.Fail("The chain of parents did not end.");
    }

    [Fact]
    public async Task ParentWalksThroughTheCommandInterpreterThatChromePutsInBetween()
    {
        // Chrome starts a native messaging host as: cmd.exe /d /c "host.bat" ... The host finds
        // Chrome two steps up. Here: this test -> cmd.exe -> node.
        using var folder = new TempDirectory();
        File.WriteAllText(folder.File("walk.cjs"), "process.stdout.write('pid ' + process.pid + '\\n'); process.stdin.on('end', () => process.exit(0)); process.stdin.resume();");
        using var shell = SandboxedProcess.Start(new SandboxedProcessOptions
        {
            Executable = Cmd,
            Arguments = ["/d", "/c", Node, "walk.cjs"], // at most the program is quoted, which cmd keeps intact
            WorkingDirectory = folder.Path,
            Environment = SystemEnvironment(),
            LowIntegrity = false,
            RestrictedToken = false,
            SingleProcess = false,
            UserInterface = UserInterfaceRestriction.None,
        });
        var line = await ReadUntilAsync(shell.StandardOutput, "pid ");
        var nodeId = int.Parse(line.AsSpan(4), System.Globalization.CultureInfo.InvariantCulture);
        Assert.NotEqual(shell.ProcessId, nodeId);

        var node = ProcessCatalog.Find(nodeId, ProcessDetails.All);
        Assert.NotNull(node);
        Assert.Equal("node.exe", node.ExecutableName, ignoreCase: true);
        Assert.Equal(shell.ProcessId, node.ParentProcessId);
        var interpreter = ProcessCatalog.Parent(node, ProcessDetails.All);
        Assert.NotNull(interpreter);
        Assert.Equal(shell.Identity, interpreter.Identity);
        Assert.Equal("cmd.exe", interpreter.ExecutableName, ignoreCase: true);
        Assert.Equal(Cmd, interpreter.ExecutablePath, ignoreCase: true);
        var top = ProcessCatalog.Parent(interpreter);
        Assert.NotNull(top);
        Assert.Equal(Environment.ProcessId, top.ProcessId);

        shell.CloseStandardInput();
        Assert.Equal(0, await ExitCodeAsync(shell));
        // Both are gone now; the parent of a vanished chain is simply not there.
        Assert.Empty(await ProcessControl.WaitForExitAsync([node.Identity], Limit));
        Assert.Null(ProcessCatalog.Find(node.Identity));
    }

    [Fact]
    public void AParentThatIsYoungerThanItsChildIsNotTrusted()
    {
        var start = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);
        static ProcessEntry Entry(int id, int claimedParent, DateTimeOffset started) => new()
        {
            ProcessId = id,
            ParentProcessId = 12345, // whatever was there is replaced
            ClaimedParentProcessId = claimedParent,
            ExecutableName = "x.exe",
            StartTime = started,
        };
        var result = ProcessCatalog.TrustParents([
            Entry(10, 0, start),                       // no parent claimed
            Entry(20, 10, start.AddSeconds(1)),        // a real child
            Entry(30, 10, start.AddTicks(-1)),         // older than its "parent": the id 10 was reused
            Entry(40, 999, start.AddSeconds(1)),       // parent not among the user's running processes
            Entry(50, 50, start.AddSeconds(1)),        // claims to be its own parent
            Entry(60, 10, start),                      // started in the same instant: possible, trusted
            Entry(70, 20, start.AddSeconds(2)),        // grandchild
        ]);
        Assert.Equal([10, 20, 30, 40, 50, 60, 70], result.Select(item => item.ProcessId));
        Assert.Equal([0, 10, 0, 0, 0, 10, 20], result.Select(item => item.ParentProcessId));
        Assert.Equal([0, 10, 10, 999, 50, 10, 20], result.Select(item => item.ClaimedParentProcessId));
        Assert.Empty(ProcessCatalog.TrustParents([]));
    }
}

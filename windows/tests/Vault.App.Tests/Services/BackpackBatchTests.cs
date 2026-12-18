using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Media.Imaging;
using Vault.App.Tests.Support;
using Vault.App.Views;
using Vault.Core;

namespace Vault.App.Tests.Services;

/// <summary>
/// A Resources folder for <see cref="BackpackBatchTests"/>: a copy of the private Node runtime as
/// <c>TF2Runtime\node.exe</c> and a <c>TF2Utility</c> folder whose <c>worker.cjs</c> is a stand-in that plays the
/// lines a test wrote into the account's password. Nothing in it reaches Steam or the network.
/// <para>
/// The runtime is a copy with a path of its own, so that <see cref="RunningHelperCount"/> counts exactly the
/// helpers these tests started, and none that another test project runs at the same time.
/// </para>
/// </summary>
public sealed class BackpackHelperFixture : IDisposable
{
    /// <summary>The upper bound for anything a test waits for; a test fails only if the event never happens.</summary>
    public static readonly TimeSpan Limit = TimeSpan.FromSeconds(60);

    private const string Worker = """
        'use strict';
        // Test stand-in for worker.cjs (BackpackBatchTests). The first line from Vault is the command; its password
        // holds the plan: {"id": "...", "steps": [...]}. A step is
        //   an object      written to Vault as one line,
        //   {"echo": {…}}  that object, with "expanders" replaced by a description of what Vault has sent so far,
        //   {"onClose": {…}} a line to write when Vault closes the pipe (a helper that speaks too late),
        //   "raw:text"     text written as it is,
        //   "gate"         wait until the test creates gates/<id>-<number of this gate>,
        //   "reply"        wait for the next line from Vault,
        //   "exit:N"       end at once with exit code N,
        //   "stall"        say nothing more,
        //   "linger"       say nothing more and stay when Vault closes the pipe (a helper that has to be ended).
        // When Vault closes the pipe the process ends, as the real helper does.
        const fs = require('node:fs');
        const path = require('node:path');
        const lines = require('node:readline').createInterface({input: process.stdin});
        const waiting = [];
        const received = [];
        let onClose = null;
        let linger = false;
        const write = text => new Promise(resolve => process.stdout.write(text + '\n', resolve));
        lines.on('line', text => {
          const value = JSON.parse(text);
          const next = waiting.shift();
          if (next) next(value); else received.push(value);
        });
        lines.on('close', () => {
          if (linger) return;
          if (onClose === null) process.exit(0);
          else process.stdout.write(onClose + '\n', () => process.exit(0));
        });
        const line = () => received.length > 0 ? Promise.resolve(received.shift()) : new Promise(resolve => waiting.push(resolve));
        const gate = name => new Promise(resolve => {
          const file = path.join(__dirname, 'gates', name);
          const timer = setInterval(() => {
            if (fs.existsSync(file)) { clearInterval(timer); resolve(); }
          }, 5);
        });
        const describe = (command, replies) => [
          'keys=' + Object.keys(command).sort().join(','),
          'operation=' + command.operation,
          'login=' + command.login,
          'steamID=' + command.steamID,
          'code=' + command.code,
          'assetIDs=' + (Array.isArray(command.assetIDs) ? command.assetIDs.join('+') : typeof command.assetIDs),
          'expectedSlots=' + command.expectedSlots,
          'confirm=' + command.confirm,
          'relayPort=' + typeof command.relayPort,
          ...replies.map(reply => 'reply=' + Object.keys(reply).sort().join(',') + ':' + reply.operation + ':' + reply.code),
          'unasked=' + received.length,
        ];
        (async () => {
          const command = await line();
          const plan = JSON.parse(command.password);
          const replies = [];
          let gates = 0;
          for (const step of plan.steps) {
            if (step === 'gate') { gates += 1; await gate(plan.id + '-' + gates); }
            else if (step === 'reply') replies.push(await line());
            else if (step === 'stall') return;
            else if (step === 'linger') { linger = true; setInterval(() => {}, 1000); return; }
            else if (typeof step === 'string' && step.startsWith('exit:')) process.exit(Number(step.slice(5)));
            else if (typeof step === 'string' && step.startsWith('raw:')) await write(step.slice(4));
            else if (step.onClose) onClose = JSON.stringify(step.onClose);
            else if (step.echo) await write(JSON.stringify(Object.assign({}, step.echo, {expanders: describe(command, replies)})));
            else await write(JSON.stringify(step));
          }
        })();
        """;

    private readonly TempDirectory root = new();

    public BackpackHelperFixture()
    {
        var source = Path.Combine(RepoPaths.Root, ".build", "tf2-runtime", "node.exe");
        // Swift skips a helper test when the runtime is missing; here that fails, so a run without it never looks like a pass.
        if (!File.Exists(source))
            throw new InvalidOperationException($"The private Node runtime is missing ({source}). Run windows\\scripts\\prepare-tf2.ps1 first.");
        Resources = Path.Combine(root.Path, "Resources");
        WriteHelperFiles(Resources, missing: null);
        File.Copy(source, Runtime, overwrite: true);
        File.WriteAllText(Path.Combine(Resources, "TF2Utility", "worker.cjs"), Worker, new UTF8Encoding(false));
        _ = Directory.CreateDirectory(Gates);
    }

    /// <summary>Every file <c>Requirements</c> asks for, relative to the Resources folder.</summary>
    public static IReadOnlyList<string> HelperFiles { get; } =
    [
        @"TF2Runtime\node.exe", @"TF2Utility\worker.cjs", @"TF2Utility\engine.cjs", @"TF2Utility\identity.cjs",
        @"TF2Utility\node_modules\steam-user\package.json", @"TF2Utility\node_modules\@tf2autobot\tf2\package.json",
    ];

    public string Resources { get; }

    public string Runtime => Path.Combine(Resources, "TF2Runtime", "node.exe");

    private string Gates => Path.Combine(Resources, "TF2Utility", "gates");

    /// <summary>Writes a placeholder for every helper file but <paramref name="missing"/> under <paramref name="resources"/>.</summary>
    public static void WriteHelperFiles(string resources, string? missing)
    {
        foreach (var name in HelperFiles)
        {
            if (name == missing) continue;
            var path = Path.Combine(resources, name);
            _ = Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, name.EndsWith(".json", StringComparison.Ordinal) ? "{}" : "// placeholder", new UTF8Encoding(false));
        }
    }

    /// <summary>Lets the stand-in helper of the plan <paramref name="id"/> pass its gate <paramref name="number"/> (counted from 1).</summary>
    public void OpenGate(string id, int number) =>
        File.WriteAllText(Path.Combine(Gates, FormattableString.Invariant($"{id}-{number}")), "");

    /// <summary>How many processes run this fixture's node.exe now.</summary>
    public int RunningHelperCount => RunningHelpers().Count;

    /// <summary>
    /// No node.exe of this fixture may outlive a test. A helper that was just cancelled gets its second of grace,
    /// so this waits for the processes to exit and fails if any remains.
    /// </summary>
    public async Task AssertNoHelperLeftAsync()
    {
        var left = await ProcessControl.WaitForExitAsync(RunningHelpers(), Limit);
        Assert.Empty(left);
    }

    public void Dispose() => root.Dispose();

    private IReadOnlyList<ProcessIdentity> RunningHelpers()
    {
        var runtime = PlatformFiles.ResolveFinalPath(Runtime);
        return [.. ProcessCatalog.List(ProcessDetails.ExecutablePath)
            .Where(entry => string.Equals(entry.ExecutablePath, runtime, StringComparison.OrdinalIgnoreCase))
            .Select(entry => entry.Identity)];
    }
}

/// <summary>
/// Port of Tests/VaultAppTests/BackpackBatchTests.swift (the first three tests), followed by tests of the
/// service against a helper process. Swift has no such tests; they are here because on Windows the way a
/// helper is started, confined, stopped and waited for is new code. They start the real private node.exe under
/// the real confinement with the stand-in script of <see cref="BackpackHelperFixture"/>: no Steam, no network.
/// </summary>
[Collection(WpfCollection.Name)]
public sealed class BackpackBatchTests(BackpackHelperFixture helper) : IClassFixture<BackpackHelperFixture>, IAsyncLifetime
{
    private const string SteamID = "76561198000000000";

    /// <summary>A backpack of 300 slots that holds five expanders, as the helper reports it.</summary>
    private const string Backpack =
        """{"event":"result","steamID":"76561198000000000","slots":300,"occupied":120,"premium":true,"expanders":["101","102","103","104","105"]}""";

    private const string Uncertain2Of3 =
        "Stopped after 1 of 3 expanders. Backpack now has 400 slots. Steam has not confirmed expander 2 of 3. It may have been used. Check the backpack again before retrying.";

    public Task InitializeAsync() => Task.CompletedTask;

    public Task DisposeAsync() => helper.AssertNoHelperLeftAsync();

    private static BackpackUtilityState State(int total, int used, int? slots) =>
        new() { UsingItem = true, UseTotal = total, UsedCount = used, UsedSlots = slots };

    [Fact]
    public void TestFailedBatchSaysHowFarItGot() => AppTest.Run(() =>
    {
        var partial = BackpackUtilityService.UseMessage("USE_UNCERTAIN", State(total: 5, used: 2, slots: 500));
        Assert.StartsWith("Stopped after 2 of 5 expanders. Backpack now has 500 slots.", partial, StringComparison.Ordinal);
        Assert.Contains("expander 3 of 5", partial, StringComparison.Ordinal);
        var none = BackpackUtilityService.UseMessage("USE_UNCERTAIN", State(total: 5, used: 0, slots: null));
        Assert.DoesNotContain("Stopped after", none, StringComparison.Ordinal);
        Assert.Contains("expander 1 of 5", none, StringComparison.Ordinal);
        var stopped = BackpackUtilityService.UseMessage("GC_DISCONNECTED", State(total: 3, used: 1, slots: 400));
        Assert.StartsWith("Stopped after 1 of 3 expanders.", stopped, StringComparison.Ordinal);
        Assert.EndsWith(BackpackUtilityService.Message("GC_DISCONNECTED"), stopped, StringComparison.Ordinal);
        var all = BackpackUtilityService.UseMessage("CONNECTION_LOST", State(total: 3, used: 3, slots: 600));
        Assert.StartsWith("All 3 expanders used. Backpack now has 600 slots.", all, StringComparison.Ordinal);
    });

    [Fact]
    public void TestSingleUseKeepsTheOriginalMessages() => AppTest.Run(() =>
    {
        Assert.Equal(BackpackUtilityService.Message("USE_UNCERTAIN"),
            BackpackUtilityService.UseMessage("USE_UNCERTAIN", State(total: 1, used: 0, slots: null)));
    });

    /// <summary>
    /// Renders the expander picker and review sheet from fixture data only; no Steam session is started.
    /// As in Swift it does nothing unless <c>VAULT_BACKPACK_SNAPSHOT_DIR</c> names a folder.
    /// </summary>
    [Fact]
    public void TestRenderExpanderPickerForVisualQA() => AppTest.Run(() =>
    {
        if (Environment.GetEnvironmentVariable("VAULT_BACKPACK_SNAPSHOT_DIR") is not { Length: > 0 } destination) return;
        var account = new Account { DisplayName = "Sample account", Login = "sample", SteamID = SteamID };
        var document = new VaultDocument { Accounts = [account] };
        using var vault = new TestVault(document);
        var model = vault.Model;
        vault.Store.Save(document, model.Key!);
        _ = Directory.CreateDirectory(destination);
        static BackpackSnapshot Snapshot(int slots) => VaultJson.Decode<BackpackSnapshot>(Encoding.UTF8.GetBytes(
            $$"""{"steamID":"76561198000000000","slots":{{slots}},"occupied":120,"premium":true,"expanders":["101","102","103","104","105"]}"""));
        (string Name, Func<FrameworkElement> View)[] pages =
        [
            ("picker-300", () => new AccountUtilitiesView { Account = account }),
            ("picker-3800", () => new AccountUtilitiesView { Account = account }),
            ("review-3", () => new ExpanderReviewView
            {
                Account = account, Review = new ExpanderReview(account.Id, ["101", "102", "103"], 300), Use = () => { },
            }),
        ];
        foreach (var (name, view) in pages)
        {
            model.Backpacks = model.Backpacks.SetItem(account.Id,
                new BackpackUtilityState { Snapshot = Snapshot(name == "picker-3800" ? 3800 : 300), CheckedAt = DateTimeOffset.UtcNow });
            ViewHarness.Run(view, model, host =>
            {
                host.Drain();
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(ViewHarness.Picture(host.View, 1)));
                using var stream = File.Create(Path.Combine(destination, name + ".png"));
                encoder.Save(stream);
            }, dark: true, width: 560, height: 1100);
        }
    });

    // ---- Windows: the service against a helper process ----

    /// <summary>One vault with the given accounts and a service that starts this fixture's stand-in helper.</summary>
    private sealed class Bench : IDisposable
    {
        private readonly TestVault vault;

        public Bench(BackpackHelperFixture helper, params Account[] accounts)
        {
            vault = new TestVault(new VaultDocument { Accounts = [.. accounts] });
            Service = new BackpackUtilityService(vault.Model) { ResourcesFolder = helper.Resources };
            vault.Model.BackpackUtility = Service;
        }

        public VaultModel Model => vault.Model;

        public string Root => vault.Root;

        public BackpackUtilityService Service { get; }

        public BackpackUtilityState? State(Account account) => Model.Backpacks.Get(account.Id);

        /// <summary>Puts a backpack that was checked earlier into the account's state, as the Swift render test does.</summary>
        public BackpackSnapshot Seed(Account account, string backpack = Backpack, BackpackUtilityState? state = null)
        {
            var snapshot = VaultJson.Decode<BackpackSnapshot>(Encoding.UTF8.GetBytes(backpack));
            Model.Backpacks = Model.Backpacks.SetItem(account.Id,
                (state ?? new BackpackUtilityState()) with { Snapshot = snapshot, CheckedAt = DateTimeOffset.UtcNow });
            return snapshot;
        }

        public void Await(Func<bool> condition, string what) => StaTest.PumpUntil(condition, BackpackHelperFixture.Limit, what);

        /// <summary>Waits until the account's run has ended and returns its state.</summary>
        public BackpackUtilityState Ended(Account account)
        {
            Await(() => State(account) is { Busy: false }, $"the end of the run of {account.Login}");
            return State(account)!;
        }

        /// <summary>Waits until every helper process of the service is gone.</summary>
        public void Idle() => Await(() => !Service.HasActiveConnections, "the helper processes to end");

        public void Dispose() => vault.Dispose();
    }

    /// <summary>An account with everything a check needs; its password is the stand-in helper's plan.</summary>
    private static Account Fixture(string login, string steps, string? id = null) => new()
    {
        DisplayName = login, Login = login, SteamID = SteamID, GuardSecrets = TestVault.GuardSecrets(),
        Password = $$"""{"id":"{{id ?? "none"}}","steps":[{{steps}}]}""",
    };

    private static string NewID() => Guid.NewGuid().ToString("N");

    private static string Using(int index, int total) =>
        FormattableString.Invariant($$"""{"event":"progress","phase":"using","index":{{index}},"total":{{total}}}""");

    private static string Used(int used, int slots) =>
        FormattableString.Invariant($$"""{"event":"progress","phase":"used","used":{{used}},"slots":{{slots}}}""");

    [Fact]
    public void TestEveryHelperCodeHasTheSentenceOfTheSwiftApp()
    {
        var swift = File.ReadAllText(Path.Combine(RepoPaths.SwiftApp, "BackpackUtilityService.swift"));
        var cases = Regex.Matches(swift, "case ((?:\"[A-Z_]+\"(?:, )?)+): return \"([^\"]+)\"");
        var codes = 0;
        foreach (Match item in cases)
        {
            foreach (Match code in Regex.Matches(item.Groups[1].Value, "\"([A-Z_]+)\""))
            {
                codes += 1;
                Assert.Equal(item.Groups[2].Value, BackpackUtilityService.Message(code.Groups[1].Value));
            }
        }
        Assert.Equal(17, codes);
        var fallback = Regex.Match(swift, "default: return \"([^\"]+)\"");
        Assert.True(fallback.Success);
        Assert.Equal(fallback.Groups[1].Value, BackpackUtilityService.Message("CONNECTION_LOST"));
        Assert.Equal(fallback.Groups[1].Value, BackpackUtilityService.Message("SOMETHING_NEW"));
    }

    [Fact]
    public void TestTheHelperIsOfferedOnlyWithItsRuntimeAndEveryScript() => AppTest.Run(() =>
    {
        var account = Fixture("requirements", Backpack);
        using var bench = new Bench(helper, account);
        var service = bench.Service;
        // The helper's confinement is part of every Windows the app runs on (the sandbox-exec check of Swift).
        Assert.True(BackpackUtilityService.SandboxAvailable);
        var ready = service.Requirements(account);
        Assert.True(ready.Ready);
        Assert.Equal("", ready.IssueSummary);

        using var incomplete = new TempDirectory();
        foreach (var missing in BackpackHelperFixture.HelperFiles)
        {
            var resources = Path.Combine(incomplete.Path, Guid.NewGuid().ToString("N"));
            BackpackHelperFixture.WriteHelperFiles(resources, missing);
            service.ResourcesFolder = resources;
            var requirements = service.Requirements(account);
            Assert.False(requirements.Ready, missing);
            Assert.Equal<string>(["TF2 connection helper"], requirements.Missing);
            Assert.Empty(requirements.Invalid);
        }
        var complete = Path.Combine(incomplete.Path, "complete");
        BackpackHelperFixture.WriteHelperFiles(complete, missing: null);
        service.ResourcesFolder = complete;
        Assert.True(service.Requirements(account).Ready);

        // Without the helper a check says what is missing and starts nothing.
        service.ResourcesFolder = Path.Combine(incomplete.Path, "nothing-here");
        service.Inspect(account.Id);
        var refused = bench.State(account)!;
        Assert.Equal("Missing: TF2 connection helper.", refused.Message);
        Assert.False(refused.Busy);
        Assert.False(service.HasActiveConnections);

        // The account's own details are part of the same answer.
        service.ResourcesFolder = helper.Resources;
        var bare = new Account { DisplayName = "Bare", Login = "bare" };
        var issues = service.Requirements(bare);
        Assert.False(issues.Ready);
        Assert.Equal<string>(["Password", "SteamID64", "Steam Guard"], issues.Missing);
    });

    [Fact]
    public void TestACheckSendsTheAccountThroughThePipeAndShowsTheBackpack() => AppTest.Run(() =>
    {
        var account = Fixture("check", $$"""{"echo":{{Backpack}}}""");
        using var bench = new Bench(helper, account);
        var (model, service) = (bench.Model, bench.Service);
        model.GuardClock.Update(1_700_000_000);
        var code = SteamGuard.Code(account.GuardSecrets!.SharedSecretData!, 1_700_000_000);
        _ = bench.Seed(account, state: new BackpackUtilityState { Message = "An earlier message", Succeeded = true });
        Assert.False(PlatformFiles.IsLowIntegrityAccessDenied(bench.Root));
        var before = DateTimeOffset.UtcNow;

        service.Inspect(account.Id);

        var started = bench.State(account)!;
        Assert.True(started.Busy);
        Assert.False(started.UsingItem);
        Assert.Equal("Signing in to Steam…", started.Phase);
        Assert.Null(started.Message);
        Assert.False(started.Succeeded);
        Assert.Equal((0, 0, (int?)null), (started.UseTotal, started.UsedCount, started.UsedSlots));
        Assert.True(service.HasActiveConnections);
        // The confined helper finds the vault's folder closed to it before it is started.
        Assert.True(PlatformFiles.IsLowIntegrityAccessDenied(bench.Root));
        // A second request for the same account starts no second helper.
        service.Inspect(account.Id);

        var state = bench.Ended(account);
        Assert.Null(state.Message);
        Assert.False(state.Succeeded);
        Assert.False(state.UsingItem);
        var snapshot = state.Snapshot!;
        Assert.Equal((SteamID, 300, 120, true), (snapshot.SteamID, snapshot.Slots, snapshot.Occupied, snapshot.Premium));
        Assert.Equal<string>(
        [
            "keys=code,login,operation,password,relayPort,steamID",
            "operation=inspect", "login=check", "steamID=" + SteamID, "code=" + code,
            "assetIDs=undefined", "expectedSlots=undefined", "confirm=undefined", "relayPort=number", "unasked=0",
        ], snapshot.Expanders);
        Assert.InRange(state.CheckedAt!.Value, before, DateTimeOffset.UtcNow);
        // The helper is told to stop, and counts as a connection until its process is gone.
        bench.Idle();
        Assert.Equal(0, helper.RunningHelperCount);
    });

    [Fact]
    public void TestProgressNamesEachStepAndLinesThatAreNotEventsAreIgnored() => AppTest.Run(() =>
    {
        var id = NewID();
        var account = Fixture("phases", string.Join(',',
            """{"event":"progress","phase":"backpack"}""", "\"gate\"",
            """{"event":"progress","phase":"gc_connected"}""", "\"gate\"",
            """{"event":"progress","phase":"backpack_loaded"}""", "\"gate\"",
            """{"event":"progress","phase":"account_loaded"}""", "\"gate\"",
            """{"event":"progress","phase":"logging_in"}""", "\"gate\"",
            """{"event":"progress","phase":"backpack"}""", "\"gate\"",
            """{"event":"progress"}""", "\"gate\"",
            "\"raw:this line is not JSON\"", """{"event":"something_new"}""", """{"phase":"backpack"}""", "\"raw:[1,2]\"", "\"raw:\"",
            // A field Vault knows with a value of another kind: the whole line is no event, as in Swift (try? decode).
            """{"event":"result","steamID":"76561198000000000","slots":"many","occupied":0,"premium":true,"expanders":[]}""",
            """{"event":"error","code":5}""",
            Backpack), id);
        using var bench = new Bench(helper, account);
        bench.Service.Inspect(account.Id);
        string[] phases =
        [
            "Checking the TF2 backpack…", "Connected to TF2; waiting for backpack data…",
            "Backpack received; waiting for account details…", "Account details received; waiting for backpack…",
            "Signing in to Steam…", "Checking the TF2 backpack…", "Signing in to Steam…",
        ];
        for (var index = 0; index < phases.Length; index += 1)
        {
            var phase = phases[index];
            bench.Await(() => bench.State(account)?.Phase == phase, $"the step “{phase}”");
            Assert.True(bench.State(account)!.Busy);
            helper.OpenGate(id, index + 1);
        }
        var state = bench.Ended(account);
        Assert.Equal("Signing in to Steam…", state.Phase);
        Assert.NotNull(state.Snapshot);
        Assert.Null(state.Message);
        bench.Idle();
    });

    [Fact]
    public void TestAResultThatIsNotThisAccountsBackpackIsRefused() => AppTest.Run(() =>
    {
        static string Result(string changes) =>
            """{"event":"result","steamID":"76561198000000000","slots":300,"occupied":120,"premium":true,"expanders":["101","102","103","104","105"]"""
            + changes + "}";
        Account[] refused =
        [
            Fixture("other_account", Result(""","steamID":"76561198000000001" """)),
            Fixture("too_few_slots", Result(""","slots":49""")),
            Fixture("negative_items", Result(""","occupied":-1,"expanders":[]""")),
            Fixture("more_expanders", Result(""","occupied":4""")),
            Fixture("premium_as_text", Result(""","premium":"yes" """)),
            Fixture("nothing_but_the_event", """{"event":"result"}"""),
        ];
        var smallest = Fixture("smallest", Result(""","slots":50,"occupied":5"""));
        using var bench = new Bench(helper, [.. refused, smallest]);
        foreach (var account in refused) _ = bench.Seed(account);
        // Seven helpers at once, one for each account.
        foreach (var account in refused) bench.Service.Inspect(account.Id);
        bench.Service.Inspect(smallest.Id);
        foreach (var account in refused)
        {
            var state = bench.Ended(account);
            Assert.Equal(BackpackUtilityService.Message("ACCOUNT_MISMATCH"), state.Message);
            // What was known before is no longer shown as this account's backpack.
            Assert.Null(state.Snapshot);
            Assert.False(state.Succeeded);
        }
        var accepted = bench.Ended(smallest);
        Assert.Null(accepted.Message);
        Assert.Equal((50, 5), (accepted.Snapshot!.Slots, accepted.Snapshot.Occupied));
        bench.Idle();
    });

    [Fact]
    public void TestAHelperThatFailsDiesOrCannotBeStartedEndsTheCheckWithItsSentence() => AppTest.Run(() =>
    {
        var rejected = Fixture("rejected", """{"event":"error","code":"BAD_PASSWORD"}""");
        var nameless = Fixture("nameless", """{"event":"error"}""");
        var unknown = Fixture("unknown", """{"event":"error","code":"NOT_A_CODE_VAULT_KNOWS","used":3,"slots":900}""");
        var dies = Fixture("dies", "\"exit:3\"");
        // A request the pipe does not take: longer than the helper's limit for one line.
        var tooLong = Fixture("too_long", "\"" + new string('x', 40_000) + "\"");
        Account[] accounts = [rejected, nameless, unknown, dies, tooLong];
        using var bench = new Bench(helper, accounts);
        foreach (var account in accounts) _ = bench.Seed(account);

        bench.Service.Inspect(tooLong.Id);
        // Refused at once, in the call itself.
        var notSent = bench.State(tooLong)!;
        Assert.False(notSent.Busy);
        Assert.Equal(BackpackUtilityService.Message("CONNECTION_FAILED"), notSent.Message);
        Assert.Null(notSent.Snapshot);

        foreach (var account in accounts.Take(4)) bench.Service.Inspect(account.Id);
        Assert.Equal(BackpackUtilityService.Message("BAD_PASSWORD"), bench.Ended(rejected).Message);
        Assert.Equal(BackpackUtilityService.Message("CONNECTION_FAILED"), bench.Ended(nameless).Message);
        var other = bench.Ended(unknown);
        Assert.Equal(BackpackUtilityService.Message("CONNECTION_FAILED"), other.Message);
        // A count that cannot belong to a check is not taken over.
        Assert.Equal((0, 0, (int?)null), (other.UseTotal, other.UsedCount, other.UsedSlots));
        var lost = bench.Ended(dies);
        Assert.Equal(BackpackUtilityService.Message("CONNECTION_LOST"), lost.Message);
        foreach (var account in accounts)
        {
            var state = bench.State(account)!;
            Assert.Null(state.Snapshot);
            Assert.False(state.UsingItem);
            Assert.False(state.Succeeded);
        }
        bench.Idle();
    });

    [Fact]
    public void TestAGuardRequestGetsTheCodeOfThatMomentAndAFreshOneAfterTheWait() => AppTest.Run(() =>
    {
        var account = Fixture("guard",
            $$"""{"event":"guard"},"reply",{"event":"guard","waitForNext":true},"reply",{"echo":{{Backpack}}}""");
        using var bench = new Bench(helper, account);
        var (model, service) = (bench.Model, bench.Service);
        service.FreshGuardCodeDelay = TimeSpan.FromSeconds(2);
        var secret = account.GuardSecrets!.SharedSecretData!;
        const long start = 1_700_000_000;
        string first = SteamGuard.Code(secret, start), fresh = SteamGuard.Code(secret, start + 60);
        Assert.NotEqual(first, fresh);
        model.GuardClock.Update(start);

        service.Inspect(account.Id);
        // The helper asks for a code, gets it at once, and then asks for a fresh one.
        bench.Await(() => bench.State(account)?.Phase == "Waiting for a fresh Steam Guard code…", "the request for a fresh Guard code");
        Assert.True(bench.State(account)!.Busy);
        // The code that is sent is the one of the moment the wait ends, not of the moment the helper asked.
        model.GuardClock.Update(start + 60);

        var state = bench.Ended(account);
        Assert.Null(state.Message);
        var said = state.Snapshot!.Expanders;
        Assert.Contains("code=" + first, said);
        Assert.Equal<string>(
        [
            "reply=code,operation,relayPort:guard:" + first,
            "reply=code,operation,relayPort:guard:" + fresh,
        ], said.Where(item => item.StartsWith("reply=", StringComparison.Ordinal)));
        Assert.Contains("unasked=0", said);
        bench.Idle();
    });

    [Fact]
    public void TestANewGuardRequestReplacesTheWaitForAFreshCode() => AppTest.Run(() =>
    {
        var id = NewID();
        var account = Fixture("guard_twice",
            $$"""{"event":"guard","waitForNext":true},{"event":"guard"},"reply","gate",{"echo":{{Backpack}}}""", id);
        using var bench = new Bench(helper, account);
        var delay = TimeSpan.FromMilliseconds(300);
        bench.Service.FreshGuardCodeDelay = delay;
        bench.Service.Inspect(account.Id);
        bench.Await(() => bench.State(account)?.Phase == "Verifying Steam Guard…", "the second request for a Guard code");
        // Long enough for the wait that was replaced to have ended, had it not been cancelled.
        var clock = Stopwatch.StartNew();
        bench.Await(() => clock.Elapsed > delay * 4, "the replaced wait to pass");
        helper.OpenGate(id, 1);
        var said = bench.Ended(account).Snapshot!.Expanders;
        _ = Assert.Single(said, item => item.StartsWith("reply=", StringComparison.Ordinal));
        Assert.Contains("unasked=0", said);
        bench.Idle();
    });

    [Fact]
    public void TestOnlyExpandersOfTheCheckedBackpackAreUsed() => AppTest.Run(() =>
    {
        var account = Fixture("refusals", "\"stall\"");
        var neverChecked = Fixture("unchecked", "\"stall\"");
        var nearlyFull = Fixture("nearly_full", "\"stall\"");
        var busy = Fixture("busy", "\"stall\"");
        using var bench = new Bench(helper, account, neverChecked, nearlyFull, busy);
        var service = bench.Service;
        _ = bench.Seed(account);
        _ = bench.Seed(nearlyFull, Backpack.Replace("\"slots\":300", "\"slots\":3950", StringComparison.Ordinal));
        _ = bench.Seed(busy, state: new BackpackUtilityState { Busy = true });
        var before = bench.Model.Backpacks;

        service.UseExpanders(account.Id, [], 300);
        service.UseExpanders(account.Id, ["101", "101"], 300);
        service.UseExpanders(account.Id, ["101", "999"], 300);
        service.UseExpanders(account.Id, ["101"], 400);
        service.UseExpanders(neverChecked.Id, ["101"], 300);
        // 3,950 slots: one more expander reaches the limit, a second would be wasted.
        service.UseExpanders(nearlyFull.Id, ["101", "102"], 3950);
        service.UseExpanders(busy.Id, ["101"], 300);
        service.UseExpanders(Guid.NewGuid(), ["101"], 300);

        Assert.Same(before, bench.Model.Backpacks);
        Assert.False(service.HasActiveConnections);
        Assert.Equal(0, helper.RunningHelperCount);
    });

    [Fact]
    public void TestABatchReportsEachExpanderAndTheNewCapacity() => AppTest.Run(() =>
    {
        var id = NewID();
        var batch = Fixture("batch", string.Join(',',
            Using(0, 3), "\"gate\"", Used(1, 400), "\"gate\"", Using(1, 3), "\"gate\"", Used(2, 500), "\"gate\"",
            Using(2, 3), "\"gate\"", Used(3, 600), "\"gate\"",
            """{"event":"result","steamID":"76561198000000000","slots":600,"occupied":117,"premium":true,"expanders":["104","105"],"beforeSlots":300,"used":3}"""),
            id);
        var single = Fixture("single", string.Join(',', Using(0, 1), "\"gate\"",
            """{"event":"result","steamID":"76561198000000000","slots":400,"occupied":119,"premium":true,"expanders":["102","103","104","105"]}"""),
            id + "s");
        var echo = Fixture("echo", $$"""{"echo":{{Backpack}}}""");
        using var bench = new Bench(helper, batch, single, echo);
        var (model, service) = (bench.Model, bench.Service);
        model.GuardClock.Update(1_700_000_000);
        var code = SteamGuard.Code(batch.GuardSecrets!.SharedSecretData!, 1_700_000_000);
        _ = bench.Seed(batch, state: new BackpackUtilityState { Message = "An earlier message", Succeeded = true });
        _ = bench.Seed(single);
        _ = bench.Seed(echo);

        service.UseExpanders(batch.Id, ["101", "102", "103"], 300);
        var started = bench.State(batch)!;
        Assert.True(started.Busy);
        Assert.True(started.UsingItem);
        Assert.Equal("Signing in to Steam…", started.Phase);
        Assert.Null(started.Message);
        Assert.False(started.Succeeded);
        Assert.Equal((3, 0, (int?)null), (started.UseTotal, started.UsedCount, started.UsedSlots));
        for (var index = 0; index < 3; index += 1)
        {
            var (phase, used) = (FormattableString.Invariant($"Using expander {index + 1} of 3…"), index + 1);
            bench.Await(() => bench.State(batch)?.Phase == phase, phase);
            Assert.Equal(index, bench.State(batch)!.UsedCount);
            helper.OpenGate(id, 2 * index + 1);
            bench.Await(() => bench.State(batch)?.UsedCount == used, $"the confirmation of expander {used}");
            Assert.Equal(300 + 100 * used, bench.State(batch)!.UsedSlots);
            Assert.True(bench.State(batch)!.Busy);
            helper.OpenGate(id, 2 * index + 2);
        }
        var done = bench.Ended(batch);
        Assert.Equal("3 expanders used. Backpack now has 600 slots.", done.Message);
        Assert.True(done.Succeeded);
        Assert.False(done.UsingItem);
        Assert.Equal<string>(["104", "105"], done.Snapshot!.Expanders);
        Assert.Equal((600, 300), (done.Snapshot.Slots, done.Snapshot.BeforeSlots));
        Assert.NotNull(done.CheckedAt);

        service.UseExpanders(single.Id, ["101"], 300);
        bench.Await(() => bench.State(single)?.Phase == "Using one expander…", "the use of one expander");
        helper.OpenGate(id + "s", 1);
        var one = bench.Ended(single);
        Assert.Equal("One expander used. Backpack now has 400 slots.", one.Message);
        Assert.True(one.Succeeded);
        Assert.Equal(400, one.Snapshot!.Slots);

        // What the helper is told for a use; a result without a count stands for all that were asked.
        service.UseExpanders(echo.Id, ["103", "101"], 300);
        var told = bench.Ended(echo);
        Assert.Equal("2 expanders used. Backpack now has 300 slots.", told.Message);
        Assert.Equal<string>(
        [
            "keys=assetIDs,code,confirm,expectedSlots,login,operation,password,relayPort,steamID",
            "operation=use", "login=echo", "steamID=" + SteamID, "code=" + code,
            "assetIDs=103+101", "expectedSlots=300", "confirm=true", "relayPort=number", "unasked=0",
        ], told.Snapshot!.Expanders);
        bench.Idle();
    });

    [Fact]
    public void TestCancellingABatchSaysWhatIsUncertainAndIgnoresWhatTheHelperSaysLater() => AppTest.Run(() =>
    {
        var account = Fixture("cancelled", string.Join(',',
            $$"""{"onClose":{{Backpack}}}""", Using(0, 3), Used(1, 400),
            // Counts that cannot be right change nothing: more than were asked, and not more than before.
            Used(7, 9999), Used(1, 1), Used(0, 2),
            Using(1, 3), "\"stall\""));
        var check = Fixture("check_cancelled", $$"""{"onClose":{{Backpack}}},{"event":"progress","phase":"backpack"},"stall" """);
        using var bench = new Bench(helper, account, check);
        var service = bench.Service;
        _ = bench.Seed(account);
        var known = bench.Seed(check, Backpack.Replace("\"slots\":300", "\"slots\":700", StringComparison.Ordinal));

        service.UseExpanders(account.Id, ["101", "102", "103"], 300);
        service.Inspect(check.Id);
        bench.Await(() => bench.State(account)?.Phase == "Using expander 2 of 3…", "the second expander to be sent");
        bench.Await(() => bench.State(check)?.Phase == "Checking the TF2 backpack…", "the check to be under way");
        var running = bench.State(account)!;
        Assert.Equal((3, 1, (int?)400), (running.UseTotal, running.UsedCount, running.UsedSlots));
        Assert.Equal(2, helper.RunningHelperCount);

        service.Cancel(account.Id);
        var cancelled = bench.State(account)!;
        Assert.Equal(Uncertain2Of3, cancelled.Message);
        Assert.False(cancelled.Busy);
        Assert.False(cancelled.UsingItem);
        Assert.False(cancelled.Succeeded);
        // The backpack is no longer known: an expander may have been used.
        Assert.Null(cancelled.Snapshot);

        service.Cancel(check.Id);
        var stopped = bench.State(check)!;
        Assert.Equal("Check cancelled.", stopped.Message);
        Assert.False(stopped.Busy);
        // A cancelled check changed nothing, so what was known stays.
        Assert.Same(known, stopped.Snapshot);

        // Both helpers were told to stop and count as connections until they are gone.
        Assert.True(service.HasActiveConnections);
        bench.Idle();
        Assert.Equal(0, helper.RunningHelperCount);
        // Each helper answered with a backpack as its pipe closed. Nobody is listening any more.
        Assert.Same(cancelled, bench.State(account));
        Assert.Same(stopped, bench.State(check));

        // Cancelling again changes nothing; clearing forgets the account's backpack.
        service.Cancel(account.Id);
        Assert.Same(cancelled, bench.State(account));
        service.Cancel(account.Id, clear: true);
        Assert.Null(bench.State(account));
        service.Cancel(Guid.NewGuid());
        _ = Assert.Single(bench.Model.Backpacks);
    });

    [Fact]
    public void TestABatchThatStopsSaysHowFarItGot() => AppTest.Run(() =>
    {
        var drops = Fixture("drops", string.Join(',', Using(0, 3), Used(1, 400), Using(1, 3), "\"exit:1\""));
        var fails = Fixture("fails", string.Join(',', Using(0, 3), Used(1, 400),
            """{"event":"error","code":"ITEM_UNAVAILABLE","used":2,"slots":500}"""));
        var keeps = Fixture("keeps", string.Join(',', Used(1, 400), """{"event":"error","code":"GC_DISCONNECTED","used":1}"""));
        var timesOut = Fixture("times_out", """{"event":"error","code":"TIMEOUT"}""");
        var allThenLost = Fixture("all_then_lost", string.Join(',', Used(1, 400), Used(2, 500), Used(3, 600), "\"exit:0\""));
        var wrongCount = Fixture("wrong_count", string.Join(',', Used(2, 500),
            """{"event":"error","code":"BACKPACK_CHANGED","used":9,"slots":9999}"""));
        var fewer = Fixture("fewer", string.Join(',', Used(2, 500), """{"event":"error","code":"MAX_CAPACITY","used":1,"slots":1}"""));
        var one = Fixture("one", "\"exit:1\"");
        var mismatch = Fixture("mismatch", string.Join(',', Used(1, 400), """{"event":"result","steamID":"76561198000000001","slots":400,"occupied":119,"premium":true,"expanders":[]}"""));
        Account[] accounts = [drops, fails, keeps, timesOut, allThenLost, wrongCount, fewer, one, mismatch];
        using var bench = new Bench(helper, accounts);
        foreach (var account in accounts) _ = bench.Seed(account);
        foreach (var account in accounts)
        {
            if (account == one) bench.Service.UseExpanders(account.Id, ["101"], 300);
            else bench.Service.UseExpanders(account.Id, ["101", "102", "103"], 300);
            Assert.True(bench.State(account)!.UsingItem);
        }

        // The helper died with the second expander sent and not confirmed.
        Assert.Equal(Uncertain2Of3, bench.Ended(drops).Message);
        Assert.Equal("Stopped after 2 of 3 expanders. Backpack now has 500 slots. " + BackpackUtilityService.Message("ITEM_UNAVAILABLE"),
            bench.Ended(fails).Message);
        Assert.Equal("Stopped after 1 of 3 expanders. Backpack now has 400 slots. " + BackpackUtilityService.Message("GC_DISCONNECTED"),
            bench.Ended(keeps).Message);
        Assert.Equal("Steam has not confirmed expander 1 of 3. It may have been used. Check the backpack again before retrying.",
            bench.Ended(timesOut).Message);
        Assert.Equal("All 3 expanders used. Backpack now has 600 slots. Check the backpack again to refresh its details.",
            bench.Ended(allThenLost).Message);
        Assert.Equal("Stopped after 2 of 3 expanders. Backpack now has 500 slots. " + BackpackUtilityService.Message("BACKPACK_CHANGED"),
            bench.Ended(wrongCount).Message);
        // An error never lowers the count that Steam confirmed.
        Assert.Equal("Stopped after 2 of 3 expanders. Backpack now has 500 slots. " + BackpackUtilityService.Message("MAX_CAPACITY"),
            bench.Ended(fewer).Message);
        Assert.Equal(BackpackUtilityService.Message("USE_UNCERTAIN"), bench.Ended(one).Message);
        Assert.Equal("Stopped after 1 of 3 expanders. Backpack now has 400 slots. " + BackpackUtilityService.Message("ACCOUNT_MISMATCH"),
            bench.Ended(mismatch).Message);
        foreach (var account in accounts)
        {
            var state = bench.State(account)!;
            Assert.False(state.Busy);
            Assert.False(state.UsingItem);
            Assert.False(state.Succeeded);
            Assert.Null(state.Snapshot);
        }
        bench.Idle();
    });

    [Fact]
    public void TestNetworkSettingsCannotChangeWhileAHelperIsConnected() => AppTest.Run(() =>
    {
        var account = Fixture("settings", string.Join(',', Using(0, 2), "\"linger\""));
        using var bench = new Bench(helper, account);
        var (model, service) = (bench.Model, bench.Service);
        // No account browser is looked for: the refusals below can only come from the helper.
        model.Browser.Processes = () => [];
        // Saving network settings asks for each proxy's country; in this test nothing is looked up.
        var locations = new ProxyLocationService(Path.Combine(bench.Root, "Proxy Locations.json"))
        {
            Lookup = (_, _) => Task.FromResult<BrowserLocale?>(null),
        };
        model.ProxyLocations = locations;
        _ = bench.Seed(account);
        var settings = new ProxySettings { Enabled = true, Endpoint = new ProxyEndpoint { Host = "localhost", Port = "8080" } };

        service.UseExpanders(account.Id, ["101", "102"], 300);
        bench.Await(() => bench.State(account)?.Phase == "Using expander 1 of 2…", "the first expander to be sent");
        Assert.Equal(ProxyError.Busy, Assert.ThrowsAny<ProxyError>(() => model.SaveProxySettings(settings)));
        Assert.Equal(new ProxySettings(), model.ProxySettings);
        // The batch goes on as if nothing had been asked.
        var running = bench.State(account)!;
        Assert.True(running.Busy);
        Assert.True(running.UsingItem);
        Assert.Equal(1, helper.RunningHelperCount);

        // Stopped by the user: its helper still holds a connection over the old route until its process is gone.
        // This one does not leave when asked and is ended a second later.
        service.Cancel(account.Id);
        Assert.False(bench.State(account)!.Busy);
        Assert.Equal(ProxyError.Busy, Assert.ThrowsAny<ProxyError>(() => model.SaveProxySettings(settings)));
        Assert.Equal(new ProxySettings(), model.ProxySettings);
        bench.Idle();
        Assert.Equal(0, helper.RunningHelperCount);
        model.SaveProxySettings(settings);
        Assert.Equal(settings, model.ProxySettings);
        bench.Await(() => locations.Busy.IsEmpty, "the location check to end");
    });

    [Fact]
    public void TestLockForgetsEveryBackpackAndStopsEveryHelper() => AppTest.Run(() =>
    {
        var use = Fixture("locked_use", string.Join(',', $$"""{"onClose":{{Backpack}}}""", Using(0, 2), "\"stall\""));
        var check = Fixture("locked_check", """{"event":"progress","phase":"backpack"},"stall" """);
        var idle = Fixture("idle", Backpack);
        var archived = Fixture("archived", Backpack) with { Archived = true };
        using var bench = new Bench(helper, use, check, idle, archived);
        var service = bench.Service;
        _ = bench.Seed(use);
        _ = bench.Seed(idle);

        // Nothing is started for an account that is archived or not in the vault.
        service.Inspect(archived.Id);
        service.Inspect(Guid.NewGuid());
        Assert.Null(bench.State(archived));
        Assert.False(service.HasActiveConnections);

        service.UseExpanders(use.Id, ["101", "102"], 300);
        service.Inspect(check.Id);
        bench.Await(() => bench.State(use)?.Phase == "Using expander 1 of 2…" && bench.State(check)?.Phase == "Checking the TF2 backpack…",
            "both helpers to be under way");
        Assert.Equal(2, helper.RunningHelperCount);

        service.Lock();
        Assert.Empty(bench.Model.Backpacks);
        Assert.True(service.HasActiveConnections);
        bench.Idle();
        Assert.Equal(0, helper.RunningHelperCount);
        // What a helper said while it was being stopped creates no state.
        Assert.Empty(bench.Model.Backpacks);
        service.Lock();
    });

    [Fact]
    public void TestNothingIsStartedWhileTheVaultIsLocked() => AppTest.Run(() =>
    {
        using var vault = new TestVault(locked: true);
        using var service = new BackpackUtilityService(vault.Model) { ResourcesFolder = helper.Resources };
        vault.Model.BackpackUtility = service;
        var id = Guid.NewGuid();
        service.Inspect(id);
        service.UseExpanders(id, ["101"], 300);
        service.Cancel(id);
        Assert.Empty(vault.Model.Backpacks);
        Assert.False(service.HasActiveConnections);
    });

    [Fact]
    public void TestDisposeEndsEveryHelperAtOnce() => AppTest.Run(() =>
    {
        var use = Fixture("quit_use", string.Join(',', Using(0, 2), "\"stall\""));
        var check = Fixture("quit_check", """{"event":"progress","phase":"backpack"},"stall" """);
        // One that has finished: its helper was told to stop and may still be on its way out.
        var done = Fixture("quit_done", Backpack);
        using var bench = new Bench(helper, use, check, done);
        var service = bench.Service;
        _ = bench.Seed(use);
        service.UseExpanders(use.Id, ["101", "102"], 300);
        service.Inspect(check.Id);
        service.Inspect(done.Id);
        bench.Await(() => bench.State(use)?.Phase == "Using expander 1 of 2…" && bench.State(check)?.Phase == "Checking the TF2 backpack…"
            && bench.State(done) is { Busy: false }, "the helpers to be under way");

        service.Dispose();
        Assert.Empty(bench.Model.Backpacks);
        Assert.False(service.HasActiveConnections);
        bench.Await(() => helper.RunningHelperCount == 0, "the helper processes to be gone");
        service.Dispose();
    });
}

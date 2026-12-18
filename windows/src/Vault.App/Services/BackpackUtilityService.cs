using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using Vault.App.Platform;
using Vault.Core;

namespace Vault.App;

// Port of Sources/VaultApp/BackpackUtilityService.swift.

public sealed record BackpackUtilityState
{
    public BackpackSnapshot? Snapshot { get; init; }
    public DateTimeOffset? CheckedAt { get; init; }
    public bool Busy { get; init; }
    public bool UsingItem { get; init; }

    /// <summary>Expanders requested in the current use, and how many Steam confirmed.</summary>
    public int UseTotal { get; init; }
    public int UsedCount { get; init; }
    public int? UsedSlots { get; init; }
    public string Phase { get; init; } = "";
    public string? Message { get; init; }
    public bool Succeeded { get; init; }
}

/// <summary>Runs the TF2 helper (Node) that reads a backpack and uses expanders. Owned lazily by the model.</summary>
public sealed class BackpackUtilityService : IDisposable
{
    private sealed class Job(Guid id, BackpackWorker worker)
    {
        public Guid Id { get; } = id;
        public BackpackWorker Worker { get; } = worker;
        public VaultTask? GuardTask { get; set; }
    }

    private static readonly string[] HelperFiles =
        ["worker.cjs", "engine.cjs", "identity.cjs", "node_modules/steam-user/package.json", "node_modules/@tf2autobot/tf2/package.json"];

    private readonly VaultModel model;
    private readonly Dictionary<Guid, Job> jobs = [];
    private readonly List<BackpackWorker> retiring = [];

    /// <summary>
    /// The app's Resources folder (Swift's <c>Bundle.main.resourceURL</c>), with <c>TF2Runtime\node.exe</c> and
    /// <c>TF2Utility</c>. Settable so that tests can point at a folder of their own.
    /// </summary>
    internal string ResourcesFolder { get; set; } = AppInfo.Current.ResourcesFolder;

    /// <summary>How long a "guard" event with <c>waitForNext</c> waits for the next Steam Guard code. Settable for tests.</summary>
    internal TimeSpan FreshGuardCodeDelay { get; set; } = TimeSpan.FromSeconds(31);

    /// <summary>
    /// Swift asks whether <c>/usr/bin/sandbox-exec</c> can be run, the program that confines the helper on macOS.
    /// On Windows the helper is confined by Windows itself (a job object and a restricted low-integrity token,
    /// see NodeHelperProcess), which every Windows 10 from version 1809 has; no file can be missing. Vault does not
    /// run on anything older, so this is true wherever the app runs. It stays a condition, so that the helper is
    /// never offered where it could not be confined.
    /// </summary>
    internal static bool SandboxAvailable => OperatingSystem.IsWindowsVersionAtLeast(10, 0, 17763);

    public bool HasActiveConnections
    {
        get
        {
            Prune();
            return jobs.Count != 0 || retiring.Count != 0;
        }
    }

    public BackpackUtilityService(VaultModel model) => this.model = model ?? throw new ArgumentNullException(nameof(model));

    public BackpackRequirements Requirements(Account account)
    {
        var root = ResourcesFolder;
        var helperAvailable = SandboxAvailable
            && File.Exists(Path.Combine(root, "TF2Runtime", "node.exe"))
            && HelperFiles.All(name => VaultStore.FileExists(Path.Combine([root, "TF2Utility", .. name.Split('/')])));
        return new BackpackRequirements(account, helperAvailable);
    }

    public void Inspect(Guid accountID) => Start(accountID, ValueList<string>.Empty, null);

    /// <summary>Uses the listed owned expanders one at a time in a single Steam session.</summary>
    public void UseExpanders(Guid accountID, ValueList<string> assetIDs, int expectedSlots)
    {
        ArgumentNullException.ThrowIfNull(assetIDs);
        if (model.Backpacks.Get(accountID) is not { } state || state.Busy || state.Snapshot is not { } snapshot
            || assetIDs.IsEmpty || assetIDs.ToHashSet(StringComparer.Ordinal).Count != assetIDs.Count
            || assetIDs.Count > snapshot.UsableExpanders || !assetIDs.All(snapshot.Expanders.Contains)
            || snapshot.Slots != expectedSlots)
        {
            return;
        }
        Start(accountID, assetIDs, expectedSlots);
    }

    public void Cancel(Guid accountID, bool clear = false)
    {
        if (jobs.Remove(accountID, out var job)) Retire(job);
        if (clear)
        {
            model.Backpacks = model.Backpacks.Remove(accountID);
            return;
        }
        var state = model.Backpacks.Get(accountID) ?? new BackpackUtilityState();
        if (state.Busy)
        {
            state = state with
            {
                Busy = false,
                Message = state.UsingItem ? UseMessage("USE_UNCERTAIN", state) : "Check cancelled.",
                Snapshot = state.UsingItem ? null : state.Snapshot,
                UsingItem = false,
            };
            model.Backpacks = model.Backpacks.SetItem(accountID, state);
        }
    }

    public void Lock()
    {
        foreach (var id in jobs.Keys.ToArray()) Cancel(id, clear: true);
        model.Backpacks = ValueDictionary<Guid, BackpackUtilityState>.Empty;
    }

    private void Start(Guid accountID, ValueList<string> assetIDs, int? expectedSlots)
    {
        if (!model.Unlocked || jobs.ContainsKey(accountID)
            || model.Accounts.FirstOrDefault(item => item.Id == accountID) is not { } account || account.Archived)
        {
            return;
        }
        var state = model.Backpacks.Get(accountID) ?? new BackpackUtilityState();
        state = state with { Message = null, Succeeded = false };
        try { model.RequireExternalConnection(accountID); }
        catch (ProxyError error)
        {
            Store(accountID, state with { Message = error.Message });
            return;
        }
        var requirements = Requirements(account);
        if (!requirements.Ready)
        {
            Store(accountID, state with { Message = requirements.IssueSummary });
            return;
        }
        if (account.SteamID is not { } steamID) return;
        var resources = ResourcesFolder;
        // Windows: the helper is a confined process that must find the store folder closed to it.
        try { model.ProtectDataFolder(); }
        catch (PlatformException error)
        {
            Store(accountID, state with
            {
                Message = "Could not start the TF2 connection helper: Vault could not protect its data folder. " + error.Message,
            });
            return;
        }
        state = state with
        {
            Busy = true, UsingItem = !assetIDs.IsEmpty, Phase = "Signing in to Steam…",
            UseTotal = assetIDs.Count, UsedCount = 0, UsedSlots = null,
        };
        Store(accountID, state);
        var jobID = Guid.NewGuid();
        try
        {
            var worker = new BackpackWorker(Path.Combine(resources, "TF2Runtime", "node.exe"),
                Path.Combine(resources, "TF2Utility", "worker.cjs"),
                receive: data => Receive(data, accountID, jobID),
                stopped: () => Failed("CONNECTION_LOST", accountID, jobID),
                proxyEndpoint: model.ProxySettings.Route(accountID),
                timeout: BackpackWorker.Timeout(assetIDs.Count));
            jobs[accountID] = new Job(jobID, worker);
            var command = new JsonObject
            {
                ["operation"] = assetIDs.IsEmpty ? "inspect" : "use",
                ["login"] = account.Login,
                ["password"] = account.Password,
                ["steamID"] = steamID,
            };
            if (model.Code(account) is { } code) command["code"] = code;
            if (!assetIDs.IsEmpty && expectedSlots is { } slots)
            {
                var list = new JsonArray();
                foreach (var assetID in assetIDs) list.Add(assetID);
                command["assetIDs"] = list;
                command["expectedSlots"] = slots;
                command["confirm"] = true;
            }
            worker.Send(command);
        }
        // Swift's catch-all: whatever stopped the start, the account must not stay "busy" for ever.
        catch (Exception)
        {
            if (jobs.ContainsKey(accountID)) Failed("CONNECTION_FAILED", accountID, jobID);
            else Store(accountID, state with { Busy = false, UsingItem = false, Message = "Could not start the TF2 connection helper." });
        }
    }

    private void Receive(ReadOnlySpan<byte> data, Guid accountID, Guid jobID)
    {
        if (!model.Unlocked || !IsJob(accountID, jobID)) return;
        BackpackWorkerEvent @event;
        try { @event = VaultJson.Decode<BackpackWorkerEvent>(data); }
        catch (JsonException) { return; }
        if (model.Accounts.FirstOrDefault(item => item.Id == accountID) is not { } account) return;
        switch (@event.Event)
        {
            case "progress":
                switch (@event.Phase)
                {
                    case "using":
                        var total = model.Backpacks.Get(accountID)?.UseTotal ?? 1;
                        SetPhase(accountID, total > 1
                            ? string.Create(CultureInfo.InvariantCulture, $"Using expander {(@event.Index ?? 0) + 1} of {total}…")
                            : "Using one expander…");
                        break;
                    case "used":
                        // Kept so a helper that stops mid-batch can still say how many were used.
                        if (@event.Used is { } used && model.Backpacks.Get(accountID) is { } progress
                            && used > progress.UsedCount && used <= progress.UseTotal)
                        {
                            Store(accountID, progress with { UsedCount = used, UsedSlots = @event.Slots });
                        }
                        break;
                    case "backpack": SetPhase(accountID, "Checking the TF2 backpack…"); break;
                    case "gc_connected": SetPhase(accountID, "Connected to TF2; waiting for backpack data…"); break;
                    case "backpack_loaded": SetPhase(accountID, "Backpack received; waiting for account details…"); break;
                    case "account_loaded": SetPhase(accountID, "Account details received; waiting for backpack…"); break;
                    default: SetPhase(accountID, "Signing in to Steam…"); break;
                }
                break;
            case "guard":
                var wait = @event.WaitForNext == true;
                SetPhase(accountID, wait ? "Waiting for a fresh Steam Guard code…" : "Verifying Steam Guard…");
                if (jobs.TryGetValue(accountID, out var job))
                {
                    job.GuardTask?.Cancel();
                    job.GuardTask = VaultTask.Run(cancellation => SendGuardCodeAsync(wait, accountID, jobID, cancellation));
                }
                break;
            case "result":
                BackpackSnapshot? snapshot;
                try { snapshot = VaultJson.Decode<BackpackSnapshot>(data); }
                catch (JsonException) { snapshot = null; }
                if (snapshot is null || snapshot.SteamID != account.SteamID || snapshot.Slots < 50 || snapshot.Occupied < 0
                    || snapshot.Expanders.Count > snapshot.Occupied)
                {
                    Failed("ACCOUNT_MISMATCH", accountID, jobID);
                    return;
                }
                var state = model.Backpacks.Get(accountID) ?? new BackpackUtilityState();
                var usedInAll = @event.Used ?? state.UseTotal;
                Store(accountID, state with
                {
                    Succeeded = state.UsingItem,
                    Message = !state.UsingItem ? null
                        : usedInAll > 1
                            ? string.Create(CultureInfo.InvariantCulture, $"{usedInAll} expanders used. Backpack now has {snapshot.Slots} slots.")
                            : string.Create(CultureInfo.InvariantCulture, $"One expander used. Backpack now has {snapshot.Slots} slots."),
                    Busy = false, UsingItem = false, Snapshot = snapshot, CheckedAt = DateTimeOffset.UtcNow,
                });
                Finish(accountID);
                break;
            case "error":
                if (@event.Used is { } reached && model.Backpacks.Get(accountID) is { } failing
                    && reached >= failing.UsedCount && reached <= failing.UseTotal)
                {
                    Store(accountID, failing with { UsedCount = reached, UsedSlots = @event.Slots ?? failing.UsedSlots });
                }
                Failed(@event.Code ?? "CONNECTION_FAILED", accountID, jobID);
                break;
            default:
                break;
        }
    }

    private async Task SendGuardCodeAsync(bool wait, Guid accountID, Guid jobID, CancellationToken cancellation)
    {
        if (wait)
        {
            // Swift: try? await Task.sleep(for: .seconds(31)); a cancelled wait falls through to the check below.
            try { await Task.Delay(FreshGuardCodeDelay, cancellation); }
            catch (OperationCanceledException) { }
        }
        if (cancellation.IsCancellationRequested || !model.Unlocked || !jobs.TryGetValue(accountID, out var job) || job.Id != jobID
            || model.Accounts.FirstOrDefault(item => item.Id == accountID) is not { } current || model.Code(current) is not { } code)
        {
            return;
        }
        try { job.Worker.Send(new JsonObject { ["operation"] = "guard", ["code"] = code }); }
        catch (NodeHelperProcess.Failure) { Failed("CONNECTION_LOST", accountID, jobID); }
    }

    private void Finish(Guid accountID)
    {
        if (jobs.Remove(accountID, out var job)) Retire(job);
    }

    private void Failed(string code, Guid accountID, Guid jobID)
    {
        if (!IsJob(accountID, jobID)) return;
        var state = model.Backpacks.Get(accountID) ?? new BackpackUtilityState();
        var uncertain = state.UsingItem && code is "CONNECTION_LOST" or "CONNECTION_FAILED" or "TIMEOUT" or "USE_UNCERTAIN";
        Store(accountID, state with
        {
            Message = state.UsingItem ? UseMessage(uncertain ? "USE_UNCERTAIN" : code, state) : Message(code),
            Busy = false, UsingItem = false, Succeeded = false, Snapshot = null,
        });
        Finish(accountID);
    }

    /// <summary>A failed use says how far a batch got before it stopped.</summary>
    public static string UseMessage(string code, BackpackUtilityState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        var total = state.UseTotal;
        var used = Math.Min(state.UsedCount, total);
        if (total <= 1) return Message(code);
        var capacity = state.UsedSlots is { } slots ? string.Create(CultureInfo.InvariantCulture, $" Backpack now has {slots} slots.") : "";
        if (used >= total)
        {
            return string.Create(CultureInfo.InvariantCulture, $"All {total} expanders used.{capacity} Check the backpack again to refresh its details.");
        }
        var reason = code == "USE_UNCERTAIN"
            ? string.Create(CultureInfo.InvariantCulture,
                $"Steam has not confirmed expander {used + 1} of {total}. It may have been used. Check the backpack again before retrying.")
            : Message(code);
        if (used <= 0) return reason;
        return string.Create(CultureInfo.InvariantCulture, $"Stopped after {used} of {total} expanders.{capacity} {reason}");
    }

    public static string Message(string code) => code switch
    {
        "BAD_PASSWORD" => "Steam rejected the password. Update it in Account information.",
        "EMAIL_GUARD" => "Steam is asking for an email verification code. Verify this account in Steam first, then try again.",
        "GUARD_REJECTED" => "Steam rejected the Guard code. Check this account’s maFile and try again later.",
        "RATE_LIMITED" => "Steam is limiting sign-in attempts. Wait a few minutes before checking again.",
        "GAME_RUNNING" or "SIGNED_IN_ELSEWHERE" =>
            "This account is active in another Steam or bot session. Stop its game or bot before checking the backpack.",
        "ACCOUNT_MISMATCH" => "Steam’s account does not match the saved SteamID64. Check Account information.",
        "ITEM_UNAVAILABLE" => "That expander is no longer available. Check the backpack again.",
        "MAX_CAPACITY" => "This backpack is already at the 4,000-slot limit.",
        "BACKPACK_CHANGED" => "The backpack capacity changed. Check it again before using an expander.",
        "USE_UNCERTAIN" => "Steam has not confirmed the result. The expander may have been used. Check the backpack again before retrying.",
        "GC_TIMEOUT" => "Steam signed in, but TF2 did not establish a session in time. Try again later.",
        "BACKPACK_TIMEOUT" => "TF2 connected, but did not send the backpack in time. Try again later.",
        "ACCOUNT_TIMEOUT" => "TF2 sent the backpack, but did not send account details in time. Try again later.",
        "TIMEOUT" => "Steam took too long to respond. Check again in a moment.",
        "BACKPACK_UNAVAILABLE" or "GC_DISCONNECTED" => "TF2 could not provide the backpack. Try again when its item servers are available.",
        _ => "Could not connect to Steam. Check your connection and try again.",
    };

    /// <summary>Windows addition, called by <see cref="VaultModel.Dispose"/> at quit: <see cref="Lock"/>, then disposes every helper process, also the retiring ones.</summary>
    public void Dispose()
    {
        Lock();
        foreach (var worker in retiring) worker.Dispose();
        retiring.Clear();
    }

    private bool IsJob(Guid accountID, Guid jobID) => jobs.TryGetValue(accountID, out var job) && job.Id == jobID;

    /// <summary><c>model.backpacks[accountID] = state</c>.</summary>
    private void Store(Guid accountID, BackpackUtilityState state) => model.Backpacks = model.Backpacks.SetItem(accountID, state);

    /// <summary><c>model.backpacks[accountID]?.phase = phase</c>: nothing when the account has no state.</summary>
    private void SetPhase(Guid accountID, string phase)
    {
        if (model.Backpacks.Get(accountID) is { } state) Store(accountID, state with { Phase = phase });
    }

    /// <summary>
    /// The end of a job in <c>cancel</c> and <c>finish</c>: its code wait and its helper are stopped, and the helper
    /// is kept until its process is gone (<see cref="HasActiveConnections"/>).
    /// </summary>
    private void Retire(Job job)
    {
        job.GuardTask?.Cancel();
        job.Worker.Cancel();
        Prune();
        retiring.Add(job.Worker);
    }

    /// <summary>
    /// <c>retiring.removeAll { !$0.isRunning }</c>. Swift frees a helper and its relay when the last reference
    /// goes; here each one that has ended is disposed, so this also runs whenever another helper retires.
    /// </summary>
    private void Prune()
    {
        _ = retiring.RemoveAll(worker =>
        {
            if (worker.IsRunning) return false;
            worker.Dispose();
            return true;
        });
    }
}

using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using Vault.App.Platform;
using Vault.Core;

namespace Vault.App;

// Port of Sources/VaultApp/CargoGrantService.swift.

/// <summary>Independent grant sessions; never assign these tokens to Account.WebSession.</summary>
public sealed class CargoGrantTokens : IDisposable
{
    private byte[] client;
    private byte[] web;

    /// <summary>Takes ownership of both arrays: they are erased by <see cref="Zeroize"/>.</summary>
    public CargoGrantTokens(byte[] client, byte[] web)
    {
        this.client = client ?? throw new ArgumentNullException(nameof(client));
        this.web = web ?? throw new ArgumentNullException(nameof(web));
    }

    public TResult WithBytes<TResult>(Func<byte[], byte[], TResult> body)
    {
        ArgumentNullException.ThrowIfNull(body);
        return body(client, web);
    }

    /// <summary>Erases both tokens; afterwards both are empty, as after Swift's <c>removeAll()</c>.</summary>
    public void Zeroize()
    {
        CryptographicOperations.ZeroMemory(client);
        CryptographicOperations.ZeroMemory(web);
        client = [];
        web = [];
    }

    /// <summary>Swift's <c>deinit { zeroize() }</c>.</summary>
    public void Dispose() => Zeroize();

    public override string ToString() => "CargoGrantTokens(<redacted>)";
}

/// <summary>Drop server-provided text before an error can reach the Cargo UI.</summary>
public sealed class CargoWebsiteLoginFailure : Exception
{
    public CargoWebsiteLoginFailure(Exception error) : base(Describe(error))
    {
    }

    private static string Describe(Exception error)
    {
        var detail = error switch
        {
            SteamWebError { Kind: SteamWebError.Case.InvalidPassword } => "Steam rejected the website sign-in password.",
            SteamWebError { Kind: SteamWebError.Case.GuardCodeRejected } => "Steam rejected the website sign-in Guard code.",
            SteamWebError { Kind: SteamWebError.Case.NeedsEmailCode } => "The website sign-in requires an email Guard code.",
            SteamWebError { Kind: SteamWebError.Case.TimedOut } => "The website sign-in timed out.",
            SteamWebError { Kind: SteamWebError.Case.Eresult, Code: >= 1 and <= 1000 } steam =>
                string.Create(CultureInfo.InvariantCulture, $"Website sign-in returned Steam error {steam.Code}."),
            SteamWebError { Kind: SteamWebError.Case.Http, Code: >= 100 and <= 599 } http =>
                string.Create(CultureInfo.InvariantCulture, $"Website sign-in returned HTTP {http.Code}."),
            SteamWebError { Kind: SteamWebError.Case.BadResponse } => "Steam returned an invalid website sign-in reply.",
            _ => "The website sign-in failed. Check the connection and try again.",
        };
        return "Steam client login succeeded. " + detail;
    }
}

/// <summary>Grants Cargo access to accounts through sealed handoff files. Owned lazily by the model; views observe it.</summary>
public sealed class CargoGrantService : ModelObject, IDisposable
{
    /// <summary>Swift's <c>typealias Login = (Account, ProxyEndpoint?, SteamConnection) async throws -> CargoGrantTokens</c>.</summary>
    public delegate Task<CargoGrantTokens> Login(Account account, ProxyEndpoint? route, SteamConnection connection,
        CancellationToken cancellationToken);

    private readonly VaultModel model;
    private readonly Func<CargoDestination, CargoHandoff> handoffs;
    private readonly Func<CargoDestination, byte[]> readRecipient;
    private readonly Login login;
    private readonly Dictionary<Guid, VaultTask> jobs = [];
    private readonly Dictionary<Guid, Guid> generations = [];
    private CargoDestination selectedDestination = CargoDestination.Cargo;
    private CargoDestination? candidateDestination;
    private ValueSet<Guid> busy = ValueSet<Guid>.Empty;
    private ValueDictionary<Guid, string> messages = ValueDictionary<Guid, string>.Empty;
    private string? signerFingerprint;
    private string? pinnedFingerprint;
    private CargoPublicKey? candidate;
    private string? message;

    public CargoHandoff Handoff => handoffs(model.Document?.CargoPairing?.Destination ?? CargoDestination.Cargo);
    public CargoHandoff SelectedHandoff => handoffs(selectedDestination);
    public bool AllowsTestDestination { get; }

    public CargoDestination SelectedDestination
    {
        get => selectedDestination;
        private set => SetProperty(ref selectedDestination, value);
    }

    public CargoDestination? CandidateDestination
    {
        get => candidateDestination;
        private set => SetProperty(ref candidateDestination, value);
    }

    public CargoDestination PinnedDestination => model.Document?.CargoPairing?.Destination ?? CargoDestination.Cargo;

    public ValueSet<Guid> Busy
    {
        get => busy;
        private set => SetProperty(ref busy, value);
    }

    public ValueDictionary<Guid, string> Messages
    {
        get => messages;
        private set => SetProperty(ref messages, value);
    }

    public string? SignerFingerprint
    {
        get => signerFingerprint;
        private set => SetProperty(ref signerFingerprint, value);
    }

    public string? PinnedFingerprint
    {
        get => pinnedFingerprint;
        private set => SetProperty(ref pinnedFingerprint, value);
    }

    public CargoPublicKey? Candidate
    {
        get => candidate;
        private set => SetProperty(ref candidate, value);
    }

    public string? Message
    {
        get => message;
        private set => SetProperty(ref message, value);
    }

    public bool HasActiveJobs => jobs.Count != 0;
    public bool IsUnlocked => model.Unlocked;

    /// <summary>The production service: the real handoff folders and the live Steam logins.</summary>
    public CargoGrantService(VaultModel model)
        : this(model, allowsTestDestination: AppInfo.Current.IsTestApp,
            handoffs: destination => new CargoHandoff(destination),
            readRecipient: destination => VaultStore.ReadFile(CargoHandoff.CargoPublicURLFor(destination)),
            login: LiveLogin(AppInfo.Current.ResourcesFolder))
    {
    }

    public CargoGrantService(VaultModel model, CargoHandoff handoff, Func<byte[]> readRecipient, Login login)
        : this(model, allowsTestDestination: false, handoffs: _ => handoff,
            readRecipient: readRecipient is null ? throw new ArgumentNullException(nameof(readRecipient)) : _ => readRecipient(), login: login)
    {
    }

    public CargoGrantService(VaultModel model, bool allowsTestDestination, Func<CargoDestination, CargoHandoff> handoffs,
        Func<CargoDestination, byte[]> readRecipient, Login login)
    {
        this.model = model ?? throw new ArgumentNullException(nameof(model));
        AllowsTestDestination = allowsTestDestination;
        this.handoffs = handoffs ?? throw new ArgumentNullException(nameof(handoffs));
        this.readRecipient = readRecipient ?? throw new ArgumentNullException(nameof(readRecipient));
        this.login = login ?? throw new ArgumentNullException(nameof(login));
        Reconcile();
    }

    public void SelectDestination(CargoDestination destination)
    {
        if (!IsUnlocked || HasActiveJobs || !(destination == CargoDestination.Cargo || AllowsTestDestination)) return;
        CancelPin();
        SelectedDestination = destination;
        Message = null;
    }

    public void Reconcile()
    {
        if (!model.Unlocked) return;
        if (model.Document?.CargoPairing is { } pairing)
        {
            SignerFingerprint = SignerFingerprintOf(pairing);
            PinnedFingerprint = pairing.CargoFingerprint;
            if (candidate is null) SelectedDestination = pairing.Destination;
        }
        foreach (var account in model.Accounts)
        {
            if (account.CargoGrant is not { } grant || grant.RevokedAt is not null || account.SteamID is not { } steamID) continue;
            if (!handoffs(grant.Destination).Exists(steamID)) Messages = messages.SetItem(account.Id, "Grant file missing; grant again.");
        }
    }

    public void CreateSigningKey()
    {
        if (!model.Unlocked || HasActiveJobs) return;
        Message = null;
        try
        {
            var pairing = model.Document?.CargoPairing
                ?? new CargoPairing { SigningPrivateKey = CargoHandoff.NewSigningPrivateKey(), Destination = selectedDestination };
            if (!model.SaveCargoPairing(pairing)) throw CargoHandoffError.WriteFailed;
            Handoff.PublishSigner(pairing);
            Reconcile();
        }
        // Swift's catch-all: whatever went wrong, the owner reads one of the fixed sentences of SafeMessage.
        catch (Exception error) { Message = SafeMessage(error); }
    }

    public void PreparePin()
    {
        if (!IsUnlocked || HasActiveJobs || model.Document?.CargoPairing is null)
        {
            Message = CargoHandoffError.PairingRequired.Message;
            return;
        }
        CancelPin();
        Message = null;
        if (!(selectedDestination == CargoDestination.Cargo || AllowsTestDestination)) return;
        try
        {
            Candidate = new CargoPublicKey(readRecipient(selectedDestination), CargoPublicKeyRole.Recipient);
            CandidateDestination = selectedDestination;
        }
        // Swift's catch-all: the reader is injected, and a file that is missing, unreadable or not a
        // pairing key all lead to the same sentence.
        catch (Exception)
        {
            Message = $"Couldn’t read {selectedDestination.DisplayName()}’s public key. Create its pairing key in Access first.";
        }
    }

    public void CancelPin()
    {
        Candidate = null;
        CandidateDestination = null;
    }

    public void ConfirmPin()
    {
        if (!model.Unlocked || HasActiveJobs || candidate is not { } pinned || candidateDestination is not { } destination
            || destination != selectedDestination || !(destination == CargoDestination.Cargo || AllowsTestDestination)
            || model.Document?.CargoPairing is not { } pairing)
        {
            return;
        }
        pairing = pairing with { CargoPublicKey = pinned.PublicKey, CargoFingerprint = pinned.Fingerprint, Destination = destination };
        try
        {
            // Only public signer bytes are published; grants keep their recorded
            // destinations until explicit re-grant/revoke removes their files.
            handoffs(destination).PublishSigner(pairing);
            if (!model.SaveCargoPairing(pairing)) throw CargoHandoffError.WriteFailed;
            CancelPin();
            Reconcile();
        }
        catch (Exception error) { Message = SafeMessage(error); }
    }

    public void Grant(IEnumerable<Guid> ids)
    {
        ArgumentNullException.ThrowIfNull(ids);
        foreach (var id in ids.ToHashSet()) Grant(id);
    }

    public void Grant(Guid id)
    {
        if (!model.Unlocked || jobs.ContainsKey(id) || model.Accounts.FirstOrDefault(item => item.Id == id) is not { } account || account.Archived)
        {
            return;
        }
        try
        {
            if (model.Document?.CargoPairing is not { } pairing || pairing.CargoPublicKey is null || pairing.CargoFingerprint is null
                || !(pairing.Destination == CargoDestination.Cargo || AllowsTestDestination))
            {
                throw CargoHandoffError.PairingRequired;
            }
            var destinationHandoff = handoffs(pairing.Destination);
            if (account.Login.Length == 0 || account.Password.Length == 0 || account.SteamID is not { } steamID
                || account.GuardSecrets?.SharedSecretData?.Length != 20 || account.GuardSecrets?.IdentitySecretData?.Length != 20
                || account.GuardSecrets?.DeviceID is not { Length: > 0 })
            {
                throw CargoHandoffError.InvalidAccount;
            }
            model.RequireExternalConnection(id);
            var route = model.ProxySettings.Route(id);
            // Windows: the sign-in runs in a confined helper process, which must find the store folder
            // closed to it. Checked here, before anything is revoked, so a refusal changes nothing.
            try { model.ProtectDataFolder(); }
            catch (PlatformException error)
            {
                Messages = messages.SetItem(id, HelperBlockedMessage(error));
                return;
            }
            // New client logins invalidate old client tokens. Revoke durably before either login.
            if (account.CargoGrant is { } prior)
            {
                handoffs(prior.Destination).Revoke(steamID);
                if (!RecordRevocation(id)) throw CargoHandoffError.WriteFailed;
            }
            // Also remove a stale file at the new target before replacement login.
            destinationHandoff.Revoke(steamID);
            var connection = model.SteamNetwork.Connection(id);
            var generation = Guid.NewGuid();
            generations[id] = generation;
            Busy = busy.Insert(id);
            Messages = messages.SetItem(id, "Signing in for Cargo…");
            jobs[id] = VaultTask.Run(async cancellation =>
            {
                try
                {
                    try
                    {
                        var tokens = await login(account, route, connection, cancellation);
                        try
                        {
                            cancellation.ThrowIfCancellationRequested();
                            if (!model.Unlocked || !IsCurrent(id, generation)
                                || model.Accounts.FirstOrDefault(item => item.Id == id) is not { } current || !SameCredentials(account, current)
                                || model.Document?.CargoPairing != pairing || model.ProxySettings.Route(id) != route)
                            {
                                throw CargoHandoffError.AccountChanged;
                            }
                            var sealedGrant = tokens.WithBytes((clientToken, webToken) =>
                                CargoHandoff.Seal(current, clientToken, webToken, pairing, route));
                            destinationHandoff.Write(sealedGrant);
                            if (!model.SaveCargoGrant(sealedGrant.Metadata, id))
                            {
                                destinationHandoff.Revoke(steamID);
                                throw CargoHandoffError.WriteFailed;
                            }
                            var name = pairing.Destination.DisplayName();
                            Messages = messages.SetItem(id, $"Granted to {name}. Activate it in {name} Access.");
                        }
                        finally { tokens.Zeroize(); }
                    }
                    // Swift's catch-all: the login is injected and every failure, a cancelled login included,
                    // ends in one of the fixed sentences of SafeMessage or in silence.
                    catch (Exception error)
                    {
                        if (IsCurrent(id, generation) && IsUnlocked && !cancellation.IsCancellationRequested)
                        {
                            Messages = messages.SetItem(id, SafeMessage(error));
                        }
                    }
                }
                finally
                {
                    if (IsCurrent(id, generation))
                    {
                        _ = jobs.Remove(id);
                        _ = generations.Remove(id);
                        Busy = busy.Remove(id);
                    }
                }
            });
        }
        catch (Exception error) { Messages = messages.SetItem(id, SafeMessage(error)); }
    }

    public void Revoke(IEnumerable<Guid> ids)
    {
        ArgumentNullException.ThrowIfNull(ids);
        if (!IsUnlocked) return;
        foreach (var id in ids.ToHashSet())
        {
            Cancel(id);
            if (model.Accounts.FirstOrDefault(item => item.Id == id) is not { } account || account.SteamID is not { } steamID) continue;
            try
            {
                var destination = account.CargoGrant?.Destination ?? PinnedDestination;
                handoffs(destination).Revoke(steamID);
                if (!RecordRevocation(id)) throw CargoHandoffError.WriteFailed;
                Messages = messages.SetItem(id, "Revoked from Cargo; account and history kept.");
            }
            catch (Exception error) { Messages = messages.SetItem(id, SafeMessage(error)); }
        }
    }

    private bool RecordRevocation(Guid id)
    {
        if (model.Accounts.FirstOrDefault(item => item.Id == id)?.CargoGrant is not { } metadata) return true;
        metadata = metadata with { RevokedAt = DateTimeOffset.UtcNow };
        return model.SaveCargoGrant(metadata, id);
    }

    public void AccountChanged(Account old, Account? @new)
    {
        ArgumentNullException.ThrowIfNull(old);
        if (@new is null || @new.Archived || !SameCredentials(old, @new)) Cancel(old.Id);
    }

    private static bool SameCredentials(Account a, Account b) =>
        a.Login == b.Login && a.Password == b.Password && a.SteamID == b.SteamID && a.GuardSecrets == b.GuardSecrets;

    private bool IsCurrent(Guid id, Guid generation) => generations.TryGetValue(id, out var current) && current == generation;

    private void Cancel(Guid id)
    {
        // Keep the account busy until its login actually exits: overlapping client
        // logins could invalidate the token produced by a newer grant.
        if (jobs.TryGetValue(id, out var job)) job.Cancel();
    }

    public void Lock()
    {
        foreach (var id in jobs.Keys.ToArray()) Cancel(id);
        Messages = ValueDictionary<Guid, string>.Empty;
        CancelPin();
        SignerFingerprint = null;
        PinnedFingerprint = null;
        Message = null;
    }

    private static string SafeMessage(Exception error) => error switch
    {
        CargoHandoffError handoff => handoff.Message,
        CargoWebsiteLoginFailure website => website.Message,
        SteamClientLogin.Failure failure => failure.Message,
        OperationCanceledException => "Cargo grant cancelled.",
        _ => "Couldn’t grant Cargo access. Check the account and connection, then try again.",
    };

    /// <summary>Windows only: what the account's row says when the sign-in helper may not be started.</summary>
    private static string HelperBlockedMessage(PlatformException error) =>
        "Couldn’t start the Cargo sign-in: Vault could not protect its data folder. " + error.Message;

    private static string? SignerFingerprintOf(CargoPairing pairing)
    {
        // Swift: (try? CargoHandoff.signingPublicKey(pairing))?.fingerprint. A key of the wrong size or one
        // the curve refuses has no fingerprint.
        try { return CargoHandoff.SigningPublicKey(pairing).Fingerprint; }
        catch (Exception error) when (error is CargoHandoffError or CryptographicException or ArgumentException) { return null; }
    }

    /// <summary>
    /// Steam may reject reuse of the code consumed by the preceding client login.
    /// Wait locally for a new period; never submit the same code to both logins.
    /// Null delegates mean Steam's time and a real delay (Swift's default arguments).
    /// </summary>
    public static async Task<string?> FreshWebsiteGuardCodeAsync(string sharedSecret, string excluding,
        Func<long>? now = null, Func<long, CancellationToken, Task>? wait = null, CancellationToken cancellationToken = default)
    {
        now ??= SteamTime.Shared.Now;
        wait ??= static (seconds, token) => Task.Delay(TimeSpan.FromSeconds(seconds), token);
        for (var attempt = 0; attempt < 3; attempt++)
        {
            if (cancellationToken.IsCancellationRequested) return null;
            var time = now();
            if (time < 0 || SteamGuard.Code(sharedSecret, time) is not { } code) return null;
            if (code != excluding) return code;
            if (attempt >= 2) return null;
            try { await wait(SteamGuard.Period - (time % SteamGuard.Period) + 1, cancellationToken); }
            // Swift: catch { return nil }. The wait is injected; the real one ends early only when cancelled.
            catch (Exception) { return null; }
        }
        return null;
    }

    /// <summary>
    /// Swift's <c>liveLogin</c>: the Steam client sign-in in the confined helper, then the website sign-in.
    /// <paramref name="resources"/> is the app's Resources folder (Swift's <c>Bundle.main.resourceURL</c>).
    /// </summary>
    internal static Login LiveLogin(string resources)
    {
        ArgumentException.ThrowIfNullOrEmpty(resources);
        return (account, route, connection, cancellationToken) => LiveLoginAsync(resources, account, route, connection, cancellationToken);
    }

    private static async Task<CargoGrantTokens> LiveLoginAsync(string resources, Account account, ProxyEndpoint? route,
        SteamConnection connection, CancellationToken cancellationToken)
    {
        if (account.SteamID is not { } steamID || account.GuardSecrets?.SharedSecret is not { } secret
            || SteamGuard.Code(secret, SteamTime.Shared.Now()) is not { } code)
        {
            throw CargoHandoffError.InvalidAccount;
        }
        var signIn = new SteamClientLogin(Path.Combine(resources, "TF2Runtime", "node.exe"),
            Path.Combine(resources, "TF2Utility", "login.cjs"), steamID, route);
        // Disposing the token erases it: Swift's defer { client.zeroize() }.
        using var client = await signIn.SignInAsync(account.Login, account.Password, code, cancellationToken);
        SteamAuth.Tokens web;
        try
        {
            web = await new SteamAuth(connection).SignInAsync(account.Login, account.Password,
                token => FreshWebsiteGuardCodeAsync(secret, excluding: code, cancellationToken: token), cancellationToken);
        }
        // Swift's catch-all: no text from the website reaches the Cargo UI, whatever the failure was.
        catch (Exception error) { throw new CargoWebsiteLoginFailure(error); }
        // Swift then overwrites web.refreshToken and web.accessToken with "". A .NET string cannot be
        // erased; nothing keeps `web` after this method returns.
        if (web.SteamID != steamID) throw CargoHandoffError.InvalidToken;
        // Pinned, so the copies are erased where they were written. CargoGrantTokens owns both from here.
        var webBytes = GC.AllocateUninitializedArray<byte>(Encoding.UTF8.GetByteCount(web.RefreshToken), pinned: true);
        try
        {
            _ = Encoding.UTF8.GetBytes(web.RefreshToken, webBytes);
            return client.WithBytes(bytes =>
            {
                var clientBytes = GC.AllocateUninitializedArray<byte>(bytes.Length, pinned: true);
                bytes.CopyTo(clientBytes);
                return new CargoGrantTokens(clientBytes, webBytes);
            });
        }
        catch
        {
            CryptographicOperations.ZeroMemory(webBytes);
            throw;
        }
    }

    /// <summary>Windows addition, called by <see cref="VaultModel.Dispose"/> at quit: cancels every job, as <see cref="Lock"/> does.</summary>
    public void Dispose()
    {
        foreach (var id in jobs.Keys.ToArray()) Cancel(id);
    }
}

public sealed partial class VaultModel
{
    public bool SaveCargoPairing(CargoPairing pairing)
    {
        if (!Unlocked || Document is not { } doc || Key is not { } key) return false;
        doc = doc with { CargoPairing = pairing };
        // Swift's do/catch spans replaceDocument too, which cannot throw; only the save can fail.
        try { Store.Save(doc, key); }
        catch (Exception)
        {
            ErrorMessage = "Couldn’t save Cargo pairing.";
            return false;
        }
        ReplaceDocument(doc);
        return true;
    }

    public bool SaveCargoGrant(CargoGrant metadata, Guid accountID)
    {
        if (!Unlocked || !FlushAllHistory() || Document is not { } doc) return false;
        var index = doc.Accounts.FirstIndex(account => account.Id == accountID);
        if (index < 0) return false;
        var before = doc.Accounts[index];
        var after = before with { CargoGrant = metadata };
        doc = doc with { Accounts = doc.Accounts.SetItem(index, after) };
        return Persist(doc, [ChangeEntry(before, after)]);
    }
}

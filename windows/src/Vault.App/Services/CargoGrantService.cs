using Vault.Core;

namespace Vault.App;

// Port of Sources/VaultApp/CargoGrantService.swift. Only the members that other files use are declared.

/// <summary>Independent grant sessions; never assign these tokens to Account.WebSession.</summary>
public sealed class CargoGrantTokens : IDisposable
{
    /// <summary>Takes ownership of both arrays: they are erased by <see cref="Zeroize"/>.</summary>
    public CargoGrantTokens(byte[] client, byte[] web) => throw new NotImplementedException();

    public TResult WithBytes<TResult>(Func<byte[], byte[], TResult> body) => throw new NotImplementedException();

    public void Zeroize() => throw new NotImplementedException();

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

    private static string Describe(Exception error) => throw new NotImplementedException();
}

/// <summary>Grants Cargo access to accounts through sealed handoff files. Owned lazily by the model; views observe it.</summary>
public sealed class CargoGrantService : ModelObject, IDisposable
{
    /// <summary>Swift's <c>typealias Login = (Account, ProxyEndpoint?, SteamConnection) async throws -> CargoGrantTokens</c>.</summary>
    public delegate Task<CargoGrantTokens> Login(Account account, ProxyEndpoint? route, SteamConnection connection,
        CancellationToken cancellationToken);

    public CargoHandoff Handoff => throw new NotImplementedException();
    public CargoHandoff SelectedHandoff => throw new NotImplementedException();
    public bool AllowsTestDestination => throw new NotImplementedException();
    public CargoDestination SelectedDestination => throw new NotImplementedException();
    public CargoDestination? CandidateDestination => throw new NotImplementedException();
    public CargoDestination PinnedDestination => throw new NotImplementedException();
    public ValueSet<Guid> Busy => throw new NotImplementedException();
    public ValueDictionary<Guid, string> Messages => throw new NotImplementedException();
    public string? SignerFingerprint => throw new NotImplementedException();
    public string? PinnedFingerprint => throw new NotImplementedException();
    public CargoPublicKey? Candidate => throw new NotImplementedException();
    public string? Message => throw new NotImplementedException();
    public bool HasActiveJobs => throw new NotImplementedException();
    public bool IsUnlocked => throw new NotImplementedException();

    /// <summary>The production service: the real handoff folders and the live Steam logins.</summary>
    public CargoGrantService(VaultModel model) => throw new NotImplementedException();

    public CargoGrantService(VaultModel model, CargoHandoff handoff, Func<byte[]> readRecipient, Login login) =>
        throw new NotImplementedException();

    public CargoGrantService(VaultModel model, bool allowsTestDestination, Func<CargoDestination, CargoHandoff> handoffs,
        Func<CargoDestination, byte[]> readRecipient, Login login) => throw new NotImplementedException();

    public void SelectDestination(CargoDestination destination) => throw new NotImplementedException();

    public void Reconcile() => throw new NotImplementedException();

    public void CreateSigningKey() => throw new NotImplementedException();

    public void PreparePin() => throw new NotImplementedException();

    public void CancelPin() => throw new NotImplementedException();

    public void ConfirmPin() => throw new NotImplementedException();

    public void Grant(IEnumerable<Guid> ids) => throw new NotImplementedException();

    public void Grant(Guid id) => throw new NotImplementedException();

    public void Revoke(IEnumerable<Guid> ids) => throw new NotImplementedException();

    public void AccountChanged(Account old, Account? @new) => throw new NotImplementedException();

    public void Lock() => throw new NotImplementedException();

    /// <summary>
    /// Steam may reject reuse of the code consumed by the preceding client login.
    /// Wait locally for a new period; never submit the same code to both logins.
    /// Null delegates mean Steam's time and a real delay (Swift's default arguments).
    /// </summary>
    public static Task<string?> FreshWebsiteGuardCodeAsync(string sharedSecret, string excluding,
        Func<long>? now = null, Func<long, CancellationToken, Task>? wait = null, CancellationToken cancellationToken = default) =>
        throw new NotImplementedException();

    /// <summary>Windows addition, called by <see cref="VaultModel.Dispose"/> at quit: cancels every job, as <see cref="Lock"/> does.</summary>
    public void Dispose() => throw new NotImplementedException();
}

public sealed partial class VaultModel
{
    public bool SaveCargoPairing(CargoPairing pairing) => throw new NotImplementedException();

    public bool SaveCargoGrant(CargoGrant metadata, Guid accountID) => throw new NotImplementedException();
}

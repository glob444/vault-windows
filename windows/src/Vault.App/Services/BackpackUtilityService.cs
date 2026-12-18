using Vault.Core;

namespace Vault.App;

// Port of Sources/VaultApp/BackpackUtilityService.swift. Only the members that other files use are declared.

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
    public bool HasActiveConnections => throw new NotImplementedException();

    public BackpackUtilityService(VaultModel model) => throw new NotImplementedException();

    public BackpackRequirements Requirements(Account account) => throw new NotImplementedException();

    public void Inspect(Guid accountID) => throw new NotImplementedException();

    /// <summary>Uses the listed owned expanders one at a time in a single Steam session.</summary>
    public void UseExpanders(Guid accountID, ValueList<string> assetIDs, int expectedSlots) => throw new NotImplementedException();

    public void Cancel(Guid accountID, bool clear = false) => throw new NotImplementedException();

    public void Lock() => throw new NotImplementedException();

    /// <summary>A failed use says how far a batch got before it stopped.</summary>
    public static string UseMessage(string code, BackpackUtilityState state) => throw new NotImplementedException();

    public static string Message(string code) => throw new NotImplementedException();

    /// <summary>Windows addition, called by <see cref="VaultModel.Dispose"/> at quit: <see cref="Lock"/>, then disposes every helper process, also the retiring ones.</summary>
    public void Dispose() => throw new NotImplementedException();
}

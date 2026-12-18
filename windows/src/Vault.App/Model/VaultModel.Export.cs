using Vault.Core;

namespace Vault.App;

// Port of Sources/VaultApp/VaultModel.swift, "MARK: Export".
public sealed partial class VaultModel
{
    /// <summary>External, removable volumes such as a flash drive: the root folders of writable removable drives ("E:\").</summary>
    public ValueList<string> ExternalVolumes => throw new NotImplementedException();

    /// <summary>The drive's label, or its root ("E:\") when it has none.</summary>
    public string VolumeName(string url) => throw new NotImplementedException();

    /// <summary>
    /// Swift returns <c>Result&lt;URL, Error&gt;</c>: here the path written, or the exception that Swift
    /// would have put in <c>.failure</c>. Exactly one of the two is non-null.
    /// </summary>
    public (string? Url, Exception? Error) Export(ValueList<Account> accounts, string destination, ExportFormat format,
        bool includeAttachments) => throw new NotImplementedException();
}

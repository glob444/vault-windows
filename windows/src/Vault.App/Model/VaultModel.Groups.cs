using Vault.Core;

namespace Vault.App;

// Port of Sources/VaultApp/VaultModel.swift, "MARK: Groups".
public sealed partial class VaultModel
{
    public void UpdateGroups(ValueList<Group> groups) => throw new NotImplementedException();

    public void SetGroupLogo(Guid id, string? svg) => throw new NotImplementedException();
}

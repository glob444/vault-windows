using System.Windows.Automation.Peers;
using System.Windows.Controls;

namespace Vault.App.Views;

/// <summary>
/// SwiftUI's <c>ForEach</c> inside a stack: an ItemsControl that only repeats its rows. To a screen reader a
/// plain ItemsControl is a list whose items are named after their data objects (here the id of a group or of
/// an account), each wrapped around the real row. This one shows its rows as they are: the buttons with the
/// names the rows give themselves. As with a lazy stack, only the rows that exist are there.
/// </summary>
public class RowRepeater : ItemsControl
{
    protected override AutomationPeer OnCreateAutomationPeer() => new RepeaterPeer(this);

    private sealed class RepeaterPeer(RowRepeater owner) : FrameworkElementAutomationPeer(owner)
    {
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Group;

        protected override string GetClassNameCore() => nameof(RowRepeater);
    }
}

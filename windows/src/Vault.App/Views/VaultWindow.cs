using System.Windows;
using Vault.App.Design;

namespace Vault.App.Views;

/// <summary>
/// Every top-level window of the app (the Swift scenes): themed by the design kit, with the model in
/// scope for its whole content. Created by <see cref="AppWindows"/> only. Its content view calls
/// <c>model.WindowDidAppear</c> and <c>WindowDidDisappear</c> itself, as the Swift views do.
/// </summary>
public class VaultWindow : Window
{
    public VaultWindow(VaultModel model, IAppWindows windows)
    {
        Model = model ?? throw new ArgumentNullException(nameof(model));
        AppTheme.Attach(this);
        VaultScope.Set(this, model, windows);
    }

    public VaultModel Model { get; }

    protected override void OnClosed(EventArgs e)
    {
        base.OnClosed(e);
        // Swift: NSWindow.willCloseNotification saves pending history (VaultModel.observeHistoryLifecycle).
        _ = Model.FlushAllHistory();
    }
}

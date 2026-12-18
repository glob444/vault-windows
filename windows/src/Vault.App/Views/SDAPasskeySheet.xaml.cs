using System.Windows;
using Vault.Core;

namespace Vault.App.Views;

// Port of `struct SDAPasskeySheet: View` in Sources/VaultApp/Sheets.swift (lines 305-347).

/// <summary>Asks for the passkey of an encrypted SDA store, then imports it.</summary>
public partial class SDAPasskeySheet : VaultView
{
    private string passkey = "";
    private string? error;
    private bool working;

    public SDAPasskeySheet(SDAStore store)
    {
        Store = store;
        InitializeComponent();
    }

    public SDAStore Store { get; }

    // MARK: State

    public string Passkey
    {
        get => passkey;
        set => SetState(ref passkey, value ?? "");
    }

    public string? Error
    {
        get => error;
        private set => SetState(ref error, value);
    }

    public bool Working
    {
        get => working;
        private set => SetState(ref working, value);
    }

    // MARK: Computed

    public string Explanation =>
        $"Your SDA store is encrypted. Enter the passkey you use in SDA to unlock the {Store.Count} maFile{(Store.Count == 1 ? "" : "s")} in {Store.Directory}. The passkey is only used to decrypt them and is not stored.";

    public bool HasError => Error is not null;

    /// <summary><c>.disabled(passkey.isEmpty || working)</c>.</summary>
    public bool CanImport => Passkey.Length != 0 && !Working;

    // MARK: Actions

    private void Run()
    {
        if (Passkey.Length == 0 || Working) return;
        Working = true;
        Error = null;
        var store = Store;
        var key = Passkey;
        _ = StartTask(async ct =>
        {
            var ok = await Task.Run(() => store.Verify(key), CancellationToken.None);
            // Swift's detached task imports even after Cancel closed the sheet; here a closed sheet imports nothing.
            if (ct.IsCancellationRequested) return;
            Working = false;
            if (!ok)
            {
                Error = "Wrong passkey.";
                return;
            }
            Model.StatusMessage = Model.ImportSDAStore(store, key).Text;
            Dismiss();
        });
    }

    private void ImportClicked(object sender, RoutedEventArgs e) => Run();

    private void CancelClicked(object sender, RoutedEventArgs e) => Dismiss();
}

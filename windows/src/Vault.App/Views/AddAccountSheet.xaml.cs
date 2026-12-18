using System.Windows;
using Vault.Core;

namespace Vault.App.Views;

// Port of `struct AddAccountSheet: View` in Sources/VaultApp/Views.swift.

/// <summary>The sheet that adds an account by hand.</summary>
public partial class AddAccountSheet : VaultView
{
    private string name = "";
    private string login = "";
    private string password = "";
    private string sharedSecret = "";
    private string identitySecret = "";
    private Guid? groupID;
    private string? error;

    public AddAccountSheet()
    {
        InitializeComponent();
        // Picker("Group") { Text("No group").tag(nil); ForEach(model.groups) { Text(g.name).tag(g.id) } }.
        // Guid.Empty stands for the nil tag (a KeyedList needs a key).
        GroupChoices = SyncedList(() => Model.Groups.Select(g => new GroupChoice(g.Id, g.Name)).Prepend(new GroupChoice(Guid.Empty, "No group")),
            choice => choice.Id);
    }

    /// <summary>Swift's <c>@State private var name</c> (the display name).</summary>
    public string DisplayName
    {
        get => name;
        set => SetState(ref name, value);
    }

    public string Login
    {
        get => login;
        set => SetState(ref login, value);
    }

    public string Password
    {
        get => password;
        set => SetState(ref password, value);
    }

    public string SharedSecret
    {
        get => sharedSecret;
        set => SetState(ref sharedSecret, value);
    }

    public string IdentitySecret
    {
        get => identitySecret;
        set => SetState(ref identitySecret, value);
    }

    public Guid? GroupID
    {
        get => groupID;
        set => SetState(ref groupID, value);
    }

    public string? Error
    {
        get => error;
        set => SetState(ref error, value);
    }

    public KeyedList<Guid, GroupChoice> GroupChoices { get; }

    /// <summary>The picker's selection: the row of <see cref="GroupID"/>, or "No group".</summary>
    public KeyedRow<Guid, GroupChoice>? SelectedGroup
    {
        get => GroupChoices.Row(GroupID ?? Guid.Empty) ?? GroupChoices.Row(Guid.Empty);
        set
        {
            if (value is null) return;
            GroupID = value.Key == Guid.Empty ? null : value.Key;
        }
    }

    /// <summary>Swift: <c>if let conflict = model.loginConflict(login) { Text("An account with login …") }</c>.</summary>
    public string? ConflictMessage => Model.LoginConflict(Login) is { } conflict ? $"An account with login {Login} already exists ({conflict.DisplayName})" : null;

    /// <summary>Swift: <c>.disabled(login.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty || model.loginConflict(login) != nil)</c>.</summary>
    public bool CanAdd => Login.TrimmingWhitespaceAndNewlines().Length != 0 && Model.LoginConflict(Login) is null;

    private void CancelClicked(object sender, RoutedEventArgs e) => Dismiss();

    private void AddClicked(object sender, RoutedEventArgs e) => Add();

    private void Add()
    {
        GuardSecrets? guardSecrets = null;
        string s = ModelText.TrimmingWhitespaces(SharedSecret), i = ModelText.TrimmingWhitespaces(IdentitySecret);
        if (s.Length != 0 || i.Length != 0)
        {
            if (SwiftBase64.Decode(s) is null || SwiftBase64.Decode(i) is null)
            {
                Error = "Secrets must be base64, as they appear in a maFile.";
                return;
            }
            guardSecrets = new GuardSecrets { SharedSecret = s, IdentitySecret = i };
        }
        var account = new Account
        {
            DisplayName = DisplayName.Length == 0 ? Login : DisplayName,
            Login = Login,
            Password = Password,
            GuardSecrets = guardSecrets,
            GroupID = GroupID,
        };
        if (Model.Add(account)) Dismiss();
    }

    /// <summary>One choice of the Group picker.</summary>
    public sealed record GroupChoice(Guid Id, string Name);
}

using System.Globalization;
using System.Windows;
using System.Windows.Data;
using Vault.App.Design;
using Vault.Core;

namespace Vault.App.Views;

// Port of `struct ConfirmationsView: View` and `struct ConfirmationStatusPanel` in
// Sources/VaultApp/ConfirmationsView.swift. The status panel is drawn once in the XAML; its symbol, tint,
// title, message and actions follow the state below. ConfirmationRow is its own internal view.
//
// Windows differences:
// - Swift starts refresh and accept/deny as `Task { }` from the view. SwiftUI never cancels such a task, so
//   they run as VaultTask.Run, not StartTask: closing the window must not cut off an accept or deny that has
//   been sent (and a cancelled refresh would show the cancellation as an error, as Swift's catch would).
//   The ".task"-like work of this file, loading the details page, is cancelled with the view
//   (ConfirmationDetailView).
// - The "Accept all" / "Deny all" confirmation dialog is a kit alert sheet on this window. It closes, without
//   acting, when the view goes away (the window locks or closes), as the SwiftUI dialog goes with its view.

/// <summary>The list of pending confirmations of an account, or the details of one.</summary>
public partial class ConfirmationsView : VaultView
{
    public static readonly DependencyProperty AccountIDProperty = Parameter<ConfirmationsView, Guid>(nameof(AccountID), default(Guid));
    public static readonly DependencyProperty OnDoneProperty = Parameter<ConfirmationsView, Action>(nameof(OnDone));

    private bool busy;
    private Confirmation? selectedConfirmation;
    private string? shownDetailKey;

    public ConfirmationsView()
    {
        InitializeComponent();
        Rows = SyncedList(() => List, confirmation => confirmation.Id);
        OpenDetailsAction = confirmation => SelectedConfirmation = confirmation;
        ActAction = (confirmation, accept) =>
        {
            if (Account is { } account) Act([confirmation], account, accept);
        };
        // .onChange(of: account?.webSession != nil) { selectedConfirmation = nil; refresh() }
        OnChange(() => Account?.WebSession is not null, () =>
        {
            SelectedConfirmation = null;
            Refresh();
        });
        // .onChange(of: list): a selected confirmation that Steam no longer lists (same id and nonce) is closed.
        OnChange(() => List, (_, fresh) =>
        {
            if (SelectedConfirmation is { } selected && !fresh.Any(c => c.Id == selected.Id && c.Nonce == selected.Nonce))
                SelectedConfirmation = null;
        });
        // The details view exists only while it is shown, and is new for each confirmation.
        OnChange(() => DetailKey, (_, key) => ShowDetail(key), initial: true);
    }

    public Guid AccountID
    {
        get => (Guid)GetValue(AccountIDProperty);
        set => SetValue(AccountIDProperty, value);
    }

    public Action? OnDone
    {
        get => (Action?)GetValue(OnDoneProperty);
        set => SetValue(OnDoneProperty, value);
    }

    // MARK: Test seams (not in Swift)
    // The model's Steam network cannot be replaced in a test, so the view tests give these fakes; null means the model.

    /// <summary><c>model.refreshConfirmations(for:)</c>.</summary>
    internal Func<Account, CancellationToken, Task>? RefreshConfirmations { get; set; }

    /// <summary><c>model.respond(_:for:accept:)</c>.</summary>
    internal Func<ValueList<Confirmation>, Account, bool, CancellationToken, Task>? RespondToConfirmations { get; set; }

    /// <summary><c>model.signIn(_:)</c>.</summary>
    internal Action<Account>? SignInAccount { get; set; }

    /// <summary><c>model.confirmationDetails(_:accountID:)</c>, handed to the details view.</summary>
    internal Func<Confirmation, Guid, CancellationToken, Task<ConfirmationDetails>>? LoadDetails { get; set; }

    // MARK: State

    public bool Busy
    {
        get => busy;
        private set => SetState(ref busy, value);
    }

    public Confirmation? SelectedConfirmation
    {
        get => selectedConfirmation;
        private set => SetState(ref selectedConfirmation, value);
    }

    public KeyedList<string, Confirmation> Rows { get; }

    /// <summary>ConfirmationRow's <c>openDetails</c>, made once.</summary>
    public Action<Confirmation> OpenDetailsAction { get; }

    /// <summary>ConfirmationRow's <c>action</c>, made once.</summary>
    public Action<Confirmation, bool> ActAction { get; }

    // MARK: Computed

    public Account? Account => Model.Accounts.FirstOrDefault(account => account.Id == AccountID);

    public ValueList<Confirmation> List => Model.Confirmations.Get(AccountID) ?? ValueList<Confirmation>.Empty;

    public bool Loading => Model.LoadingConfirmations.Contains(AccountID);

    public bool HasAccount => Account is not null;

    public string AccountName => Account?.DisplayName ?? "Account unavailable";

    public int PendingCount => List.Count;

    public string PendingText => string.Create(UserCulture.Current, $"{List.Count} pending");

    public bool ShowsPendingBadge => !List.IsEmpty && Account?.WebSession is not null;

    /// <summary><c>.disabled(account?.webSession == nil || loading || busy)</c> on Refresh.</summary>
    public bool CanRefresh => Account?.WebSession is not null && !Loading && !Busy;

    public double FrameWidth => SelectedConfirmation is null ? 500 : 680;

    public double FrameHeight => SelectedConfirmation is null ? 460 : 640;

    public bool ShowsLogin => Account is { } account && account.Login != account.DisplayName;

    /// <summary>What the middle of the window shows, in the order of Swift's <c>content(for:)</c>.</summary>
    internal ConfirmationsState State
    {
        get
        {
            if (Account is not { } account) return ConfirmationsState.Unavailable;
            if (Model.SigningIn.Contains(AccountID)) return ConfirmationsState.SigningIn;
            if (account.WebSession is null) return ConfirmationsState.SignedOut;
            if (Loading && List.IsEmpty) return ConfirmationsState.Checking;
            if (Model.ConfirmationErrors.Get(AccountID) is not null) return ConfirmationsState.Failed;
            if (SelectedConfirmation is not null) return ConfirmationsState.Detail;
            if (List.IsEmpty) return ConfirmationsState.Empty;
            return ConfirmationsState.List;
        }
    }

    public bool ShowsStatusPanel => State is not (ConfirmationsState.Detail or ConfirmationsState.List);

    public bool ShowsDetail => State == ConfirmationsState.Detail;

    public bool ShowsList => State == ConfirmationsState.List;

    /// <summary><c>model.confirmations[accountID] != nil</c>: Steam has been asked at least once.</summary>
    public bool Checked => Model.Confirmations.Get(AccountID) is not null;

    private bool NeedsSetup => Account is { } account && (account.Password.Length == 0 || !account.HasGuard);

    public string PanelSymbol => State switch
    {
        ConfirmationsState.Unavailable => "person.crop.circle.badge.questionmark",
        ConfirmationsState.SigningIn => "person.crop.circle",
        ConfirmationsState.SignedOut => "lock.open",
        ConfirmationsState.Checking => "arrow.clockwise",
        ConfirmationsState.Failed => "exclamationmark.triangle",
        _ => Checked ? "checkmark.shield" : "clock",
    };

    /// <summary>The panel's tint: "secondary", "accent", "orange" or "green" (the XAML picks the brush).</summary>
    public string PanelTint => State switch
    {
        ConfirmationsState.Unavailable => "secondary",
        ConfirmationsState.SigningIn or ConfirmationsState.Checking => "accent",
        ConfirmationsState.SignedOut or ConfirmationsState.Failed => "orange",
        _ => Checked ? "green" : "secondary",
    };

    public string PanelTitle => State switch
    {
        ConfirmationsState.Unavailable => "Account unavailable",
        ConfirmationsState.SigningIn => "Signing in…",
        ConfirmationsState.SignedOut => "Sign in to Steam",
        ConfirmationsState.Checking => "Checking Steam…",
        ConfirmationsState.Failed => "Couldn’t load confirmations",
        _ => Checked ? "You’re all caught up" : "Ready to check",
    };

    public string PanelMessage => State switch
    {
        ConfirmationsState.Unavailable => "This account is no longer in Vault.",
        ConfirmationsState.SigningIn => "Connecting this account to Steam.",
        ConfirmationsState.SignedOut => Account is { } account ? SignedOutMessage(account) : "",
        ConfirmationsState.Checking => "Looking for pending trades and market listings.",
        ConfirmationsState.Failed => Model.ConfirmationErrors.Get(AccountID) ?? "",
        _ => Checked ? "No trades or market listings are waiting for your confirmation." : "Refresh to check this account’s pending confirmations.",
    };

    public bool PanelLoading => State is ConfirmationsState.SigningIn or ConfirmationsState.Checking;

    public string? SignInError => State == ConfirmationsState.SignedOut ? Model.ConfirmationErrors.Get(AccountID) : null;

    public bool ShowsSignInError => SignInError is not null;

    public bool ShowsSignInButton => State == ConfirmationsState.SignedOut;

    public string SignInTitle => NeedsSetup ? "Open account in Vault" : "Sign in to Steam";

    public bool ShowsTryAgain => State == ConfirmationsState.Failed;

    public bool ShowsCheckButton => State == ConfirmationsState.Empty && !Checked;

    /// <summary><c>.disabled(busy || loading)</c> on the list.</summary>
    public bool ListEnabled => !(Busy || Loading);

    public bool ShowsListSpinner => Loading || Busy;

    public bool ShowsAllButtons => List.Count > 1;

    /// <summary>Swift's <c>.id(selectedConfirmation.id + ":" + selectedConfirmation.nonce)</c> while the details show; null otherwise.</summary>
    private string? DetailKey => ShowsDetail && SelectedConfirmation is { } selected ? selected.Id + ":" + selected.Nonce : null;

    // MARK: Lifetime

    protected override void OnAppear() => Refresh();

    // MARK: Actions

    private static string SignedOutMessage(Account account)
    {
        if (account.Password.Length == 0 && !account.HasGuard)
            return "Add this account’s password and Steam Guard details in Vault to get started.";
        if (account.Password.Length == 0)
            return "Add this account’s password in Vault, then sign in to see its confirmations.";
        if (!account.HasGuard)
            return "Add this account’s Steam Guard details in Vault to get started.";
        return "This account isn’t signed in. Connect to Steam to review its trades and market listings.";
    }

    private void OpenAccount(Account account)
    {
        Model.SelectedID = account.Id;
        if (!Model.ShowDetails) Model.ToggleDetails();
        Windows.OpenWindow(WindowID.Main);
        Windows.Activate();
    }

    private void Refresh()
    {
        if (Account is not { } account) return;
        var refresh = RefreshConfirmations ?? Model.RefreshConfirmationsAsync;
        _ = VaultTask.Run(cancellation => refresh(account, cancellation));
    }

    /// <summary>Acts on exactly <paramref name="confs"/>: the confirmations the user saw when they chose the action.</summary>
    private void Act(ValueList<Confirmation> confs, Account account, bool accept)
    {
        Busy = true;
        var respond = RespondToConfirmations ?? Model.RespondAsync;
        _ = VaultTask.Run(async cancellation =>
        {
            try { await respond(confs, account, accept, cancellation); }
            finally { Busy = false; }
        });
    }

    private void ConfirmAll(bool accept, Account account, ValueList<Confirmation> confs)
    {
        // The dialog acts on the list as it was when the button was pressed, not on a list that arrived meanwhile.
        var title = string.Create(UserCulture.Current, $"{(accept ? "Accept" : "Deny")} all {confs.Count} for {account.DisplayName}?");
        var action = accept
            ? new AlertButton("Accept all", AlertRole.Normal, () => Act(confs, account, accept))
            : AlertButton.Destructive("Deny all", () => Act(confs, account, accept));
        var owner = OwnerWindow;
        _ = StartTask(async dismiss => _ = await Alerts.Show(owner, title, "Steam applies these immediately.", [action, AlertButton.Cancel()], dismiss));
    }

    private void ShowDetail(string? key)
    {
        if (key == shownDetailKey) return;
        shownDetailKey = key;
        if (key is null || SelectedConfirmation is not { } selected)
        {
            DetailHost.Content = null;
            return;
        }
        var detail = new ConfirmationDetailView
        {
            AccountID = AccountID,
            Confirmation = selected,
            Back = () => SelectedConfirmation = null,
            Respond = accept =>
            {
                if (Account is { } account) Act([selected], account, accept);
            },
            LoadDetails = LoadDetails,
        };
        _ = detail.SetBinding(ConfirmationDetailView.BusyProperty, new Binding(nameof(Busy)) { Source = this, Mode = BindingMode.OneWay });
        DetailHost.Content = detail;
    }

    private void RefreshClicked(object sender, RoutedEventArgs e) => Refresh();

    private void SignInClicked(object sender, RoutedEventArgs e)
    {
        if (Account is not { } account) return;
        if (NeedsSetup) OpenAccount(account);
        else (SignInAccount ?? Model.SignIn)(account);
    }

    private void DenyAllClicked(object sender, RoutedEventArgs e)
    {
        if (Account is { } account) ConfirmAll(false, account, List);
    }

    private void AcceptAllClicked(object sender, RoutedEventArgs e)
    {
        if (Account is { } account) ConfirmAll(true, account, List);
    }

    private void DoneClicked(object sender, RoutedEventArgs e)
    {
        if (OnDone is { } onDone) onDone();
        else Dismiss();
    }

    /// <summary>
    /// Whether a failure of a Steam call is one Swift's <c>catch { error.localizedDescription }</c> shows. Swift
    /// can catch only thrown errors; what a programming mistake raises in .NET (a Swift trap) is not shown as
    /// a message but reaches the user as an unexpected failure.
    /// </summary>
    internal static bool IsReportedFailure(Exception error) => error is not (OperationCanceledException or NotImplementedException
        or NullReferenceException or InvalidCastException or IndexOutOfRangeException or ArgumentException or OverflowException
        or OutOfMemoryException);
}

/// <summary>What <see cref="ConfirmationsView"/> shows below its header.</summary>
internal enum ConfirmationsState
{
    Unavailable,
    SigningIn,
    SignedOut,
    Checking,
    Failed,
    Detail,
    Empty,
    List,
}

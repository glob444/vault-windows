using System.Windows;
using Vault.App.Platform;
using Vault.Core;

namespace Vault.App.Views;

// Port of `struct ConfirmationDetailView: View` and `struct SteamConfirmationPage` in
// Sources/VaultApp/ConfirmationDetailView.swift.
//
// SteamConfirmationPage (a WKWebView) is the platform's WebContentView, which enforces every restriction the
// Swift page sets up (non-persistent store, no scripts, no windows, every address with a scheme blocked,
// only the initial in-memory document allowed, the document dropped when the view goes away) and adds a
// second barrier: its engine cannot connect anywhere. Authentication stays in the routed transport: the
// view only ever receives Steam's response text (ConfirmationDetails.ReadOnlyHTML), never cookies, tokens
// or signed URLs. The page is a window of its own, so nothing is drawn over it: the layout keeps the
// header and the action bar beside it, as the Swift layout does.

/// <summary>One confirmation with Steam's details page. <c>Respond</c> is Swift's <c>action: (Bool) -> Void</c> (true accepts).</summary>
public partial class ConfirmationDetailView : VaultView
{
    public static readonly DependencyProperty AccountIDProperty = Parameter<ConfirmationDetailView, Guid>(nameof(AccountID), default(Guid));
    public static readonly DependencyProperty ConfirmationProperty = Parameter<ConfirmationDetailView, Confirmation>(nameof(Confirmation));
    public static readonly DependencyProperty BusyProperty = Parameter<ConfirmationDetailView, bool>(nameof(Busy), false);
    public static readonly DependencyProperty BackProperty = Parameter<ConfirmationDetailView, Action>(nameof(Back));
    public static readonly DependencyProperty RespondProperty = Parameter<ConfirmationDetailView, Action<bool>>(nameof(Respond));

    private ConfirmationDetails? details;
    private string? detailsHtml;
    private string? error;
    private int retry;
    private bool pageReady;
    private VaultTask? load;

    public ConfirmationDetailView()
    {
        InitializeComponent();
        // .task(id: retry): starts when the view appears and again, after cancelling the last one, when Try
        // again is pressed; cancelled when the view goes away.
        OnChange(() => Retry, Load);
    }

    public Guid AccountID
    {
        get => (Guid)GetValue(AccountIDProperty);
        set => SetValue(AccountIDProperty, value);
    }

    public Confirmation? Confirmation
    {
        get => (Confirmation?)GetValue(ConfirmationProperty);
        set => SetValue(ConfirmationProperty, value);
    }

    public bool Busy
    {
        get => (bool)GetValue(BusyProperty);
        set => SetValue(BusyProperty, value);
    }

    public Action? Back
    {
        get => (Action?)GetValue(BackProperty);
        set => SetValue(BackProperty, value);
    }

    public Action<bool>? Respond
    {
        get => (Action<bool>?)GetValue(RespondProperty);
        set => SetValue(RespondProperty, value);
    }

    /// <summary>
    /// Test seam (not in Swift): how the details are fetched; null is <see cref="VaultModel.ConfirmationDetailsAsync"/>.
    /// The model's Steam network cannot be replaced in a test, so the view tests pass a fake here.
    /// </summary>
    internal Func<Confirmation, Guid, CancellationToken, Task<ConfirmationDetails>>? LoadDetails { get; set; }

    public ConfirmationDetails? Details
    {
        get => details;
        private set
        {
            if (SetState(ref details, value)) DetailsHtml = value?.ReadOnlyHTML;
        }
    }

    /// <summary>The document the page shows (computed once per result, so a refresh never hands the page a new string).</summary>
    public string? DetailsHtml
    {
        get => detailsHtml;
        private set => SetState(ref detailsHtml, value);
    }

    public string? Error
    {
        get => error;
        private set => SetState(ref error, value);
    }

    public int Retry
    {
        get => retry;
        private set => SetState(ref retry, value);
    }

    public bool PageIsReady
    {
        get => pageReady;
        private set => SetState(ref pageReady, value);
    }

    public bool HasDetails => Details is not null;

    public bool ShowsError => Details is null && Error is not null;

    public bool IsLoading => Details is null && Error is null;

    /// <summary><c>.disabled(busy || !pageReady)</c> on the action bar.</summary>
    public bool ActionsEnabled => !Busy && PageIsReady;

    protected override void OnAppear() => Load();

    private void Load()
    {
        load?.Cancel();
        Details = null;
        Error = null;
        PageIsReady = false;
        if (Confirmation is not { } confirmation) return;
        var accountID = AccountID;
        var fetch = LoadDetails ?? Model.ConfirmationDetailsAsync;
        load = StartTask(async cancellation =>
        {
            try
            {
                var loaded = await fetch(confirmation, accountID, cancellation);
                if (!cancellation.IsCancellationRequested) Details = loaded;
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception failure) when (ConfirmationsView.IsReportedFailure(failure))
            {
                // Swift: catch { self.error = error.localizedDescription }
                if (!cancellation.IsCancellationRequested) Error = failure.Message;
            }
        });
    }

    private void BackClicked(object sender, RoutedEventArgs e) => Back?.Invoke();

    private void TryAgainClicked(object sender, RoutedEventArgs e) => Retry += 1;

    private void PageReady(object? sender, EventArgs e) => PageIsReady = true;

    private void PageFailed(object? sender, EventArgs e)
    {
        // Swift: details = nil; error = "The details viewer could not load. Try again." The platform view
        // gives the same sentence, or one that names the missing WebView2 runtime.
        var message = (sender as WebContentView)?.FailureMessage ?? WebContentView.FailedMessage;
        Details = null;
        Error = message;
    }
}

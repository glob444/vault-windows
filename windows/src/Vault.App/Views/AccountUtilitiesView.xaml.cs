using System.Globalization;
using System.Windows;
using Vault.App.Design;
using Vault.Core;

namespace Vault.App.Views;

// Port of `struct AccountUtilitiesView: View` and `struct ExpanderReview` in Sources/VaultApp/UtilitiesView.swift
// (used only by AccountDetailsView).
//
// While the backpack helper works (state.busy) the card shows the spinner, the helper's phase and, for a
// check, Cancel; the amount picker, the "maximum reached" and "no expanders" lines and the Check button are
// gone, and the service has cleared the last result message, so nothing looks finished until Steam answered.

/// <summary>The Utilities tab: Steam details, the account browser, the TF2 backpack expander and file links.</summary>
internal sealed partial class AccountUtilitiesView : VaultView
{
    public static readonly DependencyProperty AccountProperty = Parameter<AccountUtilitiesView, Account>(nameof(Account));

    private static readonly BackpackUtilityState NoState = new();

    private ExpanderReview? review;
    private string expanderAmount = "1";
    private bool useAllExpanders;
    private int amountModesUsable = -1;
    private IReadOnlyList<string> amountModes = [];

    public AccountUtilitiesView()
    {
        InitializeComponent();
        SubmitAmountCommand = new RelayCommand(() =>
        {
            if (Snapshot is { } snapshot) ExpanderAmount = ExpanderCount(snapshot).ToString(CultureInfo.InvariantCulture);
        });
        OnChange(() => Account?.Id, () =>
        {
            ExpanderAmount = "1";
            UseAllExpanders = false;
        });
        SheetWhen(() => Review, () => Review = null, item =>
        {
            var accountID = item.AccountID;
            return new ExpanderReviewView
            {
                Account = Account,
                Review = item,
                Use = () =>
                {
                    Review = null;
                    (UseExpandersAction ?? Model.BackpackUtility.UseExpanders)(accountID, item.AssetIDs, item.Slots);
                },
            };
        });
    }

    public Account? Account
    {
        get => (Account?)GetValue(AccountProperty);
        set => SetValue(AccountProperty, value);
    }

    // MARK: Test seams (not in Swift): the backpack service starts a helper that talks to Steam, so view tests pass fakes; null is the service.

    internal Func<Account, BackpackRequirements>? RequirementsFor { get; set; }

    internal Action<Guid>? InspectAction { get; set; }

    internal Action<Guid, ValueList<string>, int>? UseExpandersAction { get; set; }

    internal Action<Guid>? CancelAction { get; set; }

    // MARK: State

    /// <summary>Swift's <c>@State review</c>: the expanders the review sheet shows.</summary>
    public ExpanderReview? Review
    {
        get => review;
        private set => SetState(ref review, value);
    }

    /// <summary>Text, not a number binding, so a typed amount counts before Enter is pressed. Only up to two ASCII digits stay.</summary>
    public string ExpanderAmount
    {
        get => expanderAmount;
        set
        {
            var text = value ?? "";
            var digits = new string([.. text.Where(char.IsAsciiDigit).Take(2)]);
            _ = SetState(ref expanderAmount, digits);
            // The box still shows what was typed when the filter dropped something: read the value back.
            if (digits != text) Invalidate();
        }
    }

    public bool UseAllExpanders
    {
        get => useAllExpanders;
        set => SetState(ref useAllExpanders, value);
    }

    public RelayCommand SubmitAmountCommand { get; }

    // MARK: Computed

    public Guid AccountID => Account?.Id ?? Guid.Empty;

    public BackpackUtilityState State => Account is { } account ? Model.Backpacks.Get(account.Id) ?? NoState : NoState;

    public BackpackRequirements? Requirements => Account is { } account ? (RequirementsFor ?? Model.BackpackUtility.Requirements)(account) : null;

    public bool Ready => Requirements?.Ready == true && Model.Unlocked;

    public BackpackSnapshot? Snapshot => State.Snapshot;

    public bool HasSnapshot => Snapshot is not null;

    public bool Busy => State.Busy;

    public bool UsingItem => State.UsingItem;

    public string Phase => State.Phase;

    public string? Message => State.Message;

    public bool Succeeded => State.Succeeded;

    public bool HasLogin => Account?.Login.Length > 0;

    public bool HasPassword => Account?.Password.Length > 0;

    /// <summary><c>account.guardSecrets?.sharedSecretData != nil</c>.</summary>
    public bool HasSharedSecret => Account?.HasGuard == true;

    public bool HasSteamID => !string.IsNullOrEmpty(Account?.SteamID);

    public string CapacityText => Number(Snapshot?.Slots ?? 0);

    public string FreeSlotsText => Number(Snapshot?.FreeSlots ?? 0);

    public string ExpandersText => Number(Snapshot?.Expanders.Count ?? 0);

    public double Occupied => Snapshot?.Occupied ?? 0;

    public double Slots => Snapshot?.Slots ?? 0;

    public string UsageText => Snapshot is { } snapshot ? $"{Number(snapshot.Occupied)} items · {(snapshot.Premium ? "Premium" : "Free")} account" : "";

    /// <summary><c>Text(checkedAt, style: .time)</c>: the short time of day.</summary>
    public string? CheckedAtText => State.CheckedAt?.ToLocalTime().ToString("t", UserCulture.Current);

    public bool ShowsIdleSnapshotPart => HasSnapshot && !Busy;

    public bool ShowsMaximum => Snapshot?.Slots >= 4000;

    public bool ShowsNoExpanders => !ShowsMaximum && Snapshot?.Expanders.IsEmpty == true;

    public bool ShowsPicker => Snapshot is { } snapshot && snapshot.Slots < 4000 && !snapshot.Expanders.IsEmpty;

    public int Usable => Snapshot?.UsableExpanders ?? 0;

    public int Count => Snapshot is { } snapshot ? ExpanderCount(snapshot) : 0;

    public string AddedSlotsText => Snapshot is { } snapshot ? $"+{Number(snapshot.SlotsAfterUsing(Count) - snapshot.Slots)} slots" : "";

    public string UsesText => Count == 1 ? "Uses one owned expander" : $"Uses {Number(Count)} owned expanders";

    public bool ShowsAmountRow => Usable > 1;

    /// <summary>The segmented picker's two titles, made again only when the number of usable expanders changes.</summary>
    public IReadOnlyList<string> AmountModes
    {
        get
        {
            if (amountModesUsable != Usable)
            {
                amountModesUsable = Usable;
                amountModes = ["Specific amount", $"All {Number(Usable)}"];
            }
            return amountModes;
        }
    }

    public int AmountModeIndex
    {
        get => UseAllExpanders ? 1 : 0;
        set => UseAllExpanders = value == 1;
    }

    /// <summary>The stepper: <c>Binding(get: { expanderCount(snapshot) }, set: { expanderAmount = String(min(max(1, $0), max(1, usable))) })</c>.</summary>
    public double StepperValue
    {
        get => Count;
        set => ExpanderAmount = Math.Min(Math.Max(1, (int)value), Math.Max(1, Usable)).ToString(CultureInfo.InvariantCulture);
    }

    public string OfUsableText => $"of {Number(Usable)}";

    public string? LimitText => Snapshot is { } snapshot && snapshot.Expanders.Count > snapshot.UsableExpanders
        ? $"{Number(snapshot.Expanders.Count - snapshot.UsableExpanders)} more would pass the 4,000-slot limit, so Vault leaves them unused."
        : null;

    public bool ShowsNotChecked => !HasSnapshot && !Busy && Ready && Message is null;

    public bool ShowsMessage => Ready && Message is not null;

    public string MessageSymbol => Succeeded ? "checkmark.circle.fill" : "info.circle";

    public bool ProxyProtected => Account is { } account && Model.ProxyProtected(account.Id);

    public string IssueSummary => Requirements?.IssueSummary ?? "";

    public string AvailableSummary => Requirements?.AvailableSummary ?? "";

    public string InspectTitle => Snapshot is null ? "Check backpack" : "Refresh";

    /// <summary>The amount to use, never more than the expanders that still add capacity.</summary>
    private int ExpanderCount(BackpackSnapshot snapshot)
    {
        var usable = snapshot.UsableExpanders;
        return UseAllExpanders ? usable : Math.Min(Math.Max(1, SwiftNumber.ParseInt(ExpanderAmount) ?? 1), usable);
    }

    /// <summary>Swift's <c>"\(n)"</c>: digits without grouping.</summary>
    private static string Number(int value) => value.ToString(CultureInfo.InvariantCulture);

    // MARK: Actions

    private void ReviewClicked(object sender, RoutedEventArgs e)
    {
        if (Account is not { } account || Snapshot is not { } snapshot) return;
        var count = ExpanderCount(snapshot);
        if (count <= 0) return;
        Review = new ExpanderReview(account.Id, snapshot.Expanders.Take(count).ToValueList(), snapshot.Slots);
    }

    private void InspectClicked(object sender, RoutedEventArgs e)
    {
        if (Account is { } account) (InspectAction ?? Model.BackpackUtility.Inspect)(account.Id);
    }

    private void CancelClicked(object sender, RoutedEventArgs e)
    {
        if (Account is { } account) (CancelAction ?? (id => Model.BackpackUtility.Cancel(id)))(account.Id);
    }

    private void CopyLoginClicked(object sender, RoutedEventArgs e)
    {
        if (Account is { } account) Model.CopyText(account.Login);
    }

    private void CopyPasswordClicked(object sender, RoutedEventArgs e)
    {
        if (Account is { } account) Model.CopyText(account.Password);
    }

    private void CopyGuardCodeClicked(object sender, RoutedEventArgs e)
    {
        if (Account is { } account) Model.Copy(account);
    }

    private void AccountFilesClicked(object sender, RoutedEventArgs e)
    {
        if (Account is { } account) Model.OpenFolder(account);
    }

    private void CopySteamIDClicked(object sender, RoutedEventArgs e)
    {
        if (Account is { } account) Model.CopyText(account.SteamID ?? "");
    }
}

/// <summary>Swift's <c>struct ExpanderReview: Identifiable</c>: the expanders chosen for one use (a new identity each time).</summary>
internal sealed class ExpanderReview(Guid accountID, ValueList<string> assetIDs, int slots)
{
    public Guid Id { get; } = Guid.NewGuid();

    /// <summary>Not in Swift: the account the expanders belong to, so the sheet uses them for that account only.</summary>
    public Guid AccountID { get; } = accountID;

    public ValueList<string> AssetIDs { get; } = assetIDs;

    public int Slots { get; } = slots;

    public int Count => AssetIDs.Count;
}

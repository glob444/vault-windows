using System.Windows;
using Vault.Core;

namespace Vault.App.Views;

// Port of `struct SteamDetailsCard: View` in Sources/VaultApp/SteamDetailsCard.swift.

/// <summary>The card with Steam details captured from the account browser, and its links.</summary>
public partial class SteamDetailsCard : VaultView
{
    public static readonly DependencyProperty AccountIDProperty = Parameter<SteamDetailsCard, Guid>(nameof(AccountID), default(Guid));

    private HashSet<Guid> revealedFields = [];
    private int expanderQuantity = 1;

    public SteamDetailsCard()
    {
        InitializeComponent();
        SavedFields = SyncedList(() => Account is { } account ? SavedFieldsOf(account).Select(field => new SavedField(field, revealedFields.Contains(field.Id))) : [],
            item => item.Field.Id);
        // The page buttons keep the same Action objects (a new delegate at every refresh would reset the buttons).
        (OpenApiKey, CopyApiKey) = PageActions(BrowserAction.ApiKey);
        (OpenRedeemWalletCode, CopyRedeemWalletCode) = PageActions(BrowserAction.RedeemWalletCode);
        (OpenBackpackApi, CopyBackpackApi) = PageActions(BrowserAction.BackpackAPI);
        (OpenTradePrivacy, CopyTradePrivacy) = PageActions(BrowserAction.TradePrivacy);
        (OpenProfile, CopyProfile) = PageActions(BrowserAction.Profile);
        (OpenActivateGameKey, CopyActivateGameKey) = PageActions(BrowserAction.ActivateGameKey);
        // expanderButton: the quantity is read when the button is used, so one pair of actions serves every quantity.
        OpenExpanders = () =>
        {
            var id = AccountID;
            var url = ExpanderUrl;
            _ = VaultTask.Run(cancellation => Model.Browser.OpenAsync(id, BrowserAction.BackpackExpanders, url, cancellation));
        };
        CopyExpanders = () => Model.CopyText(ExpanderUrl.OriginalString);
        // .onChange(of: accountID) { revealedFields.removeAll(); expanderQuantity = 1 }
        OnChange(() => AccountID, () =>
        {
            ClearRevealed();
            ExpanderQuantity = 1;
        });
        // .onChange(of: model.unlocked) { if !unlocked { revealedFields.removeAll() } }
        OnChange(() => Model.Unlocked, (_, unlocked) =>
        {
            if (!unlocked) ClearRevealed();
        });
    }

    public Guid AccountID
    {
        get => (Guid)GetValue(AccountIDProperty);
        set => SetValue(AccountIDProperty, value);
    }

    public Account? Account => Model.Accounts.FirstOrDefault(account => account.Id == AccountID);

    public bool HasAccount => Account is not null;

    private SteamDetailsOptions Options => Account?.SteamDetailsOptions ?? new SteamDetailsOptions();

    /// <summary>The page buttons: <c>.disabled(account.archived)</c>.</summary>
    public bool IsActive => Account?.Archived == false;

    /// <summary>Swift: <c>account.steamID.map(BrowserPagePolicy.validSteamID) == true &amp;&amp; BrowserPagePolicy.validAccountName(account.login)</c>.</summary>
    public bool Matchable => Account is { } account && account.SteamID is { } steamID && BrowserPagePolicy.ValidSteamID(steamID) &&
        BrowserPagePolicy.ValidAccountName(account.Login);

    // MARK: Page buttons

    public Uri ApiKeyUrl { get; } = BrowserAction.ApiKey.Url();

    public Uri RedeemWalletCodeUrl { get; } = BrowserAction.RedeemWalletCode.Url();

    public Uri BackpackApiUrl { get; } = BrowserAction.BackpackAPI.Url();

    public Uri TradePrivacyUrl { get; } = BrowserAction.TradePrivacy.Url();

    public Uri ProfileUrl { get; } = BrowserAction.Profile.Url();

    public Uri ActivateGameKeyUrl { get; } = BrowserAction.ActivateGameKey.Url();

    public Action OpenApiKey { get; }

    public Action CopyApiKey { get; }

    public Action OpenRedeemWalletCode { get; }

    public Action CopyRedeemWalletCode { get; }

    public Action OpenBackpackApi { get; }

    public Action CopyBackpackApi { get; }

    public Action OpenTradePrivacy { get; }

    public Action CopyTradePrivacy { get; }

    public Action OpenProfile { get; }

    public Action CopyProfile { get; }

    public Action OpenActivateGameKey { get; }

    public Action CopyActivateGameKey { get; }

    public Action OpenExpanders { get; }

    public Action CopyExpanders { get; }

    // MARK: Expanders

    /// <summary>Swift's <c>@State private var expanderQuantity = 1</c>.</summary>
    public int ExpanderQuantity
    {
        get => expanderQuantity;
        set
        {
            if (SetState(ref expanderQuantity, value)) expanderUrl = null;
        }
    }

    /// <summary>The stepper's value (a RangeBase holds a double), within <c>BrowserAction.expanderQuantities</c>.</summary>
    public double ExpanderQuantityValue
    {
        get => ExpanderQuantity;
        set => ExpanderQuantity = (int)Math.Clamp(Math.Round(value), BrowserActionExtensions.ExpanderQuantities[0], BrowserActionExtensions.ExpanderQuantities[^1]);
    }

    public string ExpanderQuantityText => "× " + ExpanderQuantity.ToString(UserCulture.Current);

    public string ExpanderTitle => ExpanderQuantity == 1 ? "Buy 1 backpack expander" : $"Buy {ExpanderQuantity.ToString(UserCulture.Current)} backpack expanders";

    private Uri? expanderUrl;

    /// <summary>Steam's buy page for <see cref="ExpanderQuantity"/> expanders (one Uri per quantity, not one per read).</summary>
    public Uri ExpanderUrl => expanderUrl ??= BrowserActionExtensions.BackpackExpandersURL(quantity: ExpanderQuantity);

    // MARK: Options and notices

    /// <summary>Toggle("Update existing values", isOn: setting(\.updateExisting)).</summary>
    public bool UpdateExisting
    {
        get => Options.UpdateExisting;
        set
        {
            if (Account is null) return;
            Model.SetSteamDetailsOptions(Options with { UpdateExisting = value }, AccountID);
        }
    }

    public string UpdateExistingHelp => Options.UpdateExisting
        ? "Updates saved details when the page shows a new value."
        : "Fills missing details and keeps values you already saved.";

    public BrowserCaptureNotice? Notice => Model.BrowserCaptureNotices.Get(AccountID);

    public string NoticeSymbol => Notice?.Successful == true ? "checkmark.circle.fill" : "info.circle";

    // MARK: Saved details

    public KeyedList<Guid, SavedField> SavedFields { get; }

    public bool HasSavedFields => SavedFields.Count != 0;

    /// <summary>Swift: <c>"\(message) · \(date.formatted(date: .abbreviated, time: .shortened))"</c> when both are saved.</summary>
    public string? SavedSummary => Account is { SteamDetailsSummary: { } message, SteamDetailsLastSavedAt: { } date }
        ? $"{message} · {AccountDateText.AbbreviatedShortTime(date)}"
        : null;

    private static IEnumerable<Field> SavedFieldsOf(Account account) =>
        account.Fields.Where(field => field.Value.TrimmingWhitespaceAndNewlines().Length != 0 &&
            SwiftEnum.AllCases<SteamDetail>().Any(detail => detail.Matches(field)));

    private void ClearRevealed()
    {
        if (revealedFields.Count == 0) return;
        revealedFields = [];
        Invalidate();
    }

    private void RevealClicked(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is not KeyedRow<Guid, SavedField> row) return;
        // if !revealedFields.insert(field.id).inserted { revealedFields.remove(field.id) }
        if (!revealedFields.Add(row.Key)) _ = revealedFields.Remove(row.Key);
        Invalidate();
    }

    private void CopyFieldClicked(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is KeyedRow<Guid, SavedField> row) Model.CopyText(row.Value.Field.Value);
    }

    /// <summary>pageButton(title, action:): open in the account's browser, or copy the page address.</summary>
    private (Action Open, Action Copy) PageActions(BrowserAction action) =>
        (() =>
        {
            // Swift: Task { await model.browser.open(accountID:action:) }. Unstructured, as in Swift: the browser launch
            // goes on if the card disappears meanwhile.
            var id = AccountID;
            _ = VaultTask.Run(cancellation => Model.Browser.OpenAsync(id, action, cancellationToken: cancellation));
        },
        () => Model.CopyText(action.Url().OriginalString));

    /// <summary>One saved detail as the card shows it.</summary>
    public sealed record SavedField(Field Field, bool Revealed)
    {
        public bool IsSecret => Field.Kind == FieldKind.Secret;

        /// <summary>Secrets stay dots until shown.</summary>
        public string Shown => IsSecret && !Revealed ? "••••••••" : Field.Value;

        public string RevealTitle => Revealed ? "Hide" : "Show";

        public string RevealLabel => $"{RevealTitle} {Field.Label}";

        public string CopyLabel => $"Copy {Field.Label}";
    }
}

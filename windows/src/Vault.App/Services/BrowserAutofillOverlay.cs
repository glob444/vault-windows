using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Vault.App.Platform;
using Vault.Core;

namespace Vault.App;

// Port of Sources/VaultApp/BrowserAutofillOverlay.swift, the class. BrowserAutofillOverlayView is in Views/.

/// <summary>
/// Only page metadata lives in this model. A native click queues a short-lived
/// command; the extension still validates the active tab, document and account.
/// </summary>
public sealed class BrowserAutofillState : ModelObject
{
    public sealed record Page
    {
        [JsonPropertyName("tabID")] public int? TabID { get; init; }
        [JsonPropertyName("documentID")] public string? DocumentID { get; init; }
        [JsonPropertyName("pageURL")] public string? PageURL { get; init; }
        [JsonPropertyName("screen")] public string? Screen { get; init; }
    }

    private string displayName = "";
    private string accountName = "";
    private bool hasPassword;
    private bool hasGuard;
    private Page? page;
    private string? status;
    private bool busy;
    private bool collapsed;
    private ValueList<BrowserCaptureReceipt> receipts = ValueList<BrowserCaptureReceipt>.Empty;
    private (Guid Id, string Kind, Page Page, double Expires)? pending;
    private Guid? inFlight;
    private double busyUntil;

    public string DisplayName { get => displayName; set => SetProperty(ref displayName, value); }
    public string AccountName { get => accountName; set => SetProperty(ref accountName, value); }
    public bool HasPassword { get => hasPassword; set => SetProperty(ref hasPassword, value); }
    public bool HasGuard { get => hasGuard; set => SetProperty(ref hasGuard, value); }
    public Page? CurrentPage { get => page; set => SetProperty(ref page, value); }
    public string? Status { get => status; set => SetProperty(ref status, value); }
    public bool Busy { get => busy; set => SetProperty(ref busy, value); }
    public bool Collapsed { get => collapsed; set => SetProperty(ref collapsed, value); }

    /// <summary>Newest first. See <see cref="BrowserCaptureReceipt.Merging"/>.</summary>
    public ValueList<BrowserCaptureReceipt> Receipts { get => receipts; set => SetProperty(ref receipts, value); }

    /// <summary>Uptime in seconds (<c>MonotonicClock.UptimeSeconds</c>) when the extension last reported a page.</summary>
    public double LastSeen { get; set; }

    public bool ShouldShow => Fresh || !Receipts.IsEmpty;

    public bool Fresh => MonotonicClock.UptimeSeconds - LastSeen < 7;

    public bool CanFill(string kind)
    {
        if (!Fresh || Busy || CurrentPage is not { TabID: not null, DocumentID: not null, PageURL: { } url } current
            || !BrowserPagePolicy.IsLoginPage(url))
        {
            return false;
        }
        return kind == "login" ? HasPassword && current.Screen == "login" : kind == "guardCode" && HasGuard && current.Screen == "guard";
    }

    public void Update(Account account, Page page)
    {
        ArgumentNullException.ThrowIfNull(account);
        ArgumentNullException.ThrowIfNull(page);
        if (CurrentPage != page)
        {
            Status = null;
            Busy = false;
            pending = null;
            inFlight = null;
        }
        CurrentPage = page;
        DisplayName = account.DisplayName;
        AccountName = account.Login;
        HasPassword = account.Password.Length != 0;
        // `account.guardSecrets?.sharedSecretData != nil`, without keeping a copy of the secret.
        HasGuard = account.HasGuard;
        LastSeen = MonotonicClock.UptimeSeconds;
        if (Busy && busyUntil <= LastSeen)
        {
            pending = null;
            Busy = false;
            Status = "The page changed. Try filling again.";
        }
    }

    public void Request(string kind)
    {
        if (!CanFill(kind) || CurrentPage is not { } current) return;
        pending = (Guid.NewGuid(), kind, current, MonotonicClock.UptimeSeconds + 5);
        Busy = true;
        busyUntil = MonotonicClock.UptimeSeconds + 12;
        Status = kind == "login" ? "Filling login…" : "Getting a fresh Guard code…";
    }

    /// <summary>The command for the extension (Swift <c>[String: Any]?</c>), taken once.</summary>
    public JsonObject? TakeCommand()
    {
        if (pending is not { } command) return null;
        pending = null;
        if (!Fresh || !(command.Expires > MonotonicClock.UptimeSeconds) || command.Page != CurrentPage)
        {
            Busy = false;
            Status = "The page changed. Try filling again.";
            return null;
        }
        inFlight = command.Id;
        return new JsonObject { ["id"] = command.Id.UuidString(), ["kind"] = command.Kind };
    }

    public void Complete(Guid id, bool success)
    {
        if (inFlight != id) return;
        inFlight = null;
        Busy = false;
        Status = success ? "Filled. Continue on Steam." : "Could not fill. Check the Steam page and try again.";
    }

    public string Hint
    {
        get
        {
            if (Status is { } current) return current;
            return CurrentPage?.Screen switch
            {
                "login" => HasPassword ? "Fill this account’s Steam login." : "Save this account’s password in Vault to fill.",
                "guard" => HasGuard ? "Your Steam Guard code is ready to fill." : "Add this account’s Steam Guard authenticator to Vault to fill codes.",
                "guardChoice" => "Choose “Enter a code instead” on Steam to fill a Guard code.",
                "otherAccount" => "This Steam page belongs to another account.",
                _ => "Choose “Sign in through Steam” on this site. Autofill becomes available on Steam’s login page.",
            };
        }
    }
}

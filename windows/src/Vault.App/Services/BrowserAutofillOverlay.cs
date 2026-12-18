using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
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

    public bool Fresh => throw new NotImplementedException();

    public bool CanFill(string kind) => throw new NotImplementedException();

    public void Update(Account account, Page page) => throw new NotImplementedException();

    public void Request(string kind) => throw new NotImplementedException();

    /// <summary>The command for the extension (Swift <c>[String: Any]?</c>), taken once.</summary>
    public JsonObject? TakeCommand() => throw new NotImplementedException();

    public void Complete(Guid id, bool success) => throw new NotImplementedException();

    public string Hint => throw new NotImplementedException();
}

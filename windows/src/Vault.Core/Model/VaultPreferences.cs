using System.Text.Json;
using System.Text.Json.Serialization;

namespace Vault.Core;

// Port of Sources/VaultCore/VaultPreferences.swift.

/// <summary>Swift's nested <c>VaultPreferences.Appearance</c>, hoisted because the record has an <c>Appearance</c> property.</summary>
public enum VaultPreferencesAppearance { System, Light, Dark }

/// <summary>
/// Swift's nested <c>VaultPreferences.AccountSort</c>, hoisted because the record has an <c>AccountSort</c> property.
/// Account list order. Date orders use <c>Account.createdAt</c>; equal dates fall back to name.
/// </summary>
public enum VaultPreferencesAccountSort
{
    Name, Newest, Oldest,
    /// <summary><c>custom</c> keeps the vault's own account order, which dragging in the sidebar sets.</summary>
    Custom,
}

public static class VaultPreferencesAccountSortExtensions
{
    public static string Label(this VaultPreferencesAccountSort sort) => sort switch
    {
        VaultPreferencesAccountSort.Name => "Name",
        VaultPreferencesAccountSort.Newest => "Newest added",
        VaultPreferencesAccountSort.Oldest => "Oldest added",
        VaultPreferencesAccountSort.Custom => "Custom order",
        _ => throw new ArgumentOutOfRangeException(nameof(sort), sort, null),
    };

    /// <summary>A stable sort, as Swift's <c>sorted(by:)</c> is in practice; names compare with <see cref="NaturalOrder"/> (Swift's <c>localizedStandardCompare</c>).</summary>
    public static ValueList<Account> Sorted(this VaultPreferencesAccountSort sort, IEnumerable<Account> accounts)
    {
        if (sort == VaultPreferencesAccountSort.Custom) return accounts.ToValueList();
        return accounts.Order(Comparer<Account>.Create((a, b) =>
        {
            if (sort != VaultPreferencesAccountSort.Name && a.CreatedAt != b.CreatedAt)
            {
                var earlier = a.CreatedAt < b.CreatedAt;
                return sort == VaultPreferencesAccountSort.Newest ? (earlier ? 1 : -1) : (earlier ? -1 : 1);
            }
            return NaturalOrder.Compare(a.DisplayName, b.DisplayName);
        })).ToValueList();
    }
}

[JsonConverter(typeof(VaultPreferencesConverter))]
public sealed record VaultPreferences
{
    [JsonPropertyName("accountSort")] public VaultPreferencesAccountSort AccountSort { get; init; } = VaultPreferencesAccountSort.Name;
    [JsonPropertyName("autoLockSeconds")] public int AutoLockSeconds { get; init; }
    [JsonPropertyName("lockOnSleep")] public bool LockOnSleep { get; init; }
    [JsonPropertyName("clearClipboardSeconds")] public int ClearClipboardSeconds { get; init; }
    [JsonPropertyName("clearClipboardOnLock")] public bool ClearClipboardOnLock { get; init; }
    [JsonPropertyName("appearance")] public VaultPreferencesAppearance Appearance { get; init; } = VaultPreferencesAppearance.System;
    /// <summary>Swift's "keep in Dock"; on Windows the same preference keeps Vault on the taskbar.</summary>
    [JsonPropertyName("keepInDock")] public bool KeepInDock { get; init; }
    [JsonPropertyName("hideListCodes")] public bool HideListCodes { get; init; }
    [JsonPropertyName("copyCodeOnClick")] public bool CopyCodeOnClick { get; init; } = true;
    /// <summary>Zero keeps deleted accounts and their history indefinitely.</summary>
    [JsonPropertyName("deletedRetentionDays")] public int DeletedRetentionDays { get; init; }
    /// <summary>Sidebar sections the user folded away: group UUID strings, plus "ungrouped".</summary>
    [JsonPropertyName("collapsedSections")] public ValueSet<string> CollapsedSections { get; init; } = ValueSet<string>.Empty;

    public static readonly ValueList<int> DeletedRetentionOptions = [0, 90, 365];
    public static readonly ValueList<int> AutoLockOptions = [0, 60, 300, 900, 1800, 3600];
    public static readonly ValueList<int> ClipboardOptions = [0, 15, 30, 60, 120];

    private const string DefaultsKey = "VaultPreferences";

    /// <param name="defaults"><see cref="UserDefaults.Standard"/> when null.</param>
    public static VaultPreferences Load(UserDefaults? defaults = null)
    {
        if ((defaults ?? UserDefaults.Standard).Data(DefaultsKey) is not { } data) return new VaultPreferences();
        try { return VaultJson.Decode<VaultPreferences>(data); }
        catch (JsonException) { return new VaultPreferences(); }
    }

    /// <param name="defaults"><see cref="UserDefaults.Standard"/> when null.</param>
    public void Save(UserDefaults? defaults = null) => (defaults ?? UserDefaults.Standard).Set(VaultJson.Encode(this), DefaultsKey);
}

/// <summary>
/// Swift's hand-written <c>init(from:)</c>: every key may be missing, numbers outside their option lists fall back
/// to 0, an unknown appearance, sort or a malformed section list falls back to its default (<c>try?</c>), while a
/// number or flag of the wrong type still fails the whole decode (<c>try decodeIfPresent</c>). Encoding is the
/// synthesized one, in the order of Swift's <c>CodingKeys</c>.
/// </summary>
internal sealed class VaultPreferencesConverter : JsonConverter<VaultPreferences>
{
    public override VaultPreferences Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var values = ModelJson.KeyedContainer(ref reader, nameof(VaultPreferences));
        // Swift's Int is 64-bit: read as long so a large value falls back to 0 instead of failing.
        var idle = ModelJson.DecodeIfPresentValue<long>(values, "autoLockSeconds", options) ?? 0;
        var clipboard = ModelJson.DecodeIfPresentValue<long>(values, "clearClipboardSeconds", options) ?? 0;
        var lockOnSleep = ModelJson.DecodeIfPresentValue<bool>(values, "lockOnSleep", options) ?? false;
        var clearClipboardOnLock = ModelJson.DecodeIfPresentValue<bool>(values, "clearClipboardOnLock", options) ?? false;
        var appearance = ModelJson.TryDecodeValue<VaultPreferencesAppearance>(values, "appearance", options) ?? VaultPreferencesAppearance.System;
        var keepInDock = ModelJson.DecodeIfPresentValue<bool>(values, "keepInDock", options) ?? false;
        var hideListCodes = ModelJson.DecodeIfPresentValue<bool>(values, "hideListCodes", options) ?? false;
        var copyCodeOnClick = ModelJson.DecodeIfPresentValue<bool>(values, "copyCodeOnClick", options) ?? true;
        var retention = ModelJson.DecodeIfPresentValue<long>(values, "deletedRetentionDays", options) ?? 0;
        var accountSort = ModelJson.TryDecodeValue<VaultPreferencesAccountSort>(values, "accountSort", options) ?? VaultPreferencesAccountSort.Name;
        var collapsedSections = ModelJson.TryDecode<ValueSet<string>>(values, "collapsedSections", options) ?? ValueSet<string>.Empty;
        return new VaultPreferences
        {
            AutoLockSeconds = OneOf(VaultPreferences.AutoLockOptions, idle),
            ClearClipboardSeconds = OneOf(VaultPreferences.ClipboardOptions, clipboard),
            LockOnSleep = lockOnSleep,
            ClearClipboardOnLock = clearClipboardOnLock,
            Appearance = appearance,
            KeepInDock = keepInDock,
            HideListCodes = hideListCodes,
            CopyCodeOnClick = copyCodeOnClick,
            DeletedRetentionDays = OneOf(VaultPreferences.DeletedRetentionOptions, retention),
            AccountSort = accountSort,
            CollapsedSections = collapsedSections,
        };
    }

    private static int OneOf(ValueList<int> options, long value) => options.Any(option => option == value) ? (int)value : 0;

    public override void Write(Utf8JsonWriter writer, VaultPreferences value, JsonSerializerOptions options)
    {
        writer.WriteStartObject();
        ModelJson.Encode(writer, "autoLockSeconds", value.AutoLockSeconds, options);
        ModelJson.Encode(writer, "lockOnSleep", value.LockOnSleep, options);
        ModelJson.Encode(writer, "clearClipboardSeconds", value.ClearClipboardSeconds, options);
        ModelJson.Encode(writer, "clearClipboardOnLock", value.ClearClipboardOnLock, options);
        ModelJson.Encode(writer, "appearance", value.Appearance, options);
        ModelJson.Encode(writer, "keepInDock", value.KeepInDock, options);
        ModelJson.Encode(writer, "hideListCodes", value.HideListCodes, options);
        ModelJson.Encode(writer, "copyCodeOnClick", value.CopyCodeOnClick, options);
        ModelJson.Encode(writer, "deletedRetentionDays", value.DeletedRetentionDays, options);
        ModelJson.Encode(writer, "accountSort", value.AccountSort, options);
        ModelJson.Encode(writer, "collapsedSections", value.CollapsedSections, options);
        writer.WriteEndObject();
    }
}

/// <summary>Decisions use monotonic elapsed time; clock changes cannot postpone a lock.</summary>
public static class VaultSecurityPolicy
{
    public static bool ShouldLock(bool unlocked, double idleSeconds, int timeout) => unlocked && timeout > 0 && idleSeconds >= timeout;

    public static bool ShouldClearClipboard(int? ownedChangeCount, int currentChangeCount, double elapsedSeconds, int timeout, bool locking, bool clearOnLock)
    {
        if (ownedChangeCount is not { } owned || owned != currentChangeCount) return false;
        return (locking && clearOnLock) || (timeout > 0 && elapsedSeconds >= timeout);
    }
}

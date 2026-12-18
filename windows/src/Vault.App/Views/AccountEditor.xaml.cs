using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Vault.App.Platform;
using Vault.Core;

namespace Vault.App.Views;

// Port of `struct AccountEditor: View` in Sources/VaultApp/AccountEditor.swift.
//
// Saving as you type: every field edits State (Swift's `@State var account`), and a change of State is written to
// the model at once unless the login conflicts (`.onChange(of: account)`). A model change of the same account
// replaces State (`.onChange(of: model.accountsChangedTick)`); the two handlers run in that order in a refresh, so
// a keystroke typed before the model's change arrives is written first and never overwritten.
//
// Windows differences: a password or secret detail field stays a text box while it has keyboard focus (Swift
// swaps it for dots after the first character typed, which would move the focus away mid-word); files dropped on
// the editor are attached as a paste is.

/// <summary>The Account information tab: every field of the account, saved as it is typed. <c>Account</c> is the starting value (Swift's <c>@State var account</c>); <c>Tabs</c> is the details tab bar, drawn under this editor's header.</summary>
public partial class AccountEditor : VaultView
{
    public static readonly DependencyProperty AccountProperty = Parameter<AccountEditor, Account>(nameof(Account));
    public static readonly DependencyProperty TabsProperty = Parameter<AccountEditor, object>(nameof(Tabs));

    private static readonly string[] ImageExtensions = ["png", "jpg", "jpeg", "gif", "heic", "webp"];

    private readonly AccountDeleteConfirmation deleteConfirmation = new();
    private readonly Dictionary<Guid, ImageSource?> pictures = [];
    private Account? state;
    private bool showPassword;
    private bool showRevocation;
    private bool passwordFocused;
    private HashSet<Guid> revealedFields = [];
    private Guid? focusedField;

    public AccountEditor()
    {
        GroupBinding = new ValueBinding<Guid?>(() => State?.GroupID, value => Edit(account => account with { GroupID = value }));
        PasteAttach = Paste;
        Fields = SyncedList(() => State is { } account
                ? account.Fields.Select(field => new FieldRow(this, field, revealedFields.Contains(field.Id), focusedField == field.Id))
                : [],
            row => row.Field.Id);
        Attachments = SyncedList(() => State is { } account ? account.Attachments.Select(att => new AttachmentRow(this, att)) : [], row => row.Attachment.Id);
        // `@State var account` takes the parameter when the view is made; the caller makes a new editor per account
        // (.id(account.id)), so a parameter of another account starts over with that account.
        OnChange(() => Account, (_, account) =>
        {
            if (account is null || State?.Id == account.Id) return;
            showPassword = false;
            showRevocation = false;
            revealedFields = [];
            focusedField = null;
            pictures.Clear();
            State = account;
        }, initial: true);
        // .onChange(of: account) { _, new in guard model.loginConflict(new.login, excluding: new.id) == nil else { return }; model.update(new) }
        OnChange(() => State, (old, account) =>
        {
            if (account is null || old?.Id != account.Id) return;
            if (Model.LoginConflict(account.Login, excluding: account.Id) is not null) return;
            Model.Update(account);
        });
        // .onChange(of: model.accountsChangedTick) { if let fresh = model.selected, fresh.id == account.id { account = fresh } }
        OnChange(() => Model.AccountsChangedTick, () =>
        {
            if (Model.Selected is { } fresh && fresh.Id == State?.Id) State = fresh;
        });
        // .onChange(of: model.unlocked) { _, unlocked in if !unlocked { confirmDelete = false } }
        OnChange(() => Model.Unlocked, (_, unlocked) =>
        {
            if (!unlocked) deleteConfirmation.Dismiss();
        });
        InitializeComponent();
        // The name field lives in the header's name slot, another name scope: named here for UI Automation and tests.
        if (Header.NameContent is TextBox nameField) nameField.Name = "NameField";
        foreach (var label in Field.PresetLabels)
        {
            var item = new MenuItem { Header = new TextBlock { Text = label } };
            item.Click += (_, _) => AddField(label);
            _ = AddDetailItems.Items.Add(item);
        }
    }

    public Account? Account
    {
        get => (Account?)GetValue(AccountProperty);
        set => SetValue(AccountProperty, value);
    }

    public object? Tabs
    {
        get => (object?)GetValue(TabsProperty);
        set => SetValue(TabsProperty, value);
    }

    /// <summary>Swift's <c>@State var account</c>: the account as edited here.</summary>
    public Account? State
    {
        get => state;
        private set => SetState(ref state, value);
    }

    public Guid AccountID => State?.Id ?? Guid.Empty;

    // MARK: Header

    /// <summary><c>$account.groupID</c> for the header's "Move to group" menu (one object, so the header keeps it).</summary>
    public ValueBinding<Guid?> GroupBinding { get; }

    public string DisplayName
    {
        get => State?.DisplayName ?? "";
        set => Edit(account => account with { DisplayName = value });
    }

    // MARK: Steam Guard

    public bool HasGuard => State?.HasGuard == true;

    public DateTimeOffset? TradeHoldStart => Model.TradeHoldStarts.TryGetValue(AccountID, out var start) ? start : null;

    public bool IsCopied => State is { } account && Model.CopiedID == account.Id;

    public string CopyCodeTitle => IsCopied ? "Copied" : "Copy code";

    public string CopyCodeSymbol => IsCopied ? "checkmark" : "doc.on.doc";

    /// <summary>Swift: <c>if model.selected?.webSession == nil</c>.</summary>
    public bool ShowsSignIn => Model.Selected?.WebSession is null;

    public bool IsSigningIn => Model.SigningIn.Contains(AccountID);

    public string SignInTitle => IsSigningIn ? "Signing in…" : "Sign in to Steam";

    public bool CanSignIn => !IsSigningIn && State?.Password.Length > 0;

    /// <summary>"Signed in to Steam · valid until …" when the selected account has a session.</summary>
    public string? SessionText => Model.Selected?.WebSession is { } session
        ? "Signed in to Steam" + (session.RefreshTokenExpiry is { } expiry ? " · valid until " + AccountDateText.Abbreviated(expiry) : "")
        : null;

    public string? ConfirmationError => SessionText is null ? Model.ConfirmationErrors.Get(AccountID) : null;

    public bool ShowsPasswordHint => SessionText is null && ConfirmationError is null && State?.Password.Length == 0;

    /// <summary>The setup button shows unless a Steam signup is still in progress.</summary>
    public bool ShowsGuardSetup => State?.SteamRegistration?.Pending != true;

    /// <summary>SteamRegistrationCard draws nothing without a signup draft (no gap in the stack either).</summary>
    public bool HasRegistration => State?.SteamRegistration is not null;

    // MARK: Account information

    public string Login
    {
        get => State?.Login ?? "";
        set => Edit(account => account with { Login = value });
    }

    public string? ConflictText => State is { } account && Model.LoginConflict(account.Login, excluding: account.Id) is { } conflict
        ? $"Login already belongs to {conflict.DisplayName}. Changes are not saved until the login is unique."
        : null;

    public string Password
    {
        get => State?.Password ?? "";
        set => Edit(account => account with { Password = value });
    }

    public bool HasPassword => Password.Length != 0;

    /// <summary>Swift: <c>if showPassword || account.password.isEmpty { TextField } else { "••••••••" }</c>, kept a field while focused.</summary>
    public bool PasswordEditable => showPassword || !HasPassword || passwordFocused;

    public string ShowPasswordTitle => showPassword ? "Hide" : "Show";

    public string ShowPasswordLabel => showPassword ? "Hide password" : "Show password";

    /// <summary><c>Binding($account.steamID, replacingNilWith: "")</c>: an empty field saves nil.</summary>
    public string SteamID
    {
        get => State?.SteamID ?? "";
        set => Edit(account => account with { SteamID = value.Length == 0 ? null : value });
    }

    public string? RevocationCode => State?.GuardSecrets?.RevocationCode is { Length: > 0 } code ? code : null;

    public string RevocationShown => showRevocation ? RevocationCode ?? "" : "•••••••";

    public string ShowRevocationTitle => showRevocation ? "Hide" : "Show";

    public string ShowRevocationLabel => showRevocation ? "Hide revocation code" : "Show revocation code";

    public KeyedList<Guid, FieldRow> Fields { get; }

    // MARK: Notes and attachments

    public string Notes
    {
        get => State?.Notes ?? "";
        set => Edit(account => account with { Notes = value });
    }

    public KeyedList<Guid, AttachmentRow> Attachments { get; }

    /// <summary>The PasteAttachmentCatcher's attach action (one delegate, so the binding keeps it).</summary>
    public Func<IPasteboard, bool> PasteAttach { get; }

    // MARK: Footer

    /// <summary>"Last edited …", from the saved account (this editor's copy may be newer by one keystroke).</summary>
    public string LastEdited
    {
        get
        {
            if (State is not { } account) return "";
            var edited = (Model.Accounts.FirstOrDefault(candidate => candidate.Id == account.Id) ?? account).UpdatedAt;
            return "Last edited " + AccountDateText.RelativeNamed(edited, DateTimeOffset.Now);
        }
    }

    public string? KeyProtectionLine => Model.KeyProtection switch
    {
        KeyProtection.UserPresence => "Key guarded by Windows Hello in the Windows Credential Manager",
        KeyProtection.LoginKeychain => VaultSecurity.AsksForWindowsHello
            ? "Key stored in the Windows Credential Manager, Windows Hello gate in app"
            : "Key stored in the Windows Credential Manager",
        _ => null,
    };

    // MARK: Editing

    private void Edit(Func<Account, Account> change)
    {
        if (State is { } account) State = change(account);
    }

    private void EditField(Guid id, Func<Field, Field> change) =>
        Edit(account => account with { Fields = [.. account.Fields.Select(field => field.Id == id ? change(field) : field)] });

    private void EditAttachment(Guid id, Func<Attachment, Attachment> change) =>
        Edit(account => account with { Attachments = [.. account.Attachments.Select(att => att.Id == id ? change(att) : att)] });

    private void AddField(string label) =>
        Edit(account => account with { Fields = account.Fields.Add(new Field { Label = label, Value = "", Kind = Field.PresetKind(label) }) });

    /// <summary>Takes the attachments the model saved (Swift: <c>account.attachments = fresh.attachments</c>).</summary>
    private void TakeSavedAttachments()
    {
        if (Model.Accounts.FirstOrDefault(account => account.Id == AccountID) is { } fresh)
        {
            Edit(account => account with { Attachments = fresh.Attachments });
        }
    }

    private bool Paste(IPasteboard pasteboard)
    {
        if (State is not { } account || !Model.PasteAttachments(pasteboard, account)) return false;
        TakeSavedAttachments();
        return true;
    }

    private static T? RowOf<T>(object sender) where T : class =>
        (sender as FrameworkElement)?.DataContext is KeyedRow<Guid, T> row ? row.Value : null;

    // MARK: Guard actions

    private void CodeCardClicked(object sender, MouseButtonEventArgs e)
    {
        if (State is { } account) Model.Copy(account);
    }

    private void CopyCodeClicked(object sender, RoutedEventArgs e)
    {
        if (State is { } account) Model.Copy(account);
    }

    private void SignInClicked(object sender, RoutedEventArgs e)
    {
        if (State is { } account) Model.SignIn(account);
    }

    private void SignOutClicked(object sender, RoutedEventArgs e)
    {
        if (State is { } account) Model.SignOut(account);
    }

    /// <summary>SwiftUI's VStack(spacing: 18) skips the spacing of a view that draws nothing; the Cargo status is empty for most accounts.</summary>
    private void CargoStatusSizeChanged(object sender, SizeChangedEventArgs e) =>
        CargoStatus.Margin = new Thickness(0, 0, 0, e.NewSize.Height > 0 ? 18 : 0);

    // MARK: Information actions

    private void PasswordFocusChanged(object sender, KeyboardFocusChangedEventArgs e)
    {
        var focused = ((UIElement)sender).IsKeyboardFocusWithin;
        if (focused == passwordFocused) return;
        passwordFocused = focused;
        Invalidate();
    }

    private void ShowPasswordClicked(object sender, RoutedEventArgs e)
    {
        showPassword = !showPassword;
        // An explicit Hide wins over "stays a text box while focused".
        if (!showPassword) passwordFocused = false;
        Invalidate();
    }

    private void CopyPasswordClicked(object sender, RoutedEventArgs e) => Model.CopyText(Password);

    private void ShowRevocationClicked(object sender, RoutedEventArgs e)
    {
        showRevocation = !showRevocation;
        Invalidate();
    }

    private void CopyRevocationClicked(object sender, RoutedEventArgs e)
    {
        if (RevocationCode is { } code) Model.CopyText(code);
    }

    private void FieldFocusChanged(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (RowOf<FieldRow>(sender) is not { } row) return;
        Guid? next = ((UIElement)sender).IsKeyboardFocusWithin ? row.Field.Id : focusedField == row.Field.Id ? null : focusedField;
        if (next == focusedField) return;
        focusedField = next;
        Invalidate();
    }

    private void RevealFieldClicked(object sender, RoutedEventArgs e)
    {
        if (RowOf<FieldRow>(sender) is not { } row) return;
        // if hidden { revealedFields.insert(field.id) } else { revealedFields.remove(field.id) }
        if (row.Hidden) _ = revealedFields.Add(row.Field.Id);
        else
        {
            _ = revealedFields.Remove(row.Field.Id);
            // An explicit Hide wins over "stays a text box while focused".
            if (focusedField == row.Field.Id) focusedField = null;
        }
        Invalidate();
    }

    private void CopyFieldClicked(object sender, RoutedEventArgs e)
    {
        if (RowOf<FieldRow>(sender) is { } row) Model.CopyText(row.Field.Value);
    }

    private void RemoveFieldClicked(object sender, RoutedEventArgs e)
    {
        if (RowOf<FieldRow>(sender) is { } row) Edit(account => account with { Fields = account.Fields.RemoveAll(field => field.Id == row.Field.Id) });
    }

    // MARK: Attachment actions

    private void SaveAttachmentClicked(object sender, RoutedEventArgs e)
    {
        if (RowOf<AttachmentRow>(sender) is { } row) Model.SaveAttachmentAs(row.Attachment);
    }

    private void RemoveAttachmentClicked(object sender, RoutedEventArgs e)
    {
        if (RowOf<AttachmentRow>(sender) is not { } row || State is not { } account) return;
        Model.RemoveAttachment(row.Attachment, account);
        Edit(current => current with { Attachments = current.Attachments.RemoveAll(att => att.Id == row.Attachment.Id) });
    }

    private void AddFileClicked(object sender, RoutedEventArgs e)
    {
        if (State is not { } account) return;
        Model.AddAttachments(account);
        TakeSavedAttachments();
    }

    /// <summary>Files (or a picture) dragged from File Explorer or a browser: attached as a paste of them would be.</summary>
    private void EditorDragOver(object sender, DragEventArgs e)
    {
        if (!HasDroppedAttachment(e.Data)) return;
        e.Effects = Model.Unlocked && State is not null ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void EditorDrop(object sender, DragEventArgs e)
    {
        if (!HasDroppedAttachment(e.Data)) return;
        e.Handled = true;
        _ = AttachDropped(e.Data);
    }

    /// <summary>Attaches what a drop brings, through the paste path. True when something was attached.</summary>
    internal bool AttachDropped(IDataObject data)
    {
        var pasteboard = new MemoryPasteboard();
        if (data.GetData(DataFormats.FileDrop) is string[] paths) pasteboard.WriteFiles(paths);
        else if (DroppedPng(data) is { } png) pasteboard.SetData(png, PasteboardImageFormat.Png);
        else return false;
        return Paste(pasteboard);
    }

    private static bool HasDroppedAttachment(IDataObject data) => data.GetDataPresent(DataFormats.FileDrop) || data.GetDataPresent("PNG");

    private static byte[]? DroppedPng(IDataObject data)
    {
        try
        {
            return data.GetData("PNG") switch
            {
                MemoryStream stream => stream.ToArray(),
                byte[] bytes => bytes,
                _ => null,
            };
        }
        catch (COMException)
        {
            return null;
        }
    }

    // MARK: Footer actions

    private void ArchiveClicked(object sender, RoutedEventArgs e)
    {
        if (State is { } account) Model.SetArchived(account.Id, true);
    }

    private void DeleteClicked(object sender, RoutedEventArgs e)
    {
        if (State is not { } account) return;
        // Task { if await model.authorize(.delete(account.id)) { confirmDelete = true } }
        _ = StartTask(async cancellation =>
        {
            if (await Model.AuthorizeAsync(new VaultModel.HistoryAction.Delete(account.Id), cancellation))
            {
                await deleteConfirmation.ShowAsync(Model, OwnerWindow, () => State ?? account, cancellation);
            }
        });
    }

    // MARK: Helpers

    /// <summary>Swift's <c>isImage(_:)</c>: by the last extension.</summary>
    internal static bool IsImage(string name) =>
        ImageExtensions.Contains(name.Split('.', StringSplitOptions.RemoveEmptyEntries).LastOrDefault()?.ToLowerInvariant() ?? "");

    /// <summary>Swift's <c>iconName(_:)</c>.</summary>
    internal static string SymbolFor(string name) =>
        IsImage(name) ? "photo" : name.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase) ? "doc.richtext" : "doc";

    /// <summary>The picture of an image attachment, decoded once per attachment (Swift's ZoomablePicture loads it once per id).</summary>
    private ImageSource? Picture(Attachment att)
    {
        if (pictures.TryGetValue(att.Id, out var cached)) return cached;
        var picture = Model.AttachmentData(att) is { } data ? Decode(data) : null;
        pictures[att.Id] = picture;
        return picture;
    }

    private static ImageSource? Decode(byte[] data)
    {
        try
        {
            using var stream = new MemoryStream(data, writable: false);
            var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            if (decoder.Frames.Count == 0) return null;
            var frame = decoder.Frames[0];
            frame.Freeze();
            return frame;
        }
        catch (Exception error) when (error is NotSupportedException or FileFormatException or ArgumentException or IOException
            or InvalidOperationException or OverflowException or COMException)
        {
            return null;
        }
    }

    /// <summary>
    /// <c>ByteCountFormatter.string(fromByteCount:countStyle: .file)</c>: decimal units, "Zero KB", whole bytes and KB,
    /// one decimal for MB and two for GB and larger.
    /// </summary>
    internal static string ByteCountText(long count)
    {
        var culture = UserCulture.Current;
        if (count == 0) return "Zero KB";
        if (Math.Abs(count) == 1) return string.Create(culture, $"{count} byte");
        if (Math.Abs(count) < 1000) return string.Create(culture, $"{count} bytes");
        string[] units = ["KB", "MB", "GB", "TB", "PB", "EB"];
        double value = count;
        var unit = -1;
        do
        {
            value /= 1000;
            unit++;
        }
        while (Math.Abs(value) >= 999.5 && unit < units.Length - 1);
        var digits = unit switch { 0 => 0, 1 => 1, _ => 2 };
        var rounded = Math.Round(value, digits, MidpointRounding.AwayFromZero);
        var format = digits == 0 ? "N0" : "#,##0." + new string('#', digits);
        return rounded.ToString(format, culture) + " " + units[unit];
    }

    /// <summary>One custom detail of the information card.</summary>
    public sealed record FieldRow(AccountEditor Editor, Field Field, bool Revealed, bool Focused)
    {
        /// <summary>The value, edited in place (<c>$field.value</c>).</summary>
        public string Text
        {
            // The edited account, not this snapshot: WPF reads the getter back right after a two-way write,
            // and a stale value would reset the text (and the caret) while typing.
            get => Editor.State?.Fields.FirstOrDefault(current => current.Id == Field.Id)?.Value ?? Field.Value;
            set => Editor.EditField(Field.Id, current => current with { Value = value });
        }

        public bool IsSecret => Field.Kind == FieldKind.Secret;

        /// <summary>Swift: <c>field.kind == .secret &amp;&amp; !field.value.isEmpty &amp;&amp; !revealedFields.contains(field.id)</c>.</summary>
        public bool Hidden => IsSecret && Field.Value.Length != 0 && !Revealed;

        public bool Editable => !Hidden || Focused;

        public bool ShowsReveal => IsSecret && Field.Value.Length != 0;

        public string RevealTitle => Hidden ? "Show" : "Hide";

        public string RevealLabel => $"{RevealTitle} {Field.Label}";

        public string CopyLabel => $"Copy {Field.Label}";

        public string RemoveHelp => $"Remove {Field.Label}";
    }

    /// <summary>One attachment of the list.</summary>
    public sealed record AttachmentRow(AccountEditor Editor, Attachment Attachment)
    {
        /// <summary>The label, edited in place (<c>$att.label</c>).</summary>
        public string Label
        {
            // The edited account, not this snapshot: WPF reads the getter back right after a two-way write,
            // and a stale value would reset the text (and the caret) while typing.
            get => Editor.State?.Attachments.FirstOrDefault(current => current.Id == Attachment.Id)?.Label ?? Attachment.Label;
            set => Editor.EditAttachment(Attachment.Id, att => att with { Label = value });
        }

        public string Symbol => SymbolFor(Attachment.Filename);

        public bool IsImage => AccountEditor.IsImage(Attachment.Filename);

        public string SizeText => ByteCountText(Attachment.ByteCount);

        public string SaveLabel => $"Save {Attachment.Filename}";

        public string PictureTitle => Attachment.Label.Length == 0 ? Attachment.Filename : Attachment.Label;

        public ImageSource? Picture => IsImage ? Editor.Picture(Attachment) : null;
    }
}

using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Vault.Core;

namespace Vault.App.Views;

// Port of the body of `ForEach(customer.attachments) { attachment in … }` in CustomerEditor.attachments
// (Sources/VaultApp/CustomerLedgerViews.swift), with `captionBinding(_:)`. ZoomablePicture's
// `.task(id: attachment.id) { image = load() }` is OnAppear here: the row is keyed by the attachment id, so the
// picture is read and decoded once per row, when it appears.

/// <summary>One screenshot or file of a customer.</summary>
internal sealed partial class CustomerAttachmentRow : VaultView
{
    public static readonly DependencyProperty CustomerIDProperty = Parameter<CustomerAttachmentRow, Guid>(nameof(CustomerID));
    public static readonly DependencyProperty AttachmentProperty = Parameter<CustomerAttachmentRow, Attachment>(nameof(Attachment));
    public static readonly DependencyProperty RemoveProperty = Parameter<CustomerAttachmentRow, Action<Attachment>>(nameof(Remove));

    private ImageSource? picture;

    public CustomerAttachmentRow()
    {
        InitializeComponent();
    }

    public Guid CustomerID
    {
        get => (Guid)GetValue(CustomerIDProperty);
        set => SetValue(CustomerIDProperty, value);
    }

    public Attachment? Attachment
    {
        get => (Attachment?)GetValue(AttachmentProperty);
        set => SetValue(AttachmentProperty, value);
    }

    /// <summary>Asks to remove the file (the editor shows the confirmation dialog).</summary>
    public Action<Attachment>? Remove
    {
        get => (Action<Attachment>?)GetValue(RemoveProperty);
        set => SetValue(RemoveProperty, value);
    }

    public bool IsImage => Attachment is { } attachment && CustomerEditor.IsImage(attachment.Filename);

    public string KindSymbol => IsImage ? "photo" : "doc";

    /// <summary><c>captionBinding(attachment)</c>: the stored label, written through <c>model.editCustomer</c>.</summary>
    public string Caption
    {
        get => Attachment is { } attachment
            ? Model.CustomerFor(CustomerID)?.Attachments.FirstOrDefault(a => a.Id == attachment.Id)?.Label ?? ""
            : "";
        set
        {
            if (Attachment is not { } attachment) return;
            var attachmentID = attachment.Id;
            Model.EditCustomer(CustomerID, c => c with { Attachments = c.Attachments.Replace(a => a.Id == attachmentID, a => a with { Label = value }) });
        }
    }

    /// <summary><c>attachment.addedAt.formatted(date: .abbreviated, time: .shortened)</c>.</summary>
    public string AddedText => Attachment is { } attachment ? AccountDateText.AbbreviatedShortTime(attachment.AddedAt) : "";

    /// <summary><c>ByteCountFormatter.string(fromByteCount:, countStyle: .file)</c>.</summary>
    public string SizeText => Attachment is { } attachment ? FileSizeText.Format(attachment.ByteCount) : "";

    public string RemoveHelp => $"Remove {Attachment?.Filename}";

    public string PictureTitle => Attachment is { } attachment ? attachment.Label.Length != 0 ? attachment.Label : attachment.Filename : "";

    /// <summary>The decoded picture, or null (not a picture, not loaded yet, or not readable).</summary>
    public ImageSource? Picture
    {
        get => picture;
        private set => _ = SetState(ref picture, value);
    }

    protected override void OnAppear()
    {
        if (IsImage && Attachment is { } attachment) Picture = Decode(Model.CustomerFileData(attachment));
    }

    /// <summary><c>NSImage(data:)</c>: null when the bytes are not a picture Windows can decode.</summary>
    internal static ImageSource? Decode(byte[]? data)
    {
        if (data is null || data.Length == 0) return null;
        try
        {
            using var stream = new MemoryStream(data, writable: false);
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
            image.StreamSource = stream;
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch (Exception error) when (error is NotSupportedException or FileFormatException or IOException or ArgumentException
                                          or InvalidOperationException or OverflowException or System.Runtime.InteropServices.COMException)
        {
            return null;
        }
    }

    private void SaveClicked(object sender, RoutedEventArgs e)
    {
        if (Attachment is { } attachment) Model.SaveCustomerFileAs(attachment);
    }

    private void RemoveClicked(object sender, RoutedEventArgs e)
    {
        if (Attachment is { } attachment) Remove?.Invoke(attachment);
    }
}

/// <summary>
/// Foundation's <c>ByteCountFormatter</c> with <c>countStyle: .file</c> and its defaults, in English: decimal units
/// (1 KB is 1,000 bytes), "Zero KB", "1 byte" and "{n} bytes" below a kilobyte, whole kilobytes, megabytes with
/// one fraction digit and larger units with two, trailing zeros dropped.
/// </summary>
internal static class FileSizeText
{
    private static readonly string[] Units = ["KB", "MB", "GB", "TB", "PB", "EB"];

    public static string Format(long bytes)
    {
        var culture = UserCulture.Current;
        if (bytes == 0) return "Zero KB";
        var magnitude = Math.Abs((double)bytes);
        if (magnitude < 1000) return bytes.ToString("N0", culture) + (magnitude == 1 ? " byte" : " bytes");
        var unit = 0;
        var value = bytes / 1000.0;
        while (unit < Units.Length - 1 && Math.Abs(Math.Round(value, Digits(unit), MidpointRounding.AwayFromZero)) >= 1000)
        {
            value /= 1000;
            unit++;
        }
        var digits = Digits(unit);
        var rounded = Math.Round(value, digits, MidpointRounding.AwayFromZero);
        return rounded.ToString("#,##0." + new string('#', Math.Max(digits, 1)), culture).TrimEnd(culture.NumberFormat.NumberDecimalSeparator.ToCharArray()) + " " + Units[unit];
    }

    private static int Digits(int unit) => unit switch { 0 => 0, 1 => 1, _ => 2 };
}

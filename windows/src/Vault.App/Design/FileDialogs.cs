using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace Vault.App.Design;

/// <summary>A file type filter: the counterpart of a UTType in <c>allowedContentTypes</c>.</summary>
public sealed record FileType(string Name, IReadOnlyList<string> Extensions)
{
    public FileType(string name, params string[] extensions) : this(name, (IReadOnlyList<string>)extensions) { }

    /// <summary>The dialog pattern, e.g. "*.svg;*.svgz".</summary>
    public string Pattern => Extensions.Count == 0 ? "*.*" : string.Join(';', Extensions.Select(e => "*." + e.TrimStart('.')));

    /// <summary>The filter's label as Windows shows it: "SVG image (*.svg)".</summary>
    public string Label => Name + " (" + Pattern.Replace(";", "; ", StringComparison.Ordinal) + ")";

    /// <summary>True when <paramref name="path"/> has one of the extensions (any file for <see cref="All"/>).</summary>
    public bool Matches(string path)
    {
        if (Extensions.Count == 0) return true;
        var extension = System.IO.Path.GetExtension(path).TrimStart('.');
        return Extensions.Any(e => string.Equals(e.TrimStart('.'), extension, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>UTType.data / no restriction.</summary>
    public static FileType All { get; } = new("All files");

    /// <summary>UTType.svg (group logos).</summary>
    public static FileType Svg { get; } = new("SVG image", "svg");

    /// <summary>UTType.applicationBundle: on Windows a program (choosing Chrome).</summary>
    public static FileType Application { get; } = new("Programs", "exe");

    /// <summary>UTType(filenameExtension: "vaultexport").</summary>
    public static FileType VaultArchive { get; } = new("Vault archive", "vaultexport");

    /// <summary>Steam Desktop Authenticator account files.</summary>
    public static FileType MaFile { get; } = new("Steam authenticator file", "maFile");
}

/// <summary>NSOpenPanel's settings.</summary>
public sealed class OpenFileOptions
{
    public string? Title { get; init; }

    /// <summary>panel.message: shown as a line of text inside the dialog.</summary>
    public string? Message { get; init; }

    /// <summary>panel.prompt: the Open button's label.</summary>
    public string? OkLabel { get; init; }

    /// <summary>allowedContentTypes; empty allows every file.</summary>
    public IReadOnlyList<FileType> Types { get; init; } = [];

    public bool AllowsMultipleSelection { get; init; }
    public bool CanChooseFiles { get; init; } = true;
    public bool CanChooseDirectories { get; init; }
    public string? InitialFolder { get; init; }
}

/// <summary>NSSavePanel's settings.</summary>
public sealed class SaveFileOptions
{
    public string? Title { get; init; }
    public string? Message { get; init; }
    public string? OkLabel { get; init; }

    /// <summary>nameFieldStringValue.</summary>
    public string? FileName { get; init; }

    public IReadOnlyList<FileType> Types { get; init; } = [];
    public string? InitialFolder { get; init; }
}

/// <summary>
/// NSOpenPanel and NSSavePanel on the Windows file dialog (IFileOpenDialog / IFileSaveDialog), modal to the
/// owner window like <c>runModal()</c>. Files and folders together (the Import panel) is a file dialog with a
/// "Use this folder" button: Windows has no dialog that returns either. Cancelling returns an empty list or null.
/// </summary>
public static class FileDialogs
{
    internal const uint MessageControlId = 1;
    internal const uint FolderButtonId = 2;
    internal const string FolderButtonLabel = "Use this folder";

    /// <summary>Shows an open dialog and returns the chosen paths (empty when cancelled).</summary>
    public static IReadOnlyList<string> Open(Window? owner, OpenFileOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var dialog = (Interop.IFileOpenDialog)new Interop.FileOpenDialogClass();
        try
        {
            dialog.SetOptions(OpenFlags(options));
            if (options.Title is { } title) dialog.SetTitle(title);
            if (options.OkLabel is { } ok) dialog.SetOkButtonLabel(ok);
            if (options.CanChooseFiles) SetFilters((Interop.IFileDialog)dialog, options.Types);
            if (options.InitialFolder is { } folder && Interop.ItemFor(folder) is { } item) dialog.SetFolder(item);

            var customize = (Interop.IFileDialogCustomize)dialog;
            if (!string.IsNullOrEmpty(options.Message)) customize.AddText(MessageControlId, options.Message);
            var events = new DialogEvents(dialog);
            uint cookie = 0;
            var filesAndFolders = options.CanChooseFiles && options.CanChooseDirectories;
            if (filesAndFolders)
            {
                customize.AddPushButton(FolderButtonId, FolderButtonLabel);
                dialog.Advise(events, out cookie);
            }
            try
            {
                var hr = dialog.Show(OwnerHandle(owner));
                if (events.ChosenFolder is { } chosen) return [chosen];
                if (hr != 0) return [];
                dialog.GetResults(out var results);
                results.GetCount(out var count);
                var paths = new List<string>((int)count);
                for (uint i = 0; i < count; i++)
                {
                    results.GetItemAt(i, out var result);
                    if (Interop.PathOf(result) is { } path) paths.Add(path);
                }
                return paths;
            }
            finally
            {
                if (filesAndFolders) dialog.Unadvise(cookie);
            }
        }
        finally
        {
            _ = Marshal.FinalReleaseComObject(dialog);
        }
    }

    /// <summary>Shows a save dialog and returns the chosen path, or null when cancelled.</summary>
    public static string? Save(Window? owner, SaveFileOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var dialog = (Interop.IFileDialog)new Interop.FileSaveDialogClass();
        try
        {
            dialog.SetOptions(SaveFlags);
            if (options.Title is { } title) dialog.SetTitle(title);
            if (options.OkLabel is { } ok) dialog.SetOkButtonLabel(ok);
            SetFilters(dialog, options.Types);
            if (DefaultExtension(options.FileName, options.Types) is { } extension) dialog.SetDefaultExtension(extension);
            if (options.FileName is { } name) dialog.SetFileName(name);
            if (options.InitialFolder is { } folder && Interop.ItemFor(folder) is { } item) dialog.SetFolder(item);
            if (!string.IsNullOrEmpty(options.Message)) ((Interop.IFileDialogCustomize)dialog).AddText(MessageControlId, options.Message);
            if (dialog.Show(OwnerHandle(owner)) != 0) return null;
            dialog.GetResult(out var result);
            return Interop.PathOf(result);
        }
        finally
        {
            _ = Marshal.FinalReleaseComObject(dialog);
        }
    }

    internal const uint SaveFlags = Interop.FosOverwritePrompt | Interop.FosForceFileSystem | Interop.FosPathMustExist | Interop.FosNoReadOnlyReturn | Interop.FosNoChangeDir;

    /// <summary>The FOS_ flags for an open panel's settings.</summary>
    internal static uint OpenFlags(OpenFileOptions options)
    {
        var flags = Interop.FosForceFileSystem | Interop.FosPathMustExist | Interop.FosNoChangeDir;
        if (options.CanChooseFiles) flags |= Interop.FosFileMustExist;
        if (!options.CanChooseFiles && options.CanChooseDirectories) flags |= Interop.FosPickFolders;
        if (options.AllowsMultipleSelection) flags |= Interop.FosAllowMultiSelect;
        return flags;
    }

    /// <summary>The filter list: one entry per type, plus "All supported" first when there are several. Empty means no filter.</summary>
    internal static IReadOnlyList<(string Label, string Pattern)> Filters(IReadOnlyList<FileType> types)
    {
        var list = new List<(string, string)>();
        if (types.Count == 0) return list;
        if (types.Count > 1 && types.All(t => t.Extensions.Count > 0))
            list.Add(("All supported", string.Join(';', types.Select(t => t.Pattern))));
        list.AddRange(types.Select(t => (t.Label, t.Pattern)));
        return list;
    }

    /// <summary>The extension Windows appends when the name has none: the file name's own, or the first type's.</summary>
    internal static string? DefaultExtension(string? fileName, IReadOnlyList<FileType> types)
    {
        var own = fileName is null ? "" : System.IO.Path.GetExtension(fileName).TrimStart('.');
        if (own.Length > 0) return own;
        return types.FirstOrDefault(t => t.Extensions.Count > 0)?.Extensions[0].TrimStart('.');
    }

    private static void SetFilters(Interop.IFileDialog dialog, IReadOnlyList<FileType> types)
    {
        var filters = Filters(types);
        if (filters.Count == 0) return;
        var specs = filters.Select(f => new Interop.FilterSpec { Name = f.Label, Spec = f.Pattern }).ToArray();
        dialog.SetFileTypes((uint)specs.Length, specs);
        dialog.SetFileTypeIndex(1);
    }

    private static nint OwnerHandle(Window? owner) =>
        owner is null ? 0 : new WindowInteropHelper(owner).Handle;

    /// <summary>Handles the "Use this folder" button: takes the dialog's current folder and closes it.</summary>
    [ComVisible(true)]
    [ClassInterface(ClassInterfaceType.None)]
    private sealed class DialogEvents(Interop.IFileOpenDialog dialog) : Interop.IFileDialogEvents, Interop.IFileDialogControlEvents
    {
        public string? ChosenFolder { get; private set; }

        public int OnFileOk(nint pfd) => 0;
        public int OnFolderChanging(nint pfd, nint psiFolder) => 0;
        public int OnFolderChange(nint pfd) => 0;
        public int OnSelectionChange(nint pfd) => 0;
        public int OnShareViolation(nint pfd, nint psi, out int pResponse) { pResponse = 0; return 0; }
        public int OnTypeChange(nint pfd) => 0;
        public int OnOverwrite(nint pfd, nint psi, out int pResponse) { pResponse = 0; return 0; }

        public int OnItemSelected(nint pfdc, uint dwIDCtl, uint dwIDItem) => 0;
        public int OnCheckButtonToggled(nint pfdc, uint dwIDCtl, int bChecked) => 0;
        public int OnControlActivating(nint pfdc, uint dwIDCtl) => 0;

        public int OnButtonClicked(nint pfdc, uint dwIDCtl)
        {
            if (dwIDCtl != FolderButtonId) return 0;
            dialog.GetFolder(out var folder);
            ChosenFolder = Interop.PathOf(folder);
            if (ChosenFolder is not null) dialog.Close(0);
            return 0;
        }
    }

    /// <summary>The shell's file dialog COM interfaces (only the methods used, in vtable order).</summary>
    internal static class Interop
    {
        internal const uint FosOverwritePrompt = 0x2;
        internal const uint FosNoChangeDir = 0x8;
        internal const uint FosPickFolders = 0x20;
        internal const uint FosForceFileSystem = 0x40;
        internal const uint FosAllowMultiSelect = 0x200;
        internal const uint FosPathMustExist = 0x800;
        internal const uint FosFileMustExist = 0x1000;
        internal const uint FosNoReadOnlyReturn = 0x8000;
        private const uint SigdnFileSysPath = 0x80058000;

        [ComImport, Guid("DC1C5A9C-E88A-4DDE-A5A1-60F82A20AEF7")]
        internal class FileOpenDialogClass;

        [ComImport, Guid("C0B4E2F3-BA21-4773-8DBA-335EC946EB8B")]
        internal class FileSaveDialogClass;

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        internal struct FilterSpec
        {
            [MarshalAs(UnmanagedType.LPWStr)] public string Name;
            [MarshalAs(UnmanagedType.LPWStr)] public string Spec;
        }

        [ComImport, Guid("42F85136-DB7E-439C-85F1-E4075D135FC8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        internal interface IFileDialog
        {
            [PreserveSig] int Show(nint parent);
            void SetFileTypes(uint count, [In, MarshalAs(UnmanagedType.LPArray)] FilterSpec[] filters);
            void SetFileTypeIndex(uint index);
            void GetFileTypeIndex(out uint index);
            void Advise([MarshalAs(UnmanagedType.Interface)] IFileDialogEvents events, out uint cookie);
            void Unadvise(uint cookie);
            void SetOptions(uint options);
            void GetOptions(out uint options);
            void SetDefaultFolder(IShellItem item);
            void SetFolder(IShellItem item);
            void GetFolder(out IShellItem item);
            void GetCurrentSelection(out IShellItem item);
            void SetFileName([MarshalAs(UnmanagedType.LPWStr)] string name);
            void GetFileName([MarshalAs(UnmanagedType.LPWStr)] out string name);
            void SetTitle([MarshalAs(UnmanagedType.LPWStr)] string title);
            void SetOkButtonLabel([MarshalAs(UnmanagedType.LPWStr)] string label);
            void SetFileNameLabel([MarshalAs(UnmanagedType.LPWStr)] string label);
            void GetResult(out IShellItem item);
            void AddPlace(IShellItem item, int placement);
            void SetDefaultExtension([MarshalAs(UnmanagedType.LPWStr)] string extension);
            void Close(int hr);
        }

        [ComImport, Guid("D57C7288-D4AD-4768-BE02-9D969532D960"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        internal interface IFileOpenDialog
        {
            [PreserveSig] int Show(nint parent);
            void SetFileTypes(uint count, [In, MarshalAs(UnmanagedType.LPArray)] FilterSpec[] filters);
            void SetFileTypeIndex(uint index);
            void GetFileTypeIndex(out uint index);
            void Advise([MarshalAs(UnmanagedType.Interface)] IFileDialogEvents events, out uint cookie);
            void Unadvise(uint cookie);
            void SetOptions(uint options);
            void GetOptions(out uint options);
            void SetDefaultFolder(IShellItem item);
            void SetFolder(IShellItem item);
            void GetFolder(out IShellItem item);
            void GetCurrentSelection(out IShellItem item);
            void SetFileName([MarshalAs(UnmanagedType.LPWStr)] string name);
            void GetFileName([MarshalAs(UnmanagedType.LPWStr)] out string name);
            void SetTitle([MarshalAs(UnmanagedType.LPWStr)] string title);
            void SetOkButtonLabel([MarshalAs(UnmanagedType.LPWStr)] string label);
            void SetFileNameLabel([MarshalAs(UnmanagedType.LPWStr)] string label);
            void GetResult(out IShellItem item);
            void AddPlace(IShellItem item, int placement);
            void SetDefaultExtension([MarshalAs(UnmanagedType.LPWStr)] string extension);
            void Close(int hr);
            void SetClientGuid(ref Guid guid);
            void ClearClientData();
            void SetFilter(nint filter);
            void GetResults(out IShellItemArray items);
            void GetSelectedItems(out IShellItemArray items);
        }

        [ComImport, Guid("E6FDD21A-163F-4975-9C8C-A69F1BA37034"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        internal interface IFileDialogCustomize
        {
            void EnableOpenDropDown(uint id);
            void AddMenu(uint id, [MarshalAs(UnmanagedType.LPWStr)] string label);
            void AddPushButton(uint id, [MarshalAs(UnmanagedType.LPWStr)] string label);
            void AddComboBox(uint id);
            void AddRadioButtonList(uint id);
            void AddCheckButton(uint id, [MarshalAs(UnmanagedType.LPWStr)] string label, [MarshalAs(UnmanagedType.Bool)] bool isChecked);
            void AddEditBox(uint id, [MarshalAs(UnmanagedType.LPWStr)] string text);
            void AddSeparator(uint id);
            void AddText(uint id, [MarshalAs(UnmanagedType.LPWStr)] string text);
        }

        [ComImport, Guid("973510DB-7D7F-452B-8975-74A85828D354"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        internal interface IFileDialogEvents
        {
            [PreserveSig] int OnFileOk(nint pfd);
            [PreserveSig] int OnFolderChanging(nint pfd, nint psiFolder);
            [PreserveSig] int OnFolderChange(nint pfd);
            [PreserveSig] int OnSelectionChange(nint pfd);
            [PreserveSig] int OnShareViolation(nint pfd, nint psi, out int pResponse);
            [PreserveSig] int OnTypeChange(nint pfd);
            [PreserveSig] int OnOverwrite(nint pfd, nint psi, out int pResponse);
        }

        [ComImport, Guid("36116642-D713-4B97-9B83-7484A9D00433"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        internal interface IFileDialogControlEvents
        {
            [PreserveSig] int OnItemSelected(nint pfdc, uint dwIDCtl, uint dwIDItem);
            [PreserveSig] int OnButtonClicked(nint pfdc, uint dwIDCtl);
            [PreserveSig] int OnCheckButtonToggled(nint pfdc, uint dwIDCtl, int bChecked);
            [PreserveSig] int OnControlActivating(nint pfdc, uint dwIDCtl);
        }

        [ComImport, Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        internal interface IShellItem
        {
            void BindToHandler(nint pbc, ref Guid bhid, ref Guid riid, out nint ppv);
            void GetParent(out IShellItem parent);
            [PreserveSig] int GetDisplayName(uint sigdn, out nint name);
        }

        [ComImport, Guid("B63EA76D-1F85-456F-A19C-48159EFA858B"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        internal interface IShellItemArray
        {
            void BindToHandler(nint pbc, ref Guid bhid, ref Guid riid, out nint ppv);
            void GetPropertyStore(int flags, ref Guid riid, out nint ppv);
            void GetPropertyDescriptionList(nint keyType, ref Guid riid, out nint ppv);
            void GetAttributes(int flags, uint mask, out uint attributes);
            void GetCount(out uint count);
            void GetItemAt(uint index, out IShellItem item);
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
        private static extern int SHCreateItemFromParsingName(string path, nint pbc, ref Guid riid, [MarshalAs(UnmanagedType.Interface)] out IShellItem item);

        /// <summary>The file-system path of a shell item, or null for virtual items.</summary>
        internal static string? PathOf(IShellItem item)
        {
            if (item.GetDisplayName(SigdnFileSysPath, out var name) != 0 || name == 0) return null;
            try
            {
                return Marshal.PtrToStringUni(name);
            }
            finally
            {
                Marshal.FreeCoTaskMem(name);
            }
        }

        /// <summary>A shell item for an existing folder, or null.</summary>
        internal static IShellItem? ItemFor(string path)
        {
            if (!System.IO.Directory.Exists(path)) return null;
            var iid = typeof(IShellItem).GUID;
            return SHCreateItemFromParsingName(path, 0, ref iid, out var item) == 0 ? item : null;
        }
    }
}

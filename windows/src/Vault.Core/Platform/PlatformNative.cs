using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Vault.Core;

// Every Win32 declaration of the platform layer lives here, so that no other file of Vault.Core
// needs interop of its own. Structs hold only blittable fields (no bool, no char) and are passed
// by pointer; handles are SafeHandle types wherever the system gives us one to own.

/// <summary>A kernel object handle (process, thread, token, job, snapshot) closed with <c>CloseHandle</c>.</summary>
internal sealed class SafeKernelHandle : SafeHandleZeroOrMinusOneIsInvalid
{
    public SafeKernelHandle() : base(ownsHandle: true) { }

    public SafeKernelHandle(nint handle, bool ownsHandle) : base(ownsHandle) => SetHandle(handle);

    protected override bool ReleaseHandle() => PlatformNative.CloseHandle(handle);
}

/// <summary>Memory the system allocated with <c>LocalAlloc</c> (security descriptors, argument vectors).</summary>
internal sealed class SafeLocalMemoryHandle : SafeHandleZeroOrMinusOneIsInvalid
{
    public SafeLocalMemoryHandle() : base(ownsHandle: true) { }

    public SafeLocalMemoryHandle(nint memory) : base(ownsHandle: true) => SetHandle(memory);

    protected override bool ReleaseHandle() => PlatformNative.LocalFree(handle) == 0;
}

/// <summary>A <c>PROC_THREAD_ATTRIBUTE_LIST</c>: native memory that must be deleted, then freed.</summary>
internal sealed unsafe class SafeProcThreadAttributeList : SafeHandleZeroOrMinusOneIsInvalid
{
    private bool initialized;

    private SafeProcThreadAttributeList() : base(ownsHandle: true) { }

    public static SafeProcThreadAttributeList Create(int attributeCount)
    {
        nuint size = 0;
        // The sizing call always "fails" with ERROR_INSUFFICIENT_BUFFER and reports the size.
        _ = PlatformNative.InitializeProcThreadAttributeList(0, (uint)attributeCount, 0, ref size);
        if (size == 0) throw PlatformException.FromLastError("InitializeProcThreadAttributeList");
        var list = new SafeProcThreadAttributeList();
        try
        {
            list.SetHandle((nint)NativeMemory.AllocZeroed(size));
            if (!PlatformNative.InitializeProcThreadAttributeList(list.handle, (uint)attributeCount, 0, ref size))
                throw PlatformException.FromLastError("InitializeProcThreadAttributeList");
            list.initialized = true;
            return list;
        }
        catch
        {
            list.Dispose();
            throw;
        }
    }

    /// <summary><paramref name="value"/> must stay valid and unmoved until this list is disposed.</summary>
    public void Update(nuint attribute, void* value, nuint size)
    {
        if (!PlatformNative.UpdateProcThreadAttribute(handle, 0, attribute, value, size, 0, 0))
            throw PlatformException.FromLastError("UpdateProcThreadAttribute");
    }

    protected override bool ReleaseHandle()
    {
        if (initialized) PlatformNative.DeleteProcThreadAttributeList(handle);
        NativeMemory.Free((void*)handle);
        return true;
    }
}

internal static unsafe partial class PlatformNative
{
    // ---- Win32 error codes ----
    internal const int ErrorFileNotFound = 2;
    internal const int ErrorPathNotFound = 3;
    internal const int ErrorAccessDenied = 5;
    internal const int ErrorInvalidFunction = 1;
    internal const int ErrorNotSameDevice = 17;
    internal const int ErrorNoMoreFiles = 18;
    internal const int ErrorWriteFault = 29;
    internal const int ErrorSharingViolation = 32;
    internal const int ErrorLockViolation = 33;
    internal const int ErrorHandleEof = 38;
    internal const int ErrorNotSupported = 50;
    internal const int ErrorFileExists = 80;
    internal const int ErrorInvalidParameter = 87;
    internal const int ErrorBrokenPipe = 109;
    internal const int ErrorInsufficientBuffer = 122;
    internal const int ErrorInvalidName = 123;
    internal const int ErrorBadPathname = 161;
    internal const int ErrorAlreadyExists = 183;
    internal const int ErrorFileTooLarge = 223;
    internal const int ErrorDirectory = 267;
    internal const int ErrorOperationAborted = 995;
    internal const int ErrorIoPending = 997;
    internal const int ErrorNotFound = 1168;
    internal const int ErrorRetry = 1237;
    internal const int ErrorInvalidWindowHandle = 1400;
    internal const int ErrorTimeout = 1460;
    internal const int ErrorReparsePointEncountered = 4395;

    internal const int StatusInfoLengthMismatch = unchecked((int)0xC0000004);
    internal const int StatusBufferOverflow = unchecked((int)0x80000005);
    internal const int StatusBufferTooSmall = unchecked((int)0xC0000023);

    // ---- Files ----
    internal const uint GenericRead = 0x80000000;
    internal const uint GenericWrite = 0x40000000;
    internal const uint FileListDirectory = 0x0001;
    internal const uint FileAddFile = 0x0002;
    internal const uint FileReadAttributes = 0x0080;
    internal const uint FileWriteAttributes = 0x0100;
    internal const uint ReadControl = 0x00020000;
    internal const uint WriteDac = 0x00040000;
    internal const uint WriteOwner = 0x00080000;
    internal const uint Synchronize = 0x00100000;
    internal const uint FileShareRead = 1;
    internal const uint FileShareWrite = 2;
    internal const uint FileShareDelete = 4;
    internal const uint FileShareAll = FileShareRead | FileShareWrite | FileShareDelete;
    internal const uint CreateNew = 1;
    internal const uint OpenExisting = 3;
    internal const uint FileAttributeReadOnly = 0x1;
    internal const uint FileAttributeDirectory = 0x10;
    internal const uint FileAttributeNormal = 0x80;
    internal const uint FileAttributeReparsePoint = 0x400;
    internal const uint FileFlagOpenReparsePoint = 0x00200000;
    internal const uint FileFlagWriteThrough = 0x80000000;
    internal const uint DeleteAccess = 0x00010000;
    internal const int FileRenameInfoEx = 22;
    internal const uint FileRenameReplaceIfExists = 0x1;
    internal const uint FileRenamePosixSemantics = 0x2;
    internal const uint FileRenameIgnoreReadOnlyAttribute = 0x40;
    internal const uint FileFlagBackupSemantics = 0x02000000;
    internal const uint FileFlagSequentialScan = 0x08000000;
    internal const uint FileFlagNoBuffering = 0x20000000;
    internal const uint SecuritySqosPresent = 0x00100000; // with SECURITY_ANONYMOUS (0)
    internal const uint MoveFileReplaceExisting = 0x1;
    internal const uint MoveFileWriteThrough = 0x8;
    internal const uint DriveRemovable = 2;
    internal const uint DriveFixed = 3;
    internal const uint DriveRemote = 4;
    internal const uint DriveCdRom = 5;
    internal const uint DriveRamDisk = 6;
    internal const uint IoctlStorageQueryProperty = 0x002D1400;

    // ---- Security ----
    internal const int SeFileObject = 1;
    internal const uint OwnerSecurityInformation = 0x1;
    internal const uint DaclSecurityInformation = 0x4;
    internal const uint LabelSecurityInformation = 0x10;
    internal const uint ProtectedDaclSecurityInformation = 0x80000000;
    internal const uint TokenAssignPrimary = 0x0001;
    internal const uint TokenDuplicate = 0x0002;
    internal const uint TokenQuery = 0x0008;
    internal const uint TokenAdjustDefault = 0x0080;
    internal const uint TokenAdjustSessionId = 0x0100;
    internal const int TokenUser = 1;
    internal const int TokenGroups = 2;
    internal const uint SeGroupLogonId = 0xC0000000;
    internal const int TokenDefaultDacl = 6;
    internal const int TokenIntegrityLevel = 25;
    internal const uint DisableMaxPrivilege = 0x1;
    internal const uint SeGroupIntegrity = 0x20;
    internal const uint CredTypeGeneric = 1;
    internal const uint CredPersistLocalMachine = 2;

    // ---- Processes ----
    internal const uint ProcessTerminate = 0x0001;
    internal const uint ProcessQueryLimitedInformation = 0x1000;
    internal const uint HandleFlagInherit = 0x1;
    internal const uint DuplicateSameAccess = 0x2;
    internal const uint Th32csSnapProcess = 0x2;
    internal const uint StartfUseStdHandles = 0x100;
    internal const uint DetachedProcessFlag = 0x00000008;
    internal const uint CreateNewProcessGroup = 0x00000200;
    internal const uint CreateUnicodeEnvironment = 0x00000400;
    internal const uint CreateBreakawayFromJob = 0x01000000;
    internal const uint ExtendedStartupInfoPresent = 0x00080000;
    internal const uint CreateNoWindow = 0x08000000;
    internal const nuint ProcThreadAttributeHandleList = 0x00020002;
    internal const nuint ProcThreadAttributeJobList = 0x0002000D;
    internal const int JobObjectBasicUiRestrictions = 4;
    internal const int JobObjectExtendedLimitInformation = 9;
    internal const uint JobObjectLimitActiveProcess = 0x0008;
    internal const uint JobObjectLimitDieOnUnhandledException = 0x0400;
    internal const uint JobObjectLimitBreakawayOk = 0x0800;
    internal const uint JobObjectLimitSilentBreakawayOk = 0x1000;
    internal const uint JobObjectLimitKillOnJobClose = 0x2000;
    internal const uint JobObjectUiLimitAll = 0xFF;
    internal const int ProcessBasicInformationClass = 0;
    internal const int ProcessCommandLineInformationClass = 60;
    internal const uint WaitObject0 = 0;
    internal const uint WaitTimeout = 258;
    internal const uint WaitFailed = 0xFFFFFFFF;
    internal const uint Infinite = 0xFFFFFFFF;

    // ---- Windows and messages ----
    internal const uint WmClose = 0x0010;
    internal const uint WmQueryEndSession = 0x0011;
    internal const uint WmEndSession = 0x0016;
    internal const uint SmtoBlock = 0x0001;
    internal const uint SmtoAbortIfHung = 0x0002;
    internal const uint SmtoErrorOnExit = 0x0020;

    [StructLayout(LayoutKind.Sequential)]
    internal struct SecurityAttributes
    {
        public uint Length;
        public nint SecurityDescriptor;
        public int InheritHandle;
    }

    // WIN32_FILE_ATTRIBUTE_DATA. A FILETIME is two DWORDs (4-byte alignment), so the times are
    // declared as pairs: an 8-byte field would be padded differently.
    [StructLayout(LayoutKind.Sequential)]
    internal struct FileAttributeDataRaw
    {
        public uint FileAttributes;
        public uint CreationTimeLow, CreationTimeHigh;
        public uint LastAccessTimeLow, LastAccessTimeHigh;
        public uint LastWriteTimeLow, LastWriteTimeHigh;
        public uint FileSizeHigh;
        public uint FileSizeLow;
    }

    /// <summary>FILE_RENAME_INFO: this header, then the rest of the new name's characters.</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct FileRenameInformation
    {
        internal uint Flags;
        internal nint RootDirectory;
        internal uint FileNameLength; // in bytes, without a terminator
        internal char FileName;       // the first character
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct ByHandleFileInformation
    {
        public uint FileAttributes;
        public uint CreationTimeLow, CreationTimeHigh;
        public uint LastAccessTimeLow, LastAccessTimeHigh;
        public uint LastWriteTimeLow, LastWriteTimeHigh;
        public uint VolumeSerialNumber;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh;
        public uint FileIndexLow;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct StartupInfo
    {
        public uint Size;
        public nint Reserved;
        public nint Desktop;
        public nint Title;
        public uint X, Y, XSize, YSize, XCountChars, YCountChars, FillAttribute, Flags;
        public ushort ShowWindow;
        public ushort ReservedSize2;
        public nint Reserved2;
        public nint StdInput, StdOutput, StdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct StartupInfoEx
    {
        public StartupInfo StartupInfo;
        public nint AttributeList;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct ProcessInformation
    {
        public nint Process;
        public nint Thread;
        public uint ProcessId;
        public uint ThreadId;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct JobObjectBasicLimitInformation
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public nuint MinimumWorkingSetSize;
        public nuint MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public nuint Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct IoCounters
    {
        public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount;
        public ulong ReadTransferCount, WriteTransferCount, OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct JobObjectExtendedLimitInformationData
    {
        public JobObjectBasicLimitInformation BasicLimitInformation;
        public IoCounters IoInfo;
        public nuint ProcessMemoryLimit;
        public nuint JobMemoryLimit;
        public nuint PeakProcessMemoryUsed;
        public nuint PeakJobMemoryUsed;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct ProcessEntry32
    {
        public uint Size;
        public uint Usage;
        public uint ProcessId;
        public nuint DefaultHeapId;
        public uint ModuleId;
        public uint Threads;
        public uint ParentProcessId;
        public int PriorityClassBase;
        public uint Flags;
        public fixed ushort ExeFile[260];
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct ProcessBasicInformation
    {
        public int ExitStatus;
        public nint PebBaseAddress;
        public nuint AffinityMask;
        public int BasePriority;
        public nuint UniqueProcessId;
        public nuint InheritedFromUniqueProcessId;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct UnicodeString
    {
        public ushort Length;
        public ushort MaximumLength;
        public nint Buffer;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct SidAndAttributes
    {
        public nint Sid;
        public uint Attributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Credential
    {
        public uint Flags;
        public uint Type;
        public nint TargetName;
        public nint Comment;
        public uint LastWrittenLow, LastWrittenHigh;
        public uint CredentialBlobSize;
        public nint CredentialBlob;
        public uint Persist;
        public uint AttributeCount;
        public nint Attributes;
        public nint TargetAlias;
        public nint UserName;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct LastInputInfo
    {
        public uint Size;
        public uint Time;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct StoragePropertyQuery
    {
        public uint PropertyId;
        public uint QueryType;
        public uint AdditionalParameters;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct StorageDeviceDescriptor
    {
        public uint Version;
        public uint Size;
        public byte DeviceType;
        public byte DeviceTypeModifier;
        public byte RemovableMedia;
        public byte CommandQueueing;
        public uint VendorIdOffset;
        public uint ProductIdOffset;
        public uint ProductRevisionOffset;
        public uint SerialNumberOffset;
        public int BusType;
        public uint RawPropertiesLength;
    }

    /// <summary>
    /// The path as the wide Win32 functions need it: absolute, and with the <c>\\?\</c> prefix when it
    /// is too long for the classic 260-character limit. Throws <see cref="ArgumentException"/> for an
    /// empty path or one that contains a NUL character.
    /// </summary>
    internal static string ExtendedPath(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        var full = Path.GetFullPath(path);
        if (full.Length < 240 || full.StartsWith(@"\\?\", StringComparison.Ordinal) || full.StartsWith(@"\\.\", StringComparison.Ordinal))
            return full;
        return full.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + full[2..] : @"\\?\" + full;
    }

    /// <summary>FILETIME (100 ns ticks since 1601, UTC) as a date. The conversion is exact.</summary>
    internal static DateTimeOffset FromFileTime(long fileTime) => new(DateTime.FromFileTimeUtc(fileTime));

    // ---- kernel32 ----

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool CloseHandle(nint handle);

    [LibraryImport("kernel32.dll")]
    internal static partial nint LocalFree(nint memory);

    [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    internal static partial SafeFileHandle CreateFileW(string fileName, uint desiredAccess, uint shareMode, SecurityAttributes* securityAttributes,
        uint creationDisposition, uint flagsAndAttributes, nint templateFile);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool WriteFile(SafeHandle file, byte* buffer, uint bytesToWrite, uint* bytesWritten, NativeOverlapped* overlapped);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool ReadFile(SafeHandle file, byte* buffer, uint bytesToRead, uint* bytesRead, NativeOverlapped* overlapped);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool FlushFileBuffers(SafeHandle file);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool GetFileSizeEx(SafeHandle file, out long size);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool CancelIoEx(SafeHandle file, NativeOverlapped* overlapped);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool GetOverlappedResult(SafeHandle file, NativeOverlapped* overlapped, out uint bytesTransferred, [MarshalAs(UnmanagedType.Bool)] bool wait);

    [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool CreateHardLinkW(string newFileName, string existingFileName, nint securityAttributes);

    [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool MoveFileExW(string existingFileName, string newFileName, uint flags);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool SetFileInformationByHandle(SafeHandle file, int informationClass, void* information, uint size);

    [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool DeleteFileW(string fileName);

    [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool GetFileAttributesExW(string fileName, int infoLevel, FileAttributeDataRaw* information);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool GetFileInformationByHandle(SafeHandle file, ByHandleFileInformation* information);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    internal static partial uint GetFinalPathNameByHandleW(SafeHandle file, char* path, uint pathLength, uint flags);

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16)]
    internal static partial uint GetDriveTypeW(string rootPathName);

    internal const uint FileReadOnlyVolume = 0x00080000;

    [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool GetVolumeInformationW(string rootPathName, char* volumeName, uint volumeNameSize, uint* serialNumber,
        uint* maximumComponentLength, uint* fileSystemFlags, char* fileSystemName, uint fileSystemNameSize);

    [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool GetVolumePathNameW(string fileName, char* volumePathName, uint bufferLength);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool DeviceIoControl(SafeHandle device, uint controlCode, void* inBuffer, uint inBufferSize, void* outBuffer, uint outBufferSize,
        out uint bytesReturned, nint overlapped);

    [LibraryImport("kernel32.dll")]
    internal static partial nint GetCurrentProcess();

    [LibraryImport("kernel32.dll")]
    internal static partial void GetSystemTimePreciseAsFileTime(out long fileTime);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    internal static partial SafeKernelHandle OpenProcess(uint desiredAccess, [MarshalAs(UnmanagedType.Bool)] bool inheritHandle, uint processId);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    internal static partial uint GetProcessId(SafeHandle process);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool GetProcessTimes(SafeHandle process, out long creationTime, out long exitTime, out long kernelTime, out long userTime);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool GetExitCodeProcess(SafeHandle process, out uint exitCode);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool TerminateProcess(SafeHandle process, uint exitCode);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool QueryFullProcessImageNameW(SafeHandle process, uint flags, char* exeName, ref uint size);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    internal static partial SafeKernelHandle CreateToolhelp32Snapshot(uint flags, uint processId);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool Process32FirstW(SafeHandle snapshot, ProcessEntry32* entry);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool Process32NextW(SafeHandle snapshot, ProcessEntry32* entry);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    internal static partial SafeKernelHandle CreateJobObjectW(nint jobAttributes, nint name);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool SetInformationJobObject(SafeHandle job, int informationClass, void* information, uint informationLength);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool QueryInformationJobObject(SafeHandle job, int informationClass, void* information, uint informationLength, uint* returnLength);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool TerminateJobObject(SafeHandle job, uint exitCode);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool IsProcessInJob(nint process, nint job, out int result);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool IsProcessInJob(SafeHandle process, nint job, out int result);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool InitializeProcThreadAttributeList(nint attributeList, uint attributeCount, uint flags, ref nuint size);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool UpdateProcThreadAttribute(nint attributeList, uint flags, nuint attribute, void* value, nuint size, nint previousValue, nint returnSize);

    [LibraryImport("kernel32.dll")]
    internal static partial void DeleteProcThreadAttributeList(nint attributeList);

    [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool CreateProcessW(string applicationName, char* commandLine, nint processAttributes, nint threadAttributes,
        [MarshalAs(UnmanagedType.Bool)] bool inheritHandles, uint creationFlags, char* environment, string? currentDirectory,
        StartupInfo* startupInfo, ProcessInformation* processInformation);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool SetHandleInformation(SafeHandle handle, uint mask, uint flags);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool DuplicateHandle(nint sourceProcess, SafeHandle source, nint targetProcess, out nint target, uint desiredAccess,
        [MarshalAs(UnmanagedType.Bool)] bool inheritHandle, uint options);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    internal static partial uint WaitForSingleObject(SafeHandle handle, uint milliseconds);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    internal static partial uint WaitForMultipleObjects(uint count, nint* handles, [MarshalAs(UnmanagedType.Bool)] bool waitAll, uint milliseconds);

    // ---- advapi32 ----

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool OpenProcessToken(nint process, uint desiredAccess, out SafeKernelHandle token);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool OpenProcessToken(SafeHandle process, uint desiredAccess, out SafeKernelHandle token);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool GetTokenInformation(SafeHandle token, int informationClass, void* information, uint informationLength, out uint returnLength);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool SetTokenInformation(SafeHandle token, int informationClass, void* information, uint informationLength);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool CreateRestrictedToken(SafeHandle existingToken, uint flags, uint disableSidCount, nint sidsToDisable,
        uint deletePrivilegeCount, nint privilegesToDelete, uint restrictedSidCount, nint sidsToRestrict, out SafeKernelHandle newToken);

    [LibraryImport("advapi32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool CreateProcessAsUserW(SafeHandle token, string applicationName, char* commandLine, nint processAttributes, nint threadAttributes,
        [MarshalAs(UnmanagedType.Bool)] bool inheritHandles, uint creationFlags, char* environment, string? currentDirectory,
        StartupInfo* startupInfo, ProcessInformation* processInformation);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    internal static partial uint GetLengthSid(nint sid);

    [LibraryImport("advapi32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool ConvertStringSecurityDescriptorToSecurityDescriptorW(string stringSecurityDescriptor, uint revision,
        out SafeLocalMemoryHandle securityDescriptor, nint securityDescriptorSize);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool ConvertSecurityDescriptorToStringSecurityDescriptorW(nint securityDescriptor, uint revision, uint securityInformation,
        out SafeLocalMemoryHandle stringSecurityDescriptor, nint stringSecurityDescriptorLength);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool GetSecurityDescriptorDacl(nint securityDescriptor, out int present, out nint dacl, out int defaulted);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool GetSecurityDescriptorSacl(nint securityDescriptor, out int present, out nint sacl, out int defaulted);

    [LibraryImport("advapi32.dll")]
    internal static partial uint GetSecurityDescriptorLength(nint securityDescriptor);

    /// <summary>Returns a Win32 error code (0 on success), not a BOOL.</summary>
    [LibraryImport("advapi32.dll")]
    internal static partial uint GetSecurityInfo(SafeHandle handle, int objectType, uint securityInformation, nint* owner, nint* group, nint* dacl, nint* sacl,
        out SafeLocalMemoryHandle securityDescriptor);

    /// <summary>Returns a Win32 error code (0 on success), not a BOOL.</summary>
    [LibraryImport("advapi32.dll")]
    internal static partial uint SetSecurityInfo(SafeHandle handle, int objectType, uint securityInformation, nint owner, nint group, nint dacl, nint sacl);

    [LibraryImport("advapi32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool CredReadW(string targetName, uint type, uint flags, out nint credential);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool CredWriteW(Credential* credential, uint flags);

    [LibraryImport("advapi32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool CredDeleteW(string targetName, uint type, uint flags);

    [LibraryImport("advapi32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool CredEnumerateW(string? filter, uint flags, out uint count, out nint credentials);

    [LibraryImport("advapi32.dll")]
    internal static partial void CredFree(nint buffer);

    // ---- ntdll ----

    /// <summary>Returns an NTSTATUS.</summary>
    [LibraryImport("ntdll.dll")]
    internal static partial int NtQueryInformationProcess(SafeHandle process, int informationClass, void* information, uint informationLength, out uint returnLength);

    // ---- shell32 ----

    [LibraryImport("shell32.dll", SetLastError = true)]
    internal static partial nint CommandLineToArgvW(char* commandLine, out int argumentCount);

    // ---- user32 ----

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool EnumWindows(delegate* unmanaged[Stdcall]<nint, nint, int> callback, nint parameter);

    [LibraryImport("user32.dll")]
    internal static partial uint GetWindowThreadProcessId(nint window, out uint processId);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool IsWindowVisible(nint window);

    [LibraryImport("user32.dll")]
    internal static partial int GetClassNameW(nint window, char* className, int maxCount);

    [LibraryImport("user32.dll")]
    internal static partial nint GetForegroundWindow();

    [LibraryImport("user32.dll", SetLastError = true)]
    internal static partial nint SendMessageTimeoutW(nint window, uint message, nuint wParam, nint lParam, uint flags, uint timeout, out nuint result);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool SendNotifyMessageW(nint window, uint message, nuint wParam, nint lParam);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool PostMessageW(nint window, uint message, nuint wParam, nint lParam);

    [LibraryImport("user32.dll")]
    internal static partial uint GetClipboardSequenceNumber();

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool GetLastInputInfo(LastInputInfo* info);
}

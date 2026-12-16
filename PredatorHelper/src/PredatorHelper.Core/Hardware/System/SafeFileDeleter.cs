using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace PredatorHelper.Core.Hardware.System;

public enum DeleteOutcome
{
    Deleted,

    /// <summary>Another program has it open, or it's protected.</summary>
    InUse,

    /// <summary>A folder that still has files in it.</summary>
    NotEmpty,

    /// <summary>Already gone.</summary>
    NotFound,

    /// <summary>
    /// Not deleted on purpose: a link, or something that turned out to live outside the folder being cleaned
    /// (a folder swapped for a link while the cleanup ran).
    /// </summary>
    Refused,
}

/// <summary>Deletes single files and empty folders, but only ones that really are inside a given folder.</summary>
public interface ISafeFileDeleter
{
    /// <summary>
    /// The folder's real location with every link resolved, or null when it doesn't exist or is itself a link.
    /// </summary>
    string? ResolveRoot(string directory);

    /// <param name="path">File or folder to delete.</param>
    /// <param name="resolvedRoot">A folder from <see cref="ResolveRoot"/>; anything not inside it is refused.</param>
    /// <param name="isDirectory">What the caller expects <paramref name="path"/> to be.</param>
    DeleteOutcome Delete(string path, string resolvedRoot, bool isDirectory);
}

/// <summary>
/// PredatorHelper runs as administrator, while the folders it cleans belong to the signed-in user and any
/// program the user runs can change them. A plain delete by path would follow a folder that was swapped for
/// a link at the last moment and could remove Windows files. So every item is opened first without following
/// a link at the end of its path, the opened item's real location is checked to be inside the folder being
/// cleaned, and only then is that same open item marked for deletion. Files another program has open are
/// left alone.
/// </summary>
public sealed class SafeFileDeleter : ISafeFileDeleter
{
    private const uint DeleteAccess = 0x00010000;
    private const uint FileReadAttributes = 0x0080;
    private const uint Synchronize = 0x00100000;
    private const uint FileShareAll = 0x1 | 0x2 | 0x4;
    private const uint OpenExisting = 3;
    private const uint FileFlagBackupSemantics = 0x02000000;
    private const uint FileFlagOpenReparsePoint = 0x00200000;
    private const uint FileAttributeDirectory = 0x10;
    private const uint FileAttributeReparsePoint = 0x400;

    private const int FileBasicInfoClass = 0;
    private const int FileDispositionInfoClass = 4;
    private const int FileDispositionInfoExClass = 21;
    private const uint DispositionDelete = 0x1;
    private const uint DispositionPosixSemantics = 0x2;
    private const uint DispositionIgnoreReadonly = 0x10;

    private const int ErrorFileNotFound = 2;
    private const int ErrorPathNotFound = 3;
    private const int ErrorAccessDenied = 5;
    private const int ErrorSharingViolation = 32;
    private const int ErrorLockViolation = 33;
    private const int ErrorInvalidParameter = 87;
    private const int ErrorDirNotEmpty = 145;
    private const int ErrorNotSupported = 50;

    public static readonly SafeFileDeleter Instance = new();

    public string? ResolveRoot(string directory)
    {
        using SafeFileHandle handle = Open(directory, FileReadAttributes | Synchronize);
        if (handle.IsInvalid)
        {
            return null;
        }

        if (!TryGetAttributes(handle, out uint attributes) ||
            (attributes & FileAttributeReparsePoint) != 0 ||
            (attributes & FileAttributeDirectory) == 0)
        {
            return null;
        }

        return FinalPath(handle);
    }

    public DeleteOutcome Delete(string path, string resolvedRoot, bool isDirectory)
    {
        using SafeFileHandle handle = Open(path, DeleteAccess | FileReadAttributes | Synchronize);
        if (handle.IsInvalid)
        {
            return Marshal.GetLastPInvokeError() switch
            {
                ErrorFileNotFound or ErrorPathNotFound => DeleteOutcome.NotFound,
                _ => DeleteOutcome.InUse,
            };
        }

        if (!TryGetAttributes(handle, out uint attributes) ||
            (attributes & FileAttributeReparsePoint) != 0 ||
            ((attributes & FileAttributeDirectory) != 0) != isDirectory)
        {
            return DeleteOutcome.Refused;
        }

        string? finalPath = FinalPath(handle);
        if (finalPath is null || !IsStrictlyInside(finalPath, resolvedRoot))
        {
            return DeleteOutcome.Refused;
        }

        if (MarkForDeletion(handle))
        {
            return DeleteOutcome.Deleted;
        }

        return Marshal.GetLastPInvokeError() switch
        {
            ErrorDirNotEmpty => DeleteOutcome.NotEmpty,
            ErrorFileNotFound or ErrorPathNotFound => DeleteOutcome.NotFound,
            ErrorAccessDenied or ErrorSharingViolation or ErrorLockViolation => DeleteOutcome.InUse,
            _ => DeleteOutcome.InUse,
        };
    }

    /// <summary>True when <paramref name="path"/> is below <paramref name="root"/> (not the root itself).</summary>
    internal static bool IsStrictlyInside(string path, string root)
    {
        string trimmedRoot = root.TrimEnd('\\');
        return path.Length > trimmedRoot.Length + 1 &&
            path.StartsWith(trimmedRoot, StringComparison.OrdinalIgnoreCase) &&
            path[trimmedRoot.Length] == '\\';
    }

    private static SafeFileHandle Open(string path, uint access) =>
        NativeMethods.CreateFileW(
            path,
            access,
            FileShareAll,
            IntPtr.Zero,
            OpenExisting,
            FileFlagBackupSemantics | FileFlagOpenReparsePoint,
            IntPtr.Zero);

    private static unsafe bool TryGetAttributes(SafeFileHandle handle, out uint attributes)
    {
        FileBasicInfo info;
        if (!NativeMethods.GetFileInformationByHandleEx(handle, FileBasicInfoClass, &info, (uint)sizeof(FileBasicInfo)))
        {
            attributes = 0;
            return false;
        }

        attributes = info.FileAttributes;
        return true;
    }

    private static string? FinalPath(SafeFileHandle handle)
    {
        var buffer = new char[1024];
        while (true)
        {
            uint length = NativeMethods.GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Length, 0);
            if (length == 0)
            {
                return null;
            }

            if (length < buffer.Length)
            {
                return new string(buffer, 0, (int)length);
            }

            if (length > 32_768)
            {
                return null;
            }

            buffer = new char[length + 1];
        }
    }

    private static unsafe bool MarkForDeletion(SafeFileHandle handle)
    {
        // POSIX semantics remove the name at once even if another program still has the item open with
        // delete sharing, and read-only files don't need their attribute cleared first.
        uint flags = DispositionDelete | DispositionPosixSemantics | DispositionIgnoreReadonly;
        if (NativeMethods.SetFileInformationByHandle(handle, FileDispositionInfoExClass, &flags, sizeof(uint)))
        {
            return true;
        }

        int error = Marshal.GetLastPInvokeError();
        if (error is not (ErrorInvalidParameter or ErrorNotSupported))
        {
            Marshal.SetLastPInvokeError(error);
            return false;
        }

        // File systems without the extended form (FAT, older Windows).
        byte deleteFile = 1;
        return NativeMethods.SetFileInformationByHandle(handle, FileDispositionInfoClass, &deleteFile, sizeof(byte));
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileBasicInfo
    {
        public long CreationTime;
        public long LastAccessTime;
        public long LastWriteTime;
        public long ChangeTime;
        public uint FileAttributes;
    }

    private static class NativeMethods
    {
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
        public static extern SafeFileHandle CreateFileW(
            string lpFileName,
            uint dwDesiredAccess,
            uint dwShareMode,
            IntPtr lpSecurityAttributes,
            uint dwCreationDisposition,
            uint dwFlagsAndAttributes,
            IntPtr hTemplateFile);

        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern unsafe bool GetFileInformationByHandleEx(SafeFileHandle hFile, int fileInformationClass, void* lpFileInformation, uint dwBufferSize);

        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern unsafe bool SetFileInformationByHandle(SafeFileHandle hFile, int fileInformationClass, void* lpFileInformation, uint dwBufferSize);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
        public static extern uint GetFinalPathNameByHandleW(SafeFileHandle hFile, [Out] char[] lpszFilePath, uint cchFilePath, uint dwFlags);
    }
}

public readonly record struct RecycleBinContents(long Bytes, long Items);

/// <summary>The signed-in user's Recycle Bin on every drive.</summary>
public interface IRecycleBin
{
    HardwareResult<RecycleBinContents> Query();

    /// <summary>Empties it for good, without Windows' own confirmation (the caller asks first).</summary>
    HardwareResult Empty();
}

/// <summary>A Recycle Bin that is always empty (tests, simulation defaults).</summary>
public sealed class EmptyRecycleBin : IRecycleBin
{
    public static readonly EmptyRecycleBin Instance = new();

    public HardwareResult<RecycleBinContents> Query() => HardwareResult<RecycleBinContents>.Ok(new RecycleBinContents(0, 0));

    public HardwareResult Empty() => HardwareResult.Ok();
}

public sealed class WindowsRecycleBin : IRecycleBin
{
    private const uint NoConfirmation = 0x1;
    private const uint NoProgressUi = 0x2;
    private const uint NoSound = 0x4;
    private const int EmptyBinHresult = unchecked((int)0x8000FFFF);

    public HardwareResult<RecycleBinContents> Query()
    {
        var info = new ShQueryRbInfo { cbSize = (uint)Marshal.SizeOf<ShQueryRbInfo>() };
        int hr = NativeMethods.SHQueryRecycleBinW(null, ref info);
        return hr >= 0
            ? HardwareResult<RecycleBinContents>.Ok(new RecycleBinContents(info.i64Size, info.i64NumItems))
            : HardwareResult<RecycleBinContents>.Fail(HardwareStatus.Unavailable, $"Windows couldn't read the Recycle Bin (0x{hr:X8}).");
    }

    public HardwareResult Empty()
    {
        int hr = NativeMethods.SHEmptyRecycleBinW(IntPtr.Zero, null, NoConfirmation | NoProgressUi | NoSound);

        // Windows answers E_UNEXPECTED when the bin was already empty.
        return hr >= 0 || hr == EmptyBinHresult
            ? HardwareResult.Ok()
            : HardwareResult.Fail(HardwareStatus.Unavailable, Marshal.GetExceptionForHR(hr)?.Message ?? $"Windows couldn't empty the Recycle Bin (0x{hr:X8}).");
    }

    // shellapi.h packs its structures to 8 bytes on 64-bit Windows, so this is the natural layout there.
    [StructLayout(LayoutKind.Sequential)]
    private struct ShQueryRbInfo
    {
        public uint cbSize;
        public long i64Size;
        public long i64NumItems;
    }

    private static class NativeMethods
    {
        [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        public static extern int SHQueryRecycleBinW(string? pszRootPath, ref ShQueryRbInfo pSHQueryRBInfo);

        [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        public static extern int SHEmptyRecycleBinW(IntPtr hwnd, string? pszRootPath, uint dwFlags);
    }
}

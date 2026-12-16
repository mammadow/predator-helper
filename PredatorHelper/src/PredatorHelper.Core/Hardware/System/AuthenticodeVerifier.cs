using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace PredatorHelper.Core.Hardware.System;

/// <summary>
/// Checks a file's Windows signature the way Explorer and PowerShell's Get-AuthenticodeSignature do: a
/// signature inside the file, or, for files a driver package installs, a signed Windows catalog that lists
/// the file's hash. Revocation isn't looked up online, so the check never waits for the network.
/// </summary>
internal static unsafe class AuthenticodeVerifier
{
    private const uint WtdUiNone = 2;
    private const uint WtdRevokeNone = 0;
    private const uint WtdChoiceFile = 1;
    private const uint WtdChoiceCatalog = 2;
    private const uint WtdStateActionVerify = 1;
    private const uint WtdStateActionClose = 2;
    private const uint WtdRevocationCheckNone = 0x10;
    private const uint WtdCacheOnlyUrlRetrieval = 0x1000;
    private const int MaxHashBytes = 64;

    // WINTRUST_ACTION_GENERIC_VERIFY_V2
    private static readonly Guid GenericVerifyV2 = new("00AAC56B-CD44-11d0-8CC2-00C04FC295EE");

    /// <returns>Null when the file is validly signed; otherwise why it isn't.</returns>
    public static string? Verify(string path)
    {
        if (!File.Exists(path))
        {
            return "The file doesn't exist.";
        }

        int embedded = VerifyEmbedded(path);
        if (embedded == 0)
        {
            return null;
        }

        int catalog = VerifyThroughCatalog(path);
        if (catalog == 0)
        {
            return null;
        }

        int reported = catalog != -1 ? catalog : embedded;
        return $"The file has no valid Windows signature (0x{reported:X8}).";
    }

    private static int VerifyEmbedded(string path)
    {
        fixed (char* filePath = path)
        {
            var file = new WintrustFileInfo
            {
                cbStruct = (uint)sizeof(WintrustFileInfo),
                pcwszFilePath = filePath,
            };

            return RunWinVerifyTrust(WtdChoiceFile, &file);
        }
    }

    /// <returns>0 when a catalog vouches for the file, -1 when no catalog lists it, else the WinVerifyTrust error.</returns>
    private static int VerifyThroughCatalog(string path)
    {
        int lastError = -1;

        // Newer catalogs list SHA-256 hashes, older ones SHA-1 (a null algorithm).
        foreach (string? algorithm in new[] { "SHA256", null })
        {
            if (!NativeMethods.CryptCATAdminAcquireContext2(out IntPtr admin, IntPtr.Zero, algorithm, IntPtr.Zero, 0))
            {
                continue;
            }

            try
            {
                using SafeFileHandle file = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                byte[]? hash = HashForCatalog(admin, file);
                if (hash is null)
                {
                    continue;
                }

                IntPtr catalogInfo = NativeMethods.CryptCATAdminEnumCatalogFromHash(admin, hash, (uint)hash.Length, 0, IntPtr.Zero);
                if (catalogInfo == IntPtr.Zero)
                {
                    continue;
                }

                try
                {
                    var info = new CatalogInfo { cbStruct = (uint)sizeof(CatalogInfo) };
                    if (!NativeMethods.CryptCATCatalogInfoFromContext(catalogInfo, &info, 0))
                    {
                        continue;
                    }

                    string catalogPath = new(info.wszCatalogFile);
                    int result = VerifyCatalogMember(catalogPath, path, file, hash, admin);
                    if (result == 0)
                    {
                        return 0;
                    }

                    lastError = result;
                }
                finally
                {
                    NativeMethods.CryptCATAdminReleaseCatalogContext(admin, catalogInfo, 0);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return -1;
            }
            finally
            {
                NativeMethods.CryptCATAdminReleaseContext(admin, 0);
            }
        }

        return lastError;
    }

    private static byte[]? HashForCatalog(IntPtr admin, SafeFileHandle file)
    {
        uint size = MaxHashBytes;
        byte[] buffer = new byte[MaxHashBytes];
        if (!NativeMethods.CryptCATAdminCalcHashFromFileHandle2(admin, file, ref size, buffer, 0) || size == 0 || size > MaxHashBytes)
        {
            return null;
        }

        return buffer[..(int)size];
    }

    private static int VerifyCatalogMember(string catalogPath, string memberPath, SafeFileHandle file, byte[] hash, IntPtr admin)
    {
        // The catalog lists each member under its hash, written as upper-case hex.
        string memberTag = Convert.ToHexString(hash);
        bool addedRef = false;
        try
        {
            file.DangerousAddRef(ref addedRef);
            fixed (char* catalog = catalogPath)
            fixed (char* tag = memberTag)
            fixed (char* member = memberPath)
            fixed (byte* hashBytes = hash)
            {
                var info = new WintrustCatalogInfo
                {
                    cbStruct = (uint)sizeof(WintrustCatalogInfo),
                    pcwszCatalogFilePath = catalog,
                    pcwszMemberTag = tag,
                    pcwszMemberFilePath = member,
                    hMemberFile = file.DangerousGetHandle(),
                    pbCalculatedFileHash = hashBytes,
                    cbCalculatedFileHash = (uint)hash.Length,
                    hCatAdmin = admin,
                };

                return RunWinVerifyTrust(WtdChoiceCatalog, &info);
            }
        }
        finally
        {
            if (addedRef)
            {
                file.DangerousRelease();
            }
        }
    }

    private static int RunWinVerifyTrust(uint unionChoice, void* union)
    {
        var data = new WintrustData
        {
            cbStruct = (uint)sizeof(WintrustData),
            dwUIChoice = WtdUiNone,
            fdwRevocationChecks = WtdRevokeNone,
            dwUnionChoice = unionChoice,
            pUnion = union,
            dwStateAction = WtdStateActionVerify,
            dwProvFlags = WtdRevocationCheckNone | WtdCacheOnlyUrlRetrieval,
        };

        Guid action = GenericVerifyV2;
        int result = NativeMethods.WinVerifyTrust(new IntPtr(-1), &action, &data);

        // Release the state WinVerifyTrust kept for the verify call.
        data.dwStateAction = WtdStateActionClose;
        _ = NativeMethods.WinVerifyTrust(new IntPtr(-1), &action, &data);
        return result;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WintrustFileInfo
    {
        public uint cbStruct;
        public char* pcwszFilePath;
        public IntPtr hFile;
        public Guid* pgKnownSubject;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WintrustCatalogInfo
    {
        public uint cbStruct;
        public uint dwCatalogVersion;
        public char* pcwszCatalogFilePath;
        public char* pcwszMemberTag;
        public char* pcwszMemberFilePath;
        public IntPtr hMemberFile;
        public byte* pbCalculatedFileHash;
        public uint cbCalculatedFileHash;
        public IntPtr pcCatalogContext;
        public IntPtr hCatAdmin;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WintrustData
    {
        public uint cbStruct;
        public IntPtr pPolicyCallbackData;
        public IntPtr pSIPClientData;
        public uint dwUIChoice;
        public uint fdwRevocationChecks;
        public uint dwUnionChoice;
        public void* pUnion;
        public uint dwStateAction;
        public IntPtr hWVTStateData;
        public IntPtr pwszURLReference;
        public uint dwProvFlags;
        public uint dwUIContext;
        public IntPtr pSignatureSettings;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CatalogInfo
    {
        public uint cbStruct;
        public fixed char wszCatalogFile[260];
    }

    private static class NativeMethods
    {
        [DllImport("wintrust.dll", ExactSpelling = true)]
        public static extern int WinVerifyTrust(IntPtr hwnd, Guid* pgActionID, WintrustData* pWVTData);

        [DllImport("wintrust.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool CryptCATAdminAcquireContext2(
            out IntPtr phCatAdmin,
            IntPtr pgSubsystem,
            string? pwszHashAlgorithm,
            IntPtr pStrongHashPolicy,
            uint dwFlags);

        [DllImport("wintrust.dll", ExactSpelling = true, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool CryptCATAdminCalcHashFromFileHandle2(
            IntPtr hCatAdmin,
            SafeFileHandle hFile,
            ref uint pcbHash,
            byte[] pbHash,
            uint dwFlags);

        [DllImport("wintrust.dll", ExactSpelling = true, SetLastError = true)]
        public static extern IntPtr CryptCATAdminEnumCatalogFromHash(
            IntPtr hCatAdmin,
            byte[] pbHash,
            uint cbHash,
            uint dwFlags,
            IntPtr phPrevCatInfo);

        [DllImport("wintrust.dll", ExactSpelling = true, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool CryptCATCatalogInfoFromContext(IntPtr hCatInfo, CatalogInfo* psCatInfo, uint dwFlags);

        [DllImport("wintrust.dll", ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool CryptCATAdminReleaseCatalogContext(IntPtr hCatAdmin, IntPtr hCatInfo, uint dwFlags);

        [DllImport("wintrust.dll", ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool CryptCATAdminReleaseContext(IntPtr hCatAdmin, uint dwFlags);
    }
}

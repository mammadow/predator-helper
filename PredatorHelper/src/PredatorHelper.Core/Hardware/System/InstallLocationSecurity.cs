using System.Security.AccessControl;
using System.Security.Principal;

namespace PredatorHelper.Core.Hardware.System;

/// <summary>One entry of a file or folder's access list, in the order Windows evaluates it.</summary>
public sealed record AccessEntry(string Sid, int AccessMask, bool IsDeny, bool InheritOnly = false);

/// <summary>
/// Owner and access list of one file or folder. <see cref="Entries"/> is null when the item has no
/// access list at all (a FAT/exFAT drive, or a "null DACL"), which lets everyone change it.
/// </summary>
public sealed record PathSecurity(string Path, string? OwnerSid, IReadOnlyList<AccessEntry>? Entries);

/// <summary>Reads owners and access lists from disk. Injectable so the rules can be tested without real ACLs.</summary>
public interface IPathSecurityReader
{
    PathSecurity Read(string path);

    /// <summary>Every file and folder below <paramref name="directory"/>, recursively.</summary>
    IEnumerable<string> EnumerateEntries(string directory);
}

/// <summary>Result of checking whether accounts without admin rights can change the installed app.</summary>
public sealed record InstallLocationAssessment(
    bool IsProtected,
    string InstallDirectory,
    string? ExposedPath = null,
    string? ExposedTo = null,
    string? Error = null)
{
    /// <summary>One line for logs.</summary>
    public string Describe() =>
        IsProtected
            ? $"{InstallDirectory} can only be changed by administrators."
            : Error is not null
                ? $"Could not check who can change {InstallDirectory}: {Error}"
                : $"{ExposedTo} can change {ExposedPath} without admin rights.";
}

/// <summary>
/// Start with Windows registers a logon task that runs PredatorHelper as administrator without a UAC
/// prompt. That is only safe if nothing running without admin rights can replace the exe, drop a DLL
/// next to it, or rename one of its parent folders. This checks the folder's owners and access lists.
/// </summary>
public sealed class InstallLocationSecurity
{
    private const int GenericRead = unchecked((int)0x80000000);
    private const int GenericWrite = 0x40000000;
    private const int GenericExecute = 0x20000000;
    private const int GenericAll = 0x10000000;
    private const int MaximumAllowed = 0x02000000;

    // FILE_GENERIC_WRITE: write data, append data, write extended attributes, write attributes, read control, synchronize.
    private const int FileGenericWrite = 0x00120116;

    /// <summary>Rights on the install folder or anything in it that let someone swap or add code.</summary>
    internal const int ContentRiskMask =
        (int)(FileSystemRights.WriteData | FileSystemRights.AppendData | FileSystemRights.Delete
            | FileSystemRights.DeleteSubdirectoriesAndFiles | FileSystemRights.ChangePermissions
            | FileSystemRights.TakeOwnership);

    /// <summary>Rights on a parent folder that let someone move the install folder away and put their own in its place.</summary>
    internal const int AncestorRiskMask =
        (int)(FileSystemRights.Delete | FileSystemRights.DeleteSubdirectoriesAndFiles
            | FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership);

    /// <summary>Stops a misplaced exe (say, at the root of a data drive) from turning the check into a full disk scan.</summary>
    internal const int MaxEntriesToCheck = 5000;

    private const string OwnerRightsSid = "S-1-3-4";
    private const string CreatorOwnerSid = "S-1-3-0";

    /// <summary>Accounts that may change the install folder; they already have admin rights or more.</summary>
    private static readonly HashSet<string> TrustedSids = new(StringComparer.OrdinalIgnoreCase)
    {
        "S-1-5-18", // SYSTEM
        "S-1-5-19", // LOCAL SERVICE
        "S-1-5-20", // NETWORK SERVICE
        "S-1-5-32-544", // Administrators
        "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464", // TrustedInstaller
    };

    /// <summary>Groups every signed-in account belongs to, so a deny entry for them applies to everyone.</summary>
    private static readonly HashSet<string> EveryoneSids = new(StringComparer.OrdinalIgnoreCase)
    {
        "S-1-1-0", // Everyone
        "S-1-5-11", // Authenticated Users
    };

    private readonly IPathSecurityReader _reader;
    private readonly Func<string, string> _describeSid;

    public InstallLocationSecurity()
        : this(new WindowsPathSecurityReader(), DescribeSid)
    {
    }

    internal InstallLocationSecurity(IPathSecurityReader reader, Func<string, string>? describeSid = null)
    {
        ArgumentNullException.ThrowIfNull(reader);
        _reader = reader;
        _describeSid = describeSid ?? (sid => sid);
    }

    /// <summary>
    /// Checks the folder holding <paramref name="executablePath"/>, everything in it, and every parent folder.
    /// Never throws: if the check itself fails, the result is not protected and carries the error.
    /// </summary>
    public InstallLocationAssessment Assess(string executablePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executablePath);

        string installDirectory = executablePath;
        try
        {
            string fullPath = Path.GetFullPath(executablePath);
            installDirectory = Path.GetDirectoryName(fullPath) ?? fullPath;

            InstallLocationAssessment? exposed =
                CheckPath(installDirectory, installDirectory, ContentRiskMask)
                ?? CheckContents(installDirectory)
                ?? CheckAncestors(installDirectory);

            return exposed ?? new InstallLocationAssessment(IsProtected: true, installDirectory);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
            or NotSupportedException or PlatformNotSupportedException or InvalidOperationException
            or global::System.Security.SecurityException)
        {
            return new InstallLocationAssessment(IsProtected: false, installDirectory, Error: ex.Message);
        }
    }

    private InstallLocationAssessment? CheckContents(string installDirectory)
    {
        int checkedCount = 0;
        foreach (string entry in _reader.EnumerateEntries(installDirectory))
        {
            if (++checkedCount > MaxEntriesToCheck)
            {
                return new InstallLocationAssessment(
                    IsProtected: false,
                    installDirectory,
                    Error: $"the folder holds more than {MaxEntriesToCheck} files, so it was not checked to the end");
            }

            InstallLocationAssessment? exposed = CheckPath(installDirectory, entry, ContentRiskMask);
            if (exposed is not null)
            {
                return exposed;
            }
        }

        return null;
    }

    private InstallLocationAssessment? CheckAncestors(string installDirectory)
    {
        for (string? parent = Path.GetDirectoryName(installDirectory);
            parent is not null;
            parent = Path.GetDirectoryName(parent))
        {
            InstallLocationAssessment? exposed = CheckPath(installDirectory, parent, AncestorRiskMask);
            if (exposed is not null)
            {
                return exposed;
            }
        }

        return null;
    }

    private InstallLocationAssessment? CheckPath(string installDirectory, string path, int riskMask)
    {
        string? untrustedSid = FindUntrustedWriter(_reader.Read(path), riskMask);
        return untrustedSid is null
            ? null
            : new InstallLocationAssessment(
                IsProtected: false,
                installDirectory,
                ExposedPath: path,
                ExposedTo: untrustedSid.Length == 0 ? "Everyone" : _describeSid(untrustedSid));
    }

    /// <summary>
    /// Returns the SID of an account without admin rights that holds any of <paramref name="riskMask"/>
    /// on the item, an empty string when the item has no access list, or null when only trusted accounts do.
    /// Entries are walked in order, as Windows does: an earlier deny blocks a later allow for the same rights.
    /// </summary>
    internal static string? FindUntrustedWriter(PathSecurity security, int riskMask)
    {
        ArgumentNullException.ThrowIfNull(security);

        if (security.Entries is null)
        {
            return string.Empty;
        }

        bool ownerIsUntrusted = security.OwnerSid is not null && !IsTrusted(security.OwnerSid);
        bool hasOwnerRightsEntry = security.Entries.Any(
            e => !e.InheritOnly && string.Equals(e.Sid, OwnerRightsSid, StringComparison.OrdinalIgnoreCase));

        // An owner can always rewrite the access list, unless an OWNER RIGHTS entry limits what owners get.
        if (ownerIsUntrusted && !hasOwnerRightsEntry
            && (riskMask & (int)FileSystemRights.ChangePermissions) != 0)
        {
            return security.OwnerSid;
        }

        int deniedToEveryone = 0;
        var deniedBySid = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        foreach (AccessEntry entry in security.Entries)
        {
            if (entry.InheritOnly)
            {
                continue;
            }

            // OWNER RIGHTS stands for whoever owns the item; CREATOR OWNER only matters as an inherit-only template.
            string? sid = entry.Sid;
            if (string.Equals(sid, OwnerRightsSid, StringComparison.OrdinalIgnoreCase))
            {
                sid = security.OwnerSid;
            }
            else if (string.Equals(sid, CreatorOwnerSid, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (sid is null || IsTrusted(sid))
            {
                continue;
            }

            int rights = MapGenericRights(entry.AccessMask);
            if (entry.IsDeny)
            {
                if (EveryoneSids.Contains(sid))
                {
                    deniedToEveryone |= rights;
                }
                else
                {
                    deniedBySid[sid] = deniedBySid.GetValueOrDefault(sid) | rights;
                }

                continue;
            }

            int granted = rights & riskMask & ~deniedToEveryone & ~deniedBySid.GetValueOrDefault(sid);
            if (granted != 0)
            {
                return sid;
            }
        }

        return null;
    }

    private static bool IsTrusted(string sid) =>
        TrustedSids.Contains(sid)
        || sid.StartsWith("S-1-5-80-", StringComparison.OrdinalIgnoreCase); // per-service accounts

    private static int MapGenericRights(int mask)
    {
        int mapped = mask & ~(GenericRead | GenericWrite | GenericExecute | GenericAll | MaximumAllowed);
        if ((mask & GenericAll) != 0)
        {
            mapped |= (int)FileSystemRights.FullControl;
        }

        if ((mask & GenericWrite) != 0)
        {
            mapped |= FileGenericWrite;
        }

        return mapped;
    }

    private static string DescribeSid(string sid)
    {
        try
        {
            return new SecurityIdentifier(sid).Translate(typeof(NTAccount)).Value;
        }
        catch (SystemException)
        {
            return sid;
        }
    }
}

/// <summary>Reads real owners and access lists through the Windows security APIs.</summary>
internal sealed class WindowsPathSecurityReader : IPathSecurityReader
{
    public PathSecurity Read(string path)
    {
        FileSystemSecurity security = Directory.Exists(path)
            ? new DirectoryInfo(path).GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access)
            : new FileInfo(path).GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access);

        var descriptor = new RawSecurityDescriptor(security.GetSecurityDescriptorBinaryForm(), 0);
        if (descriptor.DiscretionaryAcl is null)
        {
            return new PathSecurity(path, descriptor.Owner?.Value, Entries: null);
        }

        var entries = new List<AccessEntry>(descriptor.DiscretionaryAcl.Count);
        foreach (GenericAce ace in descriptor.DiscretionaryAcl)
        {
            if (ace is not KnownAce known)
            {
                continue;
            }

            bool isDeny = known.AceType is AceType.AccessDenied or AceType.AccessDeniedObject
                or AceType.AccessDeniedCallback or AceType.AccessDeniedCallbackObject;
            bool isAllow = known.AceType is AceType.AccessAllowed or AceType.AccessAllowedObject
                or AceType.AccessAllowedCallback or AceType.AccessAllowedCallbackObject;
            if (!isDeny && !isAllow)
            {
                continue;
            }

            entries.Add(new AccessEntry(
                known.SecurityIdentifier.Value,
                known.AccessMask,
                isDeny,
                InheritOnly: (known.AceFlags & AceFlags.InheritOnly) != 0));
        }

        return new PathSecurity(path, descriptor.Owner?.Value, entries);
    }

    public IEnumerable<string> EnumerateEntries(string directory) =>
        Directory.EnumerateFileSystemEntries(directory, "*", new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = false,
            AttributesToSkip = FileAttributes.None,
            ReturnSpecialDirectories = false,
        });
}

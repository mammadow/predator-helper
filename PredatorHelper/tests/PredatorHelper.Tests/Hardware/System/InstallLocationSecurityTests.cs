using PredatorHelper.Core.Hardware.System;

namespace PredatorHelper.Tests.Hardware.System;

public sealed class InstallLocationSecurityTests
{
    private const string Admins = "S-1-5-32-544";
    private const string SystemSid = "S-1-5-18";
    private const string TrustedInstaller = "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464";
    private const string Users = "S-1-5-32-545";
    private const string AuthenticatedUsers = "S-1-5-11";
    private const string Everyone = "S-1-1-0";
    private const string CreatorOwner = "S-1-3-0";
    private const string OwnerRights = "S-1-3-4";
    private const string SomeUser = "S-1-5-21-1111111111-2222222222-3333333333-1001";

    private const int FullControl = 0x1F01FF;
    private const int Modify = 0x1301BF;
    private const int ReadAndExecute = 0x1200A9;
    private const int AppendData = 0x4;
    private const int DeleteChild = 0x40;
    private const int GenericAll = 0x10000000;
    private const int GenericWrite = 0x40000000;

    private const string Exe = @"C:\Program Files\PredatorHelper\PredatorHelper.exe";
    private const string InstallDir = @"C:\Program Files\PredatorHelper";
    private const string Dll = @"C:\Program Files\PredatorHelper\PredatorHelper.dll";

    [Fact]
    public void ProgramFilesStyleInstall_IsProtected()
    {
        InstallLocationAssessment result = Assess(ProgramFilesLayout());

        Assert.True(result.IsProtected, result.Describe());
        Assert.Equal(InstallDir, result.InstallDirectory);
    }

    [Fact]
    public void FolderInheritingAuthenticatedUsersModify_IsExposed()
    {
        // What C:\Tools\PredatorHelper gets from the default C:\ permissions.
        FakeReader reader = ProgramFilesLayout();
        reader.Set(InstallDir, Admins, Allow(Admins, FullControl), Allow(AuthenticatedUsers, Modify));

        InstallLocationAssessment result = Assess(reader);

        Assert.False(result.IsProtected);
        Assert.Equal(InstallDir, result.ExposedPath);
        Assert.Equal("name of " + AuthenticatedUsers, result.ExposedTo);
        Assert.Null(result.Error);
    }

    [Fact]
    public void FolderOwnedByARegularAccount_IsExposed_BecauseOwnersCanRewritePermissions()
    {
        FakeReader reader = ProgramFilesLayout();
        reader.Set(InstallDir, SomeUser, Allow(Admins, FullControl), Allow(Users, ReadAndExecute));

        InstallLocationAssessment result = Assess(reader);

        Assert.False(result.IsProtected);
        Assert.Equal(InstallDir, result.ExposedPath);
        Assert.Equal("name of " + SomeUser, result.ExposedTo);
    }

    [Fact]
    public void OwnerRightsEntry_LimitsWhatARegularOwnerCanDo()
    {
        FakeReader reader = ProgramFilesLayout();
        reader.Set(InstallDir, SomeUser, Allow(Admins, FullControl), Allow(OwnerRights, ReadAndExecute));

        Assert.True(Assess(reader).IsProtected);

        reader.Set(InstallDir, SomeUser, Allow(Admins, FullControl), Allow(OwnerRights, Modify));
        Assert.False(Assess(reader).IsProtected);
    }

    [Fact]
    public void WritableDllInsideAProtectedFolder_IsExposed()
    {
        FakeReader reader = ProgramFilesLayout();
        reader.Set(Dll, Admins, Allow(Admins, FullControl), Allow(Users, Modify));

        InstallLocationAssessment result = Assess(reader);

        Assert.False(result.IsProtected);
        Assert.Equal(Dll, result.ExposedPath);
    }

    [Fact]
    public void ParentFolderThatLetsUsersDeleteItsChildren_IsExposed()
    {
        FakeReader reader = ProgramFilesLayout();
        reader.Set(@"C:\Program Files", TrustedInstaller,
            Allow(TrustedInstaller, FullControl), Allow(Users, ReadAndExecute | DeleteChild));

        InstallLocationAssessment result = Assess(reader);

        Assert.False(result.IsProtected);
        Assert.Equal(@"C:\Program Files", result.ExposedPath);
    }

    [Fact]
    public void CreatingFoldersInAParent_IsNotARisk()
    {
        // Everyone may create folders at the root of C:, but can't move existing ones out of the way.
        FakeReader reader = ProgramFilesLayout();
        reader.Set(@"C:\", SystemSid, Allow(Admins, FullControl), Allow(AuthenticatedUsers, AppendData));

        Assert.True(Assess(reader).IsProtected);
    }

    [Fact]
    public void InheritOnlyEntries_DoNotApplyToTheFolderItself()
    {
        FakeReader reader = ProgramFilesLayout();
        reader.Set(InstallDir, Admins,
            Allow(Admins, FullControl),
            new AccessEntry(AuthenticatedUsers, Modify, IsDeny: false, InheritOnly: true),
            new AccessEntry(CreatorOwner, GenericAll, IsDeny: false, InheritOnly: true));

        Assert.True(Assess(reader).IsProtected);
    }

    [Fact]
    public void GenericWriteEntries_CountAsWriteAccess()
    {
        FakeReader reader = ProgramFilesLayout();
        reader.Set(InstallDir, Admins, Allow(Admins, FullControl), Allow(Users, GenericWrite));

        Assert.False(Assess(reader).IsProtected);
    }

    [Fact]
    public void DenyBeforeAllow_BlocksTheWrite_ButDenyAfterAllowDoesNot()
    {
        const int DenyWrites = 0x2 | 0x4 | 0x10000; // write data, append data, delete
        FakeReader reader = ProgramFilesLayout();

        reader.Set(InstallDir, Admins, Allow(Admins, FullControl), Deny(Everyone, DenyWrites), Allow(Users, Modify));
        Assert.True(Assess(reader).IsProtected);

        reader.Set(InstallDir, Admins, Allow(Admins, FullControl), Allow(Users, Modify), Deny(Everyone, DenyWrites));
        Assert.False(Assess(reader).IsProtected);
    }

    [Fact]
    public void ItemWithoutAnAccessList_IsExposedToEveryone()
    {
        FakeReader reader = ProgramFilesLayout();
        reader.SetNoAccessList(InstallDir);

        InstallLocationAssessment result = Assess(reader);

        Assert.False(result.IsProtected);
        Assert.Equal("Everyone", result.ExposedTo);
    }

    [Fact]
    public void FailedRead_IsNotProtected_AndCarriesTheError()
    {
        var reader = new FakeReader { Throw = new UnauthorizedAccessException("Access is denied.") };

        InstallLocationAssessment result = Assess(reader);

        Assert.False(result.IsProtected);
        Assert.Equal("Access is denied.", result.Error);
        Assert.Contains("Could not check", result.Describe(), StringComparison.Ordinal);
    }

    [Fact]
    public void FolderWithTooManyFiles_IsNotCheckedToTheEnd()
    {
        FakeReader reader = ProgramFilesLayout();
        for (int i = 0; i <= InstallLocationSecurity.MaxEntriesToCheck; i++)
        {
            reader.Set($@"{InstallDir}\file{i}.dat", Admins, Allow(Admins, FullControl), Allow(Users, ReadAndExecute));
        }

        InstallLocationAssessment result = Assess(reader);

        Assert.False(result.IsProtected);
        Assert.NotNull(result.Error);
    }

    [Fact]
    public void RealTempFolder_IsExposed()
    {
        string dir = Path.Combine(Path.GetTempPath(), "PredatorHelperAclTest_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string exe = Path.Combine(dir, "PredatorHelper.exe");
            File.WriteAllBytes(exe, [0x4D, 0x5A]);

            InstallLocationAssessment result = new InstallLocationSecurity().Assess(exe);

            Assert.False(result.IsProtected);
            Assert.Null(result.Error);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void RealProgramFilesAndDriveRoot_OnlyLetAdministratorsChangeThem()
    {
        var reader = new WindowsPathSecurityReader();
        string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        string root = Path.GetPathRoot(programFiles)!;

        Assert.Null(InstallLocationSecurity.FindUntrustedWriter(reader.Read(programFiles), InstallLocationSecurity.ContentRiskMask));
        Assert.Null(InstallLocationSecurity.FindUntrustedWriter(reader.Read(root), InstallLocationSecurity.AncestorRiskMask));
    }

    private static InstallLocationAssessment Assess(FakeReader reader) =>
        new InstallLocationSecurity(reader, sid => "name of " + sid).Assess(Exe);

    private static AccessEntry Allow(string sid, int mask) => new(sid, mask, IsDeny: false);

    private static AccessEntry Deny(string sid, int mask) => new(sid, mask, IsDeny: true);

    /// <summary>A default Windows install under C:\Program Files: only administrators can change anything.</summary>
    private static FakeReader ProgramFilesLayout()
    {
        var reader = new FakeReader();
        reader.Set(@"C:\", SystemSid,
            Allow(Admins, FullControl),
            Allow(SystemSid, FullControl),
            Allow(Users, ReadAndExecute),
            Allow(AuthenticatedUsers, AppendData),
            new AccessEntry(AuthenticatedUsers, Modify, IsDeny: false, InheritOnly: true));
        reader.Set(@"C:\Program Files", TrustedInstaller,
            Allow(TrustedInstaller, FullControl),
            Allow(SystemSid, Modify),
            Allow(Admins, Modify),
            Allow(Users, ReadAndExecute),
            new AccessEntry(CreatorOwner, GenericAll, IsDeny: false, InheritOnly: true));
        reader.Set(InstallDir, Admins, Allow(Admins, FullControl), Allow(SystemSid, FullControl), Allow(Users, ReadAndExecute));
        reader.Set(Exe, Admins, Allow(Admins, FullControl), Allow(SystemSid, FullControl), Allow(Users, ReadAndExecute));
        reader.Set(Dll, Admins, Allow(Admins, FullControl), Allow(SystemSid, FullControl), Allow(Users, ReadAndExecute));
        return reader;
    }

    private sealed class FakeReader : IPathSecurityReader
    {
        private readonly Dictionary<string, PathSecurity> _items = new(StringComparer.OrdinalIgnoreCase);

        public Exception? Throw { get; init; }

        public void Set(string path, string owner, params AccessEntry[] entries) =>
            _items[path] = new PathSecurity(path, owner, entries);

        public void SetNoAccessList(string path) =>
            _items[path] = new PathSecurity(path, Admins, Entries: null);

        public PathSecurity Read(string path)
        {
            if (Throw is not null)
            {
                throw Throw;
            }

            return _items.TryGetValue(path, out PathSecurity? security)
                ? security
                : throw new FileNotFoundException("Not in the fake file system.", path);
        }

        public IEnumerable<string> EnumerateEntries(string directory)
        {
            string prefix = directory.TrimEnd('\\') + @"\";
            return _items.Keys.Where(k => k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).ToList();
        }
    }
}

using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;

namespace FastGit;

public sealed partial class SessionMapTests : IDisposable
{
    private const int Size = 137;
    private readonly DirectoryInfo temp = Directory.CreateTempSubdirectory("fastgit-session-");
    private readonly Guid nonce = Guid.NewGuid();
    private string Root => Path.Combine(temp.FullName, "repo");
    private string Local => Path.Combine(temp.FullName, "repo-local");
    private string BackingFile => Assert.Single(Directory.EnumerateFiles(Local, "*", SearchOption.AllDirectories));

    public void Dispose() => temp.Delete(recursive: true);

    [LibraryImport("kernel32.dll")]
    private static unsafe partial int K32QueryWorkingSetEx(nint process, nint* data, int size);

    private static unsafe void AssertLockedPage(SessionMap map)
    {
        Assert.Equal(Environment.SystemPageSize, map.View.Capacity);
        var handle = map.View.SafeMemoryMappedViewHandle;
        // PSAPI_WORKING_SET_EX_INFORMATION for this view in the current process.
        nint* page = stackalloc nint[2] { handle.DangerousGetHandle(), 0 };
        Assert.NotEqual(0, K32QueryWorkingSetEx(-1, page, 2 * sizeof(nint)));
        const int validAndLocked = 1 | (1 << 22);
        Assert.Equal(validAndLocked, (int)page[1] & validAndLocked);
        GC.KeepAlive(handle);
    }

    [Fact]
    public void PrivateFileSurvivesServiceExitUntilTheClientCloses()
    {
        using var server = SessionMap.Create(Root, nonce, Size, out var id, Local);
        Assert.NotNull(server);
        string path = BackingFile;
        Assert.Equal(id, FileIdentity.At(path));
        Assert.True(File.GetAttributes(path).HasFlag(FileAttributes.Temporary));
        using var token = WindowsIdentity.GetCurrent();
        var security = new FileInfo(path).GetAccessControl();
        Assert.True(security.AreAccessRulesProtected);
        Assert.Equal(token.Owner, security.GetOwner(typeof(SecurityIdentifier)));
        var rules = security.GetAccessRules(true, true, typeof(SecurityIdentifier));
        var rule = Assert.Single(rules.Cast<FileSystemAccessRule>());
        Assert.Equal(token.User, rule.IdentityReference);
        Assert.Equal(AccessControlType.Allow, rule.AccessControlType);

        using (var client = SessionMap.Open(Root, nonce, Size, id, Local))
        {
            Assert.NotNull(client);
            AssertLockedPage(server);
            AssertLockedPage(client);
            server.View.Write(0, 17);
            Assert.Equal(17, client.View.ReadInt32(0));
            client.View.Write(4, 23);
            Assert.Equal(23, server.View.ReadInt32(4));
            server.Dispose();
            client.View.Write(0, 31);
            Assert.Equal(31, client.View.ReadInt32(0));
            Assert.True(client.Write([41], []));
            Assert.False(server.Read(new byte[1], []));
            Assert.False(server.Write([42], []));
        }
        Assert.False(File.Exists(path));
    }

    [Theory]
    [InlineData(Size)]
    [InlineData((1 << 20) + 4)]
    public void PayloadFitsExactlyAfterTheControlPageAndOverflowDoesNotOverwriteIt(int size)
    {
        using var server = SessionMap.Create(Root, nonce, size, out var id, Local);
        Assert.NotNull(server);
        using var client = SessionMap.Open(Root, nonce, size, id, Local);
        Assert.NotNull(client);
        int last = Environment.SystemPageSize - 1;
        server.View.Write(last, (byte)55);
        byte[] records = [11, 12, 13];
        byte[] pages = new byte[size - records.Length];
        pages[0] = 21;
        pages[^2] = 20;
        pages[^1] = 22;
        Assert.True(client.Write(records, pages));
        Assert.False(client.Write([0, 0, 0, 0], pages));
        Assert.False(client.Write(new byte[size + 1], []));
        Assert.False(server.Read(new byte[size], new byte[1]));
        var received = new byte[records.Length];
        var listings = new byte[pages.Length];
        Assert.True(server.Read(received, listings));
        Assert.Equal(records, received);
        Assert.Equal(pages, listings);
        Assert.Equal(55, server.View.ReadByte(last));
        Assert.Equal(Environment.SystemPageSize + size, new FileInfo(BackingFile).Length);
    }

    [Fact]
    public void OpenRequiresOriginalIdentityAndExactSizeAndCannotCreateOrExtend()
    {
        using var server = SessionMap.Create(Root, nonce, Size, out var id, Local);
        Assert.NotNull(server);
        Assert.Null(SessionMap.Create(Root, nonce, Size, out var duplicate, Local));
        Assert.Equal(default, duplicate);
        string other = Path.Combine(temp.FullName, "other");
        Assert.Null(SessionMap.Open(Root, nonce, Size, id, other));
        Assert.False(Directory.Exists(other));
        using var second = SessionMap.Create(Root, nonce, Size, out var otherId, other);
        Assert.NotNull(second);
        Assert.NotEqual(id, otherId);
        Assert.Null(SessionMap.Open(Root, nonce, Size, id, other));
        Assert.Null(SessionMap.Open(Root, nonce, Size, id with { Volume = id.Volume ^ 1 }, Local));
        Assert.Null(SessionMap.Open(Root, nonce, Size, id with { Id = id.Id ^ ((UInt128)1 << 127) }, Local));
        Assert.Null(SessionMap.Open(Root, nonce, Size - 1, id, Local));
        Assert.Null(SessionMap.Open(Root, nonce, Size + 1, id, Local));
        Assert.Equal(Environment.SystemPageSize + Size, new FileInfo(BackingFile).Length);
        using var client = SessionMap.Open(Root, nonce, Size, id, Local);
        Assert.NotNull(client);
    }

    [Fact]
    public void AnAdditionalReaderInvalidatesAnOtherwiseMatchingFile()
    {
        using var server = SessionMap.Create(Root, nonce, Size, out var id, Local);
        Assert.NotNull(server);
        var file = new FileInfo(BackingFile);
        var security = file.GetAccessControl();
        security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.WorldSid, null),
            FileSystemRights.Read, AccessControlType.Allow));
        file.SetAccessControl(security);
        Assert.Null(SessionMap.Open(Root, nonce, Size, id, Local));
    }

    [Fact]
    public void RefusesWorktreePathsBeforeCreatingAnything()
    {
        Assert.Null(SessionMap.Create(Root, default, Size, out _, Local));
        Assert.Null(SessionMap.Create(Root, nonce, 0, out _, Local));
        Assert.Null(SessionMap.Create(temp.FullName, nonce, Size, out _, Local));
        Assert.False(Directory.Exists(Local));
        using var server = SessionMap.Create(Root, nonce, Size, out var id, Local);
        Assert.NotNull(server);
        Assert.Null(SessionMap.Open(Local, nonce, Size, id, Local));
    }
}

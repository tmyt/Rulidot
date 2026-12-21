using Rulidot.Devices;

namespace Rulidot.Host.Test;

/// <summary>The host directory backend of 9p mounts: semantics, and that the guest cannot reach outside the directory.</summary>
public sealed class HostDirectoryFileSystemTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("rulidot-9p-").FullName;
    private readonly string _outside = Directory.CreateTempSubdirectory("rulidot-9p-outside-").FullName;
    private readonly HostDirectoryFileSystem _fs;

    private static readonly ManagedFileOpenContext ReadOnly = new(FileAccess.Read, false, 1000);
    private static readonly ManagedFileOpenContext ReadWrite = new(FileAccess.ReadWrite, false, 1000);
    private static readonly UnixFileMode NewFileMode = (UnixFileMode)0x1A4, NewDirectoryMode = (UnixFileMode)0x1ED;

    public HostDirectoryFileSystemTests()
    {
        File.WriteAllText(Path.Combine(_outside, "secret.txt"), "secret");
        File.WriteAllText(Path.Combine(_root, "hello.txt"), "hello");
        Directory.CreateDirectory(Path.Combine(_root, "dir"));
        _fs = new HostDirectoryFileSystem(_root);
    }

    public void Dispose()
    {
        Directory.Delete(_root, recursive: true);
        Directory.Delete(_outside, recursive: true);
    }

    // Every call of the host directory completes synchronously
    private static T Done<T>(ValueTask<T> task)
    {
        Assert.True(task.IsCompleted);
        return task.GetAwaiter().GetResult();
    }

    private static void Done(ValueTask task)
    {
        Assert.True(task.IsCompleted);
        task.GetAwaiter().GetResult();
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static LinuxErrno ErrnoOf(Action action) => Errno.Of(Assert.ThrowsAny<Exception>(action));

    [Fact]
    public void StatsAreThoseOfTheDirectorysVolume()
    {
        // Of the directory itself on Windows (a process that may not open the drive's root, an AppContainer's, gets them too)
        var stats = Done(_fs.GetStatsAsync(Ct));
        var drive = new DriveInfo(_root);
        Assert.Equal(4096u, stats.BlockSize);
        Assert.Equal((ulong)drive.TotalSize / 4096, stats.Blocks);
        Assert.InRange(stats.AvailableBlocks, 1ul, stats.Blocks);
        Assert.InRange(stats.FreeBlocks, stats.AvailableBlocks, stats.Blocks);
    }

    private ManagedFileInfo Info(string path) => Done(_fs.GetInfoAsync(path, Ct));

    [Fact]
    public async Task FilesAndDirectories()
    {
        Assert.Equal(ManagedFileType.Directory, Info("/").Type);
        var hello = Info("/hello.txt");
        Assert.Equal((ManagedFileType.File, 5L), (hello.Type, hello.Size));
        Assert.NotNull(hello.Version); // host files are cached in the guest
        Assert.NotEqual(0u, hello.Version);
        Assert.Equal(["dir", "hello.txt"], Done(_fs.ReadDirectoryAsync("/", Ct)).Select(e => e.Name).Order());

        await using (var f = Done(_fs.CreateAsync("/dir/new.txt", NewFileMode, ReadWrite, Ct)))
        {
            Assert.Equal(6, Done(f.WriteAsync(0, "abcdef"u8.ToArray(), Ct)));
            Done(f.SetLengthAsync(3, Ct));
            var buffer = new byte[10];
            Assert.Equal(3, Done(f.ReadAsync(0, buffer, Ct)));
            Assert.Equal("abc"u8.ToArray(), buffer[..3]);
            Assert.Equal(3, Done(f.GetInfoAsync(Ct))!.Size);
        }
        Assert.Equal(LinuxErrno.EEXIST, ErrnoOf(() => Done(_fs.CreateAsync("/dir/new.txt", NewFileMode, ReadWrite, Ct))));
        Assert.Equal(LinuxErrno.ENOENT, ErrnoOf(() => Info("/missing")));
        Assert.Equal(LinuxErrno.EISDIR, ErrnoOf(() => Done(_fs.OpenAsync("/dir", ReadOnly, Ct))));

        Done(_fs.CreateDirectoryAsync("/dir/sub", NewDirectoryMode, Ct));
        Assert.Equal(LinuxErrno.EEXIST, ErrnoOf(() => Done(_fs.CreateDirectoryAsync("/dir/sub", NewDirectoryMode, Ct))));
        Assert.Equal(LinuxErrno.ENOTEMPTY, ErrnoOf(() => Done(_fs.DeleteAsync("/dir", directory: true, Ct))));
        Assert.Equal(LinuxErrno.ENOTDIR, ErrnoOf(() => Done(_fs.DeleteAsync("/hello.txt", directory: true, Ct))));
        Done(_fs.DeleteAsync("/dir/sub", directory: true, Ct));

        Done(_fs.RenameAsync("/dir/new.txt", "/hello.txt", Ct)); // replaces the file
        Assert.Equal(3, Info("/hello.txt").Size);
        Assert.Equal(LinuxErrno.ENOENT, ErrnoOf(() => Info("/dir/new.txt")));
        Assert.Equal(LinuxErrno.EISDIR, ErrnoOf(() => Done(_fs.RenameAsync("/hello.txt", "/dir", Ct))));
        Done(_fs.RenameAsync("/dir", "/renamed", Ct));
        Assert.True(Directory.Exists(Path.Combine(_root, "renamed")));

        var time = new DateTimeOffset(2020, 1, 2, 3, 4, 5, TimeSpan.Zero);
        uint? before = Info("/hello.txt").Version;
        Done(_fs.SetInfoAsync("/hello.txt", new ManagedFileChanges { Size = 1, LastWriteTime = time }, Ct));
        var a = Info("/hello.txt");
        Assert.Equal(1, a.Size);
        Assert.Equal(time, a.LastWriteTime);
        Assert.NotEqual(before, a.Version); // the guest's cached data goes
    }

    [Fact]
    public void BadPathsAreRefused()
    {
        Assert.Equal(LinuxErrno.EINVAL, ErrnoOf(() => Info("relative")));
        Assert.Equal(LinuxErrno.EINVAL, ErrnoOf(() => Info("/dir/../hello.txt")));
        Assert.Equal(LinuxErrno.EINVAL, ErrnoOf(() => Info("/./hello.txt")));
    }

    [Fact]
    public void SymlinksAreNeverFollowed()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "creating symlinks needs a privilege on Windows");
        File.CreateSymbolicLink(Path.Combine(_root, "secret"), Path.Combine(_outside, "secret.txt"));
        Directory.CreateSymbolicLink(Path.Combine(_root, "out"), _outside);

        // The links themselves are visible and readable as links
        Assert.Equal(ManagedFileType.SymbolicLink, Info("/secret").Type);
        Assert.Equal(Path.Combine(_outside, "secret.txt"), Done(_fs.ReadSymbolicLinkAsync("/secret", Ct)));
        Assert.Contains(new ManagedDirectoryEntry("out", ManagedFileType.SymbolicLink), Done(_fs.ReadDirectoryAsync("/", Ct)));

        // ... but never followed: not as the final name, not as a directory on the way
        Assert.Equal(LinuxErrno.ELOOP, ErrnoOf(() => Done(_fs.OpenAsync("/secret", ReadOnly, Ct))));
        Assert.Equal(LinuxErrno.ESTALE, ErrnoOf(() => Info("/out/secret.txt")));
        Assert.Equal(LinuxErrno.ESTALE, ErrnoOf(() => Done(_fs.OpenAsync("/out/secret.txt", ReadOnly, Ct))));
        Assert.Equal(LinuxErrno.ESTALE, ErrnoOf(() => Done(_fs.CreateAsync("/out/planted.txt", NewFileMode, ReadWrite, Ct))));
        Assert.Equal(LinuxErrno.ESTALE, ErrnoOf(() => Done(_fs.ReadDirectoryAsync("/out/x", Ct))));
        Assert.False(File.Exists(Path.Combine(_outside, "planted.txt")));

        // A symlink made by the guest is just a link on the host; removing it leaves its target alone
        Done(_fs.CreateSymbolicLinkAsync("/mine", "/etc/passwd", Ct));
        Assert.Equal("/etc/passwd", Done(_fs.ReadSymbolicLinkAsync("/mine", Ct)));
        Done(_fs.DeleteAsync("/out", directory: false, Ct));
        Assert.True(Directory.Exists(_outside));
    }

    /// <summary>
    /// Each kind of name is told apart, in a stat and in a listing; a lookup of a name that is not there is null
    /// (<see cref="ManagedFileSystem.FindInfoAsync"/>, which the server's walks use) where a stat is ENOENT; a
    /// directory's stat and times are the directory's own.
    /// </summary>
    [Fact]
    public void EachKindOfNameIsToldApart()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "creating symlinks needs a privilege on Windows");
        File.CreateSymbolicLink(Path.Combine(_root, "file-link"), "hello.txt");
        Directory.CreateSymbolicLink(Path.Combine(_root, "dir-link"), "dir");
        File.CreateSymbolicLink(Path.Combine(_root, "dangling"), "nothing-here");
        var kinds = new Dictionary<string, ManagedFileType>
        {
            ["hello.txt"] = ManagedFileType.File,
            ["dir"] = ManagedFileType.Directory,
            ["file-link"] = ManagedFileType.SymbolicLink,
            ["dir-link"] = ManagedFileType.SymbolicLink,
            ["dangling"] = ManagedFileType.SymbolicLink,
        };
        foreach (var (name, type) in kinds)
        {
            var info = Info("/" + name);
            Assert.Equal(type, info.Type);
            var found = Done(_fs.FindInfoAsync("/" + name, Ct));
            Assert.Equal((info.Type, info.Size, info.Mode, info.Version), (found!.Type, found.Size, found.Mode, found.Version));
        }
        Assert.Equal(kinds.OrderBy(k => k.Key, StringComparer.Ordinal).Select(k => (k.Key, k.Value)),
            Done(_fs.ReadDirectoryAsync("/", Ct)).OrderBy(e => e.Name, StringComparer.Ordinal).Select(e => (e.Name, e.Type)));
        // A link's size is its target's length
        Assert.Equal(("hello.txt".Length, "dir".Length), (Info("/file-link").Size, Info("/dir-link").Size));
        Assert.Null(Done(_fs.FindInfoAsync("/missing", Ct)));
        Assert.Equal(LinuxErrno.ENOENT, ErrnoOf(() => Info("/missing")));
        Assert.Equal(LinuxErrno.ESTALE, ErrnoOf(() => Done(_fs.FindInfoAsync("/hello.txt/x", Ct))));

        var dir = new DirectoryInfo(Path.Combine(_root, "dir"));
        var dirInfo = Info("/dir");
        Assert.Equal((dir.UnixFileMode & (UnixFileMode)0xFFF, new DateTimeOffset(dir.LastWriteTimeUtc, TimeSpan.Zero)), (dirInfo.Mode, dirInfo.LastWriteTime));
        var time = new DateTimeOffset(2001, 2, 3, 4, 5, 6, TimeSpan.Zero);
        Done(_fs.SetInfoAsync("/dir", new ManagedFileChanges { LastWriteTime = time }, Ct));
        Assert.Equal(time, Info("/dir").LastWriteTime);
    }

    [Fact]
    public void ErrorsMapToLinuxErrno()
    {
        Assert.Equal(LinuxErrno.EACCES, Errno.Of(new FileSystemException(LinuxErrno.EACCES)));
        Assert.Equal(LinuxErrno.EIO, Errno.Of(new FileSystemException((LinuxErrno)512), out bool unexpected));
        Assert.True(unexpected);
        Assert.Equal(LinuxErrno.EIO, Errno.Of(new FileSystemException(LinuxErrno.EIO), out unexpected));
        Assert.False(unexpected);
        Assert.Equal(LinuxErrno.ENOENT, Errno.Of(new FileNotFoundException()));
        Assert.Equal(LinuxErrno.EACCES, Errno.Of(new UnauthorizedAccessException()));
        Assert.Equal(LinuxErrno.EOPNOTSUPP, Errno.Of(new NotSupportedException()));
        Assert.Equal(LinuxErrno.ETIMEDOUT, Errno.Of(new TimeoutException()));
        Assert.Equal(LinuxErrno.EIO, Errno.Of(new InvalidOperationException(), out unexpected));
        Assert.True(unexpected);
    }
}

using System.Buffers;
using System.IO.Enumeration;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Rulidot.Devices;

internal static class Errno
{
    /// <summary>The Linux errno the guest gets for an exception of a file system (the table of docs/managed-file-systems.md).</summary>
    public static LinuxErrno Of(Exception ex) => Of(ex, out _);

    /// <summary>
    /// The Linux errno the guest gets for an exception of a file system; <paramref name="unexpected"/>: an EIO that no
    /// handler asked for (a bug or a host failure), which the server logs.
    /// </summary>
    public static LinuxErrno Of(Exception ex, out bool unexpected)
    {
        LinuxErrno errno = ex switch
        {
            FileSystemException f => f.Error is > 0 and <= FileSystemException.MaxError ? f.Error : LinuxErrno.EIO,
            FileNotFoundException or DirectoryNotFoundException => LinuxErrno.ENOENT,
            UnauthorizedAccessException => LinuxErrno.EACCES,
            PathTooLongException => LinuxErrno.ENAMETOOLONG,
            NotSupportedException => LinuxErrno.EOPNOTSUPP,
            TimeoutException => LinuxErrno.ETIMEDOUT,
            IOException io when OperatingSystem.IsWindows() => (io.HResult & 0xFFFF) switch
            {
                2 or 3 => LinuxErrno.ENOENT,
                5 => LinuxErrno.EACCES,
                32 or 33 => LinuxErrno.EBUSY,
                80 or 183 => LinuxErrno.EEXIST,
                112 => LinuxErrno.ENOSPC,
                145 => LinuxErrno.ENOTEMPTY,
                267 => LinuxErrno.ENOTDIR,
                _ => LinuxErrno.EIO,
            },
            // On Linux, .NET reports the raw errno of the host call, which is the guest's too
            IOException io when OperatingSystem.IsLinux() && io.HResult is > 0 and < 134 => (LinuxErrno)io.HResult,
            _ => LinuxErrno.EIO,
        };
        unexpected = errno == LinuxErrno.EIO && ex is not FileSystemException { Error: LinuxErrno.EIO };
        return errno;
    }
}

/// <summary>
/// A host directory as a file system for the guest (upstream node/nodefs.ts), served by <c>LinuxMachine.MountAsync</c>
/// of a directory. Symlinks are listed and read as symlinks and never followed: every directory on a path must be a real
/// directory (no symlink or other reparse point) and opens refuse a final symlink, so the guest cannot reach outside
/// the directory through a link it made. Every file shows uid and gid 1000 (the distro images' user) and chown is
/// ignored, since host and guest ids mean different users. On Windows, files and directories get the execute bits
/// where they have read (Windows keeps only a read-only attribute). Every call completes synchronously, on the
/// connection's reader. Each file has a version from its modification time and size, so the guest caches it.
/// </summary>
internal sealed class HostDirectoryFileSystem : ManagedFileSystem
{
    private readonly string _root;

    public HostDirectoryFileSystem(string directory)
    {
        _root = Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (_root.Length == 0) _root = Path.DirectorySeparatorChar.ToString();
        if (!Directory.Exists(_root)) throw new DirectoryNotFoundException($"{directory} is not a directory");
    }

    public string Root => _root;

    /// <summary>A version for a file's data: changes with its modification time and size, never 0 (0 is "not cached").</summary>
    internal static uint VersionOf(DateTime modifyTime, long size)
    {
        uint version = (uint)(modifyTime.Ticks / 10) ^ (uint)size * 0x9E3779B1;
        return version == 0 ? 1 : version;
    }

    /// <summary>The host path of a guest path; every directory on the way must be a real directory.</summary>
    private string Real(string path, bool checkParents = true)
    {
        if (!path.StartsWith('/') || path.Contains('\0'))
            throw new FileSystemException(LinuxErrno.EINVAL, $"bad path {path}");
        foreach (var component in path.AsSpan().Split('/'))
            if (path.AsSpan(component) is "." or "..")
                throw new FileSystemException(LinuxErrno.EINVAL, $"bad path {path}");
        // On Windows a guest's name may hold what the host reads as a separator, a drive or a stream
        if (OperatingSystem.IsWindows() && (path.Contains('\\') || path.Contains(':')))
            throw new FileSystemException(LinuxErrno.EINVAL, $"bad path {path}");
        if (path == "/") return _root;
        string real = Path.DirectorySeparatorChar == '/' ? _root + path : _root + path.Replace('/', Path.DirectorySeparatorChar);
        if (checkParents)
        {
            // Each directory on the way is a prefix of the host path, separators and all
            for (int at = path.LastIndexOf('/'); at > 0; at = path.LastIndexOf('/', at - 1))
            {
                var dir = new DirectoryInfo(real[..(_root.Length + at)]);
                if (!dir.Exists || dir.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    throw new FileSystemException(LinuxErrno.ESTALE, $"{path}: a directory on its path is not one");
            }
        }
        return real;
    }

    /// <summary>
    /// A name in the directory: its entry (never its symlink target, and as a FileInfo whatever it is: what is read
    /// of it is the same), its type, and whether it is a directory or a link to one.
    /// </summary>
    private readonly record struct Found(FileInfo Info, ManagedFileType Type, bool AsDirectory)
    {
        /// <summary>
        /// The entry as the FileSystemInfo of its kind: a DirectoryInfo for a directory or a link to one, through which
        /// Windows sets a directory's times and deletes a link to a directory.
        /// </summary>
        public FileSystemInfo Kind => AsDirectory ? new DirectoryInfo(Info.FullName) : Info;
    }

    /// <summary>The entry itself (never its symlink target), or null when there is none.</summary>
    private static Found? Entry(string real)
    {
        var file = new FileInfo(real);
        // A file, or a link to one
        if (file.Exists) return new Found(file, file.LinkTarget is not null ? ManagedFileType.SymbolicLink : ManagedFileType.File, false);
        // A directory or a link to one, a dangling link, or nothing (or what cannot be seen): one look, which the
        // FileInfo took already (a DirectoryInfo of it would look again)
        FileAttributes attributes;
        try
        {
            attributes = file.Attributes;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            attributes = (FileAttributes)(-1);
        }
        if (attributes == (FileAttributes)(-1)) return file.LinkTarget is not null ? new Found(file, ManagedFileType.SymbolicLink, false) : null;
        bool directory = (attributes & FileAttributes.Directory) != 0;
        // Every link is a reparse point (on Unix a reparse point is a link)
        if ((attributes & FileAttributes.ReparsePoint) != 0 && file.LinkTarget is not null) return new Found(file, ManagedFileType.SymbolicLink, directory);
        return directory ? new Found(file, ManagedFileType.Directory, true) : null;
    }

    private static FileSystemException NotFound(string path) => new(LinuxErrno.ENOENT, path);

    private static UnixFileMode ModeOf(FileSystemInfo e, ManagedFileType type)
    {
        const UnixFileMode all = (UnixFileMode)0x1FF, readOnly = (UnixFileMode)0x16D; // 0777, 0555
        if (type == ManagedFileType.SymbolicLink) return all;
        if (OperatingSystem.IsWindows()) return e.Attributes.HasFlag(FileAttributes.ReadOnly) ? readOnly : all;
        return e.UnixFileMode & (UnixFileMode)0xFFF;
    }

    private static ManagedFileInfo InfoOf(Found found)
    {
        var (e, type, _) = found;
        long size = type switch
        {
            ManagedFileType.File => e.Length,
            ManagedFileType.SymbolicLink => Encoding.UTF8.GetByteCount(e.LinkTarget!),
            _ => 4096,
        };
        var modified = e.LastWriteTimeUtc;
        return new ManagedFileInfo(type)
        {
            Mode = ModeOf(e, type),
            Size = size,
            LastAccessTime = new DateTimeOffset(e.LastAccessTimeUtc, TimeSpan.Zero),
            LastWriteTime = new DateTimeOffset(modified, TimeSpan.Zero),
            Version = type == ManagedFileType.File ? VersionOf(modified, size) : null,
        };
    }

    public override ValueTask<ManagedFileInfo> GetInfoAsync(string path, CancellationToken cancellationToken)
        => new(InfoOf(Entry(Real(path)) ?? throw NotFound(path)));

    internal override ValueTask<ManagedFileInfo?> FindInfoAsync(string path, CancellationToken cancellationToken)
        => new(Entry(Real(path)) is { } found ? InfoOf(found) : null);

    public override ValueTask<IReadOnlyList<ManagedDirectoryEntry>> ReadDirectoryAsync(string path, CancellationToken cancellationToken)
    {
        string real = Real(path);
        if (!Directory.Exists(real)) throw new FileSystemException(File.Exists(real) ? LinuxErrno.ENOTDIR : LinuxErrno.ENOENT, path);
        // The entries as they are read, without a FileSystemInfo (and its path) for each but a link's
        var entries = new FileSystemEnumerable<ManagedDirectoryEntry>(real, ListedEntry, ListAll)
        {
            // Names the guest could not use (Windows reserved characters are fine to list, but not '/')
            ShouldIncludePredicate = static (ref FileSystemEntry e) => !e.FileName.Contains('/'),
        };
        // Gathered in a pooled array and given in an array of their number (a list would grow through several)
        var pool = ArrayPool<ManagedDirectoryEntry>.Shared;
        var gathered = pool.Rent(64);
        int n = 0;
        try
        {
            foreach (var e in entries)
            {
                if (n == gathered.Length)
                {
                    var bigger = pool.Rent(n * 2);
                    gathered.AsSpan(0, n).CopyTo(bigger);
                    gathered.AsSpan(0, n).Clear();
                    pool.Return(gathered);
                    gathered = bigger;
                }
                gathered[n++] = e;
            }
            return new(gathered.AsSpan(0, n).ToArray());
        }
        finally
        {
            gathered.AsSpan(0, n).Clear(); // no names kept in the pool
            pool.Return(gathered);
        }
    }

    internal override bool FreshListings => true;

    /// <summary>
    /// Every entry, hidden and system ones too, and an error for one that cannot be read: the options of
    /// <see cref="DirectoryInfo.EnumerateFileSystemInfos()"/>.
    /// </summary>
    private static readonly EnumerationOptions ListAll = new() { MatchType = MatchType.Win32, AttributesToSkip = 0, IgnoreInaccessible = false };

    private static ManagedDirectoryEntry ListedEntry(ref FileSystemEntry e)
    {
        // Every link is a reparse point; one of Windows' that is not a link is what it holds
        var type = (e.Attributes & FileAttributes.ReparsePoint) != 0 && e.ToFileSystemInfo().LinkTarget is not null ? ManagedFileType.SymbolicLink
            : e.IsDirectory ? ManagedFileType.Directory : ManagedFileType.File;
        return new ManagedDirectoryEntry(e.FileName.ToString(), type);
    }

    public override ValueTask<string> ReadSymbolicLinkAsync(string path, CancellationToken cancellationToken)
    {
        var e = Entry(Real(path)) ?? throw NotFound(path);
        return new(e.Info.LinkTarget ?? throw new FileSystemException(LinuxErrno.EINVAL, $"{path} is not a symlink"));
    }

    public override ValueTask<ManagedFile> OpenAsync(string path, ManagedFileOpenContext context, CancellationToken cancellationToken)
    {
        string real = Real(path);
        var type = (Entry(real) ?? throw NotFound(path)).Type;
        if (type == ManagedFileType.Directory) throw new FileSystemException(LinuxErrno.EISDIR, path);
        if (type == ManagedFileType.SymbolicLink) throw new FileSystemException(LinuxErrno.ELOOP, $"{path} is a symlink");
        // A handle, without a FileStream around it: every read and write is positional
        var handle = File.OpenHandle(real, FileMode.Open, context.Access, FileShare.ReadWrite | FileShare.Delete);
        return new(new HostFile(handle, context.Access != FileAccess.Read));
    }

    /// <summary>Creates the file open for reading and writing, whatever the guest asked (the guest checks its own access).</summary>
    public override ValueTask<ManagedFile> CreateAsync(string path, UnixFileMode mode, ManagedFileOpenContext context, CancellationToken cancellationToken)
    {
        string real = Real(path);
        if (Entry(real) is not null) throw new FileSystemException(LinuxErrno.EEXIST, path);
        var options = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.ReadWrite,
            Share = FileShare.ReadWrite | FileShare.Delete,
            BufferSize = 0,
        };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = mode & (UnixFileMode)0xFFF;
        // A FileStream for the mode a new file is made with (File.OpenHandle takes none)
        var stream = new FileStream(real, options);
        return new(new HostFile(stream.SafeFileHandle, writable: true, stream));
    }

    public override ValueTask CreateDirectoryAsync(string path, UnixFileMode mode, CancellationToken cancellationToken)
    {
        string real = Real(path);
        if (Entry(real) is not null) throw new FileSystemException(LinuxErrno.EEXIST, path);
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(real);
        else Directory.CreateDirectory(real, mode & (UnixFileMode)0xFFF);
        return default;
    }

    public override ValueTask CreateSymbolicLinkAsync(string path, string target, CancellationToken cancellationToken)
    {
        string real = Real(path);
        if (Entry(real) is not null) throw new FileSystemException(LinuxErrno.EEXIST, path);
        try
        {
            File.CreateSymbolicLink(real, target);
        }
        catch (IOException) when (OperatingSystem.IsWindows())
        {
            throw new FileSystemException(LinuxErrno.EPERM, "creating symlinks needs the privilege on Windows");
        }
        return default;
    }

    public override ValueTask DeleteAsync(string path, bool directory, CancellationToken cancellationToken)
    {
        string real = Real(path);
        var e = Entry(real) ?? throw NotFound(path);
        var type = e.Type;
        if (directory && type != ManagedFileType.Directory) throw new FileSystemException(LinuxErrno.ENOTDIR, path);
        if (!directory && type == ManagedFileType.Directory) throw new FileSystemException(LinuxErrno.EISDIR, path);
        if (type == ManagedFileType.Directory)
        {
            if (Directory.EnumerateFileSystemEntries(real).Any()) throw new FileSystemException(LinuxErrno.ENOTEMPTY, path);
            Directory.Delete(real);
        }
        else e.Kind.Delete();
        return default;
    }

    public override ValueTask RenameAsync(string from, string to, CancellationToken cancellationToken)
    {
        string src = Real(from), dst = Real(to);
        var source = Entry(src) ?? throw NotFound(from);
        var target = Entry(dst);
        bool sourceIsDir = source.Type == ManagedFileType.Directory;
        if (target is { } t)
        {
            bool targetIsDir = t.Type == ManagedFileType.Directory;
            if (sourceIsDir && !targetIsDir) throw new FileSystemException(LinuxErrno.ENOTDIR, to);
            if (!sourceIsDir && targetIsDir) throw new FileSystemException(LinuxErrno.EISDIR, to);
            if (targetIsDir)
            {
                if (Directory.EnumerateFileSystemEntries(dst).Any()) throw new FileSystemException(LinuxErrno.ENOTEMPTY, to);
                Directory.Delete(dst);
            }
        }
        if (sourceIsDir) Directory.Move(src, dst);
        else File.Move(src, dst, overwrite: true);
        return default;
    }

    /// <summary>chmod, truncate and utimes by path; the owner is ignored (host and guest ids mean different users).</summary>
    public override ValueTask SetInfoAsync(string path, ManagedFileChanges changes, CancellationToken cancellationToken)
    {
        string real = Real(path);
        var found = Entry(real) ?? throw NotFound(path);
        var type = found.Type;
        if (type == ManagedFileType.SymbolicLink)
        {
            // Only times could change on a link itself, and .NET cannot set them without following it: ignore
            if (changes.Size is not null) throw new FileSystemException(LinuxErrno.EINVAL);
            return default;
        }
        var e = found.Kind;
        if (changes.Size is { } length)
        {
            if (type == ManagedFileType.Directory) throw new FileSystemException(LinuxErrno.EISDIR, path);
            using var handle = File.OpenHandle(real, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
            RandomAccess.SetLength(handle, length);
        }
        if (changes.Mode is { } m)
        {
            if (OperatingSystem.IsWindows())
            {
                // Only the owner's write bit has a Windows counterpart: the read-only attribute
                var attributes = e.Attributes;
                e.Attributes = m.HasFlag(UnixFileMode.UserWrite) ? attributes & ~FileAttributes.ReadOnly : attributes | FileAttributes.ReadOnly;
            }
            else File.SetUnixFileMode(real, m & (UnixFileMode)0xFFF);
        }
        if (changes.LastAccessTime is { } at) e.LastAccessTimeUtc = at.UtcDateTime;
        if (changes.LastWriteTime is { } mt) e.LastWriteTimeUtc = mt.UtcDateTime;
        return default;
    }

    public override ValueTask<ManagedFileSystemStats> GetStatsAsync(CancellationToken cancellationToken)
    {
        const uint bs = 4096;
        // Windows: of the directory itself. DriveInfo asks of the drive's root, which a process may not be let open
        // (an AppContainer's is not) where the directory is its own to use: that answered 0 free, and programs that
        // check before they write refused to save
        if (OperatingSystem.IsWindows() && GetDiskFreeSpaceExW(Path.EndsInDirectorySeparator(_root) ? _root : _root + '\\', out ulong available, out ulong total, out ulong free))
            return new(new ManagedFileSystemStats(total / bs, free / bs, available / bs, bs));
        try
        {
            var drive = new DriveInfo(_root);
            return new(new ManagedFileSystemStats((ulong)drive.TotalSize / bs, (ulong)drive.TotalFreeSpace / bs, (ulong)drive.AvailableFreeSpace / bs, bs));
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
        {
            return new(new ManagedFileSystemStats(0, 0, 0));
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetDiskFreeSpaceExW(string directory, out ulong freeBytesAvailable, out ulong totalBytes, out ulong totalFreeBytes);

    /// <summary>
    /// An open host file: positional reads and writes on one handle (it survives renames and unlink), and the stream
    /// that opened it, if one did (a created file).
    /// </summary>
    private sealed class HostFile(SafeFileHandle handle, bool writable, FileStream? stream = null) : ManagedFile
    {
        public override ValueTask<int> ReadAsync(long offset, Memory<byte> buffer, CancellationToken cancellationToken)
        {
            var span = buffer.Span;
            int n = 0;
            while (n < span.Length)
            {
                int r = RandomAccess.Read(handle, span[n..], offset + n);
                if (r == 0) break;
                n += r;
            }
            return new(n);
        }

        public override ValueTask<int> WriteAsync(long offset, ReadOnlyMemory<byte> data, CancellationToken cancellationToken)
        {
            RandomAccess.Write(handle, data.Span, offset);
            return new(data.Length);
        }

        public override ValueTask<ManagedFileInfo?> GetInfoAsync(CancellationToken cancellationToken)
        {
            long length = RandomAccess.GetLength(handle);
            var now = DateTime.UtcNow;
            DateTime atime = now, mtime = now;
            var mode = (UnixFileMode)0x1A4; // 0644
            try
            {
                atime = File.GetLastAccessTimeUtc(handle);
                mtime = File.GetLastWriteTimeUtc(handle);
                if (!OperatingSystem.IsWindows()) mode = File.GetUnixFileMode(handle) & (UnixFileMode)0xFFF;
                else mode = (UnixFileMode)(File.GetAttributes(handle).HasFlag(FileAttributes.ReadOnly) ? 0x16D : 0x1FF);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
            return new(new ManagedFileInfo(ManagedFileType.File)
            {
                Mode = mode,
                Size = length,
                LastAccessTime = new DateTimeOffset(atime, TimeSpan.Zero),
                LastWriteTime = new DateTimeOffset(mtime, TimeSpan.Zero),
                Version = VersionOf(mtime, length),
            });
        }

        public override ValueTask SetLengthAsync(long length, CancellationToken cancellationToken)
        {
            if (!writable) throw new FileSystemException(LinuxErrno.EBADF);
            RandomAccess.SetLength(handle, length);
            return default;
        }

        public override ValueTask FlushAsync(CancellationToken cancellationToken)
        {
            if (writable) RandomAccess.FlushToDisk(handle);
            return default;
        }

        public override ValueTask DisposeAsync()
        {
            if (stream is not null) return stream.DisposeAsync();
            handle.Dispose();
            return default;
        }
    }
}

using Rulidot.Devices;
using Rulidot.Runtime.Execution;

namespace Rulidot.Host.Test;

/// <summary>Snapshots without a kernel: the memory copy, the file format, disk identities and the checks of a restore.</summary>
public class SnapshotTests
{
    private const int Page = 4096, Chunk = SnapshotMemory.ChunkSize;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static string TempFile()
    {
        string path = Path.Combine(Path.GetTempPath(), $"rulidot-snapshot-{Guid.NewGuid():N}.img");
        File.WriteAllBytes(path, new byte[1 << 20]);
        return path;
    }

    private static void Delete(string path)
    {
        File.Delete(path);
        File.Delete(path + ".kwsnap");
    }

    [Fact]
    public void TheCopyLeavesOutFreePagesAndZeroChunks()
    {
        using var memory = LinearMemory.Allocate(8); // 512 KiB: 8 chunks, 128 pages
        memory.WriteU8(0, 1);                        // chunk 0: page 0
        memory.WriteU8(Chunk + 5 * Page, 2);         // chunk 1: page 5, free
        memory.WriteU8(Chunk + 6 * Page, 3);         // chunk 1: page 6
        memory.WriteU8(3 * Chunk + 9 * Page, 4);     // chunk 3: page 9, every page of the chunk free
        memory.WriteU8(7 * Chunk + Chunk - 1, 5);    // chunk 7: past the free map
        var free = new byte[16];
        free[(16 + 5) / 8] |= 1 << ((16 + 5) % 8);
        free[6] = free[7] = 0xFF;                    // pages 48 to 63: chunk 3

        var copy = SnapshotMemory.Copy(memory, free, 100, out long freeBytes);

        Assert.Equal(memory.Size, (ulong)copy.Size);
        Assert.Equal(3, copy.ChunkCount);            // 0, 1 and 7
        Assert.Equal(17L * Page, freeBytes);
        var b = new byte[1];
        copy.Read(0, b);
        Assert.Equal(1, b[0]);
        copy.Read(Chunk + 5 * Page, b);
        Assert.Equal(0, b[0]);                       // free: zero in the copy
        copy.Read(Chunk + 6 * Page, b);
        Assert.Equal(3, b[0]);
        copy.Read(3 * Chunk + 9 * Page, b);
        Assert.Equal(0, b[0]);
        copy.Read(8 * Chunk - 1, b);
        Assert.Equal(5, b[0]);
    }

    [Fact]
    public void ARestoreClearsWhatInstantiationWroteAndCopiesTheRest()
    {
        using var source = LinearMemory.Allocate(4);
        source.WriteU64(8, 0x1122334455667788);
        source.WriteU64(3 * Chunk + 16, 42);
        var copy = SnapshotMemory.Copy(source, default, 0, out _);
        Assert.Equal(2, copy.ChunkCount);

        using var target = LinearMemory.Allocate(4);
        target.WriteU64(Chunk + 100, 7);             // data the fresh instance has where the snapshot has none
        target.WriteU64(2 * Chunk + 100, 9);         // above the dirty end: left alone (nothing writes there)
        copy.RestoreInto(target, dirtyEnd: 2 * Chunk);
        Assert.Equal(0x1122334455667788UL, target.ReadU64(8));
        Assert.Equal(0UL, target.ReadU64(Chunk + 100));
        Assert.Equal(9UL, target.ReadU64(2 * Chunk + 100));
        Assert.Equal(42UL, target.ReadU64(3 * Chunk + 16));

        using var other = LinearMemory.Allocate(5);
        Assert.Throws<InvalidOperationException>(() => copy.RestoreInto(other, 0));
    }

    /// <summary>
    /// The pages that a restore which copies the chunks puts in the memory itself, before the guest runs: those of the
    /// chunks kept, and those of the chunks below the dirty end, which it reads through (KernelHost.GetWrittenMemoryPages
    /// leaves them out of the guest's writes).
    /// </summary>
    [Fact]
    public void ARestoreThatCopiesTellsThePagesItPutThere()
    {
        using var source = LinearMemory.Allocate(8);
        source.WriteU8(2 * Chunk + 1, 1);
        source.WriteU8(5 * Chunk + Chunk - 1, 2);
        var copy = SnapshotMemory.Copy(source, default, 0, out _);
        long dirtyEnd = Chunk + 100; // (into chunk 1: all of it is read through)
        bool[] restored = [true, true, true, false, false, true, false, false];
        for (int c = 0; c < 8; c++)
        {
            Assert.Equal(restored[c], copy.IsRestoredPage((long)c * Chunk, dirtyEnd));
            Assert.Equal(restored[c], copy.IsRestoredPage((long)c * Chunk + Chunk - 1, dirtyEnd));
        }
        Assert.False(copy.IsRestoredPage(8L * Chunk, 0));
    }

    /// <summary>
    /// A memory of more chunks than an array holds and than one thread copies: kept in several arrays, written and
    /// read as a file has them, and put back by several threads, every chunk where it was.
    /// </summary>
    [Fact]
    public void AMemoryOfManyChunksIsKeptWrittenReadAndPutBackWhole()
    {
        const int Chunks = 600;
        using var memory = LinearMemory.Allocate(Chunks);
        var kept = new List<int>();
        for (int c = 0; c < Chunks; c++)
        {
            if (c % 3 == 1) continue; // (a third of the chunks are zero)
            kept.Add(c);
            memory.WriteU64((ulong)c * Chunk + (ulong)(c % 7) * 4096 + 24, 0xC0DE000000000000UL | (uint)c);
        }
        var snapshot = new KernelSnapshot { Fingerprint = "f", Tasks = 27, Memory = SnapshotMemory.Copy(memory, default, 0, out _) };
        Assert.Equal(kept.Count, snapshot.Memory.ChunkCount);

        var stream = new MemoryStream();
        snapshot.WriteTo(stream);
        stream.Position = 0;
        var read = KernelSnapshot.ReadFrom(stream);
        Assert.Equal(kept.Count, read.Memory.ChunkCount);
        Assert.Equal(27, read.Tasks);
        Span<byte> word = stackalloc byte[8];
        foreach (var copy in (SnapshotMemory[])[snapshot.Memory, read.Memory])
        {
            using var target = LinearMemory.Allocate(Chunks);
            copy.RestoreInto(target, dirtyEnd: 0);
            for (int c = 0; c < Chunks; c++)
            {
                ulong at = (ulong)c * Chunk + (ulong)(c % 7) * 4096 + 24;
                ulong expected = c % 3 == 1 ? 0 : 0xC0DE000000000000UL | (uint)c;
                Assert.Equal(expected, target.ReadU64(at));
                copy.Read((long)at, word);
                Assert.Equal(expected, BitConverter.ToUInt64(word));
            }
        }

        // A file that is cut short, or whose chunks are not in their order, is no snapshot
        byte[] bytes = stream.ToArray();
        Assert.Throws<EndOfStreamException>(() => KernelSnapshot.ReadFrom(new MemoryStream(bytes, 0, bytes.Length - 100)));
        // (the chunks are the file's end, at a multiple of 64 KiB, and their indices are before them)
        int chunksAt = bytes.Length - kept.Count * Chunk;
        Assert.Equal(0, chunksAt % Chunk);
        byte[] firstTwo = [.. BitConverter.GetBytes(kept[0]), .. BitConverter.GetBytes(kept[1])];
        int indices = bytes.AsSpan(0, chunksAt).LastIndexOf(firstTwo);
        Assert.True(indices > 0);
        BitConverter.TryWriteBytes(bytes.AsSpan(indices + 4), kept[0]); // the second chunk says it is the first
        Assert.Throws<InvalidDataException>(() => KernelSnapshot.ReadFrom(new MemoryStream(bytes)));
    }

    /// <summary>A snapshot of the first version of the format (each chunk's index before its bytes, as upstream writes it) is read as it was.</summary>
    [Fact]
    public void ASnapshotOfTheFirstVersionIsStillRead()
    {
        using var memory = LinearMemory.Allocate(6);
        memory.WriteU32(1 * Chunk + 40, 0x11111111);
        memory.WriteU32(4 * Chunk + 8, 0x44444444);
        var chunks = SnapshotMemory.Copy(memory, default, 0, out _);
        byte[] header = System.Text.Encoding.UTF8.GetBytes($"{{\"version\":1,\"fingerprint\":\"old\",\"memoryBytes\":{memory.Size},\"monotonicMs\":5,\"inputBytes\":2,\"chunks\":2}}");
        var file = new MemoryStream();
        file.Write("KWSNAP1\n"u8);
        file.Write(BitConverter.GetBytes(header.Length));
        file.Write(header);
        file.Write("ok"u8);
        byte[] chunk = new byte[Chunk];
        foreach (int index in (int[])[1, 4])
        {
            file.Write(BitConverter.GetBytes(index));
            chunks.Read((long)index * Chunk, chunk);
            file.Write(chunk);
        }
        file.Position = 0;
        var read = KernelSnapshot.ReadFrom(file);
        Assert.Equal("old", read.Fingerprint);
        Assert.Equal(0, read.Tasks); // (not known: nothing is started ahead for it)
        Assert.Equal("ok"u8.ToArray(), read.Input);
        Assert.Equal(2, read.Memory.ChunkCount);
        using var target = LinearMemory.Allocate(6);
        read.Memory.RestoreInto(target, dirtyEnd: 0);
        Assert.Equal(0x11111111u, target.ReadU32(1 * Chunk + 40));
        Assert.Equal(0x44444444u, target.ReadU32(4 * Chunk + 8));
        Assert.Equal(0u, target.ReadU32(2 * Chunk));
    }

    /// <summary>
    /// A snapshot file's chunks stay in the file (Linux): a restore into a guarded memory maps them, copy on
    /// write, so that what a machine writes is its own and neither the file nor another machine restored from it
    /// sees it; a restore into another memory reads them into their places. What instantiation wrote where the
    /// snapshot has nothing is cleared either way. A file saved over the one that is loaded leaves the loaded
    /// snapshot as it was, and a file that is shorter than its chunks is no snapshot.
    /// </summary>
    [Fact]
    public async Task AFilesChunksAreMappedIntoAGuardedMemoryCopyOnWrite()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "a snapshot file's chunks stay in the file on Linux");
        const int Chunks = 40;
        string path = Path.Combine(Path.GetTempPath(), $"rulidot-{Guid.NewGuid():N}.snap");
        try
        {
            using var memory = LinearMemory.Allocate(Chunks);
            // (runs of chunks side by side, and gaps between them)
            int[] kept = [0, 1, 2, 7, 20, 21, 39];
            foreach (int c in kept) memory.WriteU64((ulong)c * Chunk + 4096 + 8, 0xABCD000000000000UL | (uint)c);
            var snapshot = new KernelSnapshot { Fingerprint = "f", Memory = SnapshotMemory.Copy(memory, default, 0, out _) };
            Assert.False(snapshot.Memory.IsInFile);
            await snapshot.SaveAsync(path, Token);
            byte[] saved = File.ReadAllBytes(path);
            var read = await KernelSnapshot.LoadAsync(path, Token);
            Assert.True(read.Memory.IsInFile);
            Assert.Equal(kept.Length, read.Memory.ChunkCount);

            foreach (bool guarded in (bool[])[true, false])
            {
                if (guarded && !LinearMemory.IsGuardSupported) continue;
                using var first = guarded ? LinearMemory.TryAllocateGuarded(Chunks)! : LinearMemory.Allocate(Chunks);
                using var second = guarded ? LinearMemory.TryAllocateGuarded(Chunks)! : LinearMemory.Allocate(Chunks);
                first.WriteU64(3 * Chunk + 16, 99); // (what instantiation wrote, where the snapshot has nothing)
                first.WriteU64(0 * Chunk + 16, 98); // (and where it has a chunk)
                read.Memory.RestoreInto(first, dirtyEnd: 5 * Chunk);
                Assert.Equal(guarded, read.Memory.Mapped);
                for (int c = 0; c < Chunks; c++)
                    Assert.Equal(kept.Contains(c) ? 0xABCD000000000000UL | (uint)c : 0, first.ReadU64((ulong)c * Chunk + 4096 + 8));
                Assert.Equal(0UL, first.ReadU64(3 * Chunk + 16));
                Assert.Equal(0UL, first.ReadU64(0 * Chunk + 16));
                // What one machine writes is its own
                first.WriteU64(20 * Chunk + 4096 + 8, 1);
                first.WriteU64(21 * Chunk + Chunk - 8, 2);
                read.Memory.RestoreInto(second, dirtyEnd: 0);
                Assert.Equal(0xABCD000000000000UL | 20, second.ReadU64(20 * Chunk + 4096 + 8));
                Assert.Equal(0UL, second.ReadU64(21 * Chunk + Chunk - 8));
                Assert.Equal(1UL, first.ReadU64(20 * Chunk + 4096 + 8));
                Assert.Equal(saved, File.ReadAllBytes(path));
            }

            // Another snapshot saved to the same path: the one that is loaded is the file that was there
            memory.WriteU64(7 * Chunk + 4096 + 8, 7777);
            await new KernelSnapshot { Fingerprint = "g", Memory = SnapshotMemory.Copy(memory, default, 0, out _) }.SaveAsync(path, Token);
            Span<byte> word = stackalloc byte[8];
            read.Memory.Read(7 * Chunk + 4096 + 8, word);
            Assert.Equal(0xABCD000000000000UL | 7, BitConverter.ToUInt64(word));
            Assert.Equal("g", (await KernelSnapshot.LoadAsync(path, Token)).Fingerprint);

            // Written again from the file's chunks, it is the same snapshot
            var again = new MemoryStream();
            read.WriteTo(again);
            Assert.Equal(saved, again.ToArray());

            File.WriteAllBytes(path, saved.AsSpan(0, saved.Length - Chunk).ToArray());
            await Assert.ThrowsAsync<InvalidDataException>(() => KernelSnapshot.LoadAsync(path, Token));
        }
        finally
        {
            File.Delete(path);
        }
    }

    /// <summary>
    /// A snapshot that is taken, or read from a stream, has its chunks in an anonymous file in memory (Linux), which
    /// a restore into a guarded memory maps, copy on write, as it maps a snapshot file's: what a machine writes is its
    /// own, and neither the snapshot nor another machine restored from it sees it; a restore into another memory
    /// copies the chunks. Written out, it is the same snapshot, and a memory with nothing to keep keeps no file.
    /// </summary>
    [Fact]
    public void ASnapshotInMemoryIsMappedIntoAGuardedMemoryCopyOnWrite()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "a snapshot's chunks are in an anonymous file in memory on Linux");
        Assert.SkipWhen(Environment.GetEnvironmentVariable("RULIDOT_SNAPSHOT_MAP") == "0", "RULIDOT_SNAPSHOT_MAP=0 keeps a snapshot's chunks in arrays");
        const int Chunks = 40;
        using var memory = LinearMemory.Allocate(Chunks);
        int[] kept = [0, 1, 2, 7, 20, 21, 39];
        foreach (int c in kept) memory.WriteU64((ulong)c * Chunk + 4096 + 8, 0xABCD000000000000UL | (uint)c);
        var snapshot = new KernelSnapshot { Fingerprint = "f", Memory = SnapshotMemory.Copy(memory, default, 0, out _) };
        Assert.True(snapshot.Memory.IsInMemoryFile);
        Assert.False(snapshot.Memory.IsInFile);
        Assert.Equal(kept.Length, snapshot.Memory.ChunkCount);
        var written = new MemoryStream();
        snapshot.WriteTo(written);
        byte[] saved = written.ToArray();
        var read = KernelSnapshot.ReadFrom(new MemoryStream(saved));
        Assert.True(read.Memory.IsInMemoryFile);

        Span<byte> word = stackalloc byte[8];
        foreach (var copy in (SnapshotMemory[])[snapshot.Memory, read.Memory])
        {
            foreach (bool guarded in (bool[])[true, false])
            {
                if (guarded && !LinearMemory.IsGuardSupported) continue;
                using var first = guarded ? LinearMemory.TryAllocateGuarded(Chunks)! : LinearMemory.Allocate(Chunks);
                using var second = guarded ? LinearMemory.TryAllocateGuarded(Chunks)! : LinearMemory.Allocate(Chunks);
                first.WriteU64(3 * Chunk + 16, 99); // (what instantiation wrote, where the snapshot has nothing)
                first.WriteU64(0 * Chunk + 16, 98); // (and where it has a chunk)
                copy.RestoreInto(first, dirtyEnd: 5 * Chunk);
                Assert.Equal(guarded, copy.Mapped);
                for (int c = 0; c < Chunks; c++)
                    Assert.Equal(kept.Contains(c) ? 0xABCD000000000000UL | (uint)c : 0, first.ReadU64((ulong)c * Chunk + 4096 + 8));
                Assert.Equal(0UL, first.ReadU64(3 * Chunk + 16));
                Assert.Equal(0UL, first.ReadU64(0 * Chunk + 16));
                // What one machine writes is its own
                first.WriteU64(20 * Chunk + 4096 + 8, 1);
                first.WriteU64(21 * Chunk + Chunk - 8, 2);
                copy.RestoreInto(second, dirtyEnd: 0);
                Assert.Equal(0xABCD000000000000UL | 20, second.ReadU64(20 * Chunk + 4096 + 8));
                Assert.Equal(0UL, second.ReadU64(21 * Chunk + Chunk - 8));
                Assert.Equal(1UL, first.ReadU64(20 * Chunk + 4096 + 8));
                copy.Read(20 * Chunk + 4096 + 8, word);
                Assert.Equal(0xABCD000000000000UL | 20, BitConverter.ToUInt64(word));
            }
        }

        // Written out again after the restores, it is the same snapshot
        foreach (var again in (KernelSnapshot[])[snapshot, read])
        {
            var stream = new MemoryStream();
            again.WriteTo(stream);
            Assert.Equal(saved, stream.ToArray());
        }

        // Nothing to keep: no file, and a restore clears what instantiation wrote
        using var zero = LinearMemory.Allocate(4);
        var none = SnapshotMemory.Copy(zero, default, 0, out _);
        Assert.Equal(0, none.ChunkCount);
        Assert.False(none.IsInMemoryFile);
        using var target = LinearMemory.Allocate(4);
        target.WriteU64(Chunk + 8, 5);
        none.RestoreInto(target, dirtyEnd: 2 * Chunk);
        Assert.Equal(0UL, target.ReadU64(Chunk + 8));
    }

    [Fact]
    public void SharesRunSideBySideAndReportWhatFailed()
    {
        var ran = new int[8];
        var threads = new System.Collections.Concurrent.ConcurrentDictionary<int, bool>();
        Shares.Run(ran.Length, i =>
        {
            Interlocked.Increment(ref ran[i]);
            threads[Environment.CurrentManagedThreadId] = true;
        });
        Assert.All(ran, count => Assert.Equal(1, count));
        Assert.Equal(ran.Length, threads.Count);
        Assert.True(threads.ContainsKey(Environment.CurrentManagedThreadId)); // the last share is the caller's

        int calls = 0;
        Shares.Run(1, i => calls += i + 1);
        Shares.Run(0, i => calls += i + 1);
        Assert.Equal(2, calls);

        var failed = Assert.Throws<AggregateException>(() => Shares.Run(4, i =>
        {
            if (i % 2 == 0) throw new InvalidOperationException($"share {i}");
        }));
        Assert.Equal(["share 0", "share 2"], failed.InnerExceptions.Select(e => e.Message).Order());
    }

    [Fact]
    public void TheFileFormatRoundTrips()
    {
        using var memory = LinearMemory.Allocate(4);
        memory.WriteU32(2 * Chunk + 12, 0xDEADBEEF);
        var snapshot = new KernelSnapshot
        {
            Fingerprint = "Linux version 7.3.8+ (test) #1 SMP",
            Cpus = 2,
            Memory64 = true,
            Memory = SnapshotMemory.Copy(memory, default, 0, out _),
            FreeBytes = 12345 * Page,
            MonotonicNanoseconds = 3_141_592_653,
            ConsoleSize = 24 << 16 | 80,
            Input = "ls\r"u8.ToArray(),
            Disks = [new DiskSnapshotState("/x/alpine.erofs", "distro size=1048576 head=0011", 0, "size=1 mtime=2"), new DiskSnapshotState("/x/data.img", "file uid=ab size=4096", 3)],
            Devices = new DeviceSnapshots
            {
                Vsock = new VsockSnapshot(true, 3, 65536)
                {
                    Mounts =
                    [
                        new MountSnapshot("/mnt/share", "/home/me/share", ReadOnly: true)
                        {
                            Export = "fs2",
                            Connection = new VsockConnectionSnapshot(564, 1725261452, 365, 365, 300, 262144, 881, 0xFFFFFFF0),
                            MessageSize = 131072,
                            Fids =
                            [
                                new P9FidSnapshot(0, "/", ManagedFileType.Directory) { Listing = [(".", ManagedFileType.Directory), ("a", ManagedFileType.SymbolicLink)] },
                                new P9FidSnapshot(4, "/held.txt", ManagedFileType.File) { Open = true, Read = true },
                                new P9FidSnapshot(5, "/gone.txt", ManagedFileType.File) { Open = true, Write = true, Orphan = true, Gone = true },
                            ],
                        },
                        // A managed file system's: no host directory; a fid of root's, open for appending
                        new MountSnapshot("/srv/tree", "", ReadOnly: false)
                        {
                            Export = "fs3",
                            Connection = new VsockConnectionSnapshot(564, 1725261453, 10, 10, 0, 262144, 5, 7),
                            MessageSize = 131072,
                            Fids = [new P9FidSnapshot(1, "/log", ManagedFileType.File) { UserId = 0, Open = true, Write = true, Append = true, Direct = true }],
                        },
                    ],
                    Commands =
                    [
                        new CommandSnapshot("myapp") { Paths = [new("/usr/local/bin/myapp", CommandPathKind.Boot), new("/opt/x/myapp", CommandPathKind.Bind)] },
                        new CommandSnapshot("plain"),
                    ],
                },
                Network = new NetworkSnapshot([0x52, 0x54, 0, 0x12, 0x34, 0x56]),
                Shm = new ShmSnapshot(true, [new ShmExportSnapshot(7, 3, 2, 8192, [0x10000, 0x11000])]),
            },
        };
        var stream = new MemoryStream();
        snapshot.WriteTo(stream);
        Assert.Equal("KWSNAP1\n"u8.ToArray(), stream.ToArray()[..8]);
        stream.Position = 0;
        var read = KernelSnapshot.ReadFrom(stream);

        Assert.Equal(snapshot.Fingerprint, read.Fingerprint);
        Assert.Equal(2, read.Cpus);
        Assert.True(read.Memory64);
        Assert.Equal(snapshot.Memory.Size, read.Memory.Size);
        Assert.Equal(1, read.Memory.ChunkCount);
        var word = new byte[4];
        read.Memory.Read(2 * Chunk + 12, word);
        Assert.Equal(0xDEADBEEF, BitConverter.ToUInt32(word));
        Assert.Equal(snapshot.FreeBytes, read.FreeBytes);
        Assert.Equal(snapshot.MonotonicNanoseconds, read.MonotonicNanoseconds);
        Assert.Equal(snapshot.ConsoleSize, read.ConsoleSize);
        Assert.Equal(snapshot.Input, read.Input);
        Assert.Equal(snapshot.Disks, read.Disks);
        Assert.Equal("/x/alpine.erofs", read.DistroDisk?.Name);
        Assert.Equal((true, 3u, 65536u), (read.Devices.Vsock!.Started, read.Devices.Vsock.GuestCid, read.Devices.Vsock.RxMax));
        Assert.Equal(2, read.Devices.Vsock.Mounts.Count);
        var mount = read.Devices.Vsock.Mounts[0];
        var savedMount = snapshot.Devices.Vsock!.Mounts[0];
        Assert.Equal(("/mnt/share", "/home/me/share", true, "fs2", 131072), (mount.GuestPath, mount.HostDirectory, mount.ReadOnly, mount.Export, mount.MessageSize));
        Assert.False(mount.IsManaged);
        var managed = read.Devices.Vsock.Mounts[1];
        Assert.Equal(("/srv/tree", "", true), (managed.GuestPath, managed.HostDirectory, managed.IsManaged));
        Assert.Equal(snapshot.Devices.Vsock.Mounts[1].Fids[0], Assert.Single(managed.Fids)); // its user and O_APPEND
        Assert.Equal(savedMount.Connection, mount.Connection);
        Assert.Equal(3, mount.Fids.Count);
        Assert.Equal([(".", ManagedFileType.Directory), ("a", ManagedFileType.SymbolicLink)], mount.Fids[0].Listing!);
        Assert.Equal(savedMount.Fids[1], mount.Fids[1]);
        Assert.Equal(savedMount.Fids[2], mount.Fids[2]); // an orphan keeps how it was opened (its writes answer ESTALE, not EBADF)
        Assert.Equal(["myapp", "plain"], read.Devices.Vsock.Commands.Select(c => c.Name));
        Assert.Equal([new("/usr/local/bin/myapp", CommandPathKind.Boot), new CommandPathSnapshot("/opt/x/myapp", CommandPathKind.Bind)], read.Devices.Vsock.Commands[0].Paths);
        Assert.Empty(read.Devices.Vsock.Commands[1].Paths);
        Assert.Equal(snapshot.Devices.Network!.Mac, read.Devices.Network!.Mac);
        var export = Assert.Single(read.Devices.Shm!.Exports);
        Assert.Equal((7u, 3u, 2u, 8192UL), (export.Id, export.Flags, export.Generation, export.Size));
        Assert.Equal([0x10000u, 0x11000u], export.Pages);
    }

    [Fact]
    public void DevicesThatHadNotStartedStayConfiguredInTheFile()
    {
        using var memory = LinearMemory.Allocate(1);
        var snapshot = new KernelSnapshot
        {
            Fingerprint = "f",
            Memory = SnapshotMemory.Copy(memory, default, 0, out _),
            Devices = new DeviceSnapshots { Vsock = new VsockSnapshot(false, 0, 0), Network = new NetworkSnapshot(null) },
        };
        var stream = new MemoryStream();
        snapshot.WriteTo(stream);
        stream.Position = 0;
        var read = KernelSnapshot.ReadFrom(stream);
        Assert.False(read.Devices.Vsock!.Started);
        Assert.Null(read.Devices.Network!.Mac);
        Assert.Null(read.Devices.Shm);
        Assert.Null(read.DistroDisk);
        Assert.Equal(0, read.Memory.ChunkCount);
    }

    [Fact]
    public void AnythingButASnapshotIsRefused()
    {
        Assert.Throws<InvalidDataException>(() => KernelSnapshot.ReadFrom(new MemoryStream("KWSNAP2\n...."u8.ToArray())));
        Assert.Throws<EndOfStreamException>(() => KernelSnapshot.ReadFrom(new MemoryStream("KWSN"u8.ToArray())));
    }

    [Fact]
    public async Task SavedToAFileAndLoadedAgain()
    {
        string path = Path.Combine(Path.GetTempPath(), $"rulidot-{Guid.NewGuid():N}.snap");
        try
        {
            using var memory = LinearMemory.Allocate(2);
            memory.WriteU8(77, 77);
            var snapshot = new KernelSnapshot { Fingerprint = "f", Memory = SnapshotMemory.Copy(memory, default, 0, out _) };
            await snapshot.SaveAsync(path, Token);
            var read = await KernelSnapshot.LoadAsync(path, Token);
            var b = new byte[1];
            read.Memory.Read(77, b);
            Assert.Equal(77, b[0]);
            Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(path)!, Path.GetFileName(path) + ".*.tmp"));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task AWritableFileCountsItsGenerationsInASidecar()
    {
        string path = TempFile();
        try
        {
            using (var disk = new FileBlockDevice(path))
            {
                var first = disk.GetSnapshotState();
                Assert.Equal(0, first.Generation);
                Assert.False(File.Exists(disk.SidecarPath)); // made by the first snapshot only
                await disk.WriteAsync(0, new byte[512], Token);
                Assert.Equal(1, disk.GetSnapshotState().Generation);
                await disk.WriteAsync(512, new byte[512], Token);
                Assert.Equal(1, disk.GetSnapshotState().Generation); // one generation until the next seal

                var sealedState = disk.Seal();
                Assert.Equal(1, sealedState.Generation);
                Assert.True(File.Exists(disk.SidecarPath));
                Assert.Equal(sealedState, disk.GetSnapshotState());
            }
            // Another process (here another open) sees the same state, until it writes
            using (var again = new FileBlockDevice(path))
            {
                var state = again.GetSnapshotState();
                Assert.Equal(1, state.Generation);
                Assert.Contains("uid=", state.Identity);
                Assert.Null(DiskSnapshots.Mismatch([state], [again]));
                await again.WriteAsync(0, new byte[512], Token);
                Assert.Equal(2, again.GetSnapshotState().Generation);
                Assert.Contains("written after the snapshot", DiskSnapshots.Mismatch([state], [again]));
            }
            using (var third = new FileBlockDevice(path))
                Assert.Equal(2, third.GetSnapshotState().Generation); // stored before the data it covers
        }
        finally
        {
            Delete(path);
        }
    }

    [Fact]
    public void AReadOnlyFileIsKnownByItsContentAndStamp()
    {
        string path = TempFile();
        try
        {
            DiskSnapshotState state;
            using (var disk = new FileBlockDevice(path, readOnly: true))
            {
                state = disk.Seal();
                Assert.StartsWith("file-ro size=1048576 head=", state.Identity);
                Assert.Equal(0, state.Generation);
            }
            using (var same = new FileBlockDevice(path, readOnly: true))
                Assert.Null(DiskSnapshots.Mismatch([state], [same]));

            // Another program writes the image: another stamp
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(-5));
            using (var changed = new FileBlockDevice(path, readOnly: true))
                Assert.Contains("changed by another program", DiskSnapshots.Mismatch([state], [changed]));

            // Another content: another identity
            using (var f = File.OpenWrite(path)) f.Write([1, 2, 3]);
            using (var other = new FileBlockDevice(path, readOnly: true))
                Assert.Contains("is not the disk of the snapshot", DiskSnapshots.Mismatch([state], [other]));
        }
        finally
        {
            Delete(path);
        }
    }

    [Fact]
    public async Task AnInMemoryOverlayCanBeInASnapshotOnlyUnwritten()
    {
        string path = TempFile();
        try
        {
            using var file = new FileBlockDevice(path, readOnly: true);
            using var overlay = new MemoryBlockDevice(file);
            var state = overlay.Seal();
            Assert.StartsWith("overlay file-ro ", state.Identity);
            using (var fresh = new MemoryBlockDevice(new FileBlockDevice(path, readOnly: true), ownsBase: true))
                Assert.Null(DiskSnapshots.Mismatch([state], [fresh]));

            await overlay.WriteAsync(0, new byte[512], Token);
            Assert.Throws<InvalidOperationException>(() => overlay.GetSnapshotState());
            Assert.Contains("cannot be in a snapshot", DiskSnapshots.Mismatch([state], [overlay]));

            using var empty = new MemoryBlockDevice(1 << 20);
            Assert.Equal("memory size=1048576", empty.Seal().Identity);
        }
        finally
        {
            Delete(path);
        }
    }

    [Fact]
    public void ARestoreNeedsTheSameDisksAndDevices()
    {
        using var a = new MemoryBlockDevice(1 << 20);
        using var b = new MemoryBlockDevice(2 << 20);
        var saved = new[] { a.GetSnapshotState() };
        Assert.Null(DiskSnapshots.Mismatch(saved, [a]));
        Assert.Contains("is missing", DiskSnapshots.Mismatch([.. saved, b.GetSnapshotState()], [a]));
        Assert.Contains("was not in the snapshot", DiskSnapshots.Mismatch(saved, [a, b]));
        Assert.Contains("is not the disk of the snapshot", DiskSnapshots.Mismatch(saved, [b]));

        byte[] mac = [0x52, 0x54, 0, 0x12, 0x34, 0x56];
        var devices = new DeviceSnapshots { Vsock = new VsockSnapshot(true, 3, 4096), Network = new NetworkSnapshot(mac) };
        Assert.Null(devices.Mismatch(vsock: true, network: true, mac, shm: false));
        Assert.Contains("has a vsock device", devices.Mismatch(vsock: false, network: true, mac, shm: false));
        Assert.Contains("no shm device", devices.Mismatch(vsock: true, network: true, mac, shm: true));
        Assert.Contains("another MAC", devices.Mismatch(vsock: true, network: true, [0x52, 0x54, 0, 0x12, 0x34, 0x57], shm: false));
    }

    [Fact]
    public async Task APlaceholderIsKnownByItsShapeAndAnyDiskOfThatShapeTakesItsPlace()
    {
        string path = TempFile();
        try
        {
            using var placeholder = new PlaceholderBlockDevice(1 << 20, readOnly: false, BlockDeviceFeatures.Flush);
            var state = placeholder.Seal();
            Assert.Equal("placeholder size=1048576 block=512 rw features=2", state.Identity);
            Assert.Equal(state, placeholder.GetSnapshotState());

            // Zeros, and nothing to write
            var read = new byte[4096];
            Array.Fill(read, (byte)0xFF);
            await placeholder.ReadAsync(512, read, Token);
            Assert.Equal(new byte[4096], read);
            await Assert.ThrowsAsync<InvalidOperationException>(async () => await placeholder.WriteAsync(0, new byte[512], Token));

            // A file of its size takes its place, written or not, in a snapshot before or not
            using (var disk = new FileBlockDevice(path))
            {
                Assert.Equal(state.Identity, PlaceholderBlockDevice.For(disk).Seal().Identity);
                Assert.Null(DiskSnapshots.Mismatch([state], [disk]));
                await disk.WriteAsync(0, new byte[512], Token);
                disk.Seal();
                Assert.Null(DiskSnapshots.Mismatch([state], [disk]));
            }
            // And a disk that could not be in a snapshot itself: nothing of it is checked but its shape
            using (var memory = new MemoryBlockDevice(1 << 20))
            {
                await memory.WriteAsync(0, new byte[512], Token);
                var asMemory = PlaceholderBlockDevice.For(memory).Seal();
                Assert.Null(DiskSnapshots.Mismatch([asMemory], [memory]));
                // (it can do more than the file: the guest's driver was told so when it started)
                Assert.Contains("not of the shape of the snapshot's placeholder", DiskSnapshots.Mismatch([state], [memory]));
            }

            // Another size, or read-only where the placeholder was not
            using (var readOnly = new FileBlockDevice(path, readOnly: true))
                Assert.Contains("not of the shape of the snapshot's placeholder", DiskSnapshots.Mismatch([state], [readOnly]));
            using (var larger = new PlaceholderBlockDevice(2 << 20, readOnly: false, BlockDeviceFeatures.Flush))
                Assert.Contains("size=2097152", DiskSnapshots.Mismatch([state], [larger]));
            // A disk in a placeholder's place only where the snapshot has one
            using (var disk = new FileBlockDevice(path))
                Assert.Contains("is not the disk of the snapshot", DiskSnapshots.Mismatch([disk.Seal()], [placeholder]));
        }
        finally
        {
            Delete(path);
        }
    }
}

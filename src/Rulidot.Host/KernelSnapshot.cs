using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using Rulidot.Devices;
using Rulidot.Runtime.Execution;

namespace Rulidot.Host;

/// <summary>
/// A saved machine (<see cref="KernelHost.SnapshotAsync"/>; upstream js/core/snapshot.ts). The kernel parks every
/// task at a point where all of its state is in memory, so a snapshot is the guest's memory plus a few host values;
/// <see cref="KernelOptions.Restore"/> resumes it in another kernel host, in this process or another.
/// </summary>
/// <remarks>
/// Disks are not copied: the snapshot records each disk's identity and write generation
/// (<see cref="ISnapshotBlockDevice"/>), and a restore refuses a disk that changed since. The devices keep what the
/// kernel told their host side once (<see cref="DeviceSnapshots"/>). Connections do not survive a restore: the kernel
/// resets its vsock connections, and the network stack answers TCP segments of flows it does not know with a reset.
/// Host directories mounted in the guest do (<see cref="VsockSnapshot.Mounts"/>): the kernel keeps their connections,
/// and the restored host serves them on, given the same directories (<see cref="KernelOptions.RestoreMounts"/>).
/// </remarks>
public sealed class KernelSnapshot
{
    /// <summary>The version this host writes and reads.</summary>
    public const int CurrentVersion = 2;

    private const string Magic = "KWSNAP1\n";

    /// <summary>The kernel build it came from (its <c>linux_banner</c>); a restore refuses another.</summary>
    public required string Fingerprint { get; init; }

    /// <summary>The CPUs the machine had. A restore needs as many: each task is held on its CPU.</summary>
    public int Cpus { get; init; } = 1;

    /// <summary>Whether the kernel's memory was a memory64 one (the kernel as it is built, not lowered to a 32-bit memory). A restore needs a kernel of the same kind.</summary>
    public bool Memory64 { get; init; }

    /// <summary>
    /// The tasks the machine had parked, each on a thread of the host's, which a restore starts again all at once:
    /// it has as many threads started ahead (<see cref="KernelHost.PrepareRestore"/>). 0 where it is not known (a
    /// snapshot of an earlier host, or upstream's).
    /// </summary>
    public int Tasks { get; init; }

    /// <summary>All of the guest's memory; the pages the kernel reported free are zero.</summary>
    public required SnapshotMemory Memory { get; init; }

    /// <summary>Bytes of free pages left out of <see cref="Memory"/> (0 if the kernel reported none).</summary>
    public long FreeBytes { get; init; }

    /// <summary>The guest's monotonic clock at the snapshot; a restore continues from it.</summary>
    public long MonotonicNanoseconds { get; init; }

    /// <summary>The console size, rows &lt;&lt; 16 | columns, 0 when unknown.</summary>
    public int ConsoleSize { get; init; }

    /// <summary>Console input the guest had not read yet.</summary>
    public byte[] Input { get; init; } = [];

    /// <summary>The disks, in order (/dev/wda, wdb, ...); a restore needs the same ones, unchanged.</summary>
    public IReadOnlyList<DiskSnapshotState> Disks { get; init; } = [];

    /// <summary>The host side of the other devices.</summary>
    public DeviceSnapshots Devices { get; init; } = new();

    /// <summary>
    /// The disk a restore boots the distro from: the first disk, when the machine had a distro image
    /// (its <see cref="DiskSnapshotState.Name"/> is the image's path), else null.
    /// </summary>
    public DiskSnapshotState? DistroDisk => Disks is [var first, ..] && first.Identity.StartsWith("distro ", StringComparison.Ordinal) ? first : null;

    /// <summary>
    /// Writes the snapshot: the magic <c>KWSNAP1\n</c>, a u32 header length, the JSON header (everything but the memory
    /// and the input), the input, the index of each 64 KiB chunk of the memory that is not zero (a u32 each,
    /// little-endian), zeros up to the next multiple of 64 KiB from the snapshot's start, then the chunks' bytes one
    /// after another. The chunks so start at a multiple of the system's page in a file that starts with the
    /// snapshot, where a restore maps them (<see cref="SnapshotMemory"/>). This is version 2 of the format. Version
    /// 1, upstream unkernel's, which <see cref="ReadFrom"/> reads as well, has each chunk's index before its bytes.
    /// </summary>
    public void WriteTo(Stream stream)
    {
        var header = new MemoryStream();
        using (var json = new Utf8JsonWriter(header))
        {
            json.WriteStartObject();
            json.WriteNumber("version", CurrentVersion);
            json.WriteString("fingerprint", Fingerprint);
            json.WriteNumber("cpus", Cpus);
            json.WriteNumber("tasks", Tasks);
            json.WriteBoolean("memory64", Memory64);
            json.WriteNumber("memoryBytes", Memory.Size);
            json.WriteNumber("freeBytes", FreeBytes);
            json.WriteNumber("monotonicMs", MonotonicNanoseconds / 1e6);
            json.WriteNumber("monotonicNs", MonotonicNanoseconds);
            json.WriteNumber("consoleSize", ConsoleSize);
            json.WriteNumber("inputBytes", Input.Length);
            json.WriteNumber("chunks", Memory.ChunkCount);
            json.WriteStartArray("disks");
            foreach (var d in Disks)
            {
                json.WriteStartObject();
                json.WriteString("name", d.Name);
                json.WriteString("identity", d.Identity);
                json.WriteNumber("gen", d.Generation);
                if (d.Stamp is not null) json.WriteString("stamp", d.Stamp);
                json.WriteEndObject();
            }
            json.WriteEndArray();
            json.WritePropertyName("devices");
            Devices.Write(json);
            json.WriteString("host", "rulidot");
            json.WriteEndObject();
        }
        Span<byte> word = stackalloc byte[4];
        stream.Write(Encoding.ASCII.GetBytes(Magic));
        BinaryPrimitives.WriteUInt32LittleEndian(word, (uint)header.Length);
        stream.Write(word);
        stream.Write(header.GetBuffer().AsSpan(0, (int)header.Length));
        stream.Write(Input);
        Memory.WriteIndicesTo(stream);
        long written = Magic.Length + 4 + header.Length + Input.Length + (long)Memory.ChunkCount * sizeof(uint);
        stream.Write(new byte[(int)(ChunksAt(written) - written)]);
        Memory.WriteChunksTo(stream);
    }

    // Where the chunks start in a snapshot whose header, input and indices are this long
    private static long ChunksAt(long length) => (length + SnapshotMemory.FileAlignment - 1) / SnapshotMemory.FileAlignment * SnapshotMemory.FileAlignment;

    /// <summary>Reads a snapshot that <see cref="WriteTo"/> wrote.</summary>
    /// <exception cref="InvalidDataException">The stream holds no snapshot, or one of another version.</exception>
    public static KernelSnapshot ReadFrom(Stream stream) => ReadFrom(stream, null);

    // (with the file the stream reads from its start: the chunks of a version 2 snapshot stay in the file)
    private static KernelSnapshot ReadFrom(Stream stream, Microsoft.Win32.SafeHandles.SafeFileHandle? file)
    {
        Span<byte> word = stackalloc byte[Magic.Length];
        stream.ReadExactly(word);
        if (!word.SequenceEqual(Encoding.ASCII.GetBytes(Magic))) throw new InvalidDataException("not an unkernel snapshot");
        stream.ReadExactly(word[..4]);
        uint headerLength = BinaryPrimitives.ReadUInt32LittleEndian(word);
        if (headerLength > 64 * 1024 * 1024) throw new InvalidDataException("the snapshot's header is too large");
        var header = new byte[headerLength];
        stream.ReadExactly(header);
        using var json = JsonDocument.Parse(header);
        var h = json.RootElement;
        int version = h.GetProperty("version").GetInt32();
        if (version is not (1 or CurrentVersion)) throw new InvalidDataException($"unsupported snapshot version {version}");
        bool memory64 = h.TryGetProperty("memory64", out var m64) && m64.ValueKind == JsonValueKind.True;
        long size = h.GetProperty("memoryBytes").GetInt64();
        if (size <= 0 || size % SnapshotMemory.ChunkSize != 0) throw new InvalidDataException($"bad memory size {size}");
        int inputBytes = h.GetProperty("inputBytes").GetInt32();
        int chunks = h.GetProperty("chunks").GetInt32();
        long monotonic = h.TryGetProperty("monotonicNs", out var ns) && ns.TryGetInt64(out long n)
            ? n
            : (long)(h.GetProperty("monotonicMs").GetDouble() * 1e6);
        var disks = new List<DiskSnapshotState>();
        if (h.TryGetProperty("disks", out var ds) && ds.ValueKind == JsonValueKind.Array)
        {
            foreach (var d in ds.EnumerateArray())
            {
                disks.Add(new DiskSnapshotState(d.GetProperty("name").GetString() ?? "", d.GetProperty("identity").GetString() ?? "",
                    d.GetProperty("gen").GetInt64(), d.TryGetProperty("stamp", out var st) && st.ValueKind == JsonValueKind.String ? st.GetString() : null));
            }
        }
        var input = new byte[inputBytes];
        stream.ReadExactly(input);
        if (chunks < 0 || chunks > size / SnapshotMemory.ChunkSize) throw new InvalidDataException($"bad chunk count {chunks}");
        SnapshotMemory memory;
        if (version == 1) memory = SnapshotMemory.ReadRecordsFrom(stream, size, chunks);
        else
        {
            int[] indices = SnapshotMemory.ReadIndicesFrom(stream, size, chunks);
            long read = Magic.Length + 4 + (long)headerLength + inputBytes + (long)chunks * sizeof(uint), at = ChunksAt(read);
            // (where a restore maps the chunks or reads them into their places: elsewhere the file is read now and let go)
            if (file is not null && OperatingSystem.IsLinux()) memory = SnapshotMemory.InFile(file, at, size, indices);
            else
            {
                stream.ReadExactly(new byte[(int)(at - read)]);
                memory = SnapshotMemory.ReadChunksFrom(stream, size, indices);
            }
        }
        return new KernelSnapshot
        {
            Fingerprint = h.GetProperty("fingerprint").GetString() ?? "",
            Cpus = h.TryGetProperty("cpus", out var cpus) && cpus.TryGetInt32(out int c) && c > 1 ? c : 1,
            Memory64 = memory64,
            Tasks = h.TryGetProperty("tasks", out var tasks) && tasks.TryGetInt32(out int t) && t > 0 ? t : 0,
            Memory = memory,
            FreeBytes = h.TryGetProperty("freeBytes", out var fb) && fb.TryGetInt64(out long f) ? f : 0,
            MonotonicNanoseconds = monotonic,
            ConsoleSize = h.TryGetProperty("consoleSize", out var cs) && cs.TryGetInt32(out int s) ? s : 0,
            Input = input,
            Disks = disks,
            Devices = h.TryGetProperty("devices", out var dev) && dev.ValueKind == JsonValueKind.Object ? DeviceSnapshots.Read(dev) : new(),
        };
    }

    /// <summary>Writes the snapshot to a file (<see cref="WriteTo"/>), through a temporary file next to it, so that a failed write leaves no partial snapshot.</summary>
    public async Task SaveAsync(string path, CancellationToken cancellationToken = default)
    {
        string full = System.IO.Path.GetFullPath(path);
        string temp = $"{full}.{Environment.ProcessId}.tmp";
        try
        {
            await using (var file = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20, FileOptions.Asynchronous))
            {
                await Task.Run(() => WriteTo(file), cancellationToken).ConfigureAwait(false);
                file.Flush(flushToDisk: true);
            }
            File.Move(temp, full, overwrite: true);
        }
        catch
        {
            try { File.Delete(temp); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            throw;
        }
    }

    /// <summary>
    /// Reads a snapshot file (<see cref="ReadFrom(Stream)"/>). Of a file of the current version the header, the
    /// input and the chunks' indices are read, and the chunks stay in the file, which the snapshot keeps open: a
    /// restore maps them from there or reads them into the guest's memory (<see cref="SnapshotMemory.IsInFile"/>).
    /// The file is to stay as it is while the snapshot is used; <see cref="SaveAsync"/> replaces a file and leaves
    /// the one that was open as it was.
    /// </summary>
    public static async Task<KernelSnapshot> LoadAsync(string path, CancellationToken cancellationToken = default)
    {
        // (one handle for what is read now and what stays in the file: a file that replaces this one meanwhile is another)
        var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, FileOptions.SequentialScan);
        try
        {
            var snapshot = await Task.Run(() => ReadFrom(new HandleReader(handle), handle), cancellationToken).ConfigureAwait(false);
            if (!snapshot.Memory.IsInFile) handle.Dispose();
            return snapshot;
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    // A file read from its start through a handle that is somebody else's to close
    private sealed class HandleReader(Microsoft.Win32.SafeHandles.SafeFileHandle file) : Stream
    {
        private long _position;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => RandomAccess.GetLength(file);
        public override long Position { get => _position; set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            int n = RandomAccess.Read(file, buffer, _position);
            _position += n;
            return n;
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}

/// <summary>
/// A snapshot's memory: the guest's whole memory as chunks of 64 KiB, of which only those that are not zero are kept.
/// </summary>
/// <remarks>
/// The chunks of a snapshot file that has them at a multiple of the system's page
/// (<see cref="KernelSnapshot.CurrentVersion"/>) stay in the file: <see cref="KernelSnapshot.LoadAsync"/> reads the
/// header and the chunks' indices, and a restore maps the chunks into the guest's memory, copy on write (Linux, a
/// guarded memory), or reads them straight into it. Nothing of the memory then passes through the heap, and where it
/// is mapped a page is read when the guest first touches it and copied when the guest first writes to it; machines
/// restored from one file share the pages none of them has written. The chunks of a snapshot that was taken or read
/// from a stream are, on Linux, in an anonymous file in memory that a restore maps in the same way
/// (<see cref="SnapshotMemoryFile"/>), and elsewhere, or where the system gives no such file, in arrays of a few
/// megabytes, which a restore copies.
/// </remarks>
public sealed partial class SnapshotMemory
{
    /// <summary>The size of a chunk.</summary>
    public const int ChunkSize = 65536;
    private const int Page = 4096, PagesPerChunk = ChunkSize / Page;
    // (4 MiB to an array: one that is being filled wastes no more than that)
    private const int ChunksPerBlock = 64;
    /// <summary>What the chunks' bytes start at a multiple of in a snapshot file: no system's page is larger.</summary>
    internal const int FileAlignment = 65536;

    private readonly int[] _indices;
    // The chunks' bytes, one after another: in arrays, or in a file from _fileOffset on, which is a snapshot file or
    // an anonymous file in memory (_shared, which has a view of it too)
    private readonly byte[][]? _blocks;
    private readonly Microsoft.Win32.SafeHandles.SafeFileHandle? _file;
    private readonly long _fileOffset;
    private readonly SnapshotMemoryFile? _shared;

    private SnapshotMemory(long size, int[] indices, byte[][] blocks)
    {
        Size = size;
        _indices = indices;
        _blocks = blocks;
    }

    private SnapshotMemory(long size, int[] indices, Microsoft.Win32.SafeHandles.SafeFileHandle file, long fileOffset)
    {
        Size = size;
        _indices = indices;
        _file = file;
        _fileOffset = fileOffset;
    }

    private SnapshotMemory(long size, int[] indices, SnapshotMemoryFile shared)
    {
        Size = size;
        _indices = indices;
        _shared = shared;
        _file = shared.File;
    }

    /// <summary>The guest's memory size in bytes.</summary>
    public long Size { get; }

    /// <summary>The chunks kept (the others are zero).</summary>
    public int ChunkCount => _indices.Length;

    /// <summary>The bytes kept.</summary>
    public long StoredBytes => (long)_indices.Length * ChunkSize;

    /// <summary>The chunks are in the snapshot's file, not in this process's memory: a restore maps or reads them from there.</summary>
    public bool IsInFile => _file is not null && _shared is null;

    /// <summary>The chunks are in an anonymous file in memory (Linux), which a restore maps as it maps a snapshot file.</summary>
    internal bool IsInMemoryFile => _shared is not null;

    /// <summary>
    /// The pages of the memory that a machine restored from this snapshot is about to write (page numbers, in pages of
    /// <see cref="Environment.SystemPageSize"/>), in about the order it writes them: what one that was restored before
    /// wrote, as <see cref="Rulidot.Host.KernelHost.GetWrittenMemoryPages"/> told it. A restore has a thread of its own
    /// write them while the guest runs, so that the guest finds them there and does not wait for the system to give
    /// each its page when it first writes it (<c>MemoryPages</c>). None by default; the snapshot's file does not keep
    /// them, and whoever keeps the file keeps them beside it.
    /// </summary>
    public ReadOnlyMemory<int> WrittenPages
    {
        get => Volatile.Read(ref _writtenPages);
        // (a copy, as one reference: a restore on another thread reads the list or the one before it, never part of one)
        set => Volatile.Write(ref _writtenPages, value.ToArray());
    }

    private int[] _writtenPages = [];

    // Where the chunks of a snapshot that is taken or read from a stream go, when it is not arrays: an anonymous file
    // in memory of the chunks' bytes (Linux, and RULIDOT_SNAPSHOT_MAP not 0, which has the chunks copied)
    private static SnapshotMemoryFile? NewMemoryFile(int chunks) => s_map && chunks > 0 ? SnapshotMemoryFile.TryCreate() : null;

    private static byte[] NewBlock(int chunks) => GC.AllocateUninitializedArray<byte>(chunks * ChunkSize);

    // The chunks of block b among `chunks`
    private static int ChunksOf(int block, int chunks) => Math.Min(ChunksPerBlock, chunks - block * ChunksPerBlock);

    private void CopyChunk(int i, Span<byte> destination)
    {
        if (_blocks is not null) _blocks[i / ChunksPerBlock].AsSpan(i % ChunksPerBlock * ChunkSize, ChunkSize).CopyTo(destination);
        else if (_shared is not null) _shared.CopyTo((long)i * ChunkSize, destination[..ChunkSize]);
        else ReadFile(_file!, _fileOffset + (long)i * ChunkSize, destination[..ChunkSize]);
    }

    private static void ReadFile(Microsoft.Win32.SafeHandles.SafeFileHandle file, long offset, Span<byte> into)
    {
        while (!into.IsEmpty)
        {
            int n = RandomAccess.Read(file, into, offset);
            if (n == 0) throw new EndOfStreamException("the snapshot's file is shorter than it was");
            offset += n;
            into = into[n..];
        }
    }

    /// <summary>The chunks' indices as a snapshot file has them: a u32 each, little-endian.</summary>
    internal void WriteIndicesTo(Stream stream)
    {
        byte[] bytes = new byte[_indices.Length * sizeof(uint)];
        for (int i = 0; i < _indices.Length; i++) BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(i * sizeof(uint)), (uint)_indices[i]);
        stream.Write(bytes);
    }

    /// <summary>The chunks' bytes, one after another in the order of their indices.</summary>
    internal void WriteChunksTo(Stream stream)
    {
        if (_blocks is not null)
        {
            for (int b = 0; b < _blocks.Length; b++) stream.Write(_blocks[b], 0, ChunksOf(b, _indices.Length) * ChunkSize);
            return;
        }
        if (_shared is not null)
        {
            _shared.WriteTo(stream);
            return;
        }
        byte[] buffer = new byte[ChunkSize];
        for (int i = 0; i < _indices.Length; i++)
        {
            CopyChunk(i, buffer);
            stream.Write(buffer);
        }
    }

    private static int[] CheckIndices(ReadOnlySpan<byte> bytes, long size)
    {
        long count = size / ChunkSize;
        var indices = new int[bytes.Length / sizeof(uint)];
        for (int i = 0; i < indices.Length; i++)
        {
            uint index = BinaryPrimitives.ReadUInt32LittleEndian(bytes[(i * sizeof(uint))..]);
            if (index >= count || (i > 0 && index <= indices[i - 1])) throw new InvalidDataException($"bad chunk index {index}");
            indices[i] = (int)index;
        }
        return indices;
    }

    /// <summary>Reads the indices of <paramref name="chunks"/> chunks (<see cref="WriteIndicesTo"/>) of a memory of <paramref name="size"/> bytes.</summary>
    /// <exception cref="InvalidDataException">An index is outside the memory, or the indices do not ascend.</exception>
    internal static int[] ReadIndicesFrom(Stream stream, long size, int chunks)
    {
        byte[] bytes = new byte[chunks * sizeof(uint)];
        stream.ReadExactly(bytes);
        return CheckIndices(bytes, size);
    }

    /// <summary>Reads the chunks of these indices (<see cref="WriteChunksTo"/>) into an anonymous file in memory, or into arrays.</summary>
    internal static SnapshotMemory ReadChunksFrom(Stream stream, long size, int[] indices)
    {
        if (NewMemoryFile(indices.Length) is { } shared)
        {
            byte[] buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(ChunksPerBlock * ChunkSize);
            try
            {
                for (int b = 0, count = (indices.Length + ChunksPerBlock - 1) / ChunksPerBlock; b < count; b++)
                {
                    var block = buffer.AsSpan(0, ChunksOf(b, indices.Length) * ChunkSize);
                    stream.ReadExactly(block);
                    shared.Append(block);
                }
                shared.Finish();
                return new SnapshotMemory(size, indices, shared);
            }
            catch
            {
                shared.Dispose();
                throw;
            }
            finally
            {
                System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
            }
        }
        var blocks = new byte[(indices.Length + ChunksPerBlock - 1) / ChunksPerBlock][];
        for (int b = 0; b < blocks.Length; b++) stream.ReadExactly(blocks[b] = NewBlock(ChunksOf(b, indices.Length)));
        return new SnapshotMemory(size, indices, blocks);
    }

    /// <summary>The chunks of these indices where a file has them, from <paramref name="offset"/> on: they stay there.</summary>
    /// <exception cref="InvalidDataException">The file is shorter than its chunks.</exception>
    internal static SnapshotMemory InFile(Microsoft.Win32.SafeHandles.SafeFileHandle file, long offset, long size, int[] indices)
    {
        if (RandomAccess.GetLength(file) < offset + (long)indices.Length * ChunkSize) throw new InvalidDataException("the snapshot's file is shorter than its chunks");
        return new SnapshotMemory(size, indices, file, offset);
    }

    /// <summary>
    /// Reads <paramref name="chunks"/> records of the first version of the format (each chunk's index, a u32, then
    /// its bytes), of a memory of <paramref name="size"/> bytes.
    /// </summary>
    /// <exception cref="InvalidDataException">An index is outside the memory, or the indices do not ascend.</exception>
    internal static SnapshotMemory ReadRecordsFrom(Stream stream, long size, int chunks)
    {
        byte[] indices = new byte[chunks * sizeof(uint)];
        if (NewMemoryFile(chunks) is { } shared)
        {
            byte[] chunk = new byte[ChunkSize];
            try
            {
                for (int i = 0; i < chunks; i++)
                {
                    stream.ReadExactly(indices.AsSpan(i * sizeof(uint), sizeof(uint)));
                    stream.ReadExactly(chunk);
                    shared.Append(chunk);
                }
                var checkedIndices = CheckIndices(indices, size);
                shared.Finish();
                return new SnapshotMemory(size, checkedIndices, shared);
            }
            catch
            {
                shared.Dispose();
                throw;
            }
        }
        var blocks = new byte[(chunks + ChunksPerBlock - 1) / ChunksPerBlock][];
        for (int b = 0, i = 0; b < blocks.Length; b++)
        {
            int count = ChunksOf(b, chunks);
            var block = blocks[b] = NewBlock(count);
            for (int r = 0; r < count; r++, i++)
            {
                stream.ReadExactly(indices.AsSpan(i * sizeof(uint), sizeof(uint)));
                stream.ReadExactly(block.AsSpan(r * ChunkSize, ChunkSize));
            }
        }
        return new SnapshotMemory(size, CheckIndices(indices, size), blocks);
    }

    // What Copy makes: chunks appended to an anonymous file in memory, made with the first of them, or to blocks that
    // are allocated as they are needed
    private sealed unsafe class Builder(long size)
    {
        // (a file's appends of chunks that are side by side in the memory are one write: _run bytes from _runAt)
        private const int MaxRun = 64 << 20;
        private readonly List<int> _indices = [];
        private readonly List<byte[]> _blocks = [];
        private SnapshotMemoryFile? _shared;
        private bool _arrays;
        private byte* _runAt;
        private int _run;

        /// <summary>Appends chunk <paramref name="index"/>, whose bytes are at <paramref name="at"/> and stay there until <see cref="Build"/>.</summary>
        public void AddInPlace(int index, byte* at)
        {
            if (File() is not null)
            {
                if (_run > 0 && (at != _runAt + _run || _run + ChunkSize > MaxRun)) Flush();
                if (_run == 0) _runAt = at;
                _run += ChunkSize;
                _indices.Add(index);
            }
            else Add(index, new ReadOnlySpan<byte>(at, ChunkSize));
        }

        /// <summary>Appends the bytes of chunk <paramref name="index"/>, which is after those added before.</summary>
        public void Add(int index, ReadOnlySpan<byte> bytes)
        {
            if (File() is { } shared)
            {
                Flush();
                shared.Append(bytes);
            }
            else
            {
                int chunk = _indices.Count % ChunksPerBlock;
                if (chunk == 0) _blocks.Add(NewBlock(ChunksPerBlock));
                bytes.CopyTo(_blocks[^1].AsSpan(chunk * ChunkSize, ChunkSize));
            }
            _indices.Add(index);
        }

        public SnapshotMemory Build()
        {
            if (_shared is null) return new(size, [.. _indices], [.. _blocks]);
            Flush();
            _shared.Finish();
            return new(size, [.. _indices], _shared);
        }

        /// <summary>Lets go of what was kept (the copy failed).</summary>
        public void Abandon() => _shared?.Dispose();

        // The file, made with the first chunk, or null: the chunks go to arrays
        private SnapshotMemoryFile? File()
        {
            if (_shared is null && !_arrays && (_shared = NewMemoryFile(1)) is null) _arrays = true;
            return _shared;
        }

        private void Flush()
        {
            if (_run == 0) return;
            _shared!.Append(new ReadOnlySpan<byte>(_runAt, _run));
            _run = 0;
        }
    }

    /// <summary>Reads guest memory at <paramref name="address"/> from the snapshot (for tests and tools).</summary>
    public void Read(long address, Span<byte> destination)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(address);
        if (address + destination.Length > Size) throw new ArgumentOutOfRangeException(nameof(address));
        byte[]? buffer = null;
        while (!destination.IsEmpty)
        {
            int chunk = (int)(address / ChunkSize), at = (int)(address % ChunkSize);
            int n = Math.Min(destination.Length, ChunkSize - at);
            int i = Array.BinarySearch(_indices, chunk);
            if (i < 0) destination[..n].Clear();
            else
            {
                CopyChunk(i, buffer ??= new byte[ChunkSize]);
                buffer.AsSpan(at, n).CopyTo(destination);
            }
            destination = destination[n..];
            address += n;
        }
    }

    /// <summary>
    /// Copies the guest's memory, leaving out the pages the kernel reported free (<paramref name="free"/>: one bit per
    /// 4 KiB page, least significant bit first, for the first <paramref name="freeBits"/> pages; empty for none): they
    /// read as zero in the copy, which is what a restore gives them. Chunks that are zero are not kept.
    /// </summary>
    internal static unsafe SnapshotMemory Copy(LinearMemory memory, ReadOnlySpan<byte> free, long freeBits, out long freeBytes)
    {
        long size = (long)memory.Size;
        long pages = Math.Min(Math.Min(freeBits, size / Page), (long)free.Length * 8);
        var kept = new Builder(size);
        long freePages = 0;
        byte* p = memory.Pointer;
        byte[]? partial = null; // (a chunk that has free pages, put together without them)
        try
        {
            for (long c = 0, count = size / ChunkSize; c < count; c++)
            {
                var source = new ReadOnlySpan<byte>(p + c * ChunkSize, ChunkSize);
                // The chunk's 16 pages are two bytes of the map
                int freeMask = 0;
                long first = c * PagesPerChunk;
                if (first < pages)
                {
                    int at = (int)(first >> 3);
                    freeMask = free[at] | (at + 1 < free.Length ? free[at + 1] << 8 : 0);
                    if (pages - first < PagesPerChunk) freeMask &= (1 << (int)(pages - first)) - 1;
                    freePages += int.PopCount(freeMask);
                }
                if (freeMask == 0xFFFF) continue;
                if (freeMask == 0)
                {
                    if (source.IndexOfAnyExcept((byte)0) < 0) continue;
                    kept.AddInPlace((int)c, p + c * ChunkSize);
                    continue;
                }
                bool any = false;
                for (int pg = 0; pg < PagesPerChunk; pg++)
                {
                    if ((freeMask & (1 << pg)) != 0) continue;
                    var page = source.Slice(pg * Page, Page);
                    if (page.IndexOfAnyExcept((byte)0) < 0) continue;
                    if (!any)
                    {
                        partial ??= new byte[ChunkSize];
                        Array.Clear(partial);
                        any = true;
                    }
                    page.CopyTo(partial.AsSpan(pg * Page));
                }
                if (any) kept.Add((int)c, partial);
            }
            freeBytes = freePages * Page;
            return kept.Build();
        }
        catch
        {
            kept.Abandon();
            throw;
        }
    }

    // RULIDOT_SNAPSHOT_MAP=0: a snapshot file's chunks are read into the guest's memory, not mapped into it, and those
    // of a snapshot in memory are in arrays, copied
    private static readonly bool s_map = Environment.GetEnvironmentVariable("RULIDOT_SNAPSHOT_MAP") != "0";

    /// <summary>
    /// Puts the snapshot into a fresh instance's memory of the same size: the chunks kept, and zero in the others
    /// below <paramref name="dirtyEnd"/>, the end of what instantiation may have written (the kernel image's
    /// <c>_end</c>); the memory above it is still zero, and untouched pages stay uncommitted. Chunks that are in
    /// a file, a snapshot file or an anonymous file in memory, are mapped from it where that can be (Linux, a
    /// guarded memory), copy on write, and else read from it into their places; chunks in arrays are copied. Returns
    /// whether all of them were mapped (<see cref="Mapped"/>): where they were not, the pages that the restore put in the
    /// memory itself are told by <see cref="IsRestoredPage"/>.
    /// </summary>
    internal unsafe bool RestoreInto(LinearMemory memory, long dirtyEnd)
    {
        if ((long)memory.Size != Size) throw new InvalidOperationException($"the memory is {memory.Size} bytes, the snapshot's {Size}");
        byte* p = memory.Pointer;
        long dirtyChunks = Math.Min((dirtyEnd + ChunkSize - 1) / ChunkSize, Size / ChunkSize);
        int next = 0;
        for (long c = 0; c < dirtyChunks; c++)
        {
            while (next < _indices.Length && _indices[next] < c) next++;
            if (next < _indices.Length && _indices[next] == c) continue;
            var chunk = new Span<byte>(p + c * ChunkSize, ChunkSize);
            if (chunk.IndexOfAnyExcept((byte)0) >= 0) chunk.Clear();
        }
        Mapped = false;
        if (_file is not null && s_map && memory.IsGuarded && OperatingSystem.IsLinux() && FileAlignment % Environment.SystemPageSize == 0 && _fileOffset % Environment.SystemPageSize == 0)
        {
            // A run of chunks that are side by side in the memory is side by side in the file: one mapping
            int from = 0;
            bool mapped = true;
            while (mapped && from < _indices.Length)
            {
                int to = from + 1;
                while (to < _indices.Length && _indices[to] == _indices[to - 1] + 1) to++;
                mapped = MapPrivate(p + (long)_indices[from] * ChunkSize, (nuint)((long)(to - from) * ChunkSize), _file, _fileOffset + (long)from * ChunkSize);
                if (mapped) from = to;
            }
            if (mapped)
            {
                Mapped = true;
                return true;
            }
            // (what could not be mapped is read, from the first run that was refused on: what is mapped stays)
            ReadChunks(p, from, _indices.Length);
            return false;
        }
        // The chunks are apart from one another and each is written once: several threads copy them, a share of
        // the chunks each (most of a copy's time is the system giving the memory its pages, which it does for the
        // threads side by side). A small snapshot is not worth the threads' start.
        int threads = Math.Min(Math.Min(Environment.ProcessorCount, 4), _indices.Length / ParallelChunks);
        int share = (_indices.Length + Math.Max(1, threads) - 1) / Math.Max(1, threads);
        nint memoryBase = (nint)p;
        Shares.Run(threads, t => ReadChunks((byte*)memoryBase, t * share, Math.Min(_indices.Length, (t + 1) * share)));
        return false;
    }

    /// <summary>Whether the last restore mapped the chunks from the snapshot's file (for tests and a trace).</summary>
    internal bool Mapped { get; private set; }

    /// <summary>
    /// Whether a restore that read or copied the chunks into the memory, rather than mapped them
    /// (<see cref="RestoreInto"/> with the same <paramref name="dirtyEnd"/>), put the system's page at
    /// <paramref name="offset"/> there itself, before the guest ran: a page of a chunk kept, which it wrote, or one below
    /// the dirty end, which it read through (and cleared where instantiation had written it). Such a page is no write
    /// of the guest's (<see cref="KernelHost.GetWrittenMemoryPages"/>). A page of the system's is of one chunk: none is
    /// larger (<see cref="FileAlignment"/>).
    /// </summary>
    internal bool IsRestoredPage(long offset, long dirtyEnd)
    {
        long chunk = offset / ChunkSize;
        return chunk < (dirtyEnd + ChunkSize - 1) / ChunkSize || (chunk <= int.MaxValue && Array.BinarySearch(_indices, (int)chunk) >= 0);
    }

    // (a thread for at least 4 MiB)
    private const int ParallelChunks = 64;

    private unsafe void ReadChunks(byte* memory, int from, int to)
    {
        for (int i = from; i < to; i++)
            CopyChunk(i, new Span<byte>(memory + (long)_indices[i] * ChunkSize, ChunkSize));
    }

    // A file's bytes at an address of the guest's memory, in place of what is there, private to this process:
    // read when they are first touched and copied when they are first written to
    private static unsafe bool MapPrivate(byte* address, nuint length, Microsoft.Win32.SafeHandles.SafeFileHandle file, long offset)
    {
        const int ProtRead = 1, ProtWrite = 2, MapPrivateFlag = 0x02, MapFixed = 0x10;
        bool held = false;
        try
        {
            file.DangerousAddRef(ref held);
            return Native.mmap((nint)address, length, ProtRead | ProtWrite, MapPrivateFlag | MapFixed, (int)file.DangerousGetHandle(), offset) == (nint)address;
        }
        finally
        {
            if (held) file.DangerousRelease();
        }
    }

    private static partial class Native
    {
        [System.Runtime.InteropServices.LibraryImport("libc", SetLastError = true)]
        internal static partial nint mmap(nint address, nuint length, int protection, int flags, int fd, long offset);
    }
}

/// <summary>
/// Work in shares that run side by side, on threads of their own for as long as the work takes. For a few
/// milliseconds of work at a machine's start: the thread pool and <c>Parallel</c> take longer than that to get
/// going when it is a process's first use of them (15 to 30 ms for a first <c>Parallel.For</c> in a process that
/// has just started), and a thread starts in a tenth of a millisecond.
/// </summary>
internal static class Shares
{
    /// <summary>Runs <paramref name="share"/> for 0 to <paramref name="count"/> - 1, the last on the calling thread, and returns when all are done (at most one share: on the calling thread alone).</summary>
    /// <exception cref="AggregateException">Shares threw.</exception>
    public static void Run(int count, Action<int> share)
    {
        if (count <= 1)
        {
            share(0);
            return;
        }
        var threads = new Thread[count - 1];
        var failures = new System.Collections.Concurrent.ConcurrentQueue<Exception>();
        for (int t = 0; t < threads.Length; t++)
        {
            int index = t;
            threads[t] = new Thread(() =>
            {
                try { share(index); }
                catch (Exception e) { failures.Enqueue(e); }
            }) { IsBackground = true, Name = "Rulidot share" };
            threads[t].Start();
        }
        try { share(count - 1); }
        catch (Exception e) { failures.Enqueue(e); }
        foreach (var thread in threads) thread.Join();
        if (!failures.IsEmpty) throw new AggregateException(failures);
    }
}

/// <summary>
/// The host side of each device a snapshot's machine had: what the kernel told it once and does not tell a restored
/// host again. A device that is not null was configured; its <c>Started</c> says whether the kernel had started its
/// driver (it then starts it after the restore, as at boot). A restore needs the same devices configured.
/// </summary>
public sealed record DeviceSnapshots
{
    /// <summary>kwvsock, or null when the machine had no vsock device.</summary>
    public VsockSnapshot? Vsock { get; init; }
    /// <summary>rulidot-net, or null when the machine had no network.</summary>
    public NetworkSnapshot? Network { get; init; }
    /// <summary>Virtual evdev input, separate from the console byte queue.</summary>
    public InputSnapshot? Input { get; init; }
    /// <summary>kwshm, or null when the machine did not offer it.</summary>
    public ShmSnapshot? Shm { get; init; }
    /// <summary>The virtio balloon of free page reporting, or null when the machine did not offer it.</summary>
    public BalloonSnapshot? Balloon { get; init; }
    /// <summary>The sound card's playback stream (kwsnd), or null when the machine had no sound card.</summary>
    public SoundSnapshot? Sound { get; init; }
    /// <summary>The sound card's capture stream, or null when the machine's card had none.</summary>
    public SoundSnapshot? SoundIn { get; init; }

    internal void Write(Utf8JsonWriter json)
    {
        json.WriteStartObject();
        if (Vsock is { } v)
        {
            json.WritePropertyName("vsock");
            if (!v.Started) json.WriteNullValue();
            else
            {
                json.WriteStartObject();
                json.WriteNumber("cid", v.GuestCid);
                json.WriteNumber("rxMax", v.RxMax);
                if (v.Mounts.Count > 0)
                {
                    json.WriteStartObject("mounts");
                    json.WriteStartArray("mounts");
                    foreach (var m in v.Mounts) m.Write(json);
                    json.WriteEndArray();
                    json.WriteEndObject();
                }
                if (v.Commands.Count > 0)
                {
                    json.WriteStartArray("commands");
                    foreach (var c in v.Commands) c.Write(json);
                    json.WriteEndArray();
                }
                json.WriteEndObject();
            }
        }
        if (Network is { } n)
        {
            json.WritePropertyName("network");
            if (n.Mac is null) json.WriteNullValue();
            else
            {
                json.WriteStartObject();
                json.WriteStartArray("mac");
                foreach (byte b in n.Mac) json.WriteNumberValue(b);
                json.WriteEndArray();
                json.WriteEndObject();
            }
        }
        if (Input is { } input)
        {
            json.WriteStartObject("input");
            json.WriteNumber("mask", input.Mask);
            Numbers("keys", input.Keys);
            Numbers("buttons", input.Buttons);
            Numbers("tabletButtons", input.TabletButtons);
            Numbers("queue", input.Queue);
            json.WriteEndObject();

            void Numbers(string name, int[] values)
            {
                json.WriteStartArray(name);
                foreach (int value in values) json.WriteNumberValue(value);
                json.WriteEndArray();
            }
        }
        if (Shm is { } s)
        {
            json.WritePropertyName("shm");
            if (!s.Started) json.WriteNullValue();
            else
            {
                json.WriteStartObject();
                json.WriteStartArray("exports");
                foreach (var e in s.Exports)
                {
                    json.WriteStartObject();
                    json.WriteNumber("id", e.Id);
                    json.WriteNumber("flags", e.Flags);
                    json.WriteNumber("gen", e.Generation);
                    json.WriteNumber("size", e.Size);
                    json.WriteStartArray("pages");
                    foreach (uint page in e.Pages) json.WriteNumberValue(page);
                    json.WriteEndArray();
                    json.WriteEndObject();
                }
                json.WriteEndArray();
                json.WriteEndObject();
            }
        }
        if (Balloon is { } balloon)
        {
            json.WriteStartObject("balloon");
            json.WriteNumber("actual", balloon.Actual);
            json.WriteNumber("status", balloon.Transport.Status);
            json.WriteNumber("features", balloon.Transport.Features);
            json.WriteStartArray("queues");
            foreach (var q in balloon.Transport.Queues)
            {
                json.WriteStartObject();
                json.WriteNumber("index", q.Index);
                json.WriteNumber("size", q.Size);
                json.WriteNumber("desc", q.Desc);
                json.WriteNumber("avail", q.Avail);
                json.WriteNumber("used", q.Used);
                json.WriteNumber("lastAvail", q.LastAvail);
                json.WriteEndObject();
            }
            json.WriteEndArray();
            json.WriteEndObject();
        }
        // (upstream's shape: null where the kernel had not probed the card, else {"state": {...}})
        if (Sound is { } sound) WriteSound(json, "sound", sound);
        if (SoundIn is { } soundIn) WriteSound(json, "soundIn", soundIn);
        json.WriteEndObject();
    }

    private static void WriteSound(Utf8JsonWriter json, string name, SoundSnapshot sound)
    {
        json.WritePropertyName(name);
        if (!sound.Probed)
        {
            json.WriteNullValue();
            return;
        }
        json.WriteStartObject();
        json.WriteStartObject("state");
        json.WriteBoolean("open", sound.State.Open);
        json.WriteBoolean("playing", sound.State.Running);
        json.WritePropertyName("format");
        if (sound.State.Format is { } f)
        {
            json.WriteStartObject();
            json.WriteNumber("rate", f.Rate);
            json.WriteNumber("channels", f.Channels);
            json.WriteNumber("format", (int)f.Sample);
            json.WriteNumber("frameBytes", f.FrameBytes);
            json.WriteEndObject();
        }
        else json.WriteNullValue();
        json.WriteEndObject();
        json.WriteEndObject();
    }

    private static SoundSnapshot ReadSound(JsonElement e)
    {
        if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty("state", out var s)) return new SoundSnapshot(false, SoundState.Closed);
        SoundFormat? format = s.TryGetProperty("format", out var f) && f.ValueKind == JsonValueKind.Object
            ? new SoundFormat(f.GetProperty("rate").GetInt32(), f.GetProperty("channels").GetInt32(), (SoundSampleFormat)f.GetProperty("format").GetInt32())
            : null;
        return new SoundSnapshot(true, new SoundState(s.GetProperty("open").GetBoolean(), s.GetProperty("playing").GetBoolean(), format));
    }

    internal static DeviceSnapshots Read(JsonElement d)
    {
        VsockSnapshot? vsock = null;
        NetworkSnapshot? network = null;
        ShmSnapshot? shm = null;
        if (d.TryGetProperty("vsock", out var v))
        {
            vsock = v.ValueKind == JsonValueKind.Object
                ? new VsockSnapshot(true, v.GetProperty("cid").GetUInt32(), v.GetProperty("rxMax").GetUInt32())
                {
                    Mounts = v.TryGetProperty("mounts", out var ms) && ms.ValueKind == JsonValueKind.Object && ms.TryGetProperty("mounts", out var list)
                        ? [.. list.EnumerateArray().Select(MountSnapshot.Read)]
                        : [],
                    Commands = v.TryGetProperty("commands", out var cs) && cs.ValueKind == JsonValueKind.Array
                        ? [.. cs.EnumerateArray().Select(CommandSnapshot.Read)]
                        : [],
                }
                : new VsockSnapshot(false, 0, 0);
        }
        if (d.TryGetProperty("network", out var n))
        {
            network = new NetworkSnapshot(n.ValueKind == JsonValueKind.Object && n.TryGetProperty("mac", out var mac)
                ? [.. mac.EnumerateArray().Select(b => b.GetByte())]
                : null);
        }
        if (d.TryGetProperty("shm", out var s))
        {
            var exports = new List<ShmExportSnapshot>();
            if (s.ValueKind == JsonValueKind.Object && s.TryGetProperty("exports", out var es))
            {
                foreach (var e in es.EnumerateArray())
                {
                    exports.Add(new ShmExportSnapshot(e.GetProperty("id").GetUInt32(), e.GetProperty("flags").GetUInt32(), e.GetProperty("gen").GetUInt32(),
                        e.GetProperty("size").GetUInt64(), [.. e.GetProperty("pages").EnumerateArray().Select(p => p.GetUInt32())]));
                }
            }
            shm = new ShmSnapshot(s.ValueKind == JsonValueKind.Object, exports);
        }
        BalloonSnapshot? balloon = null;
        if (d.TryGetProperty("balloon", out var b) && b.ValueKind == JsonValueKind.Object)
        {
            balloon = new BalloonSnapshot(new VirtioDeviceSnapshot(VirtioBalloon.Id, b.GetProperty("status").GetInt32(), b.GetProperty("features").GetUInt64(),
                [.. b.GetProperty("queues").EnumerateArray().Select(q => new VirtqueueSnapshot(q.GetProperty("index").GetInt32(), q.GetProperty("size").GetInt32(),
                    q.GetProperty("desc").GetUInt64(), q.GetProperty("avail").GetUInt64(), q.GetProperty("used").GetUInt64(), q.GetProperty("lastAvail").GetUInt16()))]),
                b.GetProperty("actual").GetUInt32());
        }
        InputSnapshot? input = null;
        if (d.TryGetProperty("input", out var evdev))
        {
            int[] Numbers(string name) => [.. evdev.GetProperty(name).EnumerateArray().Select(v => v.GetInt32())];
            input = new InputSnapshot(evdev.GetProperty("mask").GetInt32(), Numbers("keys"), Numbers("buttons"),
                Numbers("tabletButtons"), Numbers("queue"));
        }
        return new DeviceSnapshots
        {
            Input = input,
            Vsock = vsock,
            Network = network,
            Shm = shm,
            Balloon = balloon,
            Sound = d.TryGetProperty("sound", out var sound) ? ReadSound(sound) : null,
            SoundIn = d.TryGetProperty("soundIn", out var soundIn) ? ReadSound(soundIn) : null,
        };
    }

    /// <summary>
    /// Why a machine with these devices configured (<paramref name="vsock"/>, <paramref name="network"/> with the MAC
    /// <paramref name="mac"/>, <paramref name="shm"/>, the balloon of free page reporting <paramref name="balloon"/>, a
    /// sound card <paramref name="sound"/> with capture <paramref name="soundIn"/>) cannot resume a snapshot with
    /// these, or null if it can: the restored kernel has exactly the drivers it had.
    /// </summary>
    public string? Mismatch(bool vsock, bool network, ReadOnlySpan<byte> mac, bool shm, bool balloon = false, bool sound = false, bool soundIn = false)
        => Mismatch(vsock, network, mac, shm, balloon, sound, soundIn, input: false);

    /// <summary>Check all devices, including the virtual input devices registered at boot.</summary>
    public string? Mismatch(bool vsock, bool network, ReadOnlySpan<byte> mac, bool shm, bool balloon, bool sound, bool soundIn, bool input)
    {
        foreach (var (kind, had, present) in (ReadOnlySpan<(string, bool, bool)>)[("vsock", Vsock is not null, vsock), ("network", Network is not null, network), ("shm", Shm is not null, shm),
            ("free page reporting (virtio balloon)", Balloon is not null, balloon), ("sound", Sound is not null, sound), ("sound capture", SoundIn is not null, soundIn),
            ("virtual input", Input is not null, input)])
        {
            if (had && !present) return $"the snapshot has a {kind} device, which this machine is not given";
            if (!had && present) return $"the snapshot has no {kind} device, but this machine is given one";
        }
        if (Network?.Mac is { } saved && network && !mac.SequenceEqual(saved)) return "the network device has another MAC than in the snapshot";
        return null;
    }
}

/// <summary>Open evdev mask, pressed codes and pending events as device/type/code/value tuples.</summary>
public sealed record InputSnapshot(int Mask, int[] Keys, int[] Buttons, int[] TabletButtons, int[] Queue);

/// <summary>A stream of the sound card in a snapshot (kwsnd): whether the kernel had probed the card, and the stream's state.</summary>
public sealed record SoundSnapshot(bool Probed, SoundState State);

/// <summary>The virtio balloon of free page reporting in a snapshot: its transport, and the size its driver said it has.</summary>
public sealed record BalloonSnapshot(VirtioDeviceSnapshot Transport, uint Actual);

/// <summary>A kwvirtio device's transport in a snapshot: its virtio ID, the driver's status and features, and its queues.</summary>
public sealed record VirtioDeviceSnapshot(int DeviceId, int Status, ulong Features, IReadOnlyList<VirtqueueSnapshot> Queues);

/// <summary>A split virtqueue in a snapshot: its rings in the kernel's memory and the next available slot the device takes.</summary>
public sealed record VirtqueueSnapshot(int Index, int Size, ulong Desc, ulong Avail, ulong Used, ushort LastAvail);

/// <summary>kwvsock's host side in a snapshot: the guest's CID and the largest packet it takes, once its driver started.</summary>
public sealed record VsockSnapshot(bool Started, uint GuestCid, uint RxMax)
{
    /// <summary>The host directories mounted in the guest, whose connections the restored kernel keeps.</summary>
    public IReadOnlyList<MountSnapshot> Mounts { get; init; } = [];

    /// <summary>
    /// The host commands the guest had (Rulidot's <c>LinuxMachine.Commands</c>): their names in /run/kw/bin and the
    /// guest paths that run them. Their handlers are host objects and do not travel: a restore is given its commands,
    /// and the guest's are made to match them.
    /// </summary>
    public IReadOnlyList<CommandSnapshot> Commands { get; init; } = [];
}

/// <summary>How a guest path runs a host command (<see cref="CommandPathSnapshot"/>).</summary>
public enum CommandPathKind
{
    /// <summary>A symlink to kwbox put into the initramfs at boot; it stays.</summary>
    Boot,
    /// <summary>A symlink into /run/kw/bin made while the machine ran.</summary>
    Link,
    /// <summary>kwbox bind-mounted over a regular file of the guest.</summary>
    Bind,
}

/// <summary>A host command in a snapshot: its name, and the guest paths that ran it.</summary>
public sealed record CommandSnapshot(string Name)
{
    public IReadOnlyList<CommandPathSnapshot> Paths { get; init; } = [];

    internal void Write(Utf8JsonWriter json)
    {
        json.WriteStartObject();
        json.WriteString("name", Name);
        json.WriteStartArray("paths");
        foreach (var p in Paths)
        {
            json.WriteStartObject();
            json.WriteString("path", p.Path);
            json.WriteString("kind", p.Kind.ToString().ToLowerInvariant());
            json.WriteEndObject();
        }
        json.WriteEndArray();
        json.WriteEndObject();
    }

    internal static CommandSnapshot Read(JsonElement c) => new(c.GetProperty("name").GetString() ?? "")
    {
        Paths = c.TryGetProperty("paths", out var ps) && ps.ValueKind == JsonValueKind.Array
            ? [.. ps.EnumerateArray().Select(p => new CommandPathSnapshot(p.GetProperty("path").GetString() ?? "",
                Enum.TryParse<CommandPathKind>(p.TryGetProperty("kind", out var k) ? k.GetString() : null, ignoreCase: true, out var kind) ? kind : CommandPathKind.Link))]
            : [],
    };
}

/// <summary>A guest path that ran a host command at a snapshot, and how.</summary>
public sealed record CommandPathSnapshot(string Path, CommandPathKind Kind);

/// <summary>
/// A file system mounted in the guest (<c>LinuxMachine.MountAsync</c>), as a snapshot keeps it: where, from which host
/// directory (for messages: a restore is given the file system again; empty for a <see cref="ManagedFileSystem"/>), and
/// its 9p session with its open files and vsock connection, which a restore takes over.
/// </summary>
public sealed record MountSnapshot(string GuestPath, string HostDirectory, bool ReadOnly)
{
    internal string Export { get; init; } = "";
    internal VsockConnectionSnapshot Connection { get; init; } = new(0, 0, 0, 0, 0, 0, 0, 0);
    internal int MessageSize { get; init; }
    internal IReadOnlyList<P9FidSnapshot> Fids { get; init; } = [];

    /// <summary>It was served by a <see cref="ManagedFileSystem"/> (it has no <see cref="HostDirectory"/>).</summary>
    public bool IsManaged => HostDirectory.Length == 0;

    // The layout of upstream's mounts (path, readOnly, export: name, conn, msize, fids), with the host directory and
    // each fid's user
    internal void Write(Utf8JsonWriter json)
    {
        json.WriteStartObject();
        json.WriteString("path", GuestPath);
        json.WriteBoolean("readOnly", ReadOnly);
        json.WriteString("host", HostDirectory);
        json.WriteStartObject("export");
        json.WriteString("name", Export);
        json.WriteStartObject("conn");
        var c = Connection;
        json.WriteNumber("localPort", c.LocalPort);
        json.WriteNumber("remotePort", c.RemotePort);
        json.WriteNumber("rxCnt", c.RxCnt);
        json.WriteNumber("fwdCnt", c.FwdCnt);
        json.WriteNumber("sentFwd", c.SentFwd);
        json.WriteNumber("peerBufAlloc", c.PeerBufAlloc);
        json.WriteNumber("peerFwdCnt", c.PeerFwdCnt);
        json.WriteNumber("txCnt", c.TxCnt);
        json.WriteEndObject();
        json.WriteNumber("msize", MessageSize);
        json.WriteStartArray("fids");
        foreach (var f in Fids)
        {
            json.WriteStartObject();
            json.WriteNumber("fid", f.Fid);
            json.WriteString("path", f.Path);
            json.WriteString("type", TypeName(f.Type));
            json.WriteNumber("uid", f.UserId);
            if (f.Open)
            {
                json.WriteStartObject("open");
                json.WriteBoolean("read", f.Read);
                json.WriteBoolean("write", f.Write);
                json.WriteBoolean("append", f.Append);
                if (f.Direct) json.WriteBoolean("direct", true);
                json.WriteEndObject();
            }
            if (f.Orphan) json.WriteBoolean("orphan", true);
            if (f.Gone) json.WriteBoolean("gone", true);
            if (f.Listing is { } listing)
            {
                json.WriteStartArray("dir");
                foreach (var (name, type) in listing)
                {
                    json.WriteStartObject();
                    json.WriteString("name", name);
                    json.WriteString("type", TypeName(type));
                    json.WriteEndObject();
                }
                json.WriteEndArray();
            }
            json.WriteEndObject();
        }
        json.WriteEndArray();
        json.WriteEndObject();
        json.WriteEndObject();
    }

    internal static MountSnapshot Read(JsonElement m)
    {
        var e = m.GetProperty("export");
        var c = e.GetProperty("conn");
        var fids = new List<P9FidSnapshot>();
        foreach (var f in e.GetProperty("fids").EnumerateArray())
        {
            bool open = f.TryGetProperty("open", out var o) && o.ValueKind == JsonValueKind.Object;
            bool orphan = f.TryGetProperty("orphan", out var or) && or.ValueKind == JsonValueKind.True;
            fids.Add(new P9FidSnapshot(f.GetProperty("fid").GetUInt32(), f.GetProperty("path").GetString() ?? "/", TypeOf(f.GetProperty("type").GetString()))
            {
                UserId = f.TryGetProperty("uid", out var uid) && uid.ValueKind == JsonValueKind.Number ? uid.GetUInt32() : 1000,
                Open = open || orphan,
                Read = open && o.TryGetProperty("read", out var r) && r.ValueKind == JsonValueKind.True,
                Write = open && o.TryGetProperty("write", out var w) && w.ValueKind == JsonValueKind.True,
                Append = open && o.TryGetProperty("append", out var a) && a.ValueKind == JsonValueKind.True,
                Direct = open && o.TryGetProperty("direct", out var direct) && direct.ValueKind == JsonValueKind.True,
                Orphan = orphan,
                Gone = f.TryGetProperty("gone", out var g) && g.ValueKind == JsonValueKind.True,
                Listing = f.TryGetProperty("dir", out var d) && d.ValueKind == JsonValueKind.Array
                    ? [.. d.EnumerateArray().Select(x => (x.GetProperty("name").GetString() ?? "", TypeOf(x.GetProperty("type").GetString())))]
                    : null,
            });
        }
        return new MountSnapshot(m.GetProperty("path").GetString() ?? "", m.TryGetProperty("host", out var h) ? h.GetString() ?? "" : "",
            m.TryGetProperty("readOnly", out var ro) && ro.ValueKind == JsonValueKind.True)
        {
            Export = e.GetProperty("name").GetString() ?? "",
            Connection = new VsockConnectionSnapshot(c.GetProperty("localPort").GetUInt32(), c.GetProperty("remotePort").GetUInt32(),
                c.GetProperty("rxCnt").GetUInt32(), c.GetProperty("fwdCnt").GetUInt32(), c.GetProperty("sentFwd").GetUInt32(),
                c.GetProperty("peerBufAlloc").GetUInt32(), c.GetProperty("peerFwdCnt").GetUInt32(), c.GetProperty("txCnt").GetUInt32()),
            MessageSize = e.GetProperty("msize").GetInt32(),
            Fids = fids,
        };
    }

    private static string TypeName(ManagedFileType t) => t switch { ManagedFileType.Directory => "dir", ManagedFileType.SymbolicLink => "symlink", _ => "file" };

    private static ManagedFileType TypeOf(string? name) => name switch { "dir" => ManagedFileType.Directory, "symlink" => ManagedFileType.SymbolicLink, _ => ManagedFileType.File };
}

/// <summary>
/// A file system for a mount a snapshot has (<see cref="KernelOptions.RestoreMounts"/>): the mount at
/// <see cref="GuestPath"/> continues on the host directory <see cref="HostDirectory"/>, or on <see cref="FileSystem"/>.
/// Either may be given for either kind of mount the snapshot has.
/// </summary>
public sealed record HostMount(string HostDirectory, string GuestPath, bool ReadOnly = false)
{
    /// <summary>The mount at <paramref name="guestPath"/> continues on <paramref name="fileSystem"/>.</summary>
    public HostMount(ManagedFileSystem fileSystem, string guestPath, bool readOnly = false)
        : this("", guestPath, readOnly)
    {
        FileSystem = fileSystem ?? throw new ArgumentNullException(nameof(fileSystem));
    }

    /// <summary>The file system the mount continues on (its open files are opened again on it by path); null for <see cref="HostDirectory"/>.</summary>
    public ManagedFileSystem? FileSystem { get; init; }
}

/// <summary>rulidot-net's host side in a snapshot: the MAC the guest's driver got, or null if it had not started.</summary>
public sealed record NetworkSnapshot(byte[]? Mac);

/// <summary>kwshm's host side in a snapshot: whether its driver started, and the exports and their pages (the kernel keeps the pages held).</summary>
public sealed record ShmSnapshot(bool Started, IReadOnlyList<ShmExportSnapshot> Exports);

/// <summary>One kwshm export: its id, flags, generation, size and the linear address of each page.</summary>
public sealed record ShmExportSnapshot(uint Id, uint Flags, uint Generation, ulong Size, uint[] Pages);

/// <summary>Options of <see cref="KernelHost.SnapshotAsync"/>.</summary>
public sealed record SnapshotOptions
{
    /// <summary>Stop the kernel right after the copy: no task runs after it, so the disks stay as saved.</summary>
    public bool Stop { get; init; }

    /// <summary>
    /// Store the snapshot before the kernel is given up: the kernel waits at its consistent point (every task parked,
    /// on SMP every other CPU held) while this runs. Completed: the kernel stops there, as with <see cref="Stop"/>.
    /// Failed, or still running after <see cref="CommitTimeout"/>: the kernel goes on as after a snapshot without
    /// <see cref="Stop"/>, and the snapshot fails with a <see cref="SnapshotCommitException"/>, so a failed save never
    /// loses the machine. The token is cancelled when the snapshot is given up (the timeout); a commit that stored
    /// something should then remove it, since the machine runs on past it.
    /// </summary>
    public Func<KernelSnapshot, CancellationToken, Task>? Commit { get; init; }

    /// <summary>How long <see cref="Commit"/> may take.</summary>
    public TimeSpan CommitTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Have the guest write back its dirty file data and drop its clean file cache on the way to the snapshot, so that
    /// the cache is not saved (its pages are free then, and left out). Default: true for a snapshot the machine stops at
    /// (<see cref="Stop"/> or <see cref="Commit"/>), false for one it runs on from. A machine with a
    /// <see cref="PlaceholderBlockDevice"/> drops its caches whatever this says: no page of a placeholder may be in
    /// the snapshot.
    /// </summary>
    public bool? DropCaches { get; init; }
}

/// <summary>A snapshot failed: the kernel runs on (unless it ended for another reason).</summary>
public class SnapshotException : Exception
{
    public SnapshotException(string message, Exception? inner = null) : base(message, inner) { }
}

/// <summary>A snapshot's <see cref="SnapshotOptions.Commit"/> failed or timed out: the kernel runs on.</summary>
public sealed class SnapshotCommitException : SnapshotException
{
    public SnapshotCommitException(string message, bool timedOut, Exception? inner = null) : base(message, inner) => TimedOut = timedOut;

    /// <summary>The commit took longer than <see cref="SnapshotOptions.CommitTimeout"/>.</summary>
    public bool TimedOut { get; }
}

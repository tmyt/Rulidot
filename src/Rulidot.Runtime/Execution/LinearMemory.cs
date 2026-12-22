using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace Rulidot.Runtime.Execution;

/// <summary>
/// A fixed-size Wasm linear memory. It lives in native memory, and every host access is bounds-checked.
/// Wasm addresses are not CLR pointers, so host functions always read and write through this class.
/// </summary>
/// <remarks>
/// A guarded memory (<see cref="TryAllocateGuarded"/>) has inaccessible address space reserved behind it, as far as a
/// memory access can reach. Code compiled for one (<see cref="Compilation.WasmCompilerOptions.GuardedMemory"/>)
/// forms its addresses without checking them: an access out of bounds lands in the reservation and faults, which
/// stops the process (the runtime reports an access violation; it is not a trap that can be caught). A 32-bit
/// access reaches 4 GiB of index and 4 GiB of offset past the base. A memory64 access would reach anywhere, so its
/// index is masked to <see cref="AddressSpan"/> first (<see cref="AddressMask"/>): an address past the memory's
/// size and inside the span faults, and one past the span wraps around inside it, as the 32-bit memory's
/// truncation of the kernel's 64-bit addresses did.
/// </remarks>
public sealed unsafe class LinearMemory : IDisposable
{
    public const ulong PageSize = 65536;

    /// <summary>
    /// The address space of a guarded memory of at most 4 GiB: every address a 32-bit index plus a 32-bit offset can
    /// form, and the bytes an access reads or writes there. A larger memory reserves more (<see cref="GuardedReservationOf"/>).
    /// </summary>
    public const ulong GuardedReservation = (1UL << 33) + PageSize;

    /// <summary>The least <see cref="AddressSpan"/> of a guarded memory: what a 32-bit index can reach.</summary>
    public const ulong MinimumAddressSpan = 1UL << 32;

    /// <summary>
    /// The span that a guarded memory of <paramref name="size"/> bytes masks a memory64 index to: the power of two
    /// that holds the memory, and at least <see cref="MinimumAddressSpan"/>, so that a 32-bit index stays inside it too.
    /// </summary>
    public static ulong AddressSpanOf(ulong size) => size <= MinimumAddressSpan ? MinimumAddressSpan : BitOperations.RoundUpToPowerOf2(size);

    /// <summary>
    /// The address space a guarded memory of <paramref name="size"/> bytes reserves: its <see cref="AddressSpanOf"/>,
    /// a 32-bit offset past it and the bytes an access reads or writes there (<see cref="GuardedReservation"/> up to 4 GiB).
    /// </summary>
    public static ulong GuardedReservationOf(ulong size) => AddressSpanOf(size) + (1UL << 32) + PageSize;

    private static readonly Lazy<bool> s_guardSupported = new(() =>
    {
        if (nint.Size < 8) return false;
        byte* p = VirtualMemory.Reserve(GuardedReservation);
        if (p == null) return false;
        VirtualMemory.Release(p, GuardedReservation);
        return true;
    });

    // RULIDOT_HUGEPAGES=0: a guarded memory does not ask for large pages (VirtualMemory.PreferLargePages)
    private static readonly bool s_largePages = Environment.GetEnvironmentVariable("RULIDOT_HUGEPAGES") != "0";

    private byte* _base;
    private readonly ulong _reserved; // of a guarded memory; 0: allocated with NativeMemory

    private LinearMemory(byte* pointer, ulong size, ulong reserved = 0)
    {
        _base = pointer;
        _reserved = reserved;
        Size = size;
    }

    /// <summary>Allocates zero-initialized memory.</summary>
    public static LinearMemory Allocate(ulong pages)
    {
        if (!BitConverter.IsLittleEndian) throw new PlatformNotSupportedException("big-endian hosts are not supported");
        if (pages > MaximumPages || pages * PageSize > (ulong)nuint.MaxValue) throw new OutOfMemoryException($"a memory of {pages} pages is larger than this process can address");
        ulong size = pages * PageSize;
        // Like calloc: the OS maps zero pages on demand for large regions, so do not touch the whole range
        var p = (byte*)NativeMemory.AllocZeroed((nuint)Math.Max(size, 16));
        return new LinearMemory(p, size);
    }

    /// <summary>Whether this process can reserve the address space of a guarded memory (<see cref="GuardedReservation"/>).</summary>
    public static bool IsGuardSupported => s_guardSupported.Value;

    /// <summary>
    /// Allocates zero-initialized memory with the rest of its reservation (<see cref="GuardedReservationOf"/>:
    /// <see cref="GuardedReservation"/> up to 4 GiB) reserved behind it and inaccessible, or returns null when the
    /// address space or the memory is not to be had (a 32-bit process, a limit on the address space).
    /// </summary>
    public static LinearMemory? TryAllocateGuarded(ulong pages)
    {
        if (!BitConverter.IsLittleEndian) throw new PlatformNotSupportedException("big-endian hosts are not supported");
        if (nint.Size < 8 || pages > MaximumPages) return null;
        ulong size = pages * PageSize;
        ulong reserved = GuardedReservationOf(size);
        byte* p = VirtualMemory.Reserve(reserved);
        if (p == null) return null;
        if (size != 0 && !VirtualMemory.Commit(p, size))
        {
            VirtualMemory.Release(p, reserved);
            return null;
        }
        if (s_largePages) VirtualMemory.PreferLargePages(p, size);
        return new LinearMemory(p, size, reserved);
    }

    /// <summary>
    /// The most pages a memory may have here: 2^48 bytes, as far as a host's user address space goes (and well past
    /// what any host can commit).
    /// </summary>
    public const ulong MaximumPages = (1UL << 48) / PageSize;

    /// <summary>Whether the memory has guard pages behind it: only then may code compiled for a guarded memory run on it.</summary>
    public bool IsGuarded => _reserved != 0;

    /// <summary>
    /// What code compiled for a guarded memory64 masks its index to (<see cref="AddressSpanOf"/>): the reservation
    /// holds this much and a 32-bit offset past it. 0 for a memory without guards.
    /// </summary>
    public ulong AddressSpan => _reserved != 0 ? AddressSpanOf(Size) : 0;

    /// <summary>The mask of a memory64 index on a guarded memory (<see cref="AddressSpan"/> − 1); all ones for a memory without guards.</summary>
    public ulong AddressMask => _reserved != 0 ? AddressSpan - 1 : ulong.MaxValue;

    public byte* Pointer
    {
        get
        {
            ObjectDisposedException.ThrowIf(_base == null, this);
            return _base;
        }
    }

    public ulong Size { get; }
    public ulong Pages => Size / PageSize;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private byte* At(ulong address, ulong length)
    {
        if (address + length > Size || address + length < address)
            ThrowOutOfBounds(address, length);
        return _base + address;
    }

    private static void ThrowOutOfBounds(ulong address, ulong length)
        => throw new WasmTrapException($"host access out of bounds (address 0x{address:x}, length {length})");

    public Span<byte> GetSpan(ulong address, int length) => new(At(address, (ulong)length), length);

    public byte ReadU8(ulong address) => *At(address, 1);
    public void WriteU8(ulong address, byte value) => *At(address, 1) = value;
    public ushort ReadU16(ulong address) => BinaryPrimitives.ReadUInt16LittleEndian(new ReadOnlySpan<byte>(At(address, 2), 2));
    public void WriteU16(ulong address, ushort value) => BinaryPrimitives.WriteUInt16LittleEndian(new Span<byte>(At(address, 2), 2), value);
    public uint ReadU32(ulong address) => BinaryPrimitives.ReadUInt32LittleEndian(new ReadOnlySpan<byte>(At(address, 4), 4));
    public void WriteU32(ulong address, uint value) => BinaryPrimitives.WriteUInt32LittleEndian(new Span<byte>(At(address, 4), 4), value);
    public ulong ReadU64(ulong address) => BinaryPrimitives.ReadUInt64LittleEndian(new ReadOnlySpan<byte>(At(address, 8), 8));
    public void WriteU64(ulong address, ulong value) => BinaryPrimitives.WriteUInt64LittleEndian(new Span<byte>(At(address, 8), 8), value);

    public void Write(ulong address, ReadOnlySpan<byte> data) => data.CopyTo(GetSpan(address, data.Length));
    public void Read(ulong address, Span<byte> destination) => GetSpan(address, destination.Length).CopyTo(destination);

    /// <summary>Reads a NUL-terminated string of at most <paramref name="max"/> bytes.</summary>
    public string ReadCString(ulong address, int max)
    {
        int len = 0;
        while (len < max && address + (ulong)len < Size && _base[address + (ulong)len] != 0) len++;
        return Encoding.UTF8.GetString(GetSpan(address, len));
    }

    /// <summary>Atomically ORs bits into a 32-bit aligned word (used to raise IRQ bits from the host).</summary>
    public void AtomicOr32(ulong address, uint bits)
    {
        if ((address & 3) != 0) throw new ArgumentException("address must be 4-byte aligned", nameof(address));
        Interlocked.Or(ref *(uint*)At(address, 4), bits);
    }

    /// <summary>
    /// Gives the host's physical memory behind the whole host pages of a range back to the operating system (free
    /// page reporting: the guest does not need the range's content). The range stays accessible; what it reads
    /// afterwards is undefined until written (zero on Linux). Only a guarded memory (<see cref="IsGuarded"/>), which
    /// the operating system mapped by itself, and on Linux any memory: elsewhere nothing is done. Returns the bytes
    /// given back.
    /// </summary>
    public ulong Discard(ulong address, ulong length)
    {
        At(address, length);
        if (!IsGuarded && !OperatingSystem.IsLinux()) return 0;
        // The host pages wholly inside the range (a host page may be larger than the guest's)
        ulong page = (ulong)Environment.SystemPageSize;
        ulong start = ((ulong)_base + address + page - 1) & ~(page - 1);
        ulong end = ((ulong)_base + address + length) & ~(page - 1);
        if (end <= start) return 0;
        return VirtualMemory.Discard((byte*)start, end - start) ? end - start : 0;
    }

    public void Dispose()
    {
        var p = _base;
        _base = null;
        if (p == null) return;
        if (_reserved != 0) VirtualMemory.Release(p, _reserved);
        else NativeMemory.Free(p);
    }
}

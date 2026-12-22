using Rulidot.Runtime.Execution;
using Rulidot.Runtime.Wasm;
using static Rulidot.Runtime.Test.TestModule;

namespace Rulidot.Runtime.Test;

/// <summary>
/// Memories of 64-bit addresses (memory64) and tables of 64-bit indices (table64): what the kernel is before it is
/// lowered to a 32-bit memory and table, and the only way to give it more than 4 GiB. Each test that a guarded memory
/// can run runs on one too, where the address space can be reserved: there a memory64's address is masked to the
/// reservation's span (<see cref="LinearMemory.AddressMask"/>), and an access out of bounds would stop the process,
/// so only the checked memory's tests make one.
/// </summary>
public class Memory64Tests
{
    private static readonly ValType[] I64I32 = [ValType.I64, ValType.I32];
    private static readonly ValType[] I64I32I64 = [ValType.I64, ValType.I32, ValType.I64];
    private static readonly ValType[] I64I64I64 = [ValType.I64, ValType.I64, ValType.I64];
    private static readonly ValType[] I64I32I32 = [ValType.I64, ValType.I32, ValType.I32];

    public static TheoryData<bool> Memories => [false, true];

    private static void RequireGuardsIf(bool guarded)
        => Assert.SkipWhen(guarded && !LinearMemory.IsGuardSupported, "address space cannot be reserved here");

    private static WasmModuleBuilder Accessors(WasmModuleBuilder b)
    {
        b.Export("load32", b.Function(I64, I32, c => c.Get(0).Load(Op.I32Load)));
        b.Export("load32_off4", b.Function(I64, I32, c => c.Get(0).Load(Op.I32Load, offset: 4)));
        b.Export("load8u", b.Function(I64, I32, c => c.Get(0).Load(Op.I32Load8U)));
        b.Export("load64", b.Function(I64, I64, c => c.Get(0).Load(Op.I64Load)));
        b.Export("load64_32u", b.Function(I64, I64, c => c.Get(0).Load(Op.I64Load32U)));
        b.Export("load64_far", b.Function(I64, I64, c => c.Get(0).Access64(Op.I64Load, (1UL << 32) + 24)));
        b.Export("store32", b.Function(I64I32, None, c => c.Get(0).Get(1).Store(Op.I32Store)));
        b.Export("store8", b.Function(I64I32, None, c => c.Get(0).Get(1).Store(Op.I32Store8)));
        b.Export("store64", b.Function(I64I64, None, c => c.Get(0).Get(1).Store(Op.I64Store)));
        b.Export("store64_off8", b.Function(I64I64, None, c => c.Get(0).Get(1).Store(Op.I64Store, offset: 8)));
        return b;
    }

    [Theory]
    [MemberData(nameof(Memories))]
    public void LoadsAndStoresTakeI64Addresses(bool guarded)
    {
        RequireGuardsIf(guarded);
        var m = Instantiate(Accessors(new WasmModuleBuilder().Memory64(1)), guarded: guarded);
        Assert.Equal(guarded, m.Memory.IsGuarded);
        m.GetFunction<Action<long, long>>("store64")(16, 0x0102030405060708);
        Assert.Equal(0x05060708, m.GetFunction<Func<long, int>>("load32")(16));
        Assert.Equal(0x01020304, m.GetFunction<Func<long, int>>("load32_off4")(16));
        Assert.Equal(0x0102030405060708, m.GetFunction<Func<long, long>>("load64")(16));
        m.GetFunction<Action<long, long>>("store64_off8")(65520, -2);
        Assert.Equal(0xFFFFFFFEL, m.GetFunction<Func<long, long>>("load64_32u")(65528));
        m.GetFunction<Action<long, int>>("store8")(65535, 0x1FF);
        Assert.Equal(255, m.GetFunction<Func<long, int>>("load8u")(65535));
        Assert.Equal(0xFF, m.Memory.ReadU8(65535));
    }

    [Fact]
    public void AccessesAreBoundsCheckedWithoutWrappingAt4GiB()
    {
        var m = Instantiate(Accessors(new WasmModuleBuilder().Memory64(1)), guarded: false);
        var load32 = m.GetFunction<Func<long, int>>("load32");
        var load32Off4 = m.GetFunction<Func<long, int>>("load32_off4");
        m.GetFunction<Action<long, int>>("store32")(0, 42);
        Assert.Equal(42, load32(0));
        Assert.Equal(0, load32(65532));
        AssertTrap(() => load32(65533), "out of bounds");
        // A 32-bit memory's address is this one's low half: here the high half counts
        AssertTrap(() => load32(1L << 32), "out of bounds");
        AssertTrap(() => load32(long.MinValue), "out of bounds");
        AssertTrap(() => load32(-1), "out of bounds");
        // The address plus the offset does not wrap around 2^64
        Assert.Equal(0, load32Off4(65528));
        AssertTrap(() => load32Off4(-4), "out of bounds");
        AssertTrap(() => load32Off4(65529), "out of bounds");
        // An offset past 32 bits
        AssertTrap(() => m.GetFunction<Func<long, long>>("load64_far")(0), "out of bounds");
        AssertTrap(() => m.GetFunction<Action<long, long>>("store64_off8")(-8, 0), "out of bounds");
    }

    [Fact]
    public void AGuardedMemory64MasksItsAddressesToItsSpan()
    {
        RequireGuardsIf(true);
        var m = Instantiate(Accessors(new WasmModuleBuilder().Memory64(1)), guarded: true);
        // Up to 4 GiB a memory's span is 4 GiB, as far as a 32-bit index reaches
        Assert.Equal(1UL << 32, m.Memory.AddressSpan);
        Assert.Equal(uint.MaxValue, m.Memory.AddressMask);
        // Past the span an address wraps around inside it, as the 32-bit memory's truncation of an i64 address did
        m.GetFunction<Action<long, long>>("store64")((1L << 32) + 16, 0x1122334455667788);
        Assert.Equal(0x1122334455667788ul, m.Memory.ReadU64(16));
        Assert.Equal(0x55667788, m.GetFunction<Func<long, int>>("load32")(16));
        // An offset past 32 bits is added before the mask
        m.Memory.WriteU64(24, 0x0A0B0C0D);
        Assert.Equal(0x0A0B0C0D, m.GetFunction<Func<long, long>>("load64_far")(0));
    }

    [Theory]
    [MemberData(nameof(Memories))]
    public void MemorySizeAndGrowAreI64(bool guarded)
    {
        RequireGuardsIf(guarded);
        var b = new WasmModuleBuilder().Memory64(3);
        b.Export("size", b.Function(None, I64, c => c.Op(Op.MemorySize, 0x00)));
        b.Export("grow", b.Function(I64, I64, c => c.Get(0).Op(0x40, 0x00)));
        var m = Instantiate(b, guarded: guarded);
        Assert.Equal(3L, m.GetFunction<Func<long>>("size")());
        Assert.Equal(3L, m.GetFunction<Func<long, long>>("grow")(0));
        Assert.Equal(-1L, m.GetFunction<Func<long, long>>("grow")(1));
        Assert.Equal(-1L, m.GetFunction<Func<long, long>>("grow")(1L << 40));
    }

    [Theory]
    [MemberData(nameof(Memories))]
    public void BulkMemoryTakesI64Operands(bool guarded)
    {
        RequireGuardsIf(guarded);
        var b = new WasmModuleBuilder().Memory64(1);
        int segment = b.PassiveData([1, 2, 3, 4, 5]);
        b.Export("fill", b.Function(I64I32I64, None, c => c.Get(0).Get(1).Get(2).Fc(11, 0)));
        b.Export("copy", b.Function(I64I64I64, None, c => c.Get(0).Get(1).Get(2).Fc(10, 0, 0)));
        b.Export("init", b.Function(I64I32I32, None, c => c.Get(0).Get(1).Get(2).Fc(8, segment, 0)));
        var m = Instantiate(b, guarded: guarded);
        var fill = m.GetFunction<Action<long, int, long>>("fill");
        var copy = m.GetFunction<Action<long, long, long>>("copy");
        var init = m.GetFunction<Action<long, int, int>>("init");

        fill(100, 0xAB, 4);
        Assert.Equal(0xABABABABu, m.Memory.ReadU32(100));
        copy(200, 100, 4);
        Assert.Equal(0xABABABABu, m.Memory.ReadU32(200));
        init(300, 1, 3);
        Assert.Equal([2, 3, 4], m.Memory.GetSpan(300, 3).ToArray());
        fill(65535, 7, 1);
        Assert.Equal(7, m.Memory.ReadU8(65535));

        // The helpers check whatever the memory: none of these touches memory
        AssertTrap(() => fill(65535, 0, 2), "out of bounds");
        AssertTrap(() => fill(1L << 32, 0, 1), "out of bounds");
        AssertTrap(() => fill(16, 0, -1), "out of bounds");
        AssertTrap(() => fill(-1, 0, 2), "out of bounds");
        AssertTrap(() => copy(0, 1L << 32, 1), "out of bounds");
        AssertTrap(() => copy(-4, 0, 8), "out of bounds");
        AssertTrap(() => init(1L << 32, 0, 1), "out of bounds");
        AssertTrap(() => init(65535, 0, 2), "out of bounds");
    }

    [Theory]
    [MemberData(nameof(Memories))]
    public void DataSegmentsHaveI64Offsets(bool guarded)
    {
        RequireGuardsIf(guarded);
        var b = new WasmModuleBuilder().Memory64(2).ActiveData64(65536 + 8, [9, 8, 7]);
        b.Export("load8u", b.Function(I64, I32, c => c.Get(0).Load(Op.I32Load8U)));
        var m = Instantiate(b, guarded: guarded);
        Assert.Equal(8, m.GetFunction<Func<long, int>>("load8u")(65536 + 9));
        Assert.Equal([9, 8, 7], m.Memory.GetSpan(65536 + 8, 3).ToArray());
    }

    [Fact]
    public void ADataSegmentPastTheMemoryTraps()
    {
        var b = new WasmModuleBuilder().Memory64(1).ActiveData64(1L << 32, [1]);
        b.Export("f", b.Function(None, None, _ => { }));
        AssertTrap(() => Instantiate(b, guarded: false), "out of bounds");
    }

    [Fact]
    public void ATable64IsCalledThroughAnI64Index()
    {
        var b = new WasmModuleBuilder().Table64(4);
        int type = b.Type(None, I32);
        int seven = b.Function(None, I32, c => c.I32(7));
        int nine = b.Function(None, I32, c => c.I32(9));
        b.Elements64(1, seven, nine);
        b.Export("call", b.Function(I64, I32, c => c.Get(0).CallIndirect(type)));
        int tail = b.Function(I64, I32, c => c.Get(0).ReturnCallIndirect(type));
        b.Export("tail", tail);
        var m = Instantiate(b);
        var call = m.GetFunction<Func<long, int>>("call");
        Assert.Equal(7, call(1));
        Assert.Equal(9, call(2));
        Assert.Equal(9, m.GetFunction<Func<long, int>>("tail")(2));
        AssertTrap(() => call(0), "uninitialized element 0");
        AssertTrap(() => call(4), "undefined element 4");
        // The index's high half counts: 2^32 + 1 is no element, not element 1
        AssertTrap(() => call((1L << 32) + 1), $"undefined element {(1L << 32) + 1}");
        AssertTrap(() => call(-1), $"undefined element {ulong.MaxValue}");
    }

    [Fact]
    public void AnElementSegmentPastTheTable64Traps()
    {
        var b = new WasmModuleBuilder().Table64(4);
        int f = b.Function(None, None, _ => { });
        b.Elements64(1L << 32, f);
        AssertTrap(() => Instantiate(b), "out of bounds table access");
    }

    [Theory]
    [MemberData(nameof(Memories))]
    public void AtomicsTakeI64Addresses(bool guarded)
    {
        RequireGuardsIf(guarded);
        var b = new WasmModuleBuilder().Memory64(1, 1, shared: true);
        b.Export("add", b.Function(I64I64, I64, c => c.Get(0).Get(1).Atomic(Atomic.Add + 1)));
        b.Export("cmpxchg", b.Function(I64I64I64, I64, c => c.Get(0).Get(1).Get(2).Atomic(Atomic.CompareExchange + 1)));
        b.Export("load", b.Function(I64, I64, c => c.Get(0).Atomic(Atomic.I64Load)));
        b.Export("store32", b.Function(I64I32, None, c => c.Get(0).Get(1).Atomic(Atomic.I32Store)));
        b.Export("notify", b.Function(I64, I32, c => c.Get(0).I32(1).Atomic(Atomic.Notify)));
        b.Export("wait32", b.Function(I64I32I64, I32, c => c.Get(0).Get(1).Get(2).Atomic(Atomic.Wait32)));
        var m = Instantiate(b, guarded: guarded);
        Assert.Equal(0L, m.GetFunction<Func<long, long, long>>("add")(64, 5));
        Assert.Equal(5L, m.GetFunction<Func<long, long, long>>("add")(64, 3));
        Assert.Equal(8L, m.GetFunction<Func<long, long, long, long>>("cmpxchg")(64, 8, 100));
        Assert.Equal(100L, m.GetFunction<Func<long, long>>("load")(64));
        m.GetFunction<Action<long, int>>("store32")(65532, -1);
        Assert.Equal(uint.MaxValue, m.Memory.ReadU32(65532));
        Assert.Equal(0, m.GetFunction<Func<long, int>>("notify")(128));
        // 1: the word is not the value expected, so nothing waits
        Assert.Equal(1, m.GetFunction<Func<long, int, long, int>>("wait32")(65532, 0, 0));
        if (!guarded) AssertTrap(() => m.GetFunction<Func<long, long>>("load")(1L << 32), "out of bounds");
    }

    [Theory]
    [MemberData(nameof(Memories))]
    public void SimdAccessesTakeI64Addresses(bool guarded)
    {
        RequireGuardsIf(guarded);
        const int V128Load = 0x00, V128Store = 0x0B, I32x4ExtractLane = 0x1B, V128Load32Lane = 0x56;
        var b = new WasmModuleBuilder().Memory64(1);
        b.Export("lane3", b.Function(I64, I32, c => c.Get(0).Simd(V128Load).Data([4, 0]).Simd(I32x4ExtractLane).Data([3])));
        b.Export("copy16", b.Function(I64I64, None, c => c.Get(0).Get(1).Simd(V128Load).Data([4, 0]).Simd(V128Store).Data([4, 0])));
        b.Export("lane", b.Function(I64, I32, c => c.Get(0).Get(0).Simd(V128Load).Data([4, 0]).Simd(V128Load32Lane).Data([2, 4, 2]).Simd(I32x4ExtractLane).Data([2])));
        var m = Instantiate(b, guarded: guarded);
        for (int i = 0; i < 4; i++) m.Memory.WriteU32(64 + 4 * (ulong)i, 10u + (uint)i);
        Assert.Equal(13, m.GetFunction<Func<long, int>>("lane3")(64));
        m.GetFunction<Action<long, long>>("copy16")(65520, 64);
        Assert.Equal(13u, m.Memory.ReadU32(65532));
        Assert.Equal(11, m.GetFunction<Func<long, int>>("lane")(64));
        if (!guarded) AssertTrap(() => m.GetFunction<Func<long, int>>("lane3")(65521), "out of bounds");
    }

    /// <summary>A memory of 4 GiB and a page: the high half of an address reaches what a 32-bit memory cannot have.</summary>
    [Theory]
    [MemberData(nameof(Memories))]
    public void AMemoryPast4GiBIsReachedAboveIt(bool guarded)
    {
        RequireGuardsIf(guarded);
        Assert.SkipUnless(Environment.Is64BitProcess, "a 64-bit process");
        const ulong pages = (1UL << 32) / LinearMemory.PageSize + 1;
        LinearMemory? memory;
        try
        {
            memory = guarded ? LinearMemory.TryAllocateGuarded(pages) : LinearMemory.Allocate(pages);
        }
        catch (OutOfMemoryException)
        {
            memory = null;
        }
        if (memory is null) Assert.Skip("the memory cannot be had here");
        using var _ = memory;
        Assert.Equal((1UL << 32) + LinearMemory.PageSize, memory.Size);
        if (guarded) Assert.Equal(1UL << 33, memory.AddressSpan);

        var b = Accessors(new WasmModuleBuilder().ImportMemory64("env", "memory", pages));
        var m = Instantiate(b, new WasmImports { Memory = memory }, guarded: guarded);
        const long high = (1L << 32) + 40;
        m.GetFunction<Action<long, long>>("store64")(high, 0x0123456789ABCDEF);
        Assert.Equal(0x0123456789ABCDEFul, memory.ReadU64((ulong)high));
        Assert.Equal(0ul, memory.ReadU64(40)); // not wrapped onto the first page
        Assert.Equal(0x0123456789ABCDEF, m.GetFunction<Func<long, long>>("load64")(high));
        long last = (long)memory.Size - 8;
        m.GetFunction<Action<long, long>>("store64")(last, -1);
        Assert.Equal(-1L, m.GetFunction<Func<long, long>>("load64")(last));
        if (!guarded) AssertTrap(() => m.GetFunction<Func<long, long>>("load64")(last + 1), "out of bounds");
    }
}

using Rulidot.Runtime.Compilation;
using Rulidot.Runtime.Execution;
using Rulidot.Runtime.Wasm;
using static Rulidot.Runtime.Test.TestModule;

namespace Rulidot.Runtime.Test;

/// <summary>
/// The constants of a load's or a store's address that the compiler leaves to the access
/// (FunctionCompiler.Addresses.cs): a constant address of a guarded memory64, which is not masked, and a constant below
/// <see cref="WasmCompilerOptions.UnusedLowMemory"/> that is added to an address, which becomes the access's offset.
/// Every program is run with and without the option, on a checked and on a guarded memory, of 32 and of 64 bits,
/// and does the same. What the option changes, an access whose address wraps around into the part that is said
/// not to be accessed, shows as a trap of the checked memory.
/// </summary>
public class AddressConstantTests
{
    private const long Low = 256; // what these modules do not access of their memory's start

    private static readonly ValType[] I64I32 = [ValType.I64, ValType.I32];
    private static readonly ValType[] I32I64 = [ValType.I32, ValType.I64];

    /// <summary>A memory of 32 or 64 bits, checked or guarded, compiled without the option and with it.</summary>
    public static TheoryData<bool, bool, long> Kinds
    {
        get
        {
            var data = new TheoryData<bool, bool, long>();
            foreach (bool memory64 in new[] { false, true })
                foreach (bool guarded in new[] { false, true })
                    foreach (long low in new[] { 0, Low })
                        data.Add(memory64, guarded, low);
            return data;
        }
    }

    private static void RequireGuardsIf(bool guarded)
        => Assert.SkipWhen(guarded && !LinearMemory.IsGuardSupported, "address space cannot be reserved here");

    // The module's memory and the instructions of its addresses, which are i64 for a memory64
    private sealed class Addressing(bool memory64)
    {
        public ValType[] Address { get; } = [memory64 ? ValType.I64 : ValType.I32];
        public ValType[] AddressAndI64 { get; } = memory64 ? I64I64 : I32I64;
        public ValType[] AddressAndI32 { get; } = memory64 ? I64I32 : I32I32;
        public ValType[] TwoAddresses { get; } = memory64 ? I64I64 : I32I32;
        public WasmModuleBuilder Module() => memory64 ? new WasmModuleBuilder().Memory64(1) : new WasmModuleBuilder().Memory(1);
        public Code Const(Code c, long value) => memory64 ? c.I64(value) : c.I32((int)value);
        public Code Add(Code c) => c.Op(memory64 ? Op.I64Add : Op.I32Add);
        /// <summary>address + constant, as a compiler leaves a field's offset.</summary>
        public Code Field(Code c, long offset) => Add(Const(c, offset));
    }

    private static long Load64(WasmInstance m, bool memory64, string name, long address)
        => memory64 ? m.GetFunction<Func<long, long>>(name)(address) : m.GetFunction<Func<int, long>>(name)((int)address);

    private static int Load32(WasmInstance m, bool memory64, string name, long address)
        => memory64 ? m.GetFunction<Func<long, int>>(name)(address) : m.GetFunction<Func<int, int>>(name)((int)address);

    private static void Store64(WasmInstance m, bool memory64, string name, long address, long value)
    {
        if (memory64) m.GetFunction<Action<long, long>>(name)(address, value);
        else m.GetFunction<Action<int, long>>(name)((int)address, value);
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public void AConstantAddedToAnAddressIsTheAccessesOffset(bool memory64, bool guarded, long low)
    {
        RequireGuardsIf(guarded);
        var a = new Addressing(memory64);
        var b = a.Module();
        b.Export("field8", b.Function(a.Address, I64, c => a.Field(c.Get(0), 8).Load(Op.I64Load)));
        // (with an offset of the load's own, and a narrow load)
        b.Export("field8_off4", b.Function(a.Address, I32, c => a.Field(c.Get(0), 8).Load(Op.I32Load, offset: 4)));
        b.Export("byte13", b.Function(a.Address, I32, c => a.Field(c.Get(0), 13).Load(Op.I32Load8U)));
        b.Export("set16", b.Function(a.AddressAndI64, None, c => a.Field(c.Get(0), 16).Get(1).Store(Op.I64Store)));
        b.Export("set16_off8", b.Function(a.AddressAndI64, None, c => a.Field(c.Get(0), 16).Get(1).Store(Op.I64Store, offset: 8)));
        // Two fields of one structure, and a field of what a field points to
        b.Export("sum", b.Function(a.Address, I64, c => a.Field(a.Field(c.Get(0), 8).Load(Op.I64Load).Get(0), 16).Load(Op.I64Load).Op(Op.I64Add)));
        b.Export("chase", b.Function(a.Address, I64, c =>
        {
            a.Field(c.Get(0), 24).Load(memory64 ? Op.I64Load : Op.I32Load);
            a.Field(c, 8).Load(Op.I64Load);
        }));
        var m = Instantiate(b, guarded: guarded, unusedLowMemory: low);
        Assert.Equal(guarded, m.Memory.IsGuarded);

        m.Memory.WriteU64(1024 + 8, 0x1122334455667788);
        m.Memory.WriteU8(3000 + 13, 0xAB);
        Assert.Equal(0x1122334455667788, Load64(m, memory64, "field8", 1024));
        Assert.Equal(0x11223344, Load32(m, memory64, "field8_off4", 1024));
        Assert.Equal(0xAB, Load32(m, memory64, "byte13", 3000));
        Store64(m, memory64, "set16", 1024, 0x0102030405060708);
        Assert.Equal(0x0102030405060708ul, m.Memory.ReadU64(1024 + 16));
        Store64(m, memory64, "set16_off8", 2048, -2);
        Assert.Equal(ulong.MaxValue - 1, m.Memory.ReadU64(2048 + 24));
        Assert.Equal(0x1122334455667788 + 0x0102030405060708, Load64(m, memory64, "sum", 1024));
        // The last bytes of the memory
        Store64(m, memory64, "set16", 65536 - 24, 77);
        Assert.Equal(77ul, m.Memory.ReadU64(65528));
        Assert.Equal(77, Load64(m, memory64, "field8", 65536 - 16));
        // p->next->value
        m.Memory.WriteU64(4096 + 24, 8192);
        m.Memory.WriteU64(8192 + 8, 4242);
        Assert.Equal(4242, Load64(m, memory64, "chase", 4096));
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public void AStoresValueIsComputedBetweenItsAddressAndTheStore(bool memory64, bool guarded, long low)
    {
        RequireGuardsIf(guarded);
        var a = new Addressing(memory64);
        var b = a.Module();
        int twice = b.Function(I64, I64, c => c.Get(0).I64(2).Op(Op.I64Mul));
        // p->a = twice(q->b + p->c) + 1: the store's address waits below a call, loads of the same kind and arithmetic
        b.Export("update", b.Function(a.TwoAddresses, None, c =>
        {
            a.Field(c.Get(0), 8);
            a.Field(c.Get(1), 16).Load(Op.I64Load);
            a.Field(c.Get(0), 24).Load(Op.I64Load);
            c.Op(Op.I64Add).Call(twice).I64(1).Op(Op.I64Add).Store(Op.I64Store);
        }));
        // The value is itself an address plus a constant: that one is no access's address, and is added
        b.Export("link", b.Function(a.TwoAddresses, None, c =>
        {
            a.Field(c.Get(0), 32);
            a.Field(c.Get(1), 40);
            c.Store(memory64 ? Op.I64Store : Op.I32Store);
        }));
        // A store into a constant address, with a load from another in its value
        b.Export("constants", b.Function(None, None, c =>
        {
            a.Const(c, 3000);
            a.Const(c, 3008).Load(Op.I64Load).I64(5).Op(Op.I64Add);
            c.Store(Op.I64Store);
        }));
        var m = Instantiate(b, guarded: guarded, unusedLowMemory: low);
        m.Memory.WriteU64(2000 + 16, 100);
        m.Memory.WriteU64(1000 + 24, 11);
        if (memory64) m.GetFunction<Action<long, long>>("update")(1000, 2000);
        else m.GetFunction<Action<int, int>>("update")(1000, 2000);
        Assert.Equal(223ul, m.Memory.ReadU64(1000 + 8));
        if (memory64) m.GetFunction<Action<long, long>>("link")(1000, 2000);
        else m.GetFunction<Action<int, int>>("link")(1000, 2000);
        Assert.Equal(2040u, m.Memory.ReadU32(1000 + 32));
        m.Memory.WriteU64(3008, 37);
        m.GetFunction<Action>("constants")();
        Assert.Equal(42ul, m.Memory.ReadU64(3000));
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public void AConstantThatIsNoAccessesAddressIsAnOperandAsBefore(bool memory64, bool guarded, long low)
    {
        RequireGuardsIf(guarded);
        var a = new Addressing(memory64);
        var b = a.Module();
        // Only arithmetic
        b.Export("plus8", b.Function(a.Address, a.Address, c => a.Field(c.Get(0), 8)));
        // Kept in a local on its way to the load: the local has the sum
        b.Export("tee", b.Function(a.Address, I64, c =>
        {
            a.Field(c.Get(0), 8).Tee(1).Load(Op.I64Load);
            c.Get(1);
            if (!memory64) c.Op(Op.I64ExtendI32U);
            c.Op(Op.I64Add);
        }, a.Address));
        // Through a block, and the constant first
        b.Export("block", b.Function(a.Address, I64, c =>
        {
            a.Field(c.Get(0), 8);
            c.Block().End();
            c.Load(Op.I64Load);
        }));
        b.Export("first", b.Function(a.Address, I64, c => a.Add(a.Const(c, 8).Get(0)).Load(Op.I64Load)));
        // Zero, a negative constant and one past what is unused are added as they are
        b.Export("zero", b.Function(a.Address, I64, c => a.Field(c.Get(0), 0).Load(Op.I64Load)));
        b.Export("back8", b.Function(a.Address, I64, c => a.Field(c.Get(0), -8).Load(Op.I64Load)));
        b.Export("far", b.Function(a.Address, I64, c => a.Field(c.Get(0), 1024).Load(Op.I64Load)));
        // Dropped, and selected
        b.Export("dropped", b.Function(a.Address, I64, c => a.Field(c.Get(0), 8).Drop().Get(0).Load(Op.I64Load)));
        b.Export("select", b.Function(a.AddressAndI32, I64, c =>
        {
            a.Field(c.Get(0), 8);
            a.Field(c.Get(0), 16);
            c.Get(1).Select().Load(Op.I64Load);
        }));
        var m = Instantiate(b, guarded: guarded, unusedLowMemory: low);
        m.Memory.WriteU64(1024, 1);
        m.Memory.WriteU64(1024 + 8, 20);
        m.Memory.WriteU64(1024 + 16, 300);
        m.Memory.WriteU64(2048, 4000);
        if (memory64) Assert.Equal(1032, m.GetFunction<Func<long, long>>("plus8")(1024));
        else Assert.Equal(1032, m.GetFunction<Func<int, int>>("plus8")(1024));
        Assert.Equal(20 + 1032, Load64(m, memory64, "tee", 1024));
        Assert.Equal(20, Load64(m, memory64, "block", 1024));
        Assert.Equal(20, Load64(m, memory64, "first", 1024));
        Assert.Equal(1, Load64(m, memory64, "zero", 1024));
        Assert.Equal(1, Load64(m, memory64, "back8", 1032));
        Assert.Equal(4000, Load64(m, memory64, "far", 1024));
        Assert.Equal(1, Load64(m, memory64, "dropped", 1024));
        if (memory64)
        {
            Assert.Equal(20, m.GetFunction<Func<long, int, long>>("select")(1024, 1));
            Assert.Equal(300, m.GetFunction<Func<long, int, long>>("select")(1024, 0));
        }
        else
        {
            Assert.Equal(20, m.GetFunction<Func<int, int, long>>("select")(1024, 1));
            Assert.Equal(300, m.GetFunction<Func<int, int, long>>("select")(1024, 0));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WhatWrapsAroundIntoTheUnusedPartIsOutOfBoundsWithTheOption(bool memory64)
    {
        // Checked memories: on a guarded one the same access would stop the process
        var a = new Addressing(memory64);
        WasmInstance Make(long low)
        {
            var b = a.Module();
            b.Export("field16", b.Function(a.Address, I64, c => a.Field(c.Get(0), 16).Load(Op.I64Load)));
            b.Export("field256", b.Function(a.Address, I64, c => a.Field(c.Get(0), Low).Load(Op.I64Load)));
            b.Export("set16", b.Function(a.AddressAndI64, None, c => a.Field(c.Get(0), 16).Get(1).Store(Op.I64Store)));
            return Instantiate(b, guarded: false, unusedLowMemory: low);
        }

        // Without the option the sum wraps around (2^32, or 2^64) as it is computed: an access of address 8
        var plain = Make(0);
        plain.Memory.WriteU64(8, 99);
        Assert.Equal(99, Load64(plain, memory64, "field16", -8));
        Store64(plain, memory64, "set16", -8, 98);
        Assert.Equal(98ul, plain.Memory.ReadU64(8));

        // With it the constant is the access's offset, which does not wrap: past the memory, where nothing is
        var folded = Make(Low);
        folded.Memory.WriteU64(8, 99);
        AssertTrap(() => Load64(folded, memory64, "field16", -8), "out of bounds");
        AssertTrap(() => Store64(folded, memory64, "set16", -8, 98), "out of bounds");
        Assert.Equal(99ul, folded.Memory.ReadU64(8));
        // A null pointer's field is read as before, and so is every address that the sum does not wrap for
        Assert.Equal(0, Load64(folded, memory64, "field16", 0));
        folded.Memory.WriteU64(1024 + 16, 55);
        Assert.Equal(55, Load64(folded, memory64, "field16", 1024));
        AssertTrap(() => Load64(folded, memory64, "field16", 65536 - 16 - 7), "out of bounds");
        // A constant that is not below what is unused is added as it was, and wraps
        folded.Memory.WriteU64(Low - 8, 7);
        Assert.Equal(7, Load64(folded, memory64, "field256", -8));
    }

    [Fact]
    public void AConstantAddressOfAGuardedMemory64IsNotMasked()
    {
        RequireGuardsIf(true);
        var b = new WasmModuleBuilder().Memory64(2);
        b.Export("get", b.Function(None, I64, c => c.I64(4096).Load(Op.I64Load)));
        b.Export("get_off8", b.Function(None, I32, c => c.I64(4096).Load(Op.I32Load, offset: 8)));
        b.Export("set", b.Function(I64, None, c => c.I64(70000).Get(0).Store(Op.I64Store)));
        b.Export("copy", b.Function(None, None, c => c.I64(70016).I64(70000).Load(Op.I64Load).I64(1).Op(Op.I64Add).Store(Op.I64Store, offset: 8)));
        // An address past 4 GiB is masked as any other (and wraps around inside the span, as it did)
        b.Export("far", b.Function(None, I64, c => c.I64((1L << 32) + 4096).Load(Op.I64Load)));
        var m = Instantiate(b, guarded: true);
        m.Memory.WriteU64(4096, 0x0A0B0C0D0E0F1011);
        m.Memory.WriteU32(4104, 0xCAFE);
        Assert.Equal(0x0A0B0C0D0E0F1011, m.GetFunction<Func<long>>("get")());
        Assert.Equal(0xCAFE, m.GetFunction<Func<int>>("get_off8")());
        m.GetFunction<Action<long>>("set")(123456789);
        Assert.Equal(123456789ul, m.Memory.ReadU64(70000));
        m.GetFunction<Action>("copy")();
        Assert.Equal(123456790ul, m.Memory.ReadU64(70024));
        Assert.Equal(0x0A0B0C0D0E0F1011, m.GetFunction<Func<long>>("far")());
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public void AtomicAndVectorAccessesTakeTheirConstantsToo(bool memory64, bool guarded, long low)
    {
        RequireGuardsIf(guarded);
        const int V128Load = 0x00, V128Store = 0x0B, I32x4ExtractLane = 0x1B;
        var a = new Addressing(memory64);
        var b = a.Module();
        b.Export("load", b.Function(a.Address, I64, c => a.Field(c.Get(0), 8).Atomic(Atomic.I64Load)));
        b.Export("store", b.Function(a.AddressAndI64, None, c => a.Field(c.Get(0), 8).Get(1).Atomic(Atomic.I64Store, offset: 8)));
        b.Export("add", b.Function(a.AddressAndI64, I64, c => a.Field(c.Get(0), 24).Get(1).Atomic(Atomic.Add + 1)));
        b.Export("cas", b.Function(a.AddressAndI64, I64, c => a.Field(c.Get(0), 24).I64(5).Get(1).Atomic(Atomic.CompareExchange + 1)));
        b.Export("lane", b.Function(a.Address, I32, c => a.Field(c.Get(0), 32).Simd(V128Load).Data([0, 4]).Simd(I32x4ExtractLane).Data([0])));
        b.Export("move16", b.Function(a.TwoAddresses, None, c =>
        {
            a.Field(c.Get(0), 64);
            a.Field(c.Get(1), 32).Simd(V128Load).Data([0, 0]);
            c.Simd(V128Store).Data([0, 0]);
        }));
        var m = Instantiate(b, guarded: guarded, unusedLowMemory: low);
        m.Memory.WriteU64(1024 + 8, 314);
        Assert.Equal(314, Load64(m, memory64, "load", 1024));
        Store64(m, memory64, "store", 1024, 271);
        Assert.Equal(271ul, m.Memory.ReadU64(1024 + 16));
        m.Memory.WriteU64(1024 + 24, 2);
        long Rmw(string name, long value) => memory64
            ? m.GetFunction<Func<long, long, long>>(name)(1024, value)
            : m.GetFunction<Func<int, long, long>>(name)(1024, value);
        Assert.Equal(2, Rmw("add", 3));
        Assert.Equal(5, Rmw("cas", 9));
        Assert.Equal(9ul, m.Memory.ReadU64(1024 + 24));
        m.Memory.WriteU32(2048 + 36, 0xBEEF);
        Assert.Equal(0xBEEF, Load32(m, memory64, "lane", 2048));
        if (memory64) m.GetFunction<Action<long, long>>("move16")(4096, 2048);
        else m.GetFunction<Action<int, int>>("move16")(4096, 2048);
        Assert.Equal(0xBEEFu, m.Memory.ReadU32(4096 + 64 + 4));
    }

    private static ILCost Measure(bool memory64, bool guarded, long low, ValType[] parameters, ValType[] results, Action<Code> body)
    {
        var b = memory64 ? new WasmModuleBuilder().Memory64(1) : new WasmModuleBuilder().Memory(1);
        int f = b.Function(parameters, results, body);
        b.Export("f", f);
        var compiled = WasmCompiler.Compile(WasmModule.Parse(b.Build()), new WasmCompilerOptions
        {
            AssemblyName = $"Rulidot.Test.Address{Guid.NewGuid():N}",
            Collectible = true,
            GuardedMemory = guarded,
            UnusedLowMemory = low,
        });
        return ILCost.Measure(compiled.GetFunctionMethod(f));
    }

    [Fact]
    public void NothingIsEmittedForAConstantLeftToItsAccess()
    {
        // p->field of a guarded memory64. As it is written: ldarg.0, ldc.i8 8, add, the mask (ldloc.1, and), conv.u,
        // the base (ldloc.0, add), ldind.i8. With the constant as the offset: ldarg.0, the mask, conv.u, the base,
        // ldc.i4.8, add, ldind.i8: as many instructions, and a constant of one byte where it had nine
        var added = Measure(memory64: true, guarded: true, 0, I64, I64, c => c.Get(0).I64(8).Op(Op.I64Add).Load(Op.I64Load));
        var offset = Measure(memory64: true, guarded: true, Low, I64, I64, c => c.Get(0).I64(8).Op(Op.I64Add).Load(Op.I64Load));
        Assert.Equal(added with { Bytes = added.Bytes - 8 }, offset);
        // The same code as the access's own offset gives
        Assert.Equal(Measure(memory64: true, guarded: true, 0, I64, I64, c => c.Get(0).Load(Op.I64Load, offset: 8)), offset);
        // A store's address, with its value between the two
        var store = Measure(memory64: true, guarded: true, Low, I64I64, None, c => c.Get(0).I64(8).Op(Op.I64Add).Get(1).I64(1).Op(Op.I64Add).Store(Op.I64Store));
        Assert.Equal(Measure(memory64: true, guarded: true, 0, I64I64, None, c => c.Get(0).Get(1).I64(1).Op(Op.I64Add).Store(Op.I64Store, offset: 8)), store);
        // A checked memory, and a 32-bit one
        Assert.Equal(Measure(memory64: true, guarded: false, 0, I64, I64, c => c.Get(0).Load(Op.I64Load, offset: 8)),
            Measure(memory64: true, guarded: false, Low, I64, I64, c => c.Get(0).I64(8).Op(Op.I64Add).Load(Op.I64Load)));
        Assert.Equal(Measure(memory64: false, guarded: true, 0, I32, I64, c => c.Get(0).Load(Op.I64Load, offset: 8)),
            Measure(memory64: false, guarded: true, Low, I32, I64, c => c.Get(0).I32(8).Op(Op.I32Add).Load(Op.I64Load)));

        // A constant address of a guarded memory64: the base and the constant (ldloc.0, ldc.i4, add, ldind.i8, ret,
        // after the base and the mask are taken into their locals: ldsfld, stloc.0, ldsfld, stloc.1), and no mask
        var constant = Measure(memory64: true, guarded: true, 0, None, I64, c => c.I64(4096).Load(Op.I64Load));
        Assert.Equal(9, constant.Instructions);
        Assert.Equal(1, constant.LocalReferences - 2);
    }

    [Fact]
    public void AModulesDataSaysWhereItBegins()
    {
        // Active segments: the least offset, of either kind of memory
        var b = new WasmModuleBuilder().Memory(1).ActiveData(4096, [1, 2, 3]).ActiveData(1024, [4]);
        Assert.Equal(1024ul, WasmModule.Parse(b.Build()).GetLowestDataAddress());
        b = new WasmModuleBuilder().Memory64(2).ActiveData64(65536, [1]).ActiveData64(70000, [2]);
        Assert.Equal(65536ul, WasmModule.Parse(b.Build()).GetLowestDataAddress());
        // No data: nothing is known
        Assert.Null(WasmModule.Parse(new WasmModuleBuilder().Memory(1).Build()).GetLowestDataAddress());

        // Passive segments that the start function places by constants (a shared memory's module)
        b = new WasmModuleBuilder().Memory64(2);
        int first = b.PassiveData([1, 2, 3, 4]), second = b.PassiveData([5, 6]);
        b.Start(b.Function(None, None, c => c
            .I64(65536).I32(0).I32(4).Fc(8, first, 0)
            .I64(66000).I32(0).I32(2).Fc(8, second, 0)));
        Assert.Equal(65536ul, WasmModule.Parse(b.Build()).GetLowestDataAddress());

        // A passive segment that nothing places there, and one placed at an address that is computed
        b = new WasmModuleBuilder().Memory64(2);
        first = b.PassiveData([1]);
        Assert.Null(WasmModule.Parse(b.Build()).GetLowestDataAddress());
        b = new WasmModuleBuilder().Memory64(2);
        first = b.PassiveData([1]);
        b.Start(b.Function(None, None, c => c.I64(65000).I64(536).Op(Op.I64Add).I32(0).I32(1).Fc(8, first, 0)));
        Assert.Null(WasmModule.Parse(b.Build()).GetLowestDataAddress());
    }
}

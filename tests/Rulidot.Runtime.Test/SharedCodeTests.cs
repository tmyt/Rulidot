using System.Reflection;
using System.Runtime.Loader;
using Rulidot.Runtime.Compilation;
using Rulidot.Runtime.Execution;
using Rulidot.Runtime.Wasm;
using static Rulidot.Runtime.Test.TestModule;

namespace Rulidot.Runtime.Test;

/// <summary>
/// Code that takes its instance's state as an object (<see cref="WasmStateMode.Argument"/>): one compiled module
/// backs several instances at once, each with its own globals, table, imports and memory.
/// </summary>
public class SharedCodeTests
{
    private static int s_counter;

    private static WasmCompilerOptions Options(FunctionSplitOptions? split = null) => new()
    {
        AssemblyName = $"Rulidot.Test.Shared{Interlocked.Increment(ref s_counter)}",
        Collectible = true,
        StateMode = WasmStateMode.Argument,
        SplitFunctions = split,
        GuardedMemory = Guarded,
    };

    /// <summary>A module that uses every kind of state: a global, its memory, the table, an import, a start function.</summary>
    private static WasmModuleBuilder Everything()
    {
        var b = new WasmModuleBuilder().Memory(1).Table(2);
        int counter = b.Global(ValType.I64, mutable: true, c => c.I64(40));
        int host = b.ImportFunction("host", "scale", I32, I32);
        int binary = b.Type(I32I32, I32);
        int add = b.Function(I32I32, I32, c => c.Get(0).Get(1).Op(Op.I32Add));
        int mul = b.Function(I32I32, I32, c => c.Get(0).Get(1).Op(Op.I32Mul));
        b.Elements(0, add, mul);
        b.ActiveData(16, [1, 2, 3, 4]);
        // f(i, x) = table[i](x, mem[16..20]) + host(x)
        b.Export("f", b.Function(I32I32, I32, c => c
            .Get(1).I32(16).Load(Op.I32Load).Get(0).CallIndirect(binary)
            .Get(1).Call(host)
            .Op(Op.I32Add)));
        // (in a block, which a forced split compiles into a method of its own)
        b.Export("bump", b.Function(None, I64, c => c
            .Block().GlobalGet(counter).I64(2).Op(Op.I64Add).GlobalSet(counter).End().GlobalGet(counter)));
        b.Export("store", b.Function(I32I32, None, c => c.Get(0).Get(1).Store(Op.I32Store)));
        b.Export("load", b.Function(I32, I32, c => c.Get(0).Load(Op.I32Load)));
        // (a tail call, direct and through the table, passes the state on as a call does)
        b.Export("tail", b.Function(I32I32, I32, c => c.Get(0).Get(1).ReturnCall(mul)));
        b.Export("tailIndirect", b.Function(I32I32, I32, c => c.Get(0).Get(1).I32(0).ReturnCallIndirect(binary)));
        b.Start(b.Function(None, None, c => c.GlobalGet(counter).I64(1).Op(Op.I64Add).GlobalSet(counter)));
        return b;
    }

    private static void EachHasItsOwnState(CompiledModule compiled)
    {
        Assert.Equal(WasmStateMode.Argument, compiled.StateMode);
        var one = WasmInstance.Instantiate(compiled, new WasmImports().AddFunction("host", "scale", (Func<int, int>)(x => x * 1000)));
        var two = WasmInstance.Instantiate(compiled, new WasmImports().AddFunction("host", "scale", (Func<int, int>)(x => x * 7)));
        Assert.NotSame(one.Memory, two.Memory);

        // The imports and the table
        var f1 = one.GetFunction<Func<int, int, int>>("f");
        var f2 = two.GetFunction<Func<int, int, int>>("f");
        Assert.Equal(0x04030201 + 5 + 5000, f1(0, 5));
        Assert.Equal(0x04030201 + 5 + 35, f2(0, 5));
        Assert.Equal(0x04030201 * 5 + 35, f2(1, 5));
        AssertTrap(() => f1(2, 5));

        // The globals, which the start function has counted up in each
        Assert.Equal(43, one.GetFunction<Func<long>>("bump")());
        Assert.Equal(45, one.GetFunction<Func<long>>("bump")());
        Assert.Equal(43, two.GetFunction<Func<long>>("bump")());

        // The memories
        one.GetFunction<Action<int, int>>("store")(64, 111);
        two.GetFunction<Action<int, int>>("store")(64, 222);
        Assert.Equal(111, one.GetFunction<Func<int, int>>("load")(64));
        Assert.Equal(222, two.GetFunction<Func<int, int>>("load")(64));

        Assert.Equal(42, two.GetFunction<Func<int, int, int>>("tail")(6, 7));
        Assert.Equal(13, one.GetFunction<Func<int, int, int>>("tailIndirect")(6, 7));

        // A table entry replaced in one instance is that instance's
        one.Table.Set(0, two.Table[1], two.Table.TypeId(1));
        Assert.Equal(0x04030201 * 5 + 5000, f1(0, 5));
        Assert.Equal(0x04030201 + 5 + 35, f2(0, 5));
    }

    [Fact]
    public void OneCompiledModuleBacksSeveralInstances()
        => EachHasItsOwnState(WasmCompiler.Compile(WasmModule.Parse(Everything().Build()), Options()));

    [Fact]
    public void SplitFunctionsPassTheStateToTheirRegions()
    {
        var compiled = WasmCompiler.Compile(WasmModule.Parse(Everything().Build()), Options(Forced));
        Assert.True(compiled.SplitRegions > 0, "nothing was split");
        EachHasItsOwnState(compiled);
    }

    [Fact]
    public void ASavedAssemblyBacksSeveralInstancesOfOneLoad()
    {
        var module = WasmModule.Parse(Everything().Build());
        using var stream = new MemoryStream();
        WasmCompiler.Save(module, stream, Options() with { Collectible = false });
        stream.Position = 0;
        var context = new AssemblyLoadContext("shared code", isCollectible: true);
        EachHasItsOwnState(WasmCompiler.Load(module, context.LoadFromStream(stream)));
        context.Unload();
    }

    [Fact]
    public void CodeWithItsStateInStaticFieldsBacksOneInstanceAtATime()
    {
        var b = new WasmModuleBuilder();
        b.Export("f", b.Function(None, I32, c => c.I32(1)));
        var compiled = WasmCompiler.Compile(WasmModule.Parse(b.Build()), Options() with { StateMode = WasmStateMode.Static });
        Assert.Equal(WasmStateMode.Static, compiled.StateMode);
        WasmInstance.Instantiate(compiled, new WasmImports());
        Assert.Throws<InvalidOperationException>(() => WasmInstance.Instantiate(compiled, new WasmImports()));
    }

    /// <summary>The functions of the import module "static" for code of one instance: the type's static methods.</summary>
    public static class Provider
    {
        public static int Opened;

        public static Part Open()
        {
            Opened++;
            return new Part();
        }

        public static int next(int by) => throw new InvalidOperationException("code for several instances calls its instance's object");

        /// <summary>And for code of several instances: an object per instance, with the functions as its methods.</summary>
        public sealed class Part
        {
            public int Total;

            public int next(int by) => Total += by;
        }
    }

    /// <summary>A type that has the functions but no object per instance to give.</summary>
    public static class StaticOnly
    {
        public static int next(int by) => by;
    }

    [Fact]
    public void StaticStateCanOpenFreshImportsOnEachInstantiation()
    {
        var b = new WasmModuleBuilder();
        int next = b.ImportFunction("counter", "next", I32, I32);
        b.Export("f", b.Function(I32, I32, c => c.Get(0).Call(next)));
        var module = WasmModule.Parse(b.Build());
        var options = Options() with
        {
            StateMode = WasmStateMode.Static,
            StaticImports = new Dictionary<string, Type> { ["counter"] = typeof(Provider) },
            OpenImportProviders = true,
        };
        var compiled = WasmCompiler.Compile(module, options);
        var first = WasmInstance.Instantiate(compiled, new WasmImports());
        Assert.Equal(8, first.GetFunction<Func<int, int>>("f")(8));
        var part = Assert.IsType<Provider.Part>(first.GetStaticImports("counter"));
        Assert.Equal(8, part.Total);
        Assert.Throws<InvalidOperationException>(() => WasmInstance.Instantiate(compiled, new WasmImports()));
        compiled.Binding.Clear(null);
        compiled.MarkReleased();

        var second = WasmInstance.Instantiate(compiled, new WasmImports());
        Assert.NotSame(part, second.GetStaticImports("counter"));
        Assert.Equal(1, second.GetFunction<Func<int, int>>("f")(1));
        Assert.Equal(8, part.Total);
    }

    [Fact]
    public void ImportsBoundWhenCompiledAreAnObjectPerInstance()
    {
        var b = new WasmModuleBuilder();
        int next = b.ImportFunction("static", "next", I32, I32);
        b.Export("f", b.Function(I32, I32, c => c.Get(0).Call(next)));
        var module = WasmModule.Parse(b.Build());
        var options = Options() with { StaticImports = new Dictionary<string, Type> { ["static"] = typeof(Provider) } };
        var compiled = WasmCompiler.Compile(module, options);

        Provider.Opened = 0;
        var one = WasmInstance.Instantiate(compiled, new WasmImports());
        var two = WasmInstance.Instantiate(compiled, new WasmImports());
        Assert.Equal(2, Provider.Opened);
        Assert.Equal(5, one.GetFunction<Func<int, int>>("f")(5));
        Assert.Equal(8, one.GetFunction<Func<int, int>>("f")(3));
        Assert.Equal(1, two.GetFunction<Func<int, int>>("f")(1));
        Assert.Equal(8, Assert.IsType<Provider.Part>(one.GetStaticImports("static")).Total);
        Assert.Equal(1, Assert.IsType<Provider.Part>(two.GetStaticImports("static")).Total);
        Assert.Null(one.GetStaticImports("host"));

        // A type that gives no such object is said when the module is compiled
        var wrong = Assert.Throws<InvalidOperationException>(() => WasmCompiler.Compile(module,
            options with { AssemblyName = "Rulidot.Test.SharedNoOpen", StaticImports = new Dictionary<string, Type> { ["static"] = typeof(StaticOnly) } }));
        Assert.Contains("Open", wrong.Message);

        // Code of one instance calls the type's static methods, and its instance has no such object
        var single = WasmInstance.Instantiate(WasmCompiler.Compile(module, options with
        {
            AssemblyName = "Rulidot.Test.SharedStatic", StateMode = WasmStateMode.Static,
            StaticImports = new Dictionary<string, Type> { ["static"] = typeof(StaticOnly) },
        }), new WasmImports());
        Assert.Equal(9, single.GetFunction<Func<int, int>>("f")(9));
        Assert.Null(single.GetStaticImports("static"));
    }
}

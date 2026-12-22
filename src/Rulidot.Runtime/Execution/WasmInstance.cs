using Rulidot.Runtime.Compilation;
using Rulidot.Runtime.Wasm;

namespace Rulidot.Runtime.Execution;

/// <summary>Imports the host provides when instantiating a module.</summary>
public sealed class WasmImports
{
    private readonly Dictionary<(string Module, string Name), Delegate> _functions = [];
    private readonly Dictionary<(string Module, string Name), (long Value, bool Returns, string? Message)> _stubs = [];

    /// <summary>The memory to provide when the module imports one.</summary>
    public LinearMemory? Memory { get; set; }

    public WasmImports AddFunction(string module, string name, Delegate function)
    {
        _functions[(module, name)] = function;
        _stubs.Remove((module, name));
        return this;
    }

    /// <summary>A function that the host does not serve: a call of it traps, saying which it is (or <paramref name="message"/>).</summary>
    public WasmImports AddTrap(string module, string name, string? message = null)
    {
        _functions.Remove((module, name));
        _stubs[(module, name)] = (0, false, message);
        return this;
    }

    /// <summary>A function that the host does not serve and that answers <paramref name="value"/> (converted to its result's type), as a probe for a device that is not there.</summary>
    public WasmImports AddConstant(string module, string name, long value)
    {
        _functions.Remove((module, name));
        _stubs[(module, name)] = (value, true, null);
        return this;
    }

    public bool TryGetFunction(string module, string name, out Delegate function)
        => _functions.TryGetValue((module, name), out function!);

    /// <summary>Whether the import is a function or a stub (<see cref="AddTrap"/>, <see cref="AddConstant"/>) of these imports'.</summary>
    public bool Has(string module, string name) => _functions.ContainsKey((module, name)) || _stubs.ContainsKey((module, name));

    internal bool TryGetStub(string module, string name, out (long Value, bool Returns, string? Message) stub) => _stubs.TryGetValue((module, name), out stub);
}

/// <summary>An instance of a module that has been compiled to CIL.</summary>
public sealed unsafe class WasmInstance
{
    private readonly CompiledModule _compiled;
    private readonly WasmBinding _binding;

    /// <summary>The state object of the generated code (null: its state is static fields, <see cref="WasmStateMode.Static"/>).</summary>
    private readonly object? _state;
    private readonly Dictionary<string, object> _staticImports;

    private WasmInstance(CompiledModule compiled, LinearMemory memory, object? state, Dictionary<string, object> staticImports)
    {
        _compiled = compiled;
        _binding = compiled.Binding;
        _state = state;
        _staticImports = staticImports;
        Memory = memory;
        Table = new FunctionTable(compiled.TableSize);
    }

    public WasmModule Module => _compiled.Module;

    /// <summary>The compiled module.</summary>
    public CompiledModule Compiled => _compiled;

    /// <summary>The function table (call_indirect calls its entry points with calli); entries may be replaced.</summary>
    public FunctionTable Table { get; }

    public LinearMemory Memory { get; }
    public int TableSize => Table.Length;

    /// <summary>
    /// Instantiates the compiled module: its memory, imports, globals, function table and data, by the generated code's
    /// binding (<see cref="CompiledModule.Binding"/>), then its start function.
    /// </summary>
    public static WasmInstance Instantiate(CompiledModule compiled, WasmImports imports)
    {
        var module = compiled.Module;
        var binding = compiled.Binding;
        compiled.MarkInstantiated();

        // Memory
        LinearMemory memory;
        var memImport = module.Imports.FirstOrDefault(i => i.Kind == ExternalKind.Memory);
        if (memImport is not null)
        {
            memory = imports.Memory ?? throw new InvalidOperationException($"memory import {memImport.Module}.{memImport.Name} was not provided");
            var lim = memImport.Memory!.Limits;
            if (memory.Pages < lim.Min || (lim.Max is { } max && memory.Pages > max))
                throw new InvalidOperationException($"memory of {memory.Pages} pages does not match the import limits ({lim.Min}..{lim.Max})");
            if (compiled.GuardedMemory && !memory.IsGuarded)
                throw new InvalidOperationException("the module was compiled for a guarded memory (its accesses are not bounds-checked), but the memory provided is not guarded");
        }
        else
        {
            ulong pages = module.Memories.Count > 0 ? module.Memories[0].Limits.Min : 0;
            memory = !compiled.GuardedMemory
                ? LinearMemory.Allocate(pages)
                : LinearMemory.TryAllocateGuarded(pages)
                    ?? throw new PlatformNotSupportedException("the module was compiled for a guarded memory, but the address space for one cannot be reserved");
        }

        object? state = binding.NewState();
        ulong Limit(ulong n) => memory.Size >= n ? memory.Size - n : 0;
        binding.SetMemory(state, memory.Pointer, memory.Size, Limit(1), Limit(2), Limit(4), Limit(8), memory.AddressMask);

        // Imported functions
        int fi = 0;
        var missing = new List<string>();
        foreach (var imp in module.FunctionImports)
        {
            // (bound when the module was compiled: the code calls a type's method itself, or, where the state is
            // an object, a method of the instance's object of that type's, which the binding opens below)
            if (compiled.StaticImports.ContainsKey(imp.Module))
            {
                fi++;
                continue;
            }
            if (imports.TryGetFunction(imp.Module, imp.Name, out var d))
            {
                if (!binding.SetImport(state, fi, d))
                {
                    // A delegate of another type of the same signature: one of the type the code calls it as
                    var expected = binding.ImportType(fi)!;
                    try
                    {
                        d = Delegate.CreateDelegate(expected, d.Target, d.Method);
                    }
                    catch (ArgumentException ex)
                    {
                        throw new InvalidOperationException(
                            $"import {imp.Module}.{imp.Name} has type {d.GetType()} but {module.Types[imp.TypeIndex]} ({expected}) is required", ex);
                    }
                    binding.SetImport(state, fi, d);
                }
            }
            else if (imports.TryGetStub(imp.Module, imp.Name, out var stub))
            {
                if (!binding.SetImportStub(state, fi, stub.Message ?? $"unimplemented import {imp.Module}.{imp.Name} called", stub.Value, stub.Returns))
                    throw new NotSupportedException($"import {imp.Module}.{imp.Name} {module.Types[imp.TypeIndex]}: no stub for a function of its results");
            }
            else missing.Add($"{imp.Module}.{imp.Name} {module.Types[imp.TypeIndex]}");
            fi++;
        }
        if (missing.Count > 0)
            throw new InvalidOperationException($"unresolved imports: {string.Join(", ", missing)}");
        var staticImports = new Dictionary<string, object>(StringComparer.Ordinal);
        if (compiled.StaticImports.Count > 0) binding.OpenStaticImports(state, staticImports);

        var instance = new WasmInstance(compiled, memory, state, staticImports);

        // Globals
        for (int g = module.ImportedGlobalCount; g < module.TotalGlobalCount; g++)
        {
            var def = module.Globals[g - module.ImportedGlobalCount];
            binding.SetGlobal(state, g, instance.EvaluateConst(def.Init, def.Type.Type));
        }

        // Function table
        var ptrs = new nint[module.TotalFunctionCount];
        binding.Fill(ptrs);

        var table = instance.Table;
        foreach (var seg in module.Elements.Where(e => e.Mode == SegmentMode.Active))
        {
            if (seg.TableIndex != 0) throw new NotSupportedException("multiple tables are not supported");
            // (an i64 of a table64, an i32 otherwise: an index of either is unsigned)
            ulong offset = module.IsTable64
                ? (ulong)Convert.ToInt64(instance.EvaluateConst(seg.Offset, ValType.I64))
                : (uint)Convert.ToInt32(instance.EvaluateConst(seg.Offset, ValType.I32));
            if (offset > (ulong)table.Length || (ulong)seg.Items.Length > (ulong)table.Length - offset)
                throw new WasmTrapException("out of bounds table access (element segment)");
            for (int j = 0; j < seg.Items.Length; j++)
            {
                var item = seg.Items[j];
                if (item.Kind == ConstExprKind.RefNull) continue;
                if (item.Kind != ConstExprKind.RefFunc) throw new NotSupportedException($"element expression {item}");
                table.Set((int)offset + j, ptrs[item.Index], compiled.CanonicalTypeIds[module.GetFunctionTypeIndex(item.Index)]);
            }
        }
        binding.SetTable(state, table, table.Address);

        // Data segments
        var passive = new byte[]?[module.Data.Count];
        for (int i = 0; i < module.Data.Count; i++)
        {
            var seg = module.Data[i];
            if (seg.Mode == SegmentMode.Passive)
            {
                passive[i] = seg.Data.ToArray();
                continue;
            }
            // (an i64 of a memory64, an i32 otherwise: an address of either is unsigned)
            ulong offset = module.IsMemory64
                ? (ulong)Convert.ToInt64(instance.EvaluateConst(seg.Offset, ValType.I64))
                : (uint)Convert.ToInt32(instance.EvaluateConst(seg.Offset, ValType.I32));
            memory.Write(offset, seg.Data.Span);
        }
        binding.SetPassiveData(state, passive);

        // Start function
        if (module.StartFunction is not null) binding.Start(state);

        return instance;
    }

    private object EvaluateConst(ConstExpr e, ValType type) => e.Kind switch
    {
        ConstExprKind.I32Const => (int)e.Value,
        ConstExprKind.I64Const => e.Value,
        ConstExprKind.F32Const => BitConverter.Int32BitsToSingle((int)e.Value),
        ConstExprKind.F64Const => BitConverter.Int64BitsToDouble(e.Value),
        ConstExprKind.GlobalGet => _binding.GetGlobal(_state, e.Index),
        _ => throw new NotSupportedException($"constant expression {e} for {type.ToShortName()}"),
    };

    // The export's position among the module's exports
    private int FindExport(string name, ExternalKind kind)
    {
        var exports = Module.Exports;
        for (int i = 0; i < exports.Count; i++)
            if (exports[i].Kind == kind && exports[i].Name == name) return i;
        throw new KeyNotFoundException($"export {name} ({kind}) not found");
    }

    public bool HasExport(string name) => Module.Exports.Any(e => e.Name == name);

    /// <summary>Gets an exported function as a delegate.</summary>
    public TDelegate GetFunction<TDelegate>(string name) where TDelegate : Delegate
    {
        // (of the function's type, a Func or an Action: another type of the same signature is made of it)
        var function = _binding.Export(_state, FindExport(name, ExternalKind.Function))!;
        return function as TDelegate ?? (TDelegate)Delegate.CreateDelegate(typeof(TDelegate), function.Target, function.Method);
    }

    /// <summary>
    /// This instance's object of the functions of an import module that was bound when the module was compiled
    /// (<see cref="WasmCompilerOptions.StaticImports"/>). Returns null for static method calls and unbound modules.
    /// </summary>
    public object? GetStaticImports(string module) => _staticImports.GetValueOrDefault(module);

    public object GetGlobal(string name) => _binding.GetGlobal(_state, Module.Exports[FindExport(name, ExternalKind.Global)].Index);

    public object GetGlobal(int index) => _binding.GetGlobal(_state, index);

    public void SetGlobal(int index, object value) => _binding.SetGlobal(_state, index, value);
}

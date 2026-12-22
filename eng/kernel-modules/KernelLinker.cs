// SPDX-License-Identifier: GPL-2.0-only
using System.Text;
using Rulidot.Host;
using Rulidot.Runtime.Wasm;
using static Rulidot.Runtime.Wasm.ValType;

/// <summary>
/// The pinned kernel's Wasm format: the wasm64 module upstream builds (a memory64 and a table64), or
/// the same lowered to a 32-bit memory and table. Adding imports shifts defined function indices. Move
/// references in calls, exports, start, the element segment and the name section together. Linux
/// function pointers in data are table slots, which never move. No kernel addresses are hardcoded.
/// </summary>
internal sealed class KernelLinker
{
    private readonly WasmModule _kernel;
    private readonly List<Import> _imports;
    private readonly Dictionary<(string Module, string Method), int> _bindings = [];
    private readonly List<FuncType> _types;
    private readonly List<(string Name, int Type, WasmBytes Code)> _functions = [];
    private readonly List<(string Name, int Index)> _exports = [];
    private readonly List<int> _table;

    /// <summary>Whether the kernel's memory is a memory64: its addresses are i64 (else the lowered kernel's i32).</summary>
    public bool Memory64 => _kernel.IsMemory64;

    public KernelLinker(WasmModule kernel, long words, params KernelModule[] modules)
    {
        _kernel = kernel;
        _imports = [.. kernel.FunctionImports];
        _types = [.. kernel.Types];
        // (a table64's element segment has an i64 offset)
        if (kernel.Tables is not [{ ElementType: ValType.FuncRef, Limits: var limits }]
            || kernel.Elements is not [{ Mode: SegmentMode.Active, TableIndex: 0, Items: var entries, Offset: var offset }]
            || offset != (limits.Is64 ? new ConstExpr(ConstExprKind.I64Const, 1, -1) : ConstExpr.I32(1))
            || limits.Min != (ulong)entries.Length + 1 || limits.Max != limits.Min
            || limits.Is64 != kernel.IsMemory64 || limits.Shared || kernel.ImportedTableCount != 0
            || entries.Any(e => e.Kind != ConstExprKind.RefFunc)
            || kernel.Globals.Any(g => g.Init.Kind == ConstExprKind.RefFunc)
            || kernel.Imports.Count != _imports.Count + 1 || kernel.Imports[0].Memory is null)
            throw new InvalidDataException("Expected the unmodified Rulidot kernel with one fixed function table");
        // Resolve all imports before emitting code so every use has its final index.
        foreach (var module in modules) Bind(module);
        _table = [.. entries.Select(e => Move(e.Index))];
        foreach (var module in modules) Lifecycle(module, words);
    }

    private int TypeIndex(FuncType type)
    {
        int index = _types.IndexOf(type);
        if (index >= 0) return index;
        _types.Add(type);
        return _types.Count - 1;
    }

    private void Bind(KernelModule module)
    {
        // A fresh Linux build already imports its CPU operations. Other modules, such as
        // procfs, have no imports until their glue is linked. Each module gets control calls.
        foreach (var (method, signature) in module.Signatures)
        {
            int index = _imports.FindIndex(f => f.Module == module.Name && f.Name == method);
            if (index < 0)
            {
                if ((module == KernelModule.Cpu || module == KernelModule.Input || module == KernelModule.Net)
                    && method is not ("Option" or "Text" or "Close"))
                    throw new InvalidDataException($"Missing Linux binding for {module.Name}.{method}");
                index = _imports.Count;
                _imports.Add(new Import(module.Name, method, ExternalKind.Function) { TypeIndex = TypeIndex(signature) });
            }
            else if (_types[_imports[index].TypeIndex] != signature)
                throw new InvalidDataException($"Wrong signature for {module.Name}.{method}");
            _bindings.Add((module.Name, method), index);
        }
    }

    public int Binding(string module, string method, FuncType signature)
    {
        if (!_bindings.TryGetValue((module, method), out int index) || _types[_imports[index].TypeIndex] != signature)
            throw new InvalidDataException($"Expected module method {module}.{method} {signature}");
        return index;
    }

    // KernelPart serializes access to a single page for all CPUs and modules. Reuse the reserved
    // storage of the input kernel, but generate every module's own exports, including the CPU's.
    private void Lifecycle(KernelModule module, long words)
    {
        // Linux reserves the page and already exports its address for the CPU.
        if (module != KernelModule.Cpu) Export("words", new([], [I64])).Const64(words);

        var option = Export("option", new([], [I32]));
        option.Const64(words); option.Const64(4096);
        option.Call(Binding(module.Name, "Option", new([I64, I64], [I32])));

        var text = Export("text", new([I32, I32], [I32]));
        text.Local(0); text.Local(1); text.Const64(words); text.Const64(4096);
        text.Call(Binding(module.Name, "Text", new([I32, I32, I64, I64], [I32])));

        var close = Export("close", new([], []));
        close.Call(Binding(module.Name, "Close", new([], [])));

        WasmBytes Export(string suffix, FuncType signature)
        {
            string name = $"{module.Name}_{suffix}";
            if (_kernel.Exports.Any(e => e.Name == name))
                throw new InvalidDataException($"Duplicate kernel export {name}");
            var code = Function(name, signature, out int index);
            _exports.Add((name, index));
            return code;
        }
    }

    private int Move(int index) => index < _kernel.ImportedFunctionCount
        ? index : index + _imports.Count - _kernel.ImportedFunctionCount;

    public int Symbol(string name, FuncType signature)
    {
        int[] matches = [.. _kernel.FunctionNames.Where(p => p.Value == name).Select(p => p.Key)];
        if (matches is not [int index] || _kernel.GetFunctionType(index) != signature)
            throw new InvalidDataException($"Expected one kernel function {name} {signature}");
        return Move(index);
    }

    public WasmBytes Function(string name, FuncType signature, out int index, params ReadOnlySpan<ValType> locals)
    {
        index = Move(_kernel.TotalFunctionCount) + _functions.Count;
        var code = new WasmBytes();
        code.U(locals.Length);
        foreach (var type in locals) code.Op(1, (byte)type);
        _functions.Add((name, TypeIndex(signature), code));
        return code;
    }

    public void ReplaceTableEntry(int oldIndex, int newIndex)
    {
        int slot = _table.IndexOf(oldIndex);
        if (slot < 0 || slot != _table.LastIndexOf(oldIndex))
            throw new InvalidDataException("Expected one table entry for the procfs initcall");
        _table[slot] = newIndex;
    }

    public int AppendTableEntry(int index)
    {
        _table.Add(index);
        return _table.Count; // slot zero is null
    }

    public byte[] Finish(ReadOnlySpan<byte> moduleHash)
    {
        var output = new WasmBytes();
        var input = new WasmReader(_kernel.Bytes.Span);
        output.Write(input.ReadBytes(8));
        while (!input.EndOfData)
        {
            byte id = input.ReadByte();
            var section = input.ReadBytes(checked((int)input.ReadU32()));
            var body = new WasmBytes();
            switch (id)
            {
                case 0:
                    var custom = new WasmReader(section);
                    string name = custom.ReadName();
                    // The patch refers to the original bytes. Link the SMP kernel separately.
                    if (name == KernelPatch.SmpPatchSection) continue;
                    if (name != "name") goto default;
                    body.Name(name);
                    WriteNames(body);
                    break;
                case 1:
                    body.AppendVector(section, _types.Count - _kernel.Types.Count);
                    foreach (var type in _types.Skip(_kernel.Types.Count))
                    {
                        body.Op(0x60);
                        body.U(type.Params.Length);
                        foreach (var t in type.Params) body.WriteByte((byte)t);
                        body.U(type.Results.Length);
                        foreach (var t in type.Results) body.WriteByte((byte)t);
                    }
                    break;
                case 2:
                    // First the original memory import (including shared limits for SMP, and a memory64's flag).
                    var memory = _kernel.Imports[0];
                    var limits = memory.Memory!.Limits;
                    if (limits.Max is null) throw new InvalidDataException("Expected a bounded memory");
                    body.U(_imports.Count + 1);
                    body.Name(memory.Module); body.Name(memory.Name);
                    body.Op((byte)ExternalKind.Memory, (byte)(1 | (limits.Shared ? 2 : 0) | (limits.Is64 ? 4 : 0)));
                    body.U(checked((int)limits.Min)); body.U(checked((int)limits.Max));
                    foreach (var import in _imports)
                    {
                        body.Name(import.Module); body.Name(import.Name);
                        body.WriteByte((byte)ExternalKind.Function); body.U(import.TypeIndex);
                    }
                    break;
                case 3:
                    body.AppendVector(section, _functions.Count);
                    foreach (var f in _functions) body.U(f.Type);
                    break;
                case 4:
                    body.Op(1, (byte)ValType.FuncRef, (byte)(Memory64 ? 5 : 1)); // a table64 with the memory64
                    body.U(_table.Count + 1); body.U(_table.Count + 1);
                    break;
                case 7:
                    body.U(_kernel.Exports.Count + _exports.Count);
                    foreach (var export in _kernel.Exports)
                    {
                        body.Name(export.Name);
                        body.WriteByte((byte)export.Kind);
                        body.U(export.Kind == ExternalKind.Function ? Move(export.Index) : export.Index);
                    }
                    foreach (var export in _exports)
                    {
                        body.Name(export.Name); body.WriteByte((byte)ExternalKind.Function); body.U(export.Index);
                    }
                    break;
                case 8:
                    body.U(Move(_kernel.StartFunction!.Value));
                    break;
                case 9:
                    body.Op(1, 0, Memory64 ? (byte)0x42 : (byte)0x41, 1, 0x0b); // one active segment at i64.const 1 of a table64, i32.const 1 of a table
                    body.U(_table.Count);
                    foreach (int index in _table) body.U(index);
                    break;
                case 10:
                    WriteCode(body, section);
                    break;
                default:
                    body.Write(section);
                    break;
            }
            output.Section(id, body);
        }
        // Different C# code must also produce a different kernel compilation ID and cache key.
        if (moduleHash.IsEmpty) return output.ToArray();
        var identity = new WasmBytes();
        identity.Name("rulidot.modules");
        identity.Write(moduleHash);
        output.Section(0, identity);
        return output.ToArray();
    }

    private void WriteNames(WasmBytes body)
    {
        var functions = _kernel.FunctionNames.ToDictionary(p => Move(p.Key), p => p.Value);
        foreach (var ((module, method), index) in _bindings) functions[index] = $"{module}_{method}";
        for (int i = 0; i < _functions.Count; i++)
            functions.Add(Move(_kernel.TotalFunctionCount) + i, _functions[i].Name);
        Map(1, functions);
        Map(7, _kernel.GlobalNames);

        void Map(byte kind, Dictionary<int, string> names)
        {
            var map = new WasmBytes();
            map.U(names.Count);
            foreach (var (index, name) in names.OrderBy(p => p.Key))
            {
                map.U(index); map.Name(name);
            }
            body.Section(kind, map);
        }
    }

    private void WriteCode(WasmBytes body, ReadOnlySpan<byte> section)
    {
        var r = new WasmReader(section);
        body.U(checked((int)r.ReadU32()) + _functions.Count);
        var moved = new WasmBytes();
        foreach (var function in _kernel.Bodies)
        {
            var original = r.ReadBytes(checked((int)r.ReadU32()));
            var code = function.Code.Span;
            moved.SetLength(0);
            moved.Write(original[..^code.Length]); // local declarations
            var instructions = new InstructionReader(code);
            int start = 0;
            while (instructions.Read(out var ins))
            {
                if (ins.Opcode is not (0x10 or 0x12 or 0xd2)) continue; // call, return_call, ref.func
                moved.Write(code[start..(ins.Offset + 1)]);
                moved.U(Move(checked((int)ins.Imm)));
                start = instructions.Position;
            }
            moved.Write(code[start..]);
            body.Vector(moved);
        }
        foreach (var f in _functions)
        {
            f.Code.WriteByte(0x0b); // end
            body.Vector(f.Code);
        }
    }
}

internal sealed class WasmBytes : MemoryStream
{
    public void Op(params ReadOnlySpan<byte> bytes) => Write(bytes);
    public void Local(int index) { WriteByte(0x20); U(index); }
    public void Global(int index) { WriteByte(0x23); U(index); }
    public void SetGlobal(int index) { WriteByte(0x24); U(index); }
    public void Call(int index) { WriteByte(0x10); U(index); }
    public void Const32(int value) { WriteByte(0x41); Signed(value); }
    public void Const64(long value) { WriteByte(0x42); Signed(value); }

    public void Name(string name)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(name);
        U(bytes.Length); Write(bytes);
    }

    public void Section(byte id, WasmBytes body) { WriteByte(id); Vector(body); }
    public void Vector(WasmBytes body) { U(checked((int)body.Length)); body.WriteTo(this); }

    public void AppendVector(ReadOnlySpan<byte> original, int extra)
    {
        var r = new WasmReader(original);
        U(checked((int)r.ReadU32() + extra));
        Write(original[r.Position..]);
    }

    public void U(int value)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(value);
        while (value >= 128)
        {
            WriteByte((byte)(value | 128));
            value >>= 7;
        }
        WriteByte((byte)value);
    }

    private void Signed(long value)
    {
        while (value is < -64 or > 63)
        {
            WriteByte((byte)(value | 128));
            value >>= 7;
        }
        WriteByte((byte)(value & 127));
    }
}

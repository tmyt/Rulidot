using System.Text;

namespace Rulidot.Runtime.Wasm;

/// <summary>
/// Reads a range of a module's bytes, for a module that reads them as they are asked for
/// (<see cref="WasmModule.Open(int, WasmPartReader)"/>).
/// </summary>
/// <param name="offset">Where the range starts in the module.</param>
/// <param name="into">The range, all of which is to be read.</param>
public delegate void WasmPartReader(int offset, Span<byte> into);

/// <summary>A parsed Wasm module.</summary>
/// <remarks>
/// <see cref="Parse"/> parses all of a module. <see cref="Open(ReadOnlyMemory{byte})"/> parses what running
/// compiled code of it takes (the types, imports, functions' types, tables, memories, globals, exports, elements
/// and data) and leaves the code and the names until they are asked for; <see cref="Open(int, WasmPartReader)"/>
/// and <see cref="OpenFile"/> leave the bytes where they are as well, and read the parts that are asked for. A
/// process that runs a kernel it has the compiled code of asks for neither the kernel's code nor most of its
/// names: of a kernel file of 12 MB it then reads three, and parses a few hundred entries where it parsed 14,000
/// functions and as many names.
/// </remarks>
public sealed class WasmModule
{
    // All of the module's bytes; or, of a module that reads them as they are asked for, the memory they are read
    // into, of which _have says block by block what has been read (the rest is whatever the memory held)
    private readonly ReadOnlyMemory<byte> _bytes;
    private readonly byte[]? _into;
    private readonly WasmPartReader? _read;
    private readonly ulong[]? _have;
    private volatile bool _whole;
    private readonly Lock _reading = new(), _parsing = new();
    // A block of a module that is read as it is asked for: what one read takes at the least, so that the small
    // sections of a module's start come in one read and a section's header brings its first entries with it
    private const int BlockBits = 16, Block = 1 << BlockBits;

    // What is parsed when it is asked for: the code sections' contents, and the name sections'
    private readonly List<(int Start, int End)> _codeAt = [], _namesAt = [], _customAt = [];
    private volatile List<FunctionBody>? _bodies;
    // A module that was written without its code (WithoutCode): what somebody keeps who has the code compiled
    private bool _withoutCode;
    private volatile bool _named;
    private readonly List<CustomSection> _customSections = [];
    private readonly Dictionary<int, string> _functionNames = [], _globalNames = [];
    private string? _moduleName;

    private WasmModule(ReadOnlyMemory<byte> bytes)
    {
        _bytes = bytes;
        _whole = true;
    }

    private WasmModule(int length, WasmPartReader read)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        _bytes = _into = GC.AllocateUninitializedArray<byte>(length);
        _read = read;
        _have = new ulong[((length + Block - 1 >> BlockBits) + 63) / 64];
        _whole = length == 0;
    }

    /// <summary>
    /// The module's bytes, all of them: a module that reads its bytes as they are asked for reads here what it
    /// has not read yet.
    /// </summary>
    public ReadOnlyMemory<byte> Bytes
    {
        get
        {
            Need(0, _bytes.Length);
            return _bytes;
        }
    }

    /// <summary>The length of the module in bytes (which reads nothing).</summary>
    public int Length => _bytes.Length;

    public List<FuncType> Types { get; } = [];
    public List<Import> Imports { get; } = [];
    /// <summary>Type indices of the functions defined in the module.</summary>
    public List<int> FunctionTypeIndices { get; } = [];
    public List<TableType> Tables { get; } = [];
    public List<MemoryType> Memories { get; } = [];
    public List<GlobalDef> Globals { get; } = [];
    public List<Export> Exports { get; } = [];
    public int? StartFunction { get; set; }
    public List<ElementSegment> Elements { get; } = [];
    public List<DataSegment> Data { get; } = [];
    public int? DataCount { get; set; }

    /// <summary>The functions' bodies. A module that was opened parses its code here, the first time.</summary>
    /// <exception cref="WasmFormatException">The code section of a module that was opened is not well formed.</exception>
    public List<FunctionBody> Bodies => _bodies ?? ParseBodies();

    /// <summary>The custom sections, each with its contents (which a module that reads its bytes as they are asked for reads here).</summary>
    public List<CustomSection> CustomSections
    {
        get
        {
            foreach (var (start, end) in _customAt) Need(start, end);
            return _customSections;
        }
    }

    public string? ModuleName
    {
        get
        {
            ParseNames();
            return _moduleName;
        }
        set
        {
            ParseNames();
            _moduleName = value;
        }
    }

    /// <summary>Function names from the name section (in the function index space, including imports).</summary>
    public Dictionary<int, string> FunctionNames
    {
        get
        {
            ParseNames();
            return _functionNames;
        }
    }

    public Dictionary<int, string> GlobalNames
    {
        get
        {
            ParseNames();
            return _globalNames;
        }
    }

    public int ImportedFunctionCount { get; private set; }
    public int ImportedTableCount { get; private set; }
    public int ImportedMemoryCount { get; private set; }
    public int ImportedGlobalCount { get; private set; }

    public int TotalFunctionCount => ImportedFunctionCount + FunctionTypeIndices.Count;
    public int TotalGlobalCount => ImportedGlobalCount + Globals.Count;

    public IEnumerable<Import> FunctionImports => Imports.Where(i => i.Kind == ExternalKind.Function);

    /// <summary>The limits of the module's memory, imported or its own; null: it has none.</summary>
    public Limits? MemoryLimits => Imports.FirstOrDefault(i => i.Memory is not null)?.Memory!.Limits ?? (Memories.Count > 0 ? Memories[0].Limits : null);

    /// <summary>
    /// Whether the module's memory is a 64-bit one (memory64): its addresses, the operands of memory.size, memory.grow
    /// and the bulk memory instructions and its data segments' offsets are i64.
    /// </summary>
    public bool IsMemory64 => MemoryLimits?.Is64 == true;

    /// <summary>The limits of the module's table, imported or its own; null: it has none.</summary>
    public Limits? TableLimits => Imports.FirstOrDefault(i => i.Table is not null)?.Table!.Limits ?? (Tables.Count > 0 ? Tables[0].Limits : null);

    /// <summary>Whether the module's table is a 64-bit one (table64): call_indirect's index and its element segments' offsets are i64.</summary>
    public bool IsTable64 => TableLimits?.Is64 == true;

    /// <summary>
    /// The lowest address at which the module's data is put when it is instantiated: the least offset of its active
    /// data segments, and for passive ones the least destination of their memory.init in the start function, which
    /// is how a module of a shared memory places its data (wasm-ld's __wasm_init_memory: constants all). A linker
    /// lays a program's data out upwards from where the program begins, so this tells where that is. Null: the
    /// module has no data, or puts some where this does not see (an offset that is no constant, a passive segment
    /// that the start function does not place by constants, a module read without its code).
    /// </summary>
    public ulong? GetLowestDataAddress()
    {
        ulong? lowest = null;
        var passive = new HashSet<int>();
        for (int i = 0; i < Data.Count; i++)
        {
            var segment = Data[i];
            if (segment.Mode != SegmentMode.Active)
            {
                passive.Add(i);
                continue;
            }
            if (segment.Offset.Kind is not (ConstExprKind.I32Const or ConstExprKind.I64Const)) return null;
            ulong offset = segment.Offset.Kind == ConstExprKind.I32Const ? (uint)segment.Offset.Value : (ulong)segment.Offset.Value;
            lowest = Math.Min(lowest ?? ulong.MaxValue, offset);
        }
        if (passive.Count == 0) return lowest;

        if (StartFunction is not { } start || start < ImportedFunctionCount || start - ImportedFunctionCount >= Bodies.Count) return null;
        // memory.init's operands are the destination, the offset in the segment and the count: three constants before it
        var reader = new InstructionReader(Bodies[start - ImportedFunctionCount].Code.Span);
        Instruction a = default, b = default, c = default; // the three instructions before the one read
        while (reader.Read(out var ins))
        {
            if (ins.Opcode == 0xFC08)
            {
                bool constants = a.Opcode is 0x41 or 0x42 && b.Opcode == 0x41 && c.Opcode == 0x41
                    && b.Offset > a.Offset && c.Offset > b.Offset;
                if (!constants) return null;
                ulong destination = a.Opcode == 0x41 ? (uint)a.Imm : (ulong)a.Imm;
                lowest = Math.Min(lowest ?? ulong.MaxValue, destination);
                passive.Remove((int)ins.Imm);
            }
            (a, b, c) = (b, c, ins);
        }
        return passive.Count == 0 ? lowest : null;
    }

    private int[]? _funcTypeIndices;
    private GlobalType[]? _globalTypes;

    /// <summary>Gets the type index of a function in the function index space (including imports).</summary>
    public int GetFunctionTypeIndex(int funcIndex)
    {
        _funcTypeIndices ??= [.. FunctionImports.Select(i => i.TypeIndex), .. FunctionTypeIndices];
        return _funcTypeIndices[funcIndex];
    }

    /// <summary>Gets the function type of a function in the function index space.</summary>
    public FuncType GetFunctionType(int funcIndex) => Types[GetFunctionTypeIndex(funcIndex)];

    public GlobalType GetGlobalType(int globalIndex)
    {
        _globalTypes ??= [.. Imports.Where(i => i.Kind == ExternalKind.Global).Select(i => i.Global!), .. Globals.Select(g => g.Type)];
        return _globalTypes[globalIndex];
    }

    /// <summary>A custom section by its name, with its contents (which a module that reads its bytes as they are asked for reads here); null: the module has none of that name.</summary>
    public CustomSection? GetCustomSection(string name)
    {
        int index = _customSections.FindIndex(c => c.Name == name);
        if (index < 0) return null;
        Need(_customAt[index].Start, _customAt[index].End);
        return _customSections[index];
    }

    public string GetFunctionName(int funcIndex)
        => FunctionNames.TryGetValue(funcIndex, out var n) ? n : $"func{funcIndex}";

    /// <summary>Parses a module, all of it.</summary>
    public static WasmModule Parse(ReadOnlyMemory<byte> bytes)
    {
        var module = new WasmModule(bytes);
        module.ParseSections();
        module.ParseBodies();
        module.ParseNames();
        return module;
    }

    /// <summary>
    /// Parses a module as far as running compiled code of it takes. Its code (<see cref="Bodies"/>) and its names
    /// (<see cref="FunctionNames"/>, <see cref="GlobalNames"/>, <see cref="ModuleName"/>) are parsed when they
    /// are first asked for, and a code section that is not well formed is reported then.
    /// </summary>
    public static WasmModule Open(ReadOnlyMemory<byte> bytes)
    {
        var module = new WasmModule(bytes);
        module.ParseSections();
        return module;
    }

    /// <summary>
    /// Opens what <see cref="WithoutCode"/> wrote of a module: everything but the functions' code, for somebody who
    /// has that compiled (<see cref="Compilation.WasmCompiler.Save"/> keeps it in the assembly). <see cref="Bodies"/>
    /// has nothing to give then, and says so.
    /// </summary>
    public static WasmModule OpenWithoutCode(ReadOnlyMemory<byte> bytes)
    {
        var module = new WasmModule(bytes) { _withoutCode = true };
        module.ParseSections();
        return module;
    }

    /// <summary>False for a module that was opened without its code (<see cref="OpenWithoutCode"/>).</summary>
    public bool HasCode => !_withoutCode;

    /// <summary>
    /// The module's bytes without its code section, and without the custom sections that
    /// <paramref name="keepCustomSection"/> says no to (all are kept without it): a module again, of which
    /// <see cref="OpenWithoutCode"/> gives everything that running compiled code of it takes.
    /// </summary>
    public byte[] WithoutCode(Func<string, bool>? keepCustomSection = null)
    {
        var bytes = Bytes.Span;
        var output = new System.IO.MemoryStream(bytes.Length / 2);
        output.Write(bytes[..8]);
        var r = new WasmReader(bytes) { Position = 8 };
        while (!r.EndOfData)
        {
            int at = r.Position;
            byte id = r.ReadByte();
            int size = checked((int)r.ReadU32());
            int start = r.Position, end = start + size;
            bool keep = id != 10;
            if (id == 0 && keepCustomSection is not null)
            {
                var sr = new WasmReader(bytes[..end], start);
                keep = keepCustomSection(sr.ReadName());
            }
            if (keep) output.Write(bytes[at..end]);
            r.Position = end;
        }
        return output.ToArray();
    }

    /// <summary>
    /// A module of <paramref name="length"/> bytes that <paramref name="read"/> reads, parsed as
    /// <see cref="Open(ReadOnlyMemory{byte})"/> parses one, and with its bytes read as they are asked for: the
    /// sections that are parsed here now, the code when <see cref="Bodies"/> is asked for, the names when they are,
    /// a custom section's contents when it is, and whatever is left when <see cref="Bytes"/> is. It reads from
    /// any thread, one read at a time, for as long as the module is used; a read that throws is the failure of
    /// what was asked for, which may be asked again.
    /// </summary>
    public static WasmModule Open(int length, WasmPartReader read)
    {
        ArgumentNullException.ThrowIfNull(read);
        var module = new WasmModule(length, read);
        module.ParseSections();
        return module;
    }

    /// <summary>
    /// The module of a file, opened as <see cref="Open(int, WasmPartReader)"/> opens one: the file is read as its
    /// parts are asked for, and is not kept open in between. It is to stay as it is while the module is used: a
    /// part that is asked for once the file has another length or time is not read.
    /// </summary>
    /// <exception cref="IOException">The file cannot be read, is longer than a module can be, or (later, from what asks for a part) is not the file it was.</exception>
    public static WasmModule OpenFile(string path)
    {
        var file = new FileInfo(path);
        return OpenFile(file.FullName, file.Length, file.LastWriteTimeUtc);
    }

    /// <summary>
    /// The module of a file as somebody found it, with this length and this time of its last write (what the
    /// caller knows the file by, a note of it perhaps): <see cref="OpenFile(string)"/> for a file that is that one
    /// still, and no part is read of one that is not.
    /// </summary>
    /// <exception cref="IOException">The file cannot be read, is longer than a module can be, or (here or later, from what asks for a part) is not the file that was found.</exception>
    public static WasmModule OpenFile(string path, long length, DateTime lastWriteTimeUtc)
    {
        path = Path.GetFullPath(path);
        if (length > Array.MaxLength) throw new IOException($"{path} is too long for a module ({length} bytes)");
        return Open((int)length, (offset, into) =>
        {
            using var file = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (RandomAccess.GetLength(file) != length || File.GetLastWriteTimeUtc(file) != lastWriteTimeUtc)
                throw new IOException($"{path} is not the file it was when its module was opened");
            while (into.Length > 0)
            {
                int n = RandomAccess.Read(file, into, offset);
                if (n == 0) throw new EndOfStreamException($"{path} is shorter than it was");
                offset += n;
                into = into[n..];
            }
        });
    }

    /// <summary>Has the bytes from <paramref name="start"/> to <paramref name="end"/> there: reads the blocks of them that have not been read.</summary>
    private void Need(int start, int end)
    {
        if (_whole || start >= end) return;
        lock (_reading)
        {
            if (_whole) return;
            int length = _into!.Length;
            int last = end - 1 >> BlockBits;
            for (int block = start >> BlockBits; block <= last; block++)
            {
                if (Has(block)) continue;
                // (the blocks that are missing side by side, in one read)
                int to = block + 1;
                while (to <= last && !Has(to)) to++;
                int from = block << BlockBits, until = (int)Math.Min((long)to << BlockBits, length);
                _read!(from, _into.AsSpan(from, until - from));
                for (int b = block; b < to; b++) _have![b >> 6] |= 1UL << (b & 63);
                block = to;
            }
            if (start == 0 && end == length) _whole = true;
        }
    }

    private bool Has(int block) => (_have![block >> 6] & 1UL << (block & 63)) != 0;

    private void ParseSections()
    {
        var span = _bytes.Span;
        Need(0, Math.Min(span.Length, 8));
        var r = new WasmReader(span);
        if (r.ReadFixedU32() != 0x6D736100) throw new WasmFormatException("not a wasm module (bad magic)", 0);
        uint version = r.ReadFixedU32();
        if (version != 1) throw new WasmFormatException($"unsupported wasm version {version}", 4);

        while (!r.EndOfData)
        {
            // (the section's id and its size, which is five bytes at the most)
            Need(r.Position, Math.Min(span.Length, r.Position + 6));
            byte id = r.ReadByte();
            int size = checked((int)r.ReadU32());
            int start = r.Position;
            int end = start + size;
            var sr = new WasmReader(span[..end], start);
            // The code and a custom section's contents stay where they are until they are asked for
            if (id is not (0 or 10)) Need(start, end);
            switch (id)
            {
                case 0: ParseCustom(ref sr, end); break;
                case 1: ParseTypes(ref sr); break;
                case 2: ParseImports(ref sr); break;
                case 3: ParseFunctions(ref sr); break;
                case 4: ParseTables(ref sr); break;
                case 5: ParseMemories(ref sr); break;
                case 6: ParseGlobals(ref sr); break;
                case 7: ParseExports(ref sr); break;
                case 8: StartFunction = checked((int)sr.ReadU32()); break;
                case 9: ParseElements(ref sr); break;
                case 10: _codeAt.Add((start, end)); break;
                case 11: ParseData(ref sr); break;
                case 12: DataCount = checked((int)sr.ReadU32()); break;
                case 13: throw new WasmFormatException("tag section (exception handling) is not supported", start);
                default: throw new WasmFormatException($"unknown section id {id}", start);
            }
            r.Position = end;
        }
    }

    private List<FunctionBody> ParseBodies()
    {
        lock (_parsing)
        {
            if (_bodies is { } parsed) return parsed;
            if (_withoutCode) throw new InvalidOperationException("this module was kept without its code (WasmModule.OpenWithoutCode): the code is what was compiled of it");
            var bodies = new List<FunctionBody>(FunctionTypeIndices.Count);
            foreach (var (start, end) in _codeAt)
            {
                Need(start, end);
                var r = new WasmReader(_bytes.Span[..end], start);
                ParseCode(ref r, bodies);
            }
            if (bodies.Count != FunctionTypeIndices.Count)
                throw new WasmFormatException("function and code section counts differ", 0);
            return _bodies = bodies;
        }
    }

    private void ParseCustom(ref WasmReader r, int end)
    {
        // The section's name, a length and that many bytes; what follows is the section's contents
        int at = r.Position;
        Need(at, Math.Min(end, at + 5));
        int length = checked((int)r.ReadU32());
        Need(at, (int)Math.Min(end, (long)r.Position + length));
        r.Position = at;
        string name = r.ReadName();
        int start = r.Position;
        _customSections.Add(new CustomSection(name, _bytes.Slice(start, end - start)));
        _customAt.Add((start, end));
        if (name == "name") _namesAt.Add((start, end));
    }

    private void ParseNames()
    {
        if (_named) return;
        lock (_parsing)
        {
            if (_named) return;
            foreach (var (start, end) in _namesAt)
            {
                Need(start, end);
                try { ParseNames(_bytes.Slice(start, end - start)); }
                catch (WasmFormatException) { /* the name section is only for diagnostics, so ignore a malformed one */ }
            }
            _named = true;
        }
    }

    /// <summary>
    /// The list of the functions' names as the name section's bytes have it (a count, then an index and a name for
    /// each), for one function's name to be found in it without the names being parsed
    /// (<see cref="Compilation.FunctionNames"/>). Null where the module has no name section, more than one, or one
    /// with no list or several: then the names are what <see cref="FunctionNames"/> makes of them.
    /// </summary>
    internal ReadOnlyMemory<byte>? FunctionNameList()
    {
        if (_namesAt.Count != 1) return null;
        var (start, end) = _namesAt[0];
        Need(start, end);
        var section = _bytes.Slice(start, end - start);
        ReadOnlyMemory<byte>? list = null;
        try
        {
            var r = new WasmReader(section.Span);
            while (!r.EndOfData)
            {
                byte sub = r.ReadByte();
                int size = checked((int)r.ReadU32());
                if (sub == 1)
                {
                    if (list is not null || size > section.Length - r.Position) return null;
                    list = section.Slice(r.Position, size);
                }
                r.Position += size;
            }
        }
        catch (Exception e) when (e is WasmFormatException or OverflowException)
        {
            return null;
        }
        return list;
    }

    private void ParseNames(ReadOnlyMemory<byte> data)
    {
        var r = new WasmReader(data.Span);
        while (!r.EndOfData)
        {
            byte sub = r.ReadByte();
            int size = checked((int)r.ReadU32());
            int end = r.Position + size;
            switch (sub)
            {
                case 0:
                    _moduleName = r.ReadName();
                    break;
                case 1:
                    ReadNameMap(ref r, _functionNames);
                    break;
                case 7:
                    ReadNameMap(ref r, _globalNames);
                    break;
            }
            r.Position = end;
        }
    }

    private static void ReadNameMap(ref WasmReader r, Dictionary<int, string> map)
    {
        uint count = r.ReadU32();
        for (uint i = 0; i < count; i++)
        {
            int idx = checked((int)r.ReadU32());
            map[idx] = r.ReadName();
        }
    }

    private void ParseTypes(ref WasmReader r)
    {
        uint count = r.ReadU32();
        for (uint i = 0; i < count; i++)
        {
            byte form = r.ReadByte();
            if (form != 0x60) throw new WasmFormatException($"unsupported type form 0x{form:x2}", r.Position - 1);
            var ps = new ValType[r.ReadU32()];
            for (int j = 0; j < ps.Length; j++) ps[j] = r.ReadValType();
            var rs = new ValType[r.ReadU32()];
            for (int j = 0; j < rs.Length; j++) rs[j] = r.ReadValType();
            Types.Add(new FuncType(ps, rs));
        }
    }

    private static Limits ReadLimits(ref WasmReader r)
    {
        byte flags = r.ReadByte();
        bool hasMax = (flags & 1) != 0;
        bool shared = (flags & 2) != 0;
        bool is64 = (flags & 4) != 0;
        ulong min = is64 ? r.ReadU64() : r.ReadU32();
        ulong? max = hasMax ? (is64 ? r.ReadU64() : r.ReadU32()) : null;
        return new Limits(min, max, shared, is64);
    }

    private static TableType ReadTableType(ref WasmReader r)
    {
        var et = r.ReadValType();
        return new TableType(et, ReadLimits(ref r));
    }

    private void ParseImports(ref WasmReader r)
    {
        uint count = r.ReadU32();
        for (uint i = 0; i < count; i++)
        {
            string mod = r.ReadName();
            string name = r.ReadName();
            var kind = (ExternalKind)r.ReadByte();
            switch (kind)
            {
                case ExternalKind.Function:
                    Imports.Add(new Import(mod, name, kind) { TypeIndex = checked((int)r.ReadU32()) });
                    ImportedFunctionCount++;
                    break;
                case ExternalKind.Table:
                    Imports.Add(new Import(mod, name, kind) { Table = ReadTableType(ref r) });
                    ImportedTableCount++;
                    break;
                case ExternalKind.Memory:
                    Imports.Add(new Import(mod, name, kind) { Memory = new MemoryType(ReadLimits(ref r)) });
                    ImportedMemoryCount++;
                    break;
                case ExternalKind.Global:
                    {
                        var t = r.ReadValType();
                        bool mut = r.ReadByte() != 0;
                        Imports.Add(new Import(mod, name, kind) { Global = new GlobalType(t, mut) });
                        ImportedGlobalCount++;
                        break;
                    }
                default:
                    throw new WasmFormatException($"unknown import kind {(byte)kind}", r.Position - 1);
            }
        }
    }

    private void ParseFunctions(ref WasmReader r)
    {
        uint count = r.ReadU32();
        for (uint i = 0; i < count; i++) FunctionTypeIndices.Add(checked((int)r.ReadU32()));
    }

    private void ParseTables(ref WasmReader r)
    {
        uint count = r.ReadU32();
        for (uint i = 0; i < count; i++) Tables.Add(ReadTableType(ref r));
    }

    private void ParseMemories(ref WasmReader r)
    {
        uint count = r.ReadU32();
        for (uint i = 0; i < count; i++) Memories.Add(new MemoryType(ReadLimits(ref r)));
    }

    private void ParseGlobals(ref WasmReader r)
    {
        uint count = r.ReadU32();
        for (uint i = 0; i < count; i++)
        {
            var t = r.ReadValType();
            bool mut = r.ReadByte() != 0;
            var init = ReadConstExpr(ref r);
            Globals.Add(new GlobalDef(new GlobalType(t, mut), init));
        }
    }

    private void ParseExports(ref WasmReader r)
    {
        uint count = r.ReadU32();
        for (uint i = 0; i < count; i++)
        {
            string name = r.ReadName();
            var kind = (ExternalKind)r.ReadByte();
            int index = checked((int)r.ReadU32());
            Exports.Add(new Export(name, kind, index));
        }
    }

    public static ConstExpr ReadConstExpr(ref WasmReader r)
    {
        int start = r.Position;
        byte op = r.ReadByte();
        ConstExpr result = op switch
        {
            0x41 => new ConstExpr(ConstExprKind.I32Const, r.ReadS32(), -1),
            0x42 => new ConstExpr(ConstExprKind.I64Const, r.ReadS64(), -1),
            0x43 => new ConstExpr(ConstExprKind.F32Const, r.ReadFixedU32(), -1),
            0x44 => new ConstExpr(ConstExprKind.F64Const, (long)r.ReadFixedU64(), -1),
            0x23 => new ConstExpr(ConstExprKind.GlobalGet, 0, checked((int)r.ReadU32())),
            0xD0 => new ConstExpr(ConstExprKind.RefNull, r.ReadByte(), -1),
            0xD2 => new ConstExpr(ConstExprKind.RefFunc, 0, checked((int)r.ReadU32())),
            _ => throw new WasmFormatException($"unsupported constant expression opcode 0x{op:x2}", start),
        };
        byte end = r.ReadByte();
        if (end != 0x0B) throw new WasmFormatException("extended constant expressions are not supported", r.Position - 1);
        return result;
    }

    private void ParseElements(ref WasmReader r)
    {
        uint count = r.ReadU32();
        for (uint i = 0; i < count; i++)
        {
            uint flags = r.ReadU32();
            var mode = (flags & 1) == 0 ? SegmentMode.Active : (flags & 2) == 0 ? SegmentMode.Passive : SegmentMode.Declarative;
            int table = 0;
            ConstExpr offset = default;
            bool explicitTable = (flags & 2) != 0 && mode == SegmentMode.Active;
            if (explicitTable) table = checked((int)r.ReadU32());
            if (mode == SegmentMode.Active) offset = ReadConstExpr(ref r);
            bool usesExprs = (flags & 4) != 0;
            ValType elemType = ValType.FuncRef;
            if (mode != SegmentMode.Active || explicitTable)
            {
                if (usesExprs) elemType = r.ReadValType();
                else
                {
                    byte kind = r.ReadByte();
                    if (kind != 0) throw new WasmFormatException($"unsupported element kind {kind}", r.Position - 1);
                }
            }
            var items = new ConstExpr[r.ReadU32()];
            for (int j = 0; j < items.Length; j++)
                items[j] = usesExprs ? ReadConstExpr(ref r) : new ConstExpr(ConstExprKind.RefFunc, 0, checked((int)r.ReadU32()));
            Elements.Add(new ElementSegment(mode, table, offset, elemType, items));
        }
    }

    private void ParseCode(ref WasmReader r, List<FunctionBody> bodies)
    {
        uint count = r.ReadU32();
        for (uint i = 0; i < count; i++)
        {
            int size = checked((int)r.ReadU32());
            int start = r.Position;
            int end = start + size;
            var locals = new List<ValType>();
            uint groups = r.ReadU32();
            long total = 0;
            for (uint g = 0; g < groups; g++)
            {
                uint n = r.ReadU32();
                var t = r.ReadValType();
                total += n;
                if (total > 50000) throw new WasmFormatException("too many locals", r.Position);
                for (uint k = 0; k < n; k++) locals.Add(t);
            }
            int codeStart = r.Position;
            bodies.Add(new FunctionBody
            {
                Locals = [.. locals],
                Code = _bytes.Slice(codeStart, end - codeStart),
                CodeOffset = codeStart,
            });
            r.Position = end;
        }
    }

    private void ParseData(ref WasmReader r)
    {
        uint count = r.ReadU32();
        for (uint i = 0; i < count; i++)
        {
            uint flags = r.ReadU32();
            int mem = 0;
            ConstExpr offset = default;
            SegmentMode mode;
            switch (flags)
            {
                case 0: mode = SegmentMode.Active; offset = ReadConstExpr(ref r); break;
                case 1: mode = SegmentMode.Passive; break;
                case 2: mode = SegmentMode.Active; mem = checked((int)r.ReadU32()); offset = ReadConstExpr(ref r); break;
                default: throw new WasmFormatException($"unknown data segment flags {flags}", r.Position);
            }
            int len = checked((int)r.ReadU32());
            int start = r.Position;
            r.Skip(len);
            Data.Add(new DataSegment(mode, mem, offset, _bytes.Slice(start, len)));
        }
    }

    /// <summary>The contents of the target_features custom section (as "+name").</summary>
    public IReadOnlyList<string> GetTargetFeatures()
    {
        var sec = GetCustomSection("target_features");
        if (sec is null) return [];
        var r = new WasmReader(sec.Data.Span);
        var list = new List<string>();
        uint n = r.ReadU32();
        for (uint i = 0; i < n; i++)
        {
            char prefix = (char)r.ReadByte();
            list.Add(prefix + r.ReadName());
        }
        return list;
    }

    public string? GetCustomSectionString(string name)
    {
        var sec = GetCustomSection(name);
        return sec is null ? null : Encoding.UTF8.GetString(sec.Data.Span);
    }
}

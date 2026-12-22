using System.Diagnostics;
using System.Reflection;
using System.Reflection.Emit;
using System.Security.Cryptography;
using System.Text;
using Rulidot.Runtime.Execution;
using Rulidot.Runtime.Wasm;

namespace Rulidot.Runtime.Compilation;

/// <summary>Where generated code keeps its instance's state: the memory, the table, the globals and the imports.</summary>
public enum WasmStateMode
{
    /// <summary>
    /// In static fields, which the code reads at fixed addresses: the fastest code, and one generated assembly
    /// backs one instance at a time.
    /// </summary>
    Static,
    /// <summary>
    /// In an object that every function takes as its last argument and passes on: any number of instances run the
    /// one code, each with a state object of its own, for a register and a load per access (a kernel's system
    /// calls measured 2 to 8% slower). For a module that is instantiated several times on one memory, as an SMP
    /// kernel is once per CPU: its code is then compiled, loaded and optimized once and not once per instance.
    /// </summary>
    Argument,
}

public sealed record WasmCompilerOptions
{
    /// <summary>Where the code keeps its instance's state, and so whether it backs one instance or many.</summary>
    public WasmStateMode StateMode { get; init; }
    /// <summary>The name of the generated assembly.</summary>
    public string AssemblyName { get; init; } = "Rulidot.Generated";
    /// <summary>The number of functions (methods) per generated class.</summary>
    public int FunctionsPerClass { get; init; } = 2048;
    /// <summary>Generates a collectible assembly (it can be unloaded, but static field access gets slower).</summary>
    public bool Collectible { get; init; }
    /// <summary>Progress callback (functions compiled, total).</summary>
    public Action<int, int>? Progress { get; init; }
    /// <summary>Split huge functions into several methods so that the JIT optimizes them (null: never).</summary>
    public FunctionSplitOptions? SplitFunctions { get; init; }
    /// <summary>
    /// Compile for a guarded memory (<see cref="Execution.LinearMemory.TryAllocateGuarded"/>): memory accesses are not
    /// bounds-checked, and one out of bounds stops the process instead of trapping. The module can only be
    /// instantiated on a guarded memory. False (the default): every access is checked and traps out of bounds.
    /// </summary>
    public bool GuardedMemory { get; init; }
    /// <summary>
    /// How much of its memory's start the module never accesses, in bytes (0, the default: nothing is known of it).
    /// A program that keeps the first page free of data, as most do for the sake of null pointers, never has a
    /// valid access there, and the compiler may then take a constant below this that is added to an address
    /// for the offset of the load or store the sum is the address of: <c>(p + 8) &amp; mask</c> of a guarded
    /// memory64 becomes <c>(p &amp; mask) + 8</c>, one mask for every field of what <c>p</c> points to and the 8
    /// a part of the instruction that accesses it. The two differ only where the sum wraps around (the memory's
    /// span, or 2^32 for a 32-bit memory, or 2^64): then the access was one below the constant, in the part that
    /// is not accessed, and now is one past the memory, which a checked memory traps and a guarded one faults for.
    /// </summary>
    public long UnusedLowMemory { get; init; }
    /// <summary>
    /// Import modules that are not bound when the module is instantiated but when it is compiled: by the module's
    /// name, a type whose public static methods are the module's functions, each of the import's name and of its
    /// signature (i32: int, i64: long, f32: float, f64: double). The compiled code calls them with nothing in
    /// between, where an import otherwise is a delegate that the instantiation fills in. With
    /// <see cref="WasmStateMode.Argument"/> or <see cref="OpenImportProviders"/> each instance gets its own imports. The
    /// type then has a public static method <c>Open</c> without parameters whose return type is a class with the
    /// functions as public instance methods; each instance of the module gets an object of it from <c>Open</c>
    /// (<see cref="Execution.WasmInstance.GetStaticImports"/>), and the code calls that object's methods. For a module that is
    /// saved (<see cref="WasmCompiler.Save"/>) the type is meant to be put into the saved assembly afterwards:
    /// <see cref="WasmCompiler.Load"/> takes the assembly only when it holds the type.
    /// </summary>
    public IReadOnlyDictionary<string, Type>? StaticImports { get; init; }
    /// <summary>
    /// Call each bound provider's <c>Open()</c> on instantiation even with <see cref="WasmStateMode.Static"/>.
    /// The single instance holds its import objects in static fields. This keeps the Wasm functions'
    /// signatures unchanged while allowing the providers to be reused with both state modes.
    /// </summary>
    public bool OpenImportProviders { get; init; }
    /// <summary>
    /// <see cref="WasmCompiler.Save"/> keeps the module in the assembly, without its code
    /// (<see cref="Wasm.WasmModule.WithoutCode"/>): the assembly is then all that running the module takes
    /// (<see cref="WasmCompiler.OpenKeptModule"/>), and the module's file need not be read for it.
    /// </summary>
    public bool KeepModule { get; init; }
    /// <summary>With <see cref="KeepModule"/>: which of the module's custom sections are kept, by their names (null: all).</summary>
    public Func<string, bool>? KeepCustomSection { get; init; }
}

/// <summary>
/// Compiles a Wasm module to CIL: a dynamic assembly (<see cref="Compile"/>), or an assembly file
/// (<see cref="Save"/>, loaded back with <see cref="Load"/>) that can be precompiled to native code.
///
/// The generated code:
/// - <c>Wasm.State</c>: static fields for the linear memory, globals, the function table and import delegates,
///   plus wrapper methods that call the imports.
/// - <c>Wasm.F{n}</c>: classes holding the Wasm functions as static methods (FunctionsPerClass each).
///   Each class's <c>__fill(nint[])</c> stores the pointers (ldftn) of its functions that the function table
///   holds at their function indices.
///
/// Because the state is static, one generated assembly backs exactly one instance. With
/// <see cref="WasmStateMode.Argument"/> the fields are instance fields of <c>Wasm.State</c>, of which every instance
/// of the module has an object: every function (the import wrappers too) takes it as its last parameter, after the
/// Wasm parameters, whose indices so stay what they are, and one generated assembly backs any number of instances.
/// </summary>
public static partial class WasmCompiler
{
    public const string StateTypeName = "Wasm.State";
    /// <summary>The literal field of <see cref="StateTypeName"/> in a saved assembly that names the import modules bound when it was compiled, and their types (<see cref="WasmCompilerOptions.StaticImports"/>).</summary>
    public const string StaticImportsFieldName = "StaticImports";
    private static readonly IReadOnlyDictionary<string, Type> EmptyStaticImports = new Dictionary<string, Type>();
    public const string FillMethodName = "__fill";
    /// <summary>The literal field of <see cref="StateTypeName"/> in a saved assembly that holds <see cref="GetCompilationId"/>.</summary>
    public const string CompilationIdFieldName = "__compilation";
    /// <summary>The literal field of <see cref="StateTypeName"/> in a saved assembly that holds <see cref="WasmCompilerOptions.GuardedMemory"/>.</summary>
    public const string GuardedMemoryFieldName = "__guardedMemory";
    /// <summary>The literal field of <see cref="StateTypeName"/> in a saved assembly that tells whether functions of the module are split (<see cref="WasmCompilerOptions.SplitFunctions"/>).</summary>
    public const string SplitFunctionsFieldName = "__splitFunctions";
    /// <summary>The literal field of <see cref="StateTypeName"/> in a saved assembly that holds <see cref="WasmCompilerOptions.FunctionsPerClass"/>: which class a function's method is in.</summary>
    public const string FunctionsPerClassFieldName = "__functionsPerClass";
    /// <summary>The manifest resource of a saved assembly that is the module without its code (<see cref="WasmCompilerOptions.KeepModule"/>).</summary>
    public const string KeptModuleResourceName = "Wasm.Module";
    /// <summary>The literal fields of <see cref="StateTypeName"/> in a saved assembly that keeps its module: the length of the module it was saved from, and the SHA-256 of each mebibyte of it (<see cref="ModuleIdentity.PieceDigests"/>).</summary>
    public const string KeptModuleLengthFieldName = "__moduleLength", KeptModuleDigestsFieldName = "__moduleDigests";
    /// <summary>The literal field of <see cref="StateTypeName"/> in a saved assembly that keeps its module: the <see cref="CompilerSourceHash"/> of the compiler that saved it, whose <see cref="CompilationIdFieldName"/> is.</summary>
    public const string KeptModuleCompilerFieldName = "__moduleCompiler";
    /// <summary>The state class's field with the address of the function table's first entry.</summary>
    public const string TableFieldName = "Table";
    /// <summary>The state class's field with the <see cref="FunctionTable"/> itself.</summary>
    public const string TableOwnerFieldName = "Functions";
    /// <summary>With <see cref="WasmStateMode.Argument"/>: before an export's name, the state class's instance method that calls the export with the instance's state.</summary>
    public const string ExportMethodPrefix = "export:";
    /// <summary>With <see cref="WasmStateMode.Argument"/>: the state class's instance method that calls the module's start function.</summary>
    public const string StartMethodName = "start:";
    /// <summary>Prefix of the state field holding a bound provider's instance (<see cref="WasmCompilerOptions.StaticImports"/>).</summary>
    public const string StaticImportsFieldPrefix = "imports:";
    /// <summary>The method of a type of <see cref="WasmCompilerOptions.StaticImports"/> that gives an instance's object of the functions (<see cref="WasmStateMode.Argument"/>).</summary>
    public const string StaticImportsOpenMethodName = "Open";

    public static CompiledModule Compile(WasmModule module, WasmCompilerOptions? options = null)
    {
        options ??= new WasmCompilerOptions();
        var sw = Stopwatch.StartNew();
        var ab = AssemblyBuilder.DefineDynamicAssembly(new AssemblyName(options.AssemblyName),
            options.Collectible ? AssemblyBuilderAccess.RunAndCollect : AssemblyBuilderAccess.Run);
        var emitted = Emit(module, ab, options);

        var emitTime = sw.Elapsed;
        var stateType = emitted.State.CreateType();
        var classTypes = emitted.Classes.Select(c => c.CreateType()).ToArray();
        emitted.Stubs?.CreateType();
        var binding = (WasmBinding)Activator.CreateInstance(emitted.Binding.CreateType())!;

        return new CompiledModule(module, stateType, binding, emitted.TypeIds, emitted.Names, emitted.Registry, options.FunctionsPerClass,
            classTypes, emitted.ImportDelegateTypes)
        {
            StaticImports = options.StaticImports ?? EmptyStaticImports,
            EmitTime = emitTime,
            CreateTypeTime = sw.Elapsed - emitTime,
            SplitRegions = emitted.SplitRegions,
            GuardedMemory = options.GuardedMemory,
        };
    }

    /// <summary>
    /// Compiles a module to an assembly file instead of a dynamic assembly (<see cref="PersistedAssemblyBuilder"/>).
    /// Load the file with <see cref="Load"/>. Unlike a dynamic assembly, the file can be precompiled to native code
    /// ahead of time (ReadyToRun, by crossgen2): the runtime then neither JIT-compiles the functions nor falls back to
    /// unoptimized code for the huge ones. Those are best saved whole for that, and split
    /// (<see cref="WasmCompilerOptions.SplitFunctions"/>) in an assembly that the JIT is to compile; the assembly
    /// records which it is (<see cref="SavedAssemblyInfo.SplitFunctions"/>).
    /// </summary>
    /// <remarks>The assembly references this assembly (<c>Rulidot.Runtime</c>) and the running runtime's System.Private.CoreLib.</remarks>
    public static void Save(WasmModule module, Stream output, WasmCompilerOptions? options = null)
    {
        options ??= new WasmCompilerOptions();
        var ab = new PersistedAssemblyBuilder(new AssemblyName(options.AssemblyName), typeof(object).Assembly);
        var emitted = Emit(module, ab, options);
        var id = emitted.State.DefineField(CompilationIdFieldName, typeof(string),
            FieldAttributes.Public | FieldAttributes.Static | FieldAttributes.Literal | FieldAttributes.HasDefault);
        id.SetConstant(GetCompilationId(module));
        var guarded = emitted.State.DefineField(GuardedMemoryFieldName, typeof(bool),
            FieldAttributes.Public | FieldAttributes.Static | FieldAttributes.Literal | FieldAttributes.HasDefault);
        guarded.SetConstant(options.GuardedMemory);
        var split = emitted.State.DefineField(SplitFunctionsFieldName, typeof(bool),
            FieldAttributes.Public | FieldAttributes.Static | FieldAttributes.Literal | FieldAttributes.HasDefault);
        split.SetConstant(emitted.SplitRegions > 0);
        var perClass = emitted.State.DefineField(FunctionsPerClassFieldName, typeof(int),
            FieldAttributes.Public | FieldAttributes.Static | FieldAttributes.Literal | FieldAttributes.HasDefault);
        perClass.SetConstant(Math.Max(1, options.FunctionsPerClass));
        if (options.StaticImports is { Count: > 0 } bound)
        {
            // (which modules, and by which types: "module=Namespace.Type;...")
            var statics = emitted.State.DefineField(StaticImportsFieldName, typeof(string),
                FieldAttributes.Public | FieldAttributes.Static | FieldAttributes.Literal | FieldAttributes.HasDefault);
            statics.SetConstant(string.Join(';', bound.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => $"{p.Key}={p.Value.FullName}")));
        }
        byte[]? kept = null;
        if (options.KeepModule)
        {
            kept = module.WithoutCode(options.KeepCustomSection);
            emitted.State.DefineField(KeptModuleLengthFieldName, typeof(int),
                FieldAttributes.Public | FieldAttributes.Static | FieldAttributes.Literal | FieldAttributes.HasDefault).SetConstant(module.Length);
            emitted.State.DefineField(KeptModuleDigestsFieldName, typeof(string),
                FieldAttributes.Public | FieldAttributes.Static | FieldAttributes.Literal | FieldAttributes.HasDefault).SetConstant(GetIdentity(module).PieceDigests);
            emitted.State.DefineField(KeptModuleCompilerFieldName, typeof(string),
                FieldAttributes.Public | FieldAttributes.Static | FieldAttributes.Literal | FieldAttributes.HasDefault).SetConstant(CompilerSourceHash);
        }
        emitted.State.CreateType();
        foreach (var c in emitted.Classes) c.CreateType();
        emitted.Stubs?.CreateType();
        emitted.Binding.CreateType();
        if (kept is null)
        {
            ab.Save(output);
            return;
        }
        // The module is a resource of the assembly: what the assembly's file is mapped from, or the application
        // that the assembly is linked into, holds its bytes, and nothing reads or copies them at a start
        var metadata = ab.GenerateMetadata(out var ilStream, out var fieldData);
        var resources = new System.Reflection.Metadata.BlobBuilder(kept.Length + 8);
        metadata.AddManifestResource(ManifestResourceAttributes.Public, metadata.GetOrAddString(KeptModuleResourceName), default, 0);
        resources.WriteInt32(kept.Length);
        resources.WriteBytes(kept);
        var pe = new System.Reflection.PortableExecutable.ManagedPEBuilder(
            new System.Reflection.PortableExecutable.PEHeaderBuilder(imageCharacteristics: System.Reflection.PortableExecutable.Characteristics.ExecutableImage | System.Reflection.PortableExecutable.Characteristics.Dll),
            new System.Reflection.Metadata.Ecma335.MetadataRootBuilder(metadata), ilStream, mappedFieldData: fieldData, managedResources: resources);
        var image = new System.Reflection.Metadata.BlobBuilder();
        pe.Serialize(image);
        image.WriteContentTo(output);
    }

    /// <summary>
    /// The module that a saved assembly keeps (<see cref="WasmCompilerOptions.KeepModule"/>), opened without its
    /// code and known for the module it was saved from: <see cref="Load"/> takes it as that module, and nothing
    /// of the module's file is read. Its bytes are the assembly's own, where the assembly is: they are neither
    /// read nor copied. Null for an assembly that keeps none.
    /// </summary>
    public static unsafe WasmModule? OpenKeptModule(Assembly assembly) => OpenKeptModule(assembly, out _);

    /// <summary><see cref="OpenKeptModule(Assembly)"/>, with the length of the module that the assembly was saved from.</summary>
    public static unsafe WasmModule? OpenKeptModule(Assembly assembly, out int savedFromLength)
    {
        savedFromLength = 0;
        var stateType = assembly.GetType(StateTypeName);
        if (stateType?.GetField(KeptModuleLengthFieldName)?.GetRawConstantValue() is not int length
            || stateType.GetField(KeptModuleDigestsFieldName)?.GetRawConstantValue() is not string hex
            || assembly.GetManifestResourceStream(KeptModuleResourceName) is not { } stream) return null;
        ReadOnlyMemory<byte> bytes;
        if (stream is UnmanagedMemoryStream mapped)
            bytes = new MappedBytes(assembly, mapped).Memory;
        else
        {
            using (stream)
            {
                byte[] copy = new byte[stream.Length];
                stream.ReadExactly(copy);
                bytes = copy;
            }
        }
        var module = WasmModule.OpenWithoutCode(bytes);
        savedFromLength = length;
        // The ID is the assembly's own where this build of the compiler saved it (nothing is hashed for it then).
        // Of another build's it is made anew of what the assembly says its module was, and is then not the
        // assembly's: such an assembly is not this module's, as Load finds
        string? id = stateType.GetField(KeptModuleCompilerFieldName)?.GetRawConstantValue() as string == CompilerSourceHash
            ? stateType.GetField(CompilationIdFieldName)?.GetRawConstantValue() as string : null;
        if (id is null)
        {
            byte[] digests;
            try { digests = Convert.FromHexString(hex); }
            catch (FormatException) { return null; }
            id = IdOf(length, digests);
        }
        s_identities.TryAdd(module, new ModuleIdentity(hex, CompilerSourceHash, id));
        return module;
    }

    // The bytes of a resource where the assembly has them, for as long as the assembly is there (which this keeps)
    private sealed unsafe class MappedBytes(Assembly assembly, UnmanagedMemoryStream stream) : System.Buffers.MemoryManager<byte>
    {
        private readonly Assembly _assembly = assembly;
        private readonly byte* _start = stream.PositionPointer;
        private readonly int _length = checked((int)(stream.Length - stream.Position));

        public override Span<byte> GetSpan() => new(_start, _length);
        public override System.Buffers.MemoryHandle Pin(int elementIndex = 0) => new(_start + elementIndex);
        public override void Unpin() { }
        protected override void Dispose(bool disposing) { }
    }

    /// <summary>Binds an assembly written by <see cref="Save"/> (and loaded by the caller) to the module it was compiled from.</summary>
    /// <exception cref="InvalidDataException">The assembly was not compiled from this module by this build of the compiler.</exception>
    public static CompiledModule Load(WasmModule module, Assembly assembly)
    {
        string name = assembly.GetName().Name ?? "the assembly";
        var stateType = assembly.GetType(StateTypeName) ?? throw new InvalidDataException($"{name} has no {StateTypeName}");
        if (stateType.GetField(CompilationIdFieldName)?.GetRawConstantValue() as string != GetCompilationId(module))
            throw new InvalidDataException($"{name} was not compiled from this module by this build of the compiler");

        // Imports bound when the module was compiled (WasmCompilerOptions.StaticImports): the types are to be in
        // this very assembly, where the code calls them
        var staticImports = new Dictionary<string, Type>(StringComparer.Ordinal);
        if (stateType.GetField(StaticImportsFieldName)?.GetRawConstantValue() is string { Length: > 0 } bound)
        {
            foreach (string pair in bound.Split(';'))
            {
                int eq = pair.IndexOf('=');
                staticImports[pair[..eq]] = assembly.GetType(pair[(eq + 1)..])
                    ?? throw new InvalidDataException($"{name} calls the imports of \"{pair[..eq]}\" as methods of {pair[(eq + 1)..]}, which is not in it");
            }
        }

        // The binding, which does what instantiation and the host ask of the code (the ID says it is this compiler's)
        var binding = (WasmBinding)Activator.CreateInstance(assembly.GetType(BindingTypeName)
            ?? throw new InvalidDataException($"{name} has no {BindingTypeName}"))!;

        var registry = new WasmTypeRegistry();
        var typeIds = module.Types.Select(registry.GetId).ToArray();
        // (neither the functions' methods nor their classes are looked up here: the ID says the assembly is this
        // module's, the binding does what an instance needs, and CompiledModule.GetFunctionMethod finds the few that
        // are asked for)
        int perClass = stateType.GetField(FunctionsPerClassFieldName)?.GetRawConstantValue() is int recorded ? recorded : new WasmCompilerOptions().FunctionsPerClass;
        return new CompiledModule(module, stateType, binding, typeIds, FunctionNames.Of(module), registry, perClass)
        {
            StaticImports = staticImports,
            GuardedMemory = stateType.GetField(GuardedMemoryFieldName)?.GetRawConstantValue() is true,
        };
    }

    /// <summary>
    /// Identifies what this compiler makes of a module: a SHA-256 of the compiler's source
    /// (<see cref="CompilerSourceHash"/>), the module's length and the SHA-256 of each mebibyte of the module. <see cref="Save"/> stores it in the assembly and <see cref="Load"/> checks
    /// it; it also names caches of saved assemblies. It does not depend on the machine or the build, so an assembly
    /// saved by one build of the compiler loads in any other build of the same source.
    /// </summary>
    public static string GetCompilationId(WasmModule module) => GetIdentity(module).CompilationId;

    /// <summary>
    /// What identifies a module's bytes and what this compiler makes of them (<see cref="GetCompilationId"/>), for
    /// somebody to keep and to give back (<see cref="Recall"/>) for the same bytes another time: the module's bytes
    /// are hashed here once, unless somebody has given this back for it already.
    /// </summary>
    public static ModuleIdentity GetIdentity(WasmModule module) => s_identities.GetValue(module, static module =>
    {
        // The module's bytes are hashed a piece at a time, the pieces side by side, and the pieces' hashes are
        // hashed: a kernel is 12 MB, which one thread takes 10 ms over and every process's first machine waits for
        var bytes = module.Bytes;
        int pieces = Pieces(bytes.Length);
        byte[] digests = new byte[pieces * SHA256.HashSizeInBytes];
        int next = -1;
        void Work()
        {
            for (int i; (i = Interlocked.Increment(ref next)) < pieces;)
                SHA256.HashData(bytes.Span.Slice(i * IdPiece, Math.Min(IdPiece, bytes.Length - i * IdPiece)), digests.AsSpan(i * SHA256.HashSizeInBytes));
        }
        // Threads of its own, for as long as the hashing takes: a process asks before it has done anything else,
        // and its first use of the thread pool or of Parallel takes longer than hashing the kernel on one thread
        var others = new Thread[Math.Max(0, Math.Min(Math.Min(Environment.ProcessorCount, 4), pieces) - 1)];
        for (int t = 0; t < others.Length; t++) (others[t] = new Thread(Work) { IsBackground = true, Name = "compilation id" }).Start();
        Work();
        foreach (var other in others) other.Join();
        return new ModuleIdentity(Convert.ToHexStringLower(digests), CompilerSourceHash, IdOf(bytes.Length, digests));
    });

    /// <summary>
    /// Takes what <see cref="GetIdentity"/> said of a module's bytes another time (in another process, by a note
    /// of the file they are of) as the identity of <paramref name="module"/>, whose bytes are then not hashed, and
    /// of a module that reads its bytes as they are asked for (<see cref="WasmModule.Open(int, WasmPartReader)"/>)
    /// not read for it. The caller answers for the bytes being the same: nothing here can tell. An identity that
    /// another build of the compiler made holds for the bytes, and the ID is made anew of it.
    /// </summary>
    /// <returns>False: the identity is not one of a module of this length, or the module has its identity already; nothing is taken.</returns>
    public static bool Recall(WasmModule module, ModuleIdentity identity)
    {
        ArgumentNullException.ThrowIfNull(module);
        ArgumentNullException.ThrowIfNull(identity);
        if (identity.PieceDigests is not { } hex || hex.Length != Pieces(module.Length) * SHA256.HashSizeInBytes * 2) return false;
        if (identity.CompilerSourceHash != CompilerSourceHash || string.IsNullOrEmpty(identity.CompilationId))
        {
            byte[] digests;
            try { digests = Convert.FromHexString(hex); }
            catch (FormatException) { return false; }
            identity = new ModuleIdentity(Convert.ToHexStringLower(digests), CompilerSourceHash, IdOf(module.Length, digests));
        }
        return s_identities.TryAdd(module, identity);
    }

    private static int Pieces(int length) => (int)(((long)length + IdPiece - 1) / IdPiece);

    private static string IdOf(int length, ReadOnlySpan<byte> digests)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        sha.AppendData(Encoding.UTF8.GetBytes(CompilerSourceHash));
        Span<byte> bytes = stackalloc byte[sizeof(long)];
        System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(bytes, length);
        sha.AppendData(bytes);
        sha.AppendData(digests);
        return Convert.ToHexStringLower(sha.GetHashAndReset());
    }

    private const int IdPiece = 1 << 20;

    // A module's bytes do not change, and hashing a kernel's takes as long as instantiating it: once per module,
    // not once per question (a machine's start asks several times: is the saved assembly current, which image is
    // the precompiled one, is the loaded assembly of this module)
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<WasmModule, ModuleIdentity> s_identities = [];

    /// <summary>
    /// A SHA-256 of the source of this assembly (Rulidot.Runtime: the compiler and the helpers the generated code
    /// calls), with line endings normalized, computed by the build. Without it (a build outside the project), the
    /// assembly's MVID, which identifies this very build.
    /// </summary>
    public static string CompilerSourceHash { get; } =
        typeof(WasmCompiler).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(a => a.Key == "Rulidot.CompilerSourceHash" && !string.IsNullOrEmpty(a.Value))?.Value
        ?? $"mvid:{typeof(WasmCompiler).Module.ModuleVersionId:N}";

    private sealed record Emitted(TypeBuilder State, TypeBuilder[] Classes, TypeBuilder Binding, TypeBuilder? Stubs, int[] TypeIds, Type[] ImportDelegateTypes, FunctionNames Names, WasmTypeRegistry Registry, int SplitRegions);

    private static Emitted Emit(WasmModule module, AssemblyBuilder ab, WasmCompilerOptions options)
    {
        var mb = ab.DefineDynamicModule(options.AssemblyName);

        // Canonical type IDs (structurally equal function types share an ID)
        var registry = new WasmTypeRegistry();
        var typeIds = module.Types.Select(registry.GetId).ToArray();

        const TypeAttributes classAttrs = TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed
            | TypeAttributes.Class | TypeAttributes.BeforeFieldInit;
        var mode = options.StateMode;
        // (with a state object, the state's fields are instance fields)
        FieldAttributes staticField = mode == WasmStateMode.Static ? FieldAttributes.Public | FieldAttributes.Static : FieldAttributes.Public;
        const MethodAttributes staticMethod = MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig;

        var state = mb.DefineType(StateTypeName, mode == WasmStateMode.Static ? classAttrs
            : TypeAttributes.Public | TypeAttributes.Sealed | TypeAttributes.Class | TypeAttributes.BeforeFieldInit);
        var stateConstructor = mode != WasmStateMode.Static ? state.DefineDefaultConstructor(MethodAttributes.Public) : null;
        var importObjects = new Dictionary<string, FieldBuilder>(StringComparer.Ordinal);
        Type[] Signature(FuncType ft) => mode == WasmStateMode.Argument ? [.. CompilationContext.ParamTypes(ft), state] : CompilationContext.ParamTypes(ft);
        var memField = state.DefineField("Mem", typeof(byte*), staticField);
        var memSizeField = state.DefineField("MemSize", typeof(ulong), staticField);
        FieldBuilder[] limits =
        [
            state.DefineField("MemLimit1", typeof(ulong), staticField),
            state.DefineField("MemLimit2", typeof(ulong), staticField),
            state.DefineField("MemLimit4", typeof(ulong), staticField),
            state.DefineField("MemLimit8", typeof(ulong), staticField),
        ];
        // (a guarded memory64's index mask: LinearMemory.AddressMask)
        var memMaskField = state.DefineField("MemMask", typeof(ulong), staticField);
        // The function table: its first entry's address for the code, and the table itself, which the field keeps
        // from being collected while the code can run
        var table = state.DefineField(TableFieldName, typeof(nint), staticField);
        var tableOwner = state.DefineField(TableOwnerFieldName, typeof(FunctionTable), staticField);
        var passiveData = state.DefineField("PassiveData", typeof(byte[][]), staticField);

        var globals = new FieldBuilder[module.TotalGlobalCount];
        for (int g = 0; g < globals.Length; g++)
            globals[g] = state.DefineField($"G{g}", CompilationContext.ClrType(module.GetGlobalType(g).Type), staticField);

        // Imports: a field holding the delegate and a wrapper method that invokes it
        var functions = new MethodBuilder[module.TotalFunctionCount];
        var names = FunctionNames.Of(module);
        var importDelegateTypes = new Type[module.ImportedFunctionCount];
        var importFields = new FieldBuilder[module.ImportedFunctionCount];
        int fi = 0;
        foreach (var imp in module.FunctionImports)
        {
            var ft = module.Types[imp.TypeIndex];
            var delType = CompilationContext.DelegateType(ft);
            importDelegateTypes[fi] = delType;
            var field = importFields[fi] = state.DefineField($"I{fi}", delType, staticField);
            var wrapper = state.DefineMethod(names[fi], staticMethod, CompilationContext.ReturnType(ft), Signature(ft));
            var il = wrapper.GetILGenerator();
            if (options.StaticImports is { } statics && statics.TryGetValue(imp.Module, out Type? provider))
            {
                // Bound now: a call of the type's method of that name (the field stays, and stays empty)
                if (mode == WasmStateMode.Argument || options.OpenImportProviders)
                {
                    // Of the instance's object of the module's functions (the state's field, which instantiation fills in)
                    if (!importObjects.TryGetValue(imp.Module, out var held))
                    {
                        var opened = provider.GetMethod(StaticImportsOpenMethodName, BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly, Type.EmptyTypes)?.ReturnType;
                        if (opened is null || !opened.IsClass || opened == typeof(object))
                            throw new InvalidOperationException($"{provider.FullName} has no public static method {StaticImportsOpenMethodName}() that gives a class with the functions of \"{imp.Module}\"");
                        importObjects[imp.Module] = held = state.DefineField(StaticImportsFieldPrefix + imp.Module, opened, staticField);
                    }
                    var method = held.FieldType.GetMethod(imp.Name, BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly, CompilationContext.ParamTypes(ft));
                    if (method is null || method.ReturnType != CompilationContext.ReturnType(ft))
                        throw new InvalidOperationException($"{held.FieldType.FullName} has no public instance method {imp.Name} of the import {imp.Module}.{imp.Name}'s signature {ft}");
                    if (mode == WasmStateMode.Static)
                        il.Emit(OpCodes.Ldsfld, held);
                    else
                    {
                        il.Emit(OpCodes.Ldarg, (short)ft.Params.Length);
                        il.Emit(OpCodes.Ldfld, held);
                    }
                    for (int p = 0; p < ft.Params.Length; p++) il.Emit(OpCodes.Ldarg, (short)p);
                    il.Emit(method.IsVirtual && !held.FieldType.IsSealed ? OpCodes.Callvirt : OpCodes.Call, method);
                    il.Emit(OpCodes.Ret);
                    functions[fi] = wrapper;
                    fi++;
                    continue;
                }
                var target = provider.GetMethod(imp.Name, BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly, CompilationContext.ParamTypes(ft));
                if (target is null || target.ReturnType != CompilationContext.ReturnType(ft))
                    throw new InvalidOperationException($"{provider.FullName} has no public static method {imp.Name} of the import {imp.Module}.{imp.Name}'s signature {ft}");
                for (int p = 0; p < ft.Params.Length; p++) il.Emit(OpCodes.Ldarg, (short)p);
                il.Emit(OpCodes.Call, target);
                il.Emit(OpCodes.Ret);
                functions[fi] = wrapper;
                fi++;
                continue;
            }
            if (mode == WasmStateMode.Static)
            {
                il.Emit(OpCodes.Ldsfld, field);
            }
            else
            {
                il.Emit(OpCodes.Ldarg, (short)ft.Params.Length);
                il.Emit(OpCodes.Ldfld, field);
            }
            for (int p = 0; p < ft.Params.Length; p++) il.Emit(OpCodes.Ldarg, (short)p);
            il.Emit(OpCodes.Callvirt, delType.GetMethod("Invoke")!);
            il.Emit(OpCodes.Ret);
            functions[fi] = wrapper;
            fi++;
        }
        // The functions whose addresses the instance needs: those of the element segments, which go into the
        // function table. (Half of a kernel's. An address taken is a method the runtime has to prepare, and in
        // precompiled code a fixup to resolve before the fill runs: of all 14,000 it was most of an instantiation.)
        var inTable = new HashSet<int>();
        foreach (var segment in module.Elements)
            foreach (var item in segment.Items)
                if (item.Kind == ConstExprKind.RefFunc) inTable.Add(item.Index);
        var fills = new List<MethodBuilder> { EmitFill(state, functions, 0, module.ImportedFunctionCount, inTable) };

        // Function classes
        int defined = module.FunctionTypeIndices.Count;
        int perClass = Math.Max(1, options.FunctionsPerClass);
        var classes = new List<(TypeBuilder Type, int Start, int End)>();
        for (int start = 0; start < defined; start += perClass)
        {
            int end = Math.Min(defined, start + perClass);
            var tb = mb.DefineType($"Wasm.F{classes.Count}", classAttrs);
            for (int i = start; i < end; i++)
            {
                int index = module.ImportedFunctionCount + i;
                var ft = module.Types[module.FunctionTypeIndices[i]];
                functions[index] = tb.DefineMethod(names[index], staticMethod,
                    CompilationContext.ReturnType(ft), Signature(ft));
            }
            classes.Add((tb, module.ImportedFunctionCount + start, module.ImportedFunctionCount + end));
        }

        var ctx = new CompilationContext
        {
            Module = module,
            StateMode = mode,
            StateType = state,
            MemField = memField,
            MemSizeField = memSizeField,
            MemLimitFields = limits,
            MemMaskField = memMaskField,
            UnusedLowMemory = Math.Max(0, options.UnusedLowMemory),
            TableField = table,
            TableSize = module.Tables.Count > 0 ? checked((int)module.Tables[0].Limits.Min) : 0,
            PassiveDataField = passiveData,
            GlobalFields = globals,
            Functions = functions,
            CanonicalTypeIds = typeIds,
            Split = options.SplitFunctions,
            GuardedMemory = options.GuardedMemory,
        };

        int regions = 0;
        for (int i = 0; i < defined; i++)
        {
            int index = module.ImportedFunctionCount + i;
            var ft = module.Types[module.FunctionTypeIndices[i]];
            var fc = new FunctionCompiler(ctx, functions[index], ft, module.Bodies[i], module.GetFunctionName(index));
            fc.Compile();
            regions += fc.SplitRegions;
            if ((i & 1023) == 0) options.Progress?.Invoke(i, defined);
        }
        options.Progress?.Invoke(defined, defined);

        foreach (var (tb, start, end) in classes) fills.Add(EmitFill(tb, functions, start, end, inTable));

        // For a host, which has the state object and not the functions' signatures with it: instance methods of
        // the state class that call the exports, and the start function, with the object they are called on
        var entries = new Dictionary<string, MethodBuilder>(StringComparer.Ordinal);
        if (mode == WasmStateMode.Argument)
        {
            void Entry(string name, int funcIndex)
            {
                var ft = module.GetFunctionType(funcIndex);
                var entry = state.DefineMethod(name, MethodAttributes.Public | MethodAttributes.HideBySig, CompilationContext.ReturnType(ft), CompilationContext.ParamTypes(ft));
                var il = entry.GetILGenerator();
                for (int p = 1; p <= ft.Params.Length; p++) il.Emit(OpCodes.Ldarg, (short)p);
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Call, functions[funcIndex]);
                il.Emit(OpCodes.Ret);
                entries[name] = entry;
            }
            var exported = new HashSet<string>(StringComparer.Ordinal);
            foreach (var export in module.Exports)
                if (export.Kind == ExternalKind.Function && exported.Add(export.Name)) Entry(ExportMethodPrefix + export.Name, export.Index);
            if (module.StartFunction is { } start) Entry(StartMethodName, start);
        }
        var (binding, stubs) = EmitBinding(mb, module, options, new BindingParts(state, stateConstructor, memField, memSizeField, limits, memMaskField, table, tableOwner,
            passiveData, globals, importFields, importDelegateTypes, importObjects, functions, fills, entries));
        return new Emitted(state, [.. classes.Select(c => c.Type)], binding, stubs, typeIds, importDelegateTypes, names, registry, regions);
    }

    private static MethodBuilder EmitFill(TypeBuilder type, MethodBuilder[] functions, int start, int end, HashSet<int> inTable)
    {
        var fill = type.DefineMethod(FillMethodName, MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig,
            typeof(void), [typeof(nint[])]);
        var il = fill.GetILGenerator();
        for (int i = start; i < end; i++)
        {
            if (!inTable.Contains(i)) continue;
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldc_I4, i);
            il.Emit(OpCodes.Ldftn, functions[i]);
            il.Emit(OpCodes.Stelem_I);
        }
        il.Emit(OpCodes.Ret);
        return fill;
    }
}

/// <summary>Assigns unique method names to function indices (based on the name section, avoiding duplicates).</summary>
public sealed class FunctionNames
{
    private readonly WasmModule _module;
    private string[]? _names;

    // The table is made when it is needed. An assembly that is bound to its module asks for a dozen names (the
    // functions a host calls), and the table is 14,000 strings of a kernel's name section, with a set of them to
    // tell the names that come twice: 2 to 3 ms of every start. The first few names that are asked for are found
    // in the section's bytes instead (Few; a compiler, which asks for every name, has the table after those).
    public FunctionNames(WasmModule module) => _module = module;

    private string[] Make()
    {
        var module = _module;
        string[] names = new string[module.TotalFunctionCount];
        var used = new HashSet<string>(StringComparer.Ordinal) { WasmCompiler.FillMethodName };
        for (int i = 0; i < names.Length; i++)
        {
            string baseName = module.FunctionNames.TryGetValue(i, out var n) && n.Length > 0 && !n.Contains('\0') ? n : $"func{i}";
            string name = baseName;
            if (!used.Add(name))
            {
                name = $"{baseName}#{i}";
                used.Add(name);
            }
            names[i] = name;
        }
        return names;
    }

    public string this[int index]
    {
        get
        {
            if (_names is { } names) return names[index];
            if (Volatile.Read(ref _asked) < Few && Interlocked.Increment(ref _asked) <= Few && One(index) is { } name) return name;
            return LazyInitializer.EnsureInitialized(ref _names, Make)[index];
        }
    }

    private const int Few = 32;
    private int _asked;
    // Where each function's name is in the name section's list of them (the name's bytes, and how many), -1 for
    // a function that the list does not name
    private ReadOnlyMemory<byte> _list;
    private int[]? _length;
    private volatile int[]? _at;
    private volatile bool _noList;
    private static readonly byte[] s_fill = Encoding.ASCII.GetBytes(WasmCompiler.FillMethodName);

    /// <summary>
    /// One function's name as <see cref="Make"/> gives it, found in the name section's bytes; null where only the
    /// table can say (the function has no name, or one with something in it that the table's rules turn on).
    /// </summary>
    /// <remarks>
    /// The table gives a function the name of the name section, or "func" and its index where it has none (or an
    /// empty one, or one with a NUL), and puts "#" and the index after a name that a function before it has
    /// got. A name here is of plain printable characters, with no "#", not starting with "func" and not the
    /// fill method's: such a name is taken by a function before this one only as that function's own name in the
    /// section, so looking for the same bytes among the names before it says all. The list is to be in the order
    /// of the indices with each once, as a well-formed one is; any other is left to the table, which says which
    /// of two names holds.
    /// </remarks>
    private string? One(int index)
    {
        if (_noList) return null;
        int[]? at = _at;
        if (at is null)
        {
            if (!Find())
            {
                _noList = true;
                return null;
            }
            at = _at!;
        }
        if ((uint)index >= (uint)at.Length || at[index] < 0) return null;
        int[] lengths = _length!;
        int length = lengths[index];
        var list = _list.Span;
        var name = list.Slice(at[index], length);
        if (length == 0 || name.ContainsAnyExceptInRange((byte)0x20, (byte)0x7E) || name.Contains((byte)'#') || name.StartsWith("func"u8) || name.SequenceEqual(s_fill))
            return null;
        bool taken = false;
        for (int j = 0; j < index && !taken; j++)
            taken = lengths[j] == length && at[j] >= 0 && list.Slice(at[j], length).SequenceEqual(name);
        string text = Encoding.ASCII.GetString(name);
        return taken ? $"{text}#{index}" : text;
    }

    private bool Find()
    {
        if (_module.FunctionNameList() is not { } list) return false;
        int count = _module.TotalFunctionCount;
        int[] at = new int[count], length = new int[count];
        Array.Fill(at, -1);
        try
        {
            var r = new WasmReader(list.Span);
            uint names = r.ReadU32();
            long last = -1;
            for (uint n = 0; n < names; n++)
            {
                uint function = r.ReadU32();
                int size = checked((int)r.ReadU32());
                if (function <= last) return false;
                last = function;
                if (function < count)
                {
                    at[function] = r.Position;
                    length[function] = size;
                }
                r.Skip(size);
            }
        }
        catch (Exception e) when (e is WasmFormatException or OverflowException)
        {
            return false;
        }
        _list = list;
        _length = length;
        _at = at;
        return true;
    }

    // The names are the module's alone: one table for all that is compiled or loaded of it (every CPU of an SMP
    // kernel loads the assembly again)
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<WasmModule, FunctionNames> s_of = [];

    /// <summary>The names of a module's functions, made once for the module.</summary>
    public static FunctionNames Of(WasmModule module) => s_of.GetValue(module, static m => new FunctionNames(m));
}

namespace Rulidot.Runtime.Execution;

/// <summary>
/// What instantiating a compiled module, and a host's calls of the instance, ask of the generated code, done by code
/// that the compiler generates with it (<c>Wasm.Binding</c> of the generated assembly): the state's fields set and
/// read, the imports bound, the function table filled, the exports made delegates. Nothing of the generated types is
/// looked up by name for it. Done by reflection it was most of a kernel's instantiation, compiled ahead of time above
/// all: a field found among a hundred by its name, a value set through it, a method invoked, each tens of
/// microseconds.
/// </summary>
/// <remarks>
/// The <c>state</c> of each method is the instance's state object (<see cref="NewState"/>), which the code takes as
/// its last argument (<see cref="Compilation.WasmStateMode.Argument"/>); where the state is static fields
/// (<see cref="Compilation.WasmStateMode.Static"/>) it is null and the fields are the type's.
/// </remarks>
public abstract unsafe class WasmBinding
{
    /// <summary>A new instance's state object; null where the state is static fields.</summary>
    public abstract object? NewState();

    /// <summary>
    /// The memory: its first byte, its size, the highest addresses that accesses of 1, 2, 4 and 8 bytes may start at,
    /// and the mask of a memory64 index on a guarded memory (<see cref="LinearMemory.AddressMask"/>).
    /// </summary>
    public abstract void SetMemory(object? state, byte* memory, ulong size, ulong limit1, ulong limit2, ulong limit4, ulong limit8, ulong addressMask);

    /// <summary>A function import, by its index among the module's function imports; false where the delegate is not of the type the code calls it as (<see cref="ImportType"/>).</summary>
    public abstract bool SetImport(object? state, int import, Delegate function);

    /// <summary>The type of delegate the code calls a function import as.</summary>
    public abstract Type? ImportType(int import);

    /// <summary>
    /// A function import that the host does not serve: a call traps (a <see cref="WasmTrapException"/> of
    /// <paramref name="message"/>), or, with <paramref name="returns"/>, returns <paramref name="value"/> (converted
    /// to the function's result type). False for a function of more than one result, which has no such stub.
    /// </summary>
    public abstract bool SetImportStub(object? state, int import, string message, long value, bool returns);

    /// <summary>
    /// Opens each instance provider, stores it in the generated state (including static fields)
    /// and records it by module name in <paramref name="opened"/>. Static methods require no object.
    /// </summary>
    public abstract void OpenStaticImports(object? state, Dictionary<string, object> opened);

    /// <summary>A global's value, boxed, by its index (imported globals first).</summary>
    public abstract object GetGlobal(object? state, int global);

    /// <summary>Sets a global, by its index, to a value of its type (boxed).</summary>
    public abstract void SetGlobal(object? state, int global, object value);

    /// <summary>The entry points of the functions that the element segments put into the function table, at their function indices.</summary>
    public abstract void Fill(nint[] functions);

    /// <summary>The function table, and the address of its first entry, which the code calls through.</summary>
    public abstract void SetTable(object? state, FunctionTable table, nint address);

    /// <summary>The passive data segments, by their indices (null for an active one).</summary>
    public abstract void SetPassiveData(object? state, byte[]?[] data);

    /// <summary>Calls the module's start function, if it has one.</summary>
    public abstract void Start(object? state);

    /// <summary>An exported function, by the export's position among the module's exports, as a delegate of its type; null for an export that is not a function.</summary>
    public abstract Delegate? Export(object? state, int export);

    /// <summary>Clears the state's fields (memory, imports, table, globals): what they reach can be collected, and static fields can be set for another instance.</summary>
    public abstract void Clear(object? state);
}

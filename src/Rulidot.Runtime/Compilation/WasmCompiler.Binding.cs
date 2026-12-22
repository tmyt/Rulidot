using System.Reflection;
using System.Reflection.Emit;
using Rulidot.Runtime.Execution;
using Rulidot.Runtime.Wasm;

namespace Rulidot.Runtime.Compilation;

public static partial class WasmCompiler
{
    /// <summary>The generated class that binds the generated code to an instance and to its host (<see cref="WasmBinding"/>).</summary>
    public const string BindingTypeName = "Wasm.Binding";

    // The generated class of the stubs for imports that a host does not serve: an object holds a stub's message
    // and value, and its methods (one of each kind per delegate type) are the stubs' code
    private const string StubsTypeName = "Wasm.Stub";

    /// <summary>What of the generated state and code the binding sets, reads and calls.</summary>
    private sealed record BindingParts(TypeBuilder State, ConstructorBuilder? StateConstructor, FieldBuilder Memory, FieldBuilder MemorySize,
        FieldBuilder[] Limits, FieldBuilder MemoryMask, FieldBuilder Table, FieldBuilder TableOwner, FieldBuilder PassiveData, FieldBuilder[] Globals,
        FieldBuilder[] Imports, Type[] ImportTypes, Dictionary<string, FieldBuilder> ImportObjects, MethodBuilder[] Functions,
        List<MethodBuilder> Fills, Dictionary<string, MethodBuilder> Entries);

    /// <summary>
    /// The binding of the generated code (<see cref="WasmBinding"/>, <see cref="BindingTypeName"/>): an override of each
    /// of its methods that does what it says with the state's fields and the code's methods themselves, and the
    /// class of the import stubs it makes, if any import can have one.
    /// </summary>
    private static (TypeBuilder Binding, TypeBuilder? Stubs) EmitBinding(ModuleBuilder mb, WasmModule module, WasmCompilerOptions options, BindingParts parts)
    {
        bool isStatic = options.StateMode == WasmStateMode.Static;
        var binding = mb.DefineType(BindingTypeName, TypeAttributes.Public | TypeAttributes.Sealed | TypeAttributes.Class | TypeAttributes.BeforeFieldInit, typeof(WasmBinding));
        binding.DefineDefaultConstructor(MethodAttributes.Public);

        ILGenerator Override(string name)
        {
            var abstractMethod = typeof(WasmBinding).GetMethod(name)!;
            var method = binding.DefineMethod(name, MethodAttributes.Public | MethodAttributes.Virtual | MethodAttributes.HideBySig | MethodAttributes.Final,
                abstractMethod.ReturnType, [.. abstractMethod.GetParameters().Select(p => p.ParameterType)]);
            return method.GetILGenerator();
        }
        // The state's fields: before a field is set or its address taken, the state object (the first argument)
        // where they are an object's; the type's where they are static
        void State(ILGenerator il)
        {
            if (isStatic) return;
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Castclass, parts.State);
        }
        void Store(ILGenerator il, FieldInfo field) => il.Emit(isStatic ? OpCodes.Stsfld : OpCodes.Stfld, field);
        void Load(ILGenerator il, FieldInfo field) => il.Emit(isStatic ? OpCodes.Ldsfld : OpCodes.Ldfld, field);
        // A switch on an argument, to a label per case (none: straight to the default)
        Label[] Switch(ILGenerator il, OpCode argument, int count, Label otherwise)
        {
            var labels = new Label[count];
            for (int i = 0; i < count; i++) labels[i] = il.DefineLabel();
            if (count > 0)
            {
                il.Emit(argument);
                il.Emit(OpCodes.Switch, labels);
            }
            il.Emit(OpCodes.Br, otherwise);
            return labels;
        }
        void Throw(ILGenerator il, Type exception, string message)
        {
            il.Emit(OpCodes.Ldstr, message);
            il.Emit(OpCodes.Newobj, exception.GetConstructor([typeof(string)])!);
            il.Emit(OpCodes.Throw);
        }
        static ConstructorInfo DelegateConstructor(Type type) => type.GetConstructor([typeof(object), typeof(nint)])!;

        // NewState
        var il = Override(nameof(WasmBinding.NewState));
        if (isStatic) il.Emit(OpCodes.Ldnull);
        else il.Emit(OpCodes.Newobj, parts.StateConstructor!);
        il.Emit(OpCodes.Ret);

        // SetMemory(state, memory, size, limit1, limit2, limit4, limit8, addressMask)
        il = Override(nameof(WasmBinding.SetMemory));
        State(il);
        il.Emit(OpCodes.Ldarg_2);
        Store(il, parts.Memory);
        State(il);
        il.Emit(OpCodes.Ldarg_3);
        Store(il, parts.MemorySize);
        for (int l = 0; l < parts.Limits.Length; l++)
        {
            State(il);
            il.Emit(OpCodes.Ldarg_S, (byte)(4 + l));
            Store(il, parts.Limits[l]);
        }
        State(il);
        il.Emit(OpCodes.Ldarg_S, (byte)(4 + parts.Limits.Length));
        Store(il, parts.MemoryMask);
        il.Emit(OpCodes.Ret);

        // SetImport(state, import, function): the delegate where it is of the import's type
        il = Override(nameof(WasmBinding.SetImport));
        var no = il.DefineLabel();
        var cases = Switch(il, OpCodes.Ldarg_2, parts.Imports.Length, no);
        for (int i = 0; i < parts.Imports.Length; i++)
        {
            il.MarkLabel(cases[i]);
            il.Emit(OpCodes.Ldarg_3);
            il.Emit(OpCodes.Isinst, parts.ImportTypes[i]);
            il.Emit(OpCodes.Brfalse, no);
            State(il);
            il.Emit(OpCodes.Ldarg_3);
            il.Emit(OpCodes.Castclass, parts.ImportTypes[i]);
            Store(il, parts.Imports[i]);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Ret);
        }
        il.MarkLabel(no);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ret);

        // ImportType(import)
        il = Override(nameof(WasmBinding.ImportType));
        var none = il.DefineLabel();
        cases = Switch(il, OpCodes.Ldarg_1, parts.Imports.Length, none);
        for (int i = 0; i < parts.Imports.Length; i++)
        {
            il.MarkLabel(cases[i]);
            il.Emit(OpCodes.Ldtoken, parts.ImportTypes[i]);
            il.Emit(OpCodes.Call, typeof(Type).GetMethod(nameof(Type.GetTypeFromHandle))!);
            il.Emit(OpCodes.Ret);
        }
        il.MarkLabel(none);
        il.Emit(OpCodes.Ldnull);
        il.Emit(OpCodes.Ret);

        // SetImportStub(state, import, message, value, returns): a stub object, and a delegate of the import's type
        // on its method that traps or returns the value
        TypeBuilder? stubs = null;
        FieldBuilder? message = null, value = null;
        ConstructorBuilder? stubConstructor = null;
        var stubMethods = new Dictionary<Type, (MethodBuilder Trap, MethodBuilder Value)>();
        (MethodBuilder Trap, MethodBuilder Value)? StubOf(int import)
        {
            var ft = module.GetFunctionType(import);
            if (ft.Results.Length > 1 || ft.Results is [var r] && r is not (ValType.I32 or ValType.I64 or ValType.F32 or ValType.F64)) return null;
            var type = parts.ImportTypes[import];
            if (stubMethods.TryGetValue(type, out var known)) return known;
            if (stubs is null)
            {
                stubs = mb.DefineType(StubsTypeName, TypeAttributes.Public | TypeAttributes.Sealed | TypeAttributes.Class | TypeAttributes.BeforeFieldInit);
                message = stubs.DefineField("Message", typeof(string), FieldAttributes.Public | FieldAttributes.InitOnly);
                value = stubs.DefineField("Value", typeof(long), FieldAttributes.Public | FieldAttributes.InitOnly);
                stubConstructor = stubs.DefineConstructor(MethodAttributes.Public | MethodAttributes.HideBySig, CallingConventions.HasThis, [typeof(string), typeof(long)]);
                var ctor = stubConstructor.GetILGenerator();
                ctor.Emit(OpCodes.Ldarg_0);
                ctor.Emit(OpCodes.Call, typeof(object).GetConstructor(Type.EmptyTypes)!);
                ctor.Emit(OpCodes.Ldarg_0);
                ctor.Emit(OpCodes.Ldarg_1);
                ctor.Emit(OpCodes.Stfld, message);
                ctor.Emit(OpCodes.Ldarg_0);
                ctor.Emit(OpCodes.Ldarg_2);
                ctor.Emit(OpCodes.Stfld, value);
                ctor.Emit(OpCodes.Ret);
            }
            int k = stubMethods.Count;
            var trap = stubs.DefineMethod($"trap{k}", MethodAttributes.Public | MethodAttributes.HideBySig, CompilationContext.ReturnType(ft), CompilationContext.ParamTypes(ft));
            var t = trap.GetILGenerator();
            t.Emit(OpCodes.Ldarg_0);
            t.Emit(OpCodes.Ldfld, message!);
            t.Emit(OpCodes.Newobj, typeof(WasmTrapException).GetConstructor([typeof(string)])!);
            t.Emit(OpCodes.Throw);
            var answer = stubs.DefineMethod($"value{k}", MethodAttributes.Public | MethodAttributes.HideBySig, CompilationContext.ReturnType(ft), CompilationContext.ParamTypes(ft));
            var v = answer.GetILGenerator();
            if (ft.Results is [var result])
            {
                v.Emit(OpCodes.Ldarg_0);
                v.Emit(OpCodes.Ldfld, value!);
                if (result == ValType.I32) v.Emit(OpCodes.Conv_I4);
                else if (result == ValType.F32) v.Emit(OpCodes.Conv_R4);
                else if (result == ValType.F64) v.Emit(OpCodes.Conv_R8);
            }
            v.Emit(OpCodes.Ret);
            return stubMethods[type] = (trap, answer);
        }
        il = Override(nameof(WasmBinding.SetImportStub));
        no = il.DefineLabel();
        cases = Switch(il, OpCodes.Ldarg_2, parts.Imports.Length, no);
        for (int i = 0; i < parts.Imports.Length; i++)
        {
            il.MarkLabel(cases[i]);
            if (StubOf(i) is not { } stub)
            {
                il.Emit(OpCodes.Br, no);
                continue;
            }
            var (trap, answer) = stub;
            var returns = il.DefineLabel();
            var make = il.DefineLabel();
            State(il);
            il.Emit(OpCodes.Ldarg_3);
            il.Emit(OpCodes.Ldarg_S, (byte)4);
            il.Emit(OpCodes.Newobj, stubConstructor!);
            il.Emit(OpCodes.Ldarg_S, (byte)5);
            il.Emit(OpCodes.Brtrue, returns);
            il.Emit(OpCodes.Ldftn, trap);
            il.Emit(OpCodes.Br, make);
            il.MarkLabel(returns);
            il.Emit(OpCodes.Ldftn, answer);
            il.MarkLabel(make);
            il.Emit(OpCodes.Newobj, DelegateConstructor(parts.ImportTypes[i]));
            Store(il, parts.Imports[i]);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Ret);
        }
        il.MarkLabel(no);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ret);

        // OpenStaticImports(state, opened): each module's object of its Open, into the state's field and the dictionary
        il = Override(nameof(WasmBinding.OpenStaticImports));
        foreach (var (name, field) in parts.ImportObjects.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            var open = options.StaticImports![name].GetMethod(StaticImportsOpenMethodName, BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly, Type.EmptyTypes)!;
            var opened = il.DeclareLocal(field.FieldType);
            il.Emit(OpCodes.Call, open);
            il.Emit(OpCodes.Stloc, opened);
            State(il);
            il.Emit(OpCodes.Ldloc, opened);
            Store(il, field);
            il.Emit(OpCodes.Ldarg_2);
            il.Emit(OpCodes.Ldstr, name);
            il.Emit(OpCodes.Ldloc, opened);
            il.Emit(OpCodes.Callvirt, typeof(Dictionary<string, object>).GetMethod("set_Item")!);
        }
        il.Emit(OpCodes.Ret);

        // GetGlobal(state, global), SetGlobal(state, global, value)
        il = Override(nameof(WasmBinding.GetGlobal));
        var outside = il.DefineLabel();
        cases = Switch(il, OpCodes.Ldarg_2, parts.Globals.Length, outside);
        for (int g = 0; g < parts.Globals.Length; g++)
        {
            il.MarkLabel(cases[g]);
            State(il);
            Load(il, parts.Globals[g]);
            il.Emit(OpCodes.Box, parts.Globals[g].FieldType);
            il.Emit(OpCodes.Ret);
        }
        il.MarkLabel(outside);
        Throw(il, typeof(ArgumentOutOfRangeException), "global");
        il = Override(nameof(WasmBinding.SetGlobal));
        outside = il.DefineLabel();
        cases = Switch(il, OpCodes.Ldarg_2, parts.Globals.Length, outside);
        for (int g = 0; g < parts.Globals.Length; g++)
        {
            il.MarkLabel(cases[g]);
            State(il);
            il.Emit(OpCodes.Ldarg_3);
            il.Emit(OpCodes.Unbox_Any, parts.Globals[g].FieldType);
            Store(il, parts.Globals[g]);
            il.Emit(OpCodes.Ret);
        }
        il.MarkLabel(outside);
        Throw(il, typeof(ArgumentOutOfRangeException), "global");

        // Fill(functions): the state class's fill (the import wrappers) and every function class's
        il = Override(nameof(WasmBinding.Fill));
        foreach (var fill in parts.Fills)
        {
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Call, fill);
        }
        il.Emit(OpCodes.Ret);

        // SetTable(state, table, address), SetPassiveData(state, data)
        il = Override(nameof(WasmBinding.SetTable));
        State(il);
        il.Emit(OpCodes.Ldarg_2);
        Store(il, parts.TableOwner);
        State(il);
        il.Emit(OpCodes.Ldarg_3);
        Store(il, parts.Table);
        il.Emit(OpCodes.Ret);
        il = Override(nameof(WasmBinding.SetPassiveData));
        State(il);
        il.Emit(OpCodes.Ldarg_2);
        Store(il, parts.PassiveData);
        il.Emit(OpCodes.Ret);

        // Start(state)
        il = Override(nameof(WasmBinding.Start));
        if (module.StartFunction is { } start)
        {
            State(il);
            il.Emit(OpCodes.Call, parts.Functions[start]);
        }
        il.Emit(OpCodes.Ret);

        // Export(state, export): a function's delegate, on the function's method (static), or on the state class's
        // method that calls it with the object (an object per instance)
        il = Override(nameof(WasmBinding.Export));
        var notAFunction = il.DefineLabel();
        cases = Switch(il, OpCodes.Ldarg_2, module.Exports.Count, notAFunction);
        for (int e = 0; e < module.Exports.Count; e++)
        {
            il.MarkLabel(cases[e]);
            var export = module.Exports[e];
            if (export.Kind != ExternalKind.Function)
            {
                il.Emit(OpCodes.Br, notAFunction);
                continue;
            }
            var type = WasmClrTypes.DelegateType(module.GetFunctionType(export.Index));
            if (isStatic)
            {
                il.Emit(OpCodes.Ldnull);
                il.Emit(OpCodes.Ldftn, parts.Functions[export.Index]);
            }
            else
            {
                State(il);
                il.Emit(OpCodes.Ldftn, parts.Entries[ExportMethodPrefix + export.Name]);
            }
            il.Emit(OpCodes.Newobj, DelegateConstructor(type));
            il.Emit(OpCodes.Ret);
        }
        il.MarkLabel(notAFunction);
        il.Emit(OpCodes.Ldnull);
        il.Emit(OpCodes.Ret);

        // Clear(state): every field the instantiation sets, to its type's default
        il = Override(nameof(WasmBinding.Clear));
        var done = il.DefineLabel();
        if (!isStatic)
        {
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Brfalse, done);
        }
        foreach (var field in (IEnumerable<FieldBuilder>)[parts.Memory, parts.MemorySize, .. parts.Limits, parts.Table, parts.TableOwner, parts.PassiveData,
            .. parts.Globals, .. parts.Imports, .. parts.ImportObjects.Values])
        {
            if (field.FieldType.IsPointer)
            {
                State(il);
                il.Emit(OpCodes.Ldc_I4_0);
                il.Emit(OpCodes.Conv_U);
                Store(il, field);
                continue;
            }
            State(il);
            il.Emit(isStatic ? OpCodes.Ldsflda : OpCodes.Ldflda, field);
            il.Emit(OpCodes.Initobj, field.FieldType);
        }
        il.MarkLabel(done);
        il.Emit(OpCodes.Ret);

        return (binding, stubs);
    }
}

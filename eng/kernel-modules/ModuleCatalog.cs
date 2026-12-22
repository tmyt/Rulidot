// SPDX-License-Identifier: GPL-2.0-only
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.Loader;
using Rulidot.Kernel.Modules;
using Rulidot.Kernel.Modules.Input;

/// <summary>
/// Inspect trusted module assemblies once, at link time. Both Linux variants and the generated
/// provider use the same indices. A null name identifies an init hook, a name identifies a file.
/// </summary>
internal sealed class ModuleCatalog
{
    internal sealed record Entry(string? Name, MethodInfo Method);
    public IReadOnlyList<Entry> Entries { get; }

    public Type? InputDriver { get; }

    public ModuleCatalog(IEnumerable<Assembly> assemblies)
    {
        var entries = new List<Entry>();
        var files = new HashSet<string>(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var assembly in assemblies)
        {
            if (!seen.Add(assembly.GetName().Name!))
                throw new InvalidDataException($"Duplicate module assembly: {assembly.GetName().Name}");
            int before = entries.Count;
            var previousInput = InputDriver;
            const BindingFlags flags = BindingFlags.DeclaredOnly | BindingFlags.Static | BindingFlags.Instance
                | BindingFlags.Public | BindingFlags.NonPublic;
            foreach (var type in assembly.GetTypes().OrderBy(t => t.FullName, StringComparer.Ordinal))
            {
                if (type.IsDefined(typeof(KernelInputAttribute), inherit: false))
                {
                    if (!type.IsVisible || !type.IsClass || type.IsAbstract || type.ContainsGenericParameters
                        || !typeof(IInputDriver).IsAssignableFrom(type) || type.GetConstructor(Type.EmptyTypes) is null)
                        throw new InvalidDataException($"Expected a public IInputDriver class with a public parameterless constructor on {type.FullName}");
                    if (InputDriver is not null)
                        throw new InvalidDataException($"Multiple input drivers: {InputDriver.FullName} and {type.FullName}");
                    InputDriver = type;
                }
                foreach (var method in type.GetMethods(flags).OrderBy(m => m.MetadataToken))
                {
                    if (Read(method) is not { } entry) continue;
                    if (entry.Name is { } name && !files.Add(name))
                        throw new InvalidDataException($"Duplicate procfs name: {name}");
                    entries.Add(entry);
                }
            }
            if (entries.Count == before && previousInput == InputDriver)
                throw new InvalidDataException($"No [ProcFile], [KernelInit] or [KernelInput] hooks in {assembly.GetName().Name}");
        }
        Entries = entries;
    }

    internal static Entry? Read(MethodInfo method)
    {
        var file = method.GetCustomAttribute<ProcFileAttribute>();
        bool init = method.IsDefined(typeof(KernelInitAttribute), false);
        if (file is null && !init) return null;
        var type = method.DeclaringType!;
        string where = $"{type.FullName}.{method.Name}";
        if (file is not null && init) throw new InvalidDataException($"Multiple hooks on {where}");
        if (!type.IsVisible || !method.IsPublic || !method.IsStatic || method.IsAbstract
            || method.ContainsGenericParameters || method.ReturnType != typeof(int)
            || method.GetParameters() is not [var output, var time]
            || output.ParameterType != typeof(Span<byte>) || time.ParameterType != typeof(long))
            throw new InvalidDataException($"Expected public static int {where}(Span<byte>, long) on a public type");
        if (file is { Name: var name } && (string.IsNullOrEmpty(name) || name.Length > 255
            || name is "." or ".." || name.All(char.IsAsciiDigit)
            || name.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-' or '.'))))
            throw new InvalidDataException($"Invalid procfs name on {where}: {name}");
        return new(file?.Name, method);
    }

    // Generate Open() with direct method references. The linker merges this small factory, the
    // hooks and the shared bridge into the kernel. Native AOT needs no runtime discovery or JIT.
    public KernelModule EmitInputProvider(string path)
        => Emit(path, "InputFactory", InputProvider.ImportModule, typeof(InputImports), il =>
        {
            il.Emit(OpCodes.Newobj, InputDriver!.GetConstructor(Type.EmptyTypes)!);
            il.Emit(OpCodes.Newobj, typeof(InputImports).GetConstructor([typeof(IInputDriver)])!);
        });

    public KernelModule EmitProvider(string path) => Emit(path, "Hooks", "rulidot_modules", typeof(ModuleImports), EmitHooks);

    private void EmitHooks(ILGenerator il)
    {
        il.Emit(OpCodes.Ldc_I4, Entries.Count);
        il.Emit(OpCodes.Newarr, typeof(string));
        for (int i = 0; i < Entries.Count; i++)
        {
            if (Entries[i].Name is not string name) continue;
            il.Emit(OpCodes.Dup);
            il.Emit(OpCodes.Ldc_I4, i);
            il.Emit(OpCodes.Ldstr, name);
            il.Emit(OpCodes.Stelem_Ref);
        }
        il.Emit(OpCodes.Ldc_I4, Entries.Count);
        il.Emit(OpCodes.Newarr, typeof(KernelCallback));
        var ctor = typeof(KernelCallback).GetConstructor([typeof(object), typeof(nint)])!;
        for (int i = 0; i < Entries.Count; i++)
        {
            il.Emit(OpCodes.Dup);
            il.Emit(OpCodes.Ldc_I4, i);
            il.Emit(OpCodes.Ldnull);
            il.Emit(OpCodes.Ldftn, Entries[i].Method);
            il.Emit(OpCodes.Newobj, ctor);
            il.Emit(OpCodes.Stelem_Ref);
        }
        il.Emit(OpCodes.Newobj, typeof(ModuleImports).GetConstructor([typeof(string[]), typeof(KernelCallback[])])!);
    }

    private static KernelModule Emit(string path, string name, string module, Type imports, Action<ILGenerator> open)
    {
        string provider = "Rulidot.Kernel.Generated." + name;
        var assembly = new PersistedAssemblyBuilder(new AssemblyName("Rulidot.Kernel." + name), typeof(object).Assembly);
        var type = assembly.DefineDynamicModule(name).DefineType(provider,
            TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed);
        if (module == InputProvider.ImportModule)
            type.DefineField("SourceHash", typeof(string), FieldAttributes.Public | FieldAttributes.Static | FieldAttributes.Literal)
                .SetConstant(InputProvider.SourceHash);
        const MethodAttributes flags = MethodAttributes.Public | MethodAttributes.Static;
        var supported = Getter("IsSupported", typeof(bool));
        supported.Emit(OpCodes.Ldc_I4_1);
        supported.Emit(OpCodes.Ret);
        var reason = Getter("Unsupported", typeof(string));
        reason.Emit(OpCodes.Ldstr, "");
        reason.Emit(OpCodes.Ret);

        var il = type.DefineMethod("Open", flags, imports, Type.EmptyTypes).GetILGenerator();
        open(il);
        il.Emit(OpCodes.Ret);
        type.CreateType();
        assembly.Save(path);
        using var file = File.OpenRead(path);
        var loaded = AssemblyLoadContext.Default.LoadFromStream(file);
        return new(module, loaded.GetType(provider, throwOnError: true)!);

        ILGenerator Getter(string name, Type result)
        {
            var method = type.DefineMethod("get_" + name, flags | MethodAttributes.SpecialName, result, Type.EmptyTypes);
            type.DefineProperty(name, PropertyAttributes.None, result, null).SetGetMethod(method);
            return method.GetILGenerator();
        }
    }
}

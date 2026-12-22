using System.Reflection;
using System.Runtime.CompilerServices;
using Rulidot.Runtime.Compilation;
using Rulidot.Runtime.Wasm;

namespace Rulidot.Host;

/// <summary>
/// A kernel's saved assembly that is linked into the application instead of loaded by it: what a process has that
/// can neither load an assembly nor compile one (Native AOT). The application references the saved assembly
/// (<c>kernel/unkernel.cil.dll</c>), keeps all of it (<c>TrimmerRootAssembly</c>: the host finds the kernel's
/// functions by their names) and names it in its own assembly's metadata (<see cref="MetadataKey"/>: the saved
/// assembly's name, which is its file's as eng/update-kernel leaves it, <c>unkernel.cil.dll</c>). The compiler that
/// makes the application's code then makes the kernel's with it: nothing is loaded, compiled or bound to its
/// callers when a machine starts. The SMP kernel's saved assembly (<c>kernel/unkernel.smp.cil.dll</c>) may be linked
/// beside it the same way (<see cref="SmpMetadataKey"/>), for machines of more than one CPU.
/// </summary>
/// <remarks>
/// Each linked kernel is reserved for one machine at a time. UP keeps its state in static fields.
/// SMP passes a state object per CPU. Both open a fresh CPU module on each instantiation.
/// Disposing the machine releases the reservation. The linked
/// assemblies must be the ones that were saved from the kernel file (eng/update-kernel saves the two of one file);
/// where they keep the kernel's modules and the file is noted as that one, nothing of the file is read
/// (<see cref="KeptModule(long, string)"/>).
/// </remarks>
internal static class LinkedKernel
{
    /// <summary>The key of the assembly metadata by which an application names the kernel assembly that is linked into it.</summary>
    public const string MetadataKey = "Rulidot.LinkedKernel";

    /// <summary>The key of the assembly metadata by which an application names the SMP kernel's assembly that is linked into it beside the kernel's.</summary>
    public const string SmpMetadataKey = "Rulidot.LinkedKernel.Smp";

    private static readonly Lock s_lock = new();
    private static readonly Linked s_up = new(MetadataKey), s_smp = new(SmpMetadataKey);

    /// <summary>Whether this process can run only a kernel that is linked into it: it has no way to load or compile one.</summary>
    public static bool IsTheOnlyWay => !RuntimeFeature.IsDynamicCodeSupported;

    // One of the linked kernels: its assembly, the module it keeps, and the compiled module a machine has of it
    private sealed class Linked(string key)
    {
        public string Key { get; } = key;
        public Assembly? Assembly;
        public WasmModule? Kept;
        public bool Asked;
        public int KeptOf;
        public CompiledModule? Bound;
        public bool Taken;
    }

    private const string How = $"the application references the kernel's saved assembly, keeps all of it (TrimmerRootAssembly) and names it in its assembly metadata ({MetadataKey}; {SmpMetadataKey} for the SMP kernel's)";

    private static string? NameOf(Linked linked)
        => Assembly.GetEntryAssembly()?.GetCustomAttributes<AssemblyMetadataAttribute>().FirstOrDefault(a => a.Key == linked.Key)?.Value;

    private static Assembly AssemblyOf(Linked linked)
    {
        if (linked.Assembly is { } assembly) return assembly;
        string name = NameOf(linked)
            ?? throw new PlatformNotSupportedException(linked == s_smp
                ? $"this process can neither load nor compile a kernel (Native AOT), and has no SMP kernel linked into it: it runs machines of one CPU ({How})"
                : $"this process can neither load nor compile a kernel (Native AOT), and names none that is linked into it: {How}");
        try
        {
            return linked.Assembly = Assembly.Load(new AssemblyName(name));
        }
        catch (Exception ex) when (ex is FileNotFoundException or FileLoadException or BadImageFormatException)
        {
            throw new PlatformNotSupportedException($"this process can neither load nor compile a kernel (Native AOT), and the kernel it names, {name}, is not linked into it: {How}", ex);
        }
    }

    private static WasmModule? KeptModuleOf(Linked linked)
    {
        if (!IsTheOnlyWay) return null;
        lock (s_lock)
        {
            if (!linked.Asked)
            {
                linked.Asked = true;
                if (linked == s_up || NameOf(linked) is not null)
                {
                    try { linked.Kept = WasmCompiler.OpenKeptModule(AssemblyOf(linked), out linked.KeptOf); }
                    catch (PlatformNotSupportedException) { }
                }
            }
            return linked.Kept;
        }
    }

    /// <summary>
    /// The module that the linked kernel keeps (<see cref="WasmCompilerOptions.KeepModule"/>), when the kernel it
    /// was saved from is the one of this length and these digests (<see cref="ModuleIdentity.PieceDigests"/>: a
    /// kernel file's, as somebody noted them): the kernel file is then not read. Null where no kernel is linked
    /// in, it keeps no module, or it is another's.
    /// </summary>
    public static WasmModule? KeptModule(long length, string pieceDigests)
        => KeptModule() is { } kept && s_up.KeptOf == length && WasmCompiler.GetIdentity(kept).PieceDigests == pieceDigests ? kept : null;

    /// <summary>The module that the linked kernel keeps, whatever kernel file there is: for a process that has none. Null where no kernel is linked in or it keeps no module.</summary>
    public static WasmModule? KeptModule() => KeptModuleOf(s_up);

    /// <summary>
    /// The module that the SMP kernel linked beside the kernel keeps: the kernel file's SMP kernel, where the linked
    /// kernel is that file's (eng/update-kernel saves the two of one file). Null where no SMP kernel is linked in.
    /// </summary>
    public static WasmModule? KeptSmpModule() => KeptModuleOf(s_smp);

    /// <summary>The linked kernel for a machine of <paramref name="module"/> (the SMP kernel's for an SMP kernel), until <see cref="Return"/> gives it back.</summary>
    /// <exception cref="PlatformNotSupportedException">No kernel, or no SMP kernel for an SMP module, is linked into the application.</exception>
    /// <exception cref="InvalidOperationException">Another machine of the process has it.</exception>
    /// <exception cref="InvalidDataException">The linked kernel was not saved from this kernel file by this build of the compiler.</exception>
    public static CompiledModule Take(WasmModule module)
    {
        var linked = KernelHost.IsSmpKernel(module) ? s_smp : s_up;
        lock (s_lock)
        {
            if (linked.Taken) throw new InvalidOperationException($"this application has its {(linked == s_smp ? "SMP " : "")}kernel linked in, of which there is one: it runs one machine of it at a time");
            if (linked.Bound is null || !ReferenceEquals(linked.Bound.Module, module))
            {
                linked.Bound = WasmCompiler.Load(module, AssemblyOf(linked));
            }
            linked.Taken = true;
            return linked.Bound;
        }
    }

    /// <summary>Gives the linked kernel back for the next machine, its instance released; false for a module that is not it.</summary>
    public static bool Return(CompiledModule compiled)
    {
        lock (s_lock)
        {
            foreach (var linked in (ReadOnlySpan<Linked>)[s_up, s_smp])
            {
                if (!ReferenceEquals(compiled, linked.Bound)) continue;
                compiled.MarkReleased();
                linked.Taken = false;
                return true;
            }
            return false;
        }
    }
}

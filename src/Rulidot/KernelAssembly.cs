using Rulidot.Runtime.Compilation;
using Rulidot.Runtime.Execution;
using Rulidot.Runtime.Wasm;

namespace Rulidot;

/// <summary>Whether a kernel assembly can stand in for compiling the kernel (<see cref="KernelAssembly.Check"/>).</summary>
public enum KernelAssemblyStatus
{
    /// <summary>It was saved from this kernel by this compiler, for the memory asked for.</summary>
    Current,
    /// <summary>There is no such file.</summary>
    Missing,
    /// <summary>The file is not an assembly saved by <see cref="WasmCompiler.Save"/>.</summary>
    Invalid,
    /// <summary>It was saved from another kernel, or by a compiler of another source: it needs to be saved again.</summary>
    Stale,
    /// <summary>It was saved for the other kind of memory (guarded or checked).</summary>
    OtherMemory,
}

/// <summary>
/// The kernel compiled to CIL and saved as an assembly, which spares the compilation at start-up (about two seconds).
/// The repository carries one next to its kernel (<c>kernel/unkernel.wasm</c> and <c>kernel/unkernel.cil.dll</c>,
/// rebuilt by <c>eng/update-kernel</c>); <see cref="LinuxMachine"/> runs it when it is current and compiles the kernel
/// otherwise. The SMP kernel that a kernel file carries as a patch (<see cref="LinuxMachineOptions.Cpus"/>) is
/// another module and has an assembly of its own beside it (<c>kernel/unkernel.smp.cil.dll</c>). Its code takes
/// its instance's state as an object (<see cref="Host.KernelHost.StateModeOf"/>): every CPU is an instance of the
/// kernel, and all of a machine's CPUs run the one load of the assembly.
/// </summary>
/// <remarks>
/// <para>
/// The assembly is identified by <see cref="WasmCompiler.GetCompilationId"/>: the kernel and the source of
/// Rulidot.Runtime, the compiler and the helpers the generated code calls. Any change to that source makes the
/// assembly stale until it is saved again; until then the kernel is compiled at start-up as without it.
/// </para>
/// <para>
/// It is the CIL only, portable across operating systems, architectures and runtime versions; the native code of
/// <see cref="KernelPrecompiler"/> is built from it on the machine that runs it. It is compiled for a guarded memory
/// (the default, <see cref="LinuxMachineOptions.GuardedMemory"/>); with checked memory the kernel is compiled.
/// </para>
/// <para>
/// The assembly is a translation of the kernel (Linux, the base initramfs): it is under the kernel's license,
/// GPL-2.0. See THIRD-PARTY.md.
/// </para>
/// </remarks>
public static class KernelAssembly
{
    /// <summary>The name of saved kernel assemblies.</summary>
    public const string AssemblyName = "Rulidot.Kernel";

    /// <summary>Where the assembly of a kernel file is kept: next to it, <c>unkernel.wasm</c> → <c>unkernel.cil.dll</c>.</summary>
    public static string GetPath(string kernelPath) => Path.ChangeExtension(kernelPath, ".cil.dll");

    /// <summary>
    /// Where the assembly of the SMP kernel that a kernel file carries is kept: next to the file too,
    /// <c>unkernel.wasm</c> → <c>unkernel.smp.cil.dll</c>. (A kernel file that is an SMP kernel itself has its
    /// assembly at <see cref="GetPath"/>.)
    /// </summary>
    public static string GetSmpPath(string kernelPath) => Path.ChangeExtension(kernelPath, ".smp.cil.dll");

    /// <summary>Whether the assembly at <paramref name="assemblyPath"/> was saved from <paramref name="kernel"/> by this compiler for the memory asked for.</summary>
    /// <param name="guardedMemory">For a guarded memory; false for checked memory. A process that cannot have a guarded memory has checked memory whatever is asked.</param>
    public static KernelAssemblyStatus Check(WasmModule kernel, string assemblyPath, bool guardedMemory = true)
        => File.Exists(assemblyPath) ? Check(WasmCompiler.GetCompilationId(kernel), assemblyPath, guardedMemory) : KernelAssemblyStatus.Missing;

    // (by the kernel's compilation ID, for somebody who knows the kernel by that alone: a note of its file, or its own saved assembly)
    internal static KernelAssemblyStatus Check(string compilationId, string assemblyPath, bool guardedMemory)
    {
        if (!File.Exists(assemblyPath)) return KernelAssemblyStatus.Missing;
        var info = Read(assemblyPath).Info;
        if (info is null) return KernelAssemblyStatus.Invalid;
        if (info.CompilationId != compilationId) return KernelAssemblyStatus.Stale;
        return info.GuardedMemory == Guarded(guardedMemory) ? KernelAssemblyStatus.Current : KernelAssemblyStatus.OtherMemory;
    }

    /// <summary>The compilation ID that the saved assembly at <paramref name="assemblyPath"/> says it was saved with; null for a file that is no saved assembly.</summary>
    internal static string? CompilationIdOf(string assemblyPath) => Read(assemblyPath).Info?.CompilationId;

    // The first use of the PE metadata reader can take as long as opening the
    // Wasm file. Read the candidate in parallel with that open. Start still
    // checks the file key, compilation ID, memory mode and split functions.
    internal static Thread? ReadAhead(string assemblyPath)
    {
        if (!File.Exists(assemblyPath)) return null;
        var reader = new Thread(() =>
        {
            try { Read(assemblyPath); }
            catch (Exception)
            {
                // Speculative reads must never take down the process. A start
                // that actually needs this file retries and reports any error.
            }
        }) { IsBackground = true, Name = "Rulidot kernel metadata" };
        reader.Start();
        return reader;
    }

    /// <summary>
    /// Whether the saved assembly at <paramref name="assemblyPath"/> holds the kernel with its huge functions split
    /// (<see cref="SaveAsync"/>): what the JIT needs, and not what crossgen2 compiles best.
    /// </summary>
    public static bool IsSplit(string assemblyPath) => Read(assemblyPath).Info?.SplitFunctions ?? false;

    // What a saved assembly's metadata says, by the file as it is (its path, length and time): a machine's start
    // asks three times over, and a process starts machine after machine of one file
    private readonly record struct Metadata(SavedAssemblyInfo? Info, string? CpuSources, string? ModuleSources);
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Metadata> s_read = new();

    private static Metadata Read(string assemblyPath)
    {
        var file = new FileInfo(assemblyPath);
        if (!file.Exists) return default;
        string key = KeyOf(file);
        if (s_read.TryGetValue(key, out var read)) return read;
        var (cpu, modules) = ReadSources(assemblyPath);
        read = new Metadata(WasmCompiler.ReadSavedAssemblyInfo(assemblyPath), cpu, modules);
        return Remember(key, read);
    }

    private static string KeyOf(FileInfo file) => $"{file.FullName}|{file.Length}|{file.LastWriteTimeUtc.Ticks}";

    private static Metadata Remember(string key, Metadata read)
    {
        if (s_read.Count >= 16) s_read.Clear();
        return s_read[key] = read;
    }

    /// <summary>
    /// What the saved assembly's metadata says, taken from a note in <paramref name="directory"/> where an earlier
    /// process left one for the file as it is (its path, length and time), and left there for the next process where
    /// it has to be read. A process that runs the precompiled kernel asks what the saved assembly says only to
    /// name the image (is it this kernel's, which modules are in it), and reading that from a 12 MB assembly's metadata is
    /// the first use of the metadata reader in the process: 25 to 40 ms of a start that takes 250, for a few values.
    /// The note is trusted as the process's own memory of the file is: by the file's path, length and time. An
    /// image that was found by a note that is wrong is still not loaded for another kernel: it carries the ID it
    /// was compiled with (<see cref="WasmCompiler.Load"/>).
    /// </summary>
    internal static void Prime(string assemblyPath, string directory)
    {
        var file = new FileInfo(assemblyPath);
        if (!file.Exists) return;
        string key = KeyOf(file);
        if (s_read.ContainsKey(key)) return;
        string note = Path.Combine(directory, $"saved-{Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(key)))[..32]}.txt");
        try
        {
            // The key in full, then the ID, the memory, the split and the providers' sources ("" for none)
            if (File.Exists(note) && File.ReadAllLines(note) is [NoteVersion, var noted, { Length: > 0 } id, var guarded and ("0" or "1"), var split and ("0" or "1"), var cpu, var modules] && noted == key)
            {
                Remember(key, new Metadata(new SavedAssemblyInfo(id, guarded == "1", split == "1"),
                    cpu.Length > 0 ? cpu : null, modules.Length > 0 ? modules : null));
                return;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
        var read = Read(assemblyPath);
        if (read.Info is not { } info) return;
        try
        {
            Directory.CreateDirectory(directory);
            string temp = $"{note}.{Environment.ProcessId}.tmp";
            File.WriteAllLines(temp, [NoteVersion, key, info.CompilationId, info.GuardedMemory ? "1" : "0", info.SplitFunctions ? "1" : "0", read.CpuSources ?? "", read.ModuleSources ?? ""]);
            File.Move(temp, note, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }

    private const string NoteVersion = "rulidot saved assembly 3";

    /// <summary>
    /// The kernel's CPU for guest code in a saved assembly, where the two are one file (eng/update-kernel puts the
    /// CPU's assembly, kernel/cpu, into the kernel's): the hash of the sources it was built from (the constant
    /// <c>SourceHash</c> that a part of a kernel's side has in its types, and nothing of the kernel's code or of
    /// the runtime's), read without loading the file. Null: the assembly holds none.
    /// </summary>
    public static string? CpuSources(string assemblyPath) => Read(assemblyPath).CpuSources;

    internal static string? ModuleSources(string assemblyPath) => Read(assemblyPath).ModuleSources;

    private static (string? Cpu, string? Modules) ReadSources(string assemblyPath)
    {
        try
        {
            using var file = File.OpenRead(assemblyPath);
            using var pe = new System.Reflection.PortableExecutable.PEReader(file);
            if (!pe.HasMetadata) return default;
            var md = System.Reflection.Metadata.PEReaderExtensions.GetMetadataReader(pe);
            string? cpu = null, modules = null;
            foreach (var handle in md.TypeDefinitions)
            {
                var type = md.GetTypeDefinition(handle);
                bool isCpu = md.StringComparer.Equals(type.Name, "KernelCpu") && md.StringComparer.Equals(type.Namespace, "Rulidot.GuestCpu");
                if (!isCpu && !(md.StringComparer.Equals(type.Name, "ModuleSources") && md.StringComparer.Equals(type.Namespace, "Rulidot.Kernel.Modules")))
                    continue;
                foreach (var fieldHandle in type.GetFields())
                {
                    var field = md.GetFieldDefinition(fieldHandle);
                    if (!md.StringComparer.Equals(field.Name, "SourceHash") || field.GetDefaultValue().IsNil) continue;
                    var blob = md.GetBlobReader(md.GetConstant(field.GetDefaultValue()).Value);
                    if (isCpu) cpu = blob.ReadUTF16(blob.Length);
                    else modules = blob.ReadUTF16(blob.Length);
                    break;
                }
            }
            return (cpu, modules);
        }
        catch (Exception ex) when (ex is IOException or BadImageFormatException or UnauthorizedAccessException)
        {
            return default;
        }
    }

    /// <summary>The assembly next to <paramref name="kernelPath"/> (<see cref="GetPath"/>) when it is current, else null.</summary>
    public static string? Find(WasmModule kernel, string kernelPath, bool guardedMemory = true)
    {
        string path = GetPath(kernelPath);
        return Check(kernel, path, guardedMemory) == KernelAssemblyStatus.Current ? path : null;
    }

    /// <summary>
    /// Compiles <paramref name="kernel"/> to CIL and saves it at <paramref name="assemblyPath"/> (replacing the file
    /// only once it is complete).
    /// </summary>
    /// <param name="guardedMemory">For a guarded memory (the default), else with every memory access checked.</param>
    /// <param name="splitFunctions">
    /// The kernel's functions that are too large for CoreCLR's JIT to optimize are compiled in several methods, as in
    /// a kernel compiled at start-up (<see cref="KernelOptions.SplitKernelFunctions"/>): the JIT compiles this
    /// assembly's methods. False keeps every function whole, which is what <see cref="KernelPrecompiler"/> hands to
    /// crossgen2: that has no such limits, and whole functions are faster then.
    /// </param>
    /// <param name="cpuInAssembly">
    /// The kernel's code calls its CPU for guest code (the imports of "rulidot_cpu") as methods of the kernel side's type
    /// with nothing in between. The saved assembly then is of use only once that type's assembly has been put into
    /// it (eng/update-kernel does both); until then it does not load, and the kernel is compiled instead.
    /// </param>
    public static async Task SaveAsync(WasmModule kernel, string assemblyPath, bool guardedMemory = true, bool splitFunctions = true,
        CancellationToken cancellationToken = default, bool cpuInAssembly = false)
    {
        var staticImports = cpuInAssembly
            ? Host.KernelHost.GuestCpuStaticImports ?? throw new InvalidOperationException("the kernel's CPU for guest code is not beside the application: there is nothing for the kernel's code to call")
            : null;
        string full = Path.GetFullPath(assemblyPath);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        string temp = $"{full}.{Guid.NewGuid():N}.tmp";
        try
        {
            await Task.Run(() =>
            {
                using var file = File.Create(temp);
                WasmCompiler.Save(kernel, file, new WasmCompilerOptions
                {
                    AssemblyName = AssemblyName,
                    GuardedMemory = guardedMemory,
                    SplitFunctions = splitFunctions ? FunctionSplitOptions.OutsideLoops : null,
                    StaticImports = staticImports,
                    StateMode = Host.KernelHost.StateModeOf(kernel),
                    UnusedLowMemory = Host.KernelHost.UnusedLowMemoryOf(kernel),
                    OpenImportProviders = cpuInAssembly,
                    // (the assembly is all a start takes of the kernel; the SMP kernel's patch is of no use to it)
                    KeepModule = true,
                    KeepCustomSection = static name => name != Host.KernelPatch.SmpPatchSection,
                });
            }, cancellationToken).ConfigureAwait(false);
            File.Move(temp, full, overwrite: true);
        }
        finally
        {
            File.Delete(temp);
        }
    }

    /// <summary>An assembly for a guarded memory is of no use where the process cannot have one.</summary>
    internal static bool Guarded(bool guardedMemory) => guardedMemory && LinearMemory.IsGuardSupported;
}

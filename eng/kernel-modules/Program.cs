// SPDX-License-Identifier: GPL-2.0-only
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Rulidot.GuestCpu;
using Rulidot.Host;
using Rulidot.Kernel.Modules.Input;
using Rulidot.Kernel.Samples;
using Rulidot.Runtime.Compilation;
using Rulidot.Runtime.Wasm;

// Source builds generate the ABI declarations before the Linux link and add the host
// control exports afterwards. Saving a pinned kernel needs neither clang nor Linux sources.
if (args is ["--emit-cpu", var header, var c])
{
    CpuContract.Generate(header, c);
    return;
}
if (args is ["--link-builtins", var wasm, var destination])
{
    var raw = WasmModule.Parse(File.ReadAllBytes(wasm));
    KernelModule[] builtins = [KernelModule.Cpu, KernelModule.Input, KernelModule.Net];
    var linker = new KernelLinker(raw, MessagePage(raw), builtins);
    byte[] linked = linker.Finish([]);
    var built = WasmModule.Parse(linked);
    foreach (var module in builtins) module.Validate(built);
    File.WriteAllBytes(destination, linked);
    return;
}

string output;
List<Assembly> libraries;
ModuleCatalog? catalog;
try
{
    (output, libraries) = ReadOptions(args);
    catalog = libraries.Count == 0 ? null : new ModuleCatalog(libraries);
}
catch (Exception e) when (e is ArgumentException or InvalidDataException or IOException
    or BadImageFormatException or ReflectionTypeLoadException or UnauthorizedAccessException)
{
    Console.Error.WriteLine($"kernel-modules: {e.Message}");
    Environment.ExitCode = 1;
    return;
}
Directory.CreateDirectory(output);
byte[] bundle = File.ReadAllBytes("kernel/unkernel.wasm");
using var manifest = JsonDocument.Parse(File.ReadAllBytes("upstream/manifest.json"));
var pinned = manifest.RootElement.GetProperty("kernel");
if (Convert.ToHexStringLower(SHA256.HashData(bundle)) != pinned.GetProperty("sha256").GetString())
    throw new InvalidDataException("The linker requires the kernel pinned by upstream/manifest.json");
var build = Regex.Match(pinned.GetProperty("linuxBanner").GetString()!, @"#[a-f0-9]{12} ");
if (!build.Success) throw new InvalidDataException("Missing kernel build number");
byte[] original = Encoding.ASCII.GetBytes(build.Value);
var up = WasmModule.Parse(bundle);
var implementations = new List<string> { typeof(KernelCpu).Assembly.Location, typeof(InputProvider).Assembly.Location };
implementations.AddRange(libraries.Select(library => library.Location));
using var identity = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
foreach (string path in implementations) identity.AppendData(SHA256.HashData(File.ReadAllBytes(path)));
byte[] hash = identity.GetHashAndReset();
// Finish both builds before replacing either kernel. ILRepack names the assembly after its
// output without the final extension, so keep the .cil.dll portion before .tmp.
var stage = Directory.CreateDirectory(Path.Combine(output, Guid.NewGuid().ToString("N")));
try
{
    string factory = Path.Combine(stage.FullName, "Rulidot.Kernel.Hooks.dll");
    var hooks = catalog is { Entries.Count: > 0 } ? catalog.EmitProvider(factory) : null;
    var input = KernelModule.Input;
    if (catalog?.InputDriver is not null)
    {
        string inputFactory = Path.Combine(stage.FullName, "Rulidot.Kernel.InputFactory.dll");
        input = catalog.EmitInputProvider(inputFactory);
        implementations.Add(inputFactory);
    }
    KernelModule[] modules = [KernelModule.Cpu, input, KernelModule.Net];
    if (hooks is not null) modules = [.. modules, hooks];
    var providers = modules.ToDictionary(m => m.Name, m => m.Provider);
    // The factory is derived from the inputs. Its generated MVID must not change snapshot identity.
    if (hooks is not null) implementations.Add(factory);
    Build("unkernel", up);
    var smp = KernelPatch.SmpKernelFromBundle(bundle) ?? throw new InvalidDataException("Missing SMP kernel");
    Build("unkernel.smp", WasmModule.Parse(smp));
    foreach (string file in new[] { "unkernel.cil.dll", "unkernel.smp.cil.dll" })
        File.Move(Path.Combine(stage.FullName, file + ".tmp"), Path.Combine(output, file), overwrite: true);

    void Build(string name, WasmModule kernel)
    {
        Console.WriteLine($"Linking {name}.cil.dll...");
        long words = MessagePage(kernel);
        if (catalog is not null)
        {
            var linker = new KernelLinker(kernel, words, hooks is null ? [] : [hooks]);
            if (hooks is not null) HookLinker.Link(linker, kernel, hooks.Name, catalog.Entries);
            kernel = WithBuildNumber(linker.Finish(hash));
        }
        foreach (var module in modules) module.Validate(kernel);

        string path = Path.Combine(stage.FullName, name);
        string temp = path + ".cil.dll.tmp";
        string saved = path + ".input.dll";
        using (var stream = File.Create(saved))
            WasmCompiler.Save(kernel, stream, new WasmCompilerOptions
            {
                AssemblyName = "Rulidot.Kernel",
                GuardedMemory = true,
                SplitFunctions = FunctionSplitOptions.OutsideLoops,
                // UP needs no state argument on each call. Both modes open fresh module objects.
                StateMode = KernelHost.StateModeOf(kernel),
                UnusedLowMemory = KernelHost.UnusedLowMemoryOf(kernel),
                OpenImportProviders = true,
                KeepModule = true,
                KeepCustomSection = static name => name != KernelPatch.SmpPatchSection,
                StaticImports = providers,
            });
        var start = new ProcessStartInfo("dotnet")
        {
            ArgumentList =
            {
                "tool", "run", "ilrepack", $"/out:{temp}", $"/lib:{RuntimeEnvironment.GetRuntimeDirectory()}",
                $"/lib:{AppContext.BaseDirectory}", saved,
            },
        };
        foreach (string pathToMerge in implementations) start.ArgumentList.Add(pathToMerge);
        using var merge = Process.Start(start)!;
        merge.WaitForExit();
        if (merge.ExitCode != 0) throw new InvalidOperationException("ILRepack failed. Run dotnet tool restore first.");
    }
}
finally
{
    stage.Delete(recursive: true);
}

WasmModule WithBuildNumber(byte[] linked)
{
    // A snapshot is checked against linux_banner. Give the new kernel its own build number
    // everywhere Linux stores it (including uname), keeping every data address unchanged.
    var kernel = WasmModule.Parse(linked);
    string version = Convert.ToHexStringLower(SHA256.HashData(linked))[..12];
    int changes = 0;
    foreach (var data in kernel.Data)
    {
        if (!linked.AsSpan().Overlaps(data.Data.Span, out int offset)) continue;
        var bytes = linked.AsSpan(offset, data.Data.Length);
        while (bytes.IndexOf(original) is int at && at >= 0)
        {
            Encoding.ASCII.GetBytes(version, bytes[(at + 1)..]);
            bytes = bytes[(at + original.Length)..];
            changes++;
        }
    }
    if (changes == 0) throw new InvalidDataException("Kernel build number not found in the data segments");
    return kernel;
}

static long MessagePage(WasmModule input)
{
    if (Constant(input, "kw_abi_version", 0x41) != KernelCpu.AbiVersion)
        throw new InvalidDataException("The engine and the kernel use different CPU ABIs");
    long words = Constant(input, KernelCpu.ImportModule + "_words", 0x42);
    int end = input.Exports.Single(e => e.Name == "_end" && e.Kind == ExternalKind.Global).Index;
    if (words <= 0 || words > input.Globals[end - input.ImportedGlobalCount].Init.Value - 4096)
        throw new InvalidDataException("Unexpected kernel module message page");
    return words;
}

static long Constant(WasmModule kernel, string name, byte opcode)
{
    var export = kernel.Exports.Single(e => e.Name == name && e.Kind == ExternalKind.Function);
    var code = new InstructionReader(kernel.Bodies[export.Index - kernel.ImportedFunctionCount].Code.Span);
    if (!code.Read(out var value) || value.Opcode != opcode || !code.Read(out var end) || end.Opcode != 0x0b || !code.EndOfCode)
        throw new InvalidDataException($"Expected a constant export {name}");
    return value.Imm;
}

static (string Output, List<Assembly> Libraries) ReadOptions(string[] args)
{
    const string usage = "Usage: KernelModules [--standard | --module FILE.dll ...] [--output DIR]";
    string? standard = null;
    string? directory = null;
    var libraries = new List<Assembly>();
    for (int i = 0; i < args.Length; i++)
    {
        switch (args[i])
        {
            case "--standard" or "--cpu-only" when standard is null && libraries.Count == 0:
                standard = args[i][2..];
                break;
            case "--module" when standard is null && i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal):
                libraries.Add(AssemblyLoadContext.Default.LoadFromAssemblyPath(Path.GetFullPath(args[++i])));
                break;
            case "--output" when directory is null && i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal):
                directory = args[++i];
                break;
            default:
                throw new ArgumentException(usage);
        }
    }
    if (standard is null && libraries.Count == 0) libraries.Add(typeof(Example).Assembly);
    string output = Path.GetFullPath(directory ?? Path.Combine("artifacts/kernel-modules", standard ?? ""));
    return (output, libraries);
}

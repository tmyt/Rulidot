using System.Globalization;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using Rulidot.Host;
using Rulidot.Networking;
using Rulidot.Runtime.Execution;

namespace Rulidot.Test;

/// <summary>The standard CPU, input and network modules and the optional procfs module.</summary>
public class KernelModuleTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static (string Modules, string Stock) KernelsOrSkip(bool proc)
    {
        Assert.SkipUnless(LinearMemory.IsGuardSupported, "The saved kernels need guarded memory");
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            string stock = Path.Combine(dir.FullName, "kernel", "unkernel.wasm");
            if (!File.Exists(stock)) continue;
            string extra = Path.Combine(dir.FullName, "artifacts", "kernel-modules", "unkernel");
            Assert.SkipUnless(!proc || File.Exists(KernelAssembly.GetPath(extra)),
                "Build the procfs module with dotnet run --project eng/kernel-modules -c Release");
            return (extra, stock);
        }
        Assert.Skip("The repository kernel was not found");
        return default;
    }

    private static void CheckBindings(string path, int cpus, bool proc)
    {
        string assembly = cpus == 1 ? KernelAssembly.GetPath(path) : KernelAssembly.GetSmpPath(path);
        string? modules = KernelAssembly.ModuleSources(Path.Combine(AppContext.BaseDirectory, "Rulidot.Kernel.Modules.dll"));
        Assert.NotNull(modules);
        Assert.Equal(modules, KernelAssembly.ModuleSources(assembly));
        Assert.NotEqual(modules, KernelAssembly.CpuSources(assembly));
        var kernel = KernelHost.KeptModule(assembly);
        Assert.NotNull(kernel);
        Assert.DoesNotContain(kernel.FunctionImports, f => f.Module == "kw_emu");
        Assert.DoesNotContain(kernel.Exports, e => e.Name.StartsWith("kw_emu_", StringComparison.Ordinal));
        Assert.DoesNotContain(kernel.FunctionNames.Values, n => n.StartsWith("kw_emu_", StringComparison.Ordinal));
        Assert.Equal(15, kernel.FunctionImports.Count(f => f.Module == "rulidot_cpu"));
        Assert.Contains(kernel.FunctionImports, f => f.Module == "rulidot_cpu" && f.Name == "Run");
        Assert.DoesNotContain(kernel.FunctionNames.Values, n => n.StartsWith("kwinput_", StringComparison.Ordinal));
        foreach (string call in new[] { "Init", "Change", "Interrupt" })
            Assert.Contains(kernel.FunctionImports, f => f.Module == "rulidot_input" && f.Name == call);
        foreach (string call in new[] { "Init", "Up", "Down", "Interrupt", "Poll", "Transmit", "Drain" })
            Assert.Contains(kernel.FunctionImports, f => f.Module == "rulidot_net" && f.Name == call);
        Assert.DoesNotContain(kernel.FunctionImports, f => f.Name.StartsWith("wasm_driver_net_", StringComparison.Ordinal));
        foreach (string relay in new[] { "probe", "pending", "batch", "fill", "send", "sendv" })
            Assert.DoesNotContain(kernel.Exports, e => e.Name == "rulidot_net_" + relay);
        foreach (string operation in new[] { "allocate_skb", "gro", "head", "fragment" })
            Assert.Contains(kernel.Exports, e => e.Name == "rulidot_net_" + operation);
        var initrd = KernelHost.GetBundledBoot(kernel).Initrd;
        Assert.NotNull(initrd);
        foreach (string name in new[] { "Rulidot keyboard", "Rulidot mouse", "Rulidot tablet" })
        {
            byte[] label = System.Text.Encoding.UTF8.GetBytes($"Identifier \"{name}\"");
            Assert.True(initrd.AsSpan().IndexOf(label) >= 0, $"Missing X.Org identifier for {name}");
        }
        Assert.Equal(proc, kernel.FunctionImports.Any(f => f.Module == "rulidot_modules"));
        foreach (string module in new[] { "rulidot_cpu", "rulidot_input", "rulidot_net" })
        foreach (string suffix in new[] { "words", "option", "text", "close" })
            Assert.Contains(kernel.Exports, e => e.Name == $"{module}_{suffix}");

        using var pe = new PEReader(File.OpenRead(assembly));
        var md = pe.GetMetadataReader();
        string[] types = [.. md.TypeDefinitions.Select(h => md.GetString(md.GetTypeDefinition(h).Name))];
        Assert.Contains("KernelCpu", types);
        Assert.DoesNotContain("KwEmu", types);
        Assert.Contains("InputImports", types);
        Assert.Contains("RulidotNetDriver", types);
        Assert.Contains("RulidotInputDriver", types);
        Assert.Equal(proc, types.Contains("Hooks"));
        Assert.Equal(proc, types.Contains("Example"));
        Assert.DoesNotContain(md.AssemblyReferences, h => md.GetString(md.GetAssemblyReference(h).Name)
            is "KernelBindings" or "Rulidot.Kernel.Cpu" or "Rulidot.Kernel.CpuModule" or "Rulidot.Kernel.Modules"
            or "Rulidot.Kernel.Hooks" or "Rulidot.Kernel.Samples");
    }

    private static async Task<string> ReadAsync(LinuxMachine machine, string command)
    {
        var result = await machine.ExecuteAsync("sh", ["-c", command], cancellationToken: Token);
        Assert.True(result.ExitCode == 0, result.StandardError);
        return result.StandardOutput;
    }

    private static async Task<long> ClockAsync(LinuxMachine machine)
    {
        string value = await ReadAsync(machine, "cat /proc/rulidot_clock");
        const string prefix = "monotonic_ns ";
        Assert.StartsWith(prefix, value);
        return long.Parse(value.AsSpan(prefix.Length), CultureInfo.InvariantCulture);
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(2, true)]
    [InlineData(1, false)]
    [InlineData(2, false)]
    public async Task CpuModuleRunsWithoutProcfsModule(int cpus, bool saved)
    {
        var (_, stock) = KernelsOrSkip(proc: false);
        if (saved) CheckBindings(stock, cpus, proc: false);
        using var network = new NetStack();
        await using var machine = LinuxMachine.Create(new LinuxMachineOptions
        {
            KernelPath = stock, UseKernelAssembly = saved, MemoryMiB = 128, Cpus = cpus, CpuEngine = GuestCpuEngine.Interpreter,
            Hypervisor = GuestCpuHypervisor.Off, Network = network,
        });
        await machine.StartAsync(Token);
        Assert.Equal("aarch64\n500500\n", await ReadAsync(machine,
            "test ! -e /proc/rulidot_clock && uname -m && seq 1 1000 | awk '{ s += $1 } END { print s }'"));
        Assert.Equal(cpus, machine.CpusStarted);
        Assert.Equal(saved, machine.GuestCpuIsOfTheKernelsAssembly);
        await ReadAsync(machine, "ping -c 1 -W 3 10.0.2.2");
        Assert.True(network.Statistics.FramesToGuest > 0);
        Assert.Null(machine.Input);
        Assert.Equal("", await ReadAsync(machine, "test ! -e /dev/input/event0"));
        Assert.Contains("interpreter alone", machine.GuestCodeRunner);
        var counters = machine.GuestCpuCounters!;
        Assert.True(counters["runs"] > 0);
        Assert.Equal(0, counters["blocks"]);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task ProcFilesRunInTheSavedKernelAndSurviveRestore(int cpus)
    {
        var (modules, stockKernel) = KernelsOrSkip(proc: true);
        CheckBindings(modules, cpus, proc: true);
        var options = new LinuxMachineOptions { KernelPath = modules, MemoryMiB = 128, Cpus = cpus };
        const string hello = "Hello from a C# kernel module!\n";
        KernelSnapshot snapshot;
        long before;
        await using (var machine = LinuxMachine.Create(options))
        {
            await machine.StartAsync(Token);
            Assert.True(machine.Timings!.Precompiled);
            Assert.True(machine.GuestCpuIsOfTheKernelsAssembly);
            Assert.StartsWith("Linux version ", await ReadAsync(machine, "cat /proc/version"));
            Assert.Equal(cpus, machine.CpusStarted);
            Assert.Equal("1\n", await ReadAsync(machine, "dmesg | grep -Fc 'Rulidot C# example initialized'"));
            Assert.Equal("444\n", await ReadAsync(machine, "stat -c %a /proc/rulidot_hello"));
            Assert.Equal(hello, await ReadAsync(machine, "dd if=/proc/rulidot_hello bs=1 2>/dev/null"));
            before = await ClockAsync(machine);
            Assert.True(before > 0);
            snapshot = await machine.SnapshotAsync(new SnapshotOptions { Stop = true }, Token);
        }

        await using (var restored = LinuxMachine.Create(options with { Restore = snapshot }))
        {
            await restored.StartAsync(Token);
            Assert.True(await ClockAsync(restored) > before);
            Assert.Equal("1\n", await ReadAsync(restored, "dmesg | grep -Fc 'Rulidot C# example initialized'"));
            Assert.Equal(hello, await ReadAsync(restored, "cat /proc/rulidot_hello"));
        }

        // Its Linux function table has more entries. The stock kernel must reject this snapshot.
        await using var stock = LinuxMachine.Create(options with { KernelPath = stockKernel, Restore = snapshot });
        var error = await Assert.ThrowsAsync<SnapshotException>(() => stock.StartAsync(Token));
        Assert.Contains("another kernel build", error.Message);
    }
}

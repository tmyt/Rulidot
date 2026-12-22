using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using Rulidot.Host;
using Rulidot.Runtime.Compilation;
using Rulidot.Runtime.Execution;
using Rulidot.Runtime.Wasm;

namespace Rulidot.Test;

/// <summary>The kernel compiled to CIL ahead of time (<see cref="KernelAssembly"/>) and the repository's kernel/.</summary>
public class KernelAssemblyTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private const string Workload = "seq 1 3000 | awk '{ s += $1 * $1 } END { print s }'; uname -m";

    private static string KernelOrSkip()
    {
        string? kernel = LinuxMachine.FindKernel();
        Assert.SkipWhen(kernel is null, "unkernel.wasm was not found (the repository's kernel/unkernel.wasm)");
        return kernel;
    }

    [Fact]
    public async Task ASavedAssemblyBootsInsteadOfCompiling()
    {
        Assert.SkipUnless(LinearMemory.IsGuardSupported, "address space cannot be reserved here");
        string dir = CreateDirectory();
        try
        {
            string kernelPath = Path.Combine(dir, "unkernel.wasm");
            File.Copy(KernelOrSkip(), kernelPath);
            var kernel = WasmModule.Parse(File.ReadAllBytes(kernelPath));
            string assembly = KernelAssembly.GetPath(kernelPath);
            Assert.Equal(KernelAssemblyStatus.Missing, KernelAssembly.Check(kernel, assembly));

            await KernelAssembly.SaveAsync(kernel, assembly, cancellationToken: Token);

            Assert.Equal(KernelAssemblyStatus.Current, KernelAssembly.Check(kernel, assembly));
            Assert.Equal(assembly, KernelAssembly.Find(kernel, kernelPath));
            Assert.Equal(KernelAssemblyStatus.OtherMemory, KernelAssembly.Check(kernel, assembly, guardedMemory: false));
            var other = WasmModule.Parse(new byte[] { 0x00, 0x61, 0x73, 0x6d, 0x01, 0x00, 0x00, 0x00 });
            Assert.Equal(KernelAssemblyStatus.Stale, KernelAssembly.Check(other, assembly));

            // The JIT compiles this assembly's methods: the kernel's huge functions are split in it
            Assert.True(KernelAssembly.IsSplit(assembly));
            using (var pe = new PEReader(File.OpenRead(assembly)))
            {
                var md = pe.GetMetadataReader();
                // (a function of Linux that is too large as one method)
                Assert.Contains(md.MethodDefinitions, h => md.GetString(md.GetMethodDefinition(h).Name).StartsWith("ZSTD_decompressBlock_internal$region", StringComparison.Ordinal));
            }

            await using var m = LinuxMachine.Create(new LinuxMachineOptions { KernelPath = kernelPath, MemoryMiB = 128, CpuEngine = GuestCpuEngine.Interpreter });
            await m.StartAsync(Token);
            Assert.True(m.Timings!.Precompiled);
            var r = await m.ExecuteAsync("sh", ["-c", Workload], new GuestProcessOptions { Timeout = TimeSpan.FromMinutes(3) }, Token);
            Assert.Equal(0, r.ExitCode);
            Assert.Equal("9004500500\naarch64\n", r.StandardOutput);

            // A kernel with its functions whole is not what the assembly holds: it is compiled
            await using (var whole = LinuxMachine.Create(new LinuxMachineOptions { KernelPath = kernelPath, MemoryMiB = 128, CpuEngine = GuestCpuEngine.Interpreter, SplitKernelFunctions = false }))
            {
                await whole.StartAsync(Token);
                Assert.False(whole.Timings!.Precompiled);
            }

            // Saved again with its functions whole, the assembly serves that too. On a copy of the two files: the
            // process has loaded the first assembly by now, and Windows does not replace the file of one
            string wholeKernelPath = Path.Combine(Directory.CreateDirectory(Path.Combine(dir, "whole")).FullName, "unkernel.wasm");
            string wholeAssembly = KernelAssembly.GetPath(wholeKernelPath);
            File.Copy(kernelPath, wholeKernelPath);
            File.Copy(assembly, wholeAssembly);
            await KernelAssembly.SaveAsync(kernel, wholeAssembly, splitFunctions: false, cancellationToken: Token);
            Assert.Equal(KernelAssemblyStatus.Current, KernelAssembly.Check(kernel, wholeAssembly));
            Assert.False(KernelAssembly.IsSplit(wholeAssembly));
            await using (var whole = LinuxMachine.Create(new LinuxMachineOptions { KernelPath = wholeKernelPath, MemoryMiB = 128, CpuEngine = GuestCpuEngine.Interpreter, SplitKernelFunctions = false }))
            {
                await whole.StartAsync(Token);
                Assert.True(whole.Timings!.Precompiled);
            }
        }
        finally
        {
            DeleteDirectory(dir);
        }
    }

    private const string DirectoryPrefix = "rulidot-test-assembly-";

    /// <summary>
    /// A directory for a kernel and the assembly saved next to it. Windows does not delete the file of an assembly
    /// that a process has loaded, and a kernel's load context lasts as long as the process: there a run leaves its
    /// assemblies behind, and a later run removes them.
    /// </summary>
    private static string CreateDirectory()
    {
        // Left an hour ago: not by a run that is still going on
        foreach (string left in Directory.GetDirectories(Path.GetTempPath(), DirectoryPrefix + "*"))
            if (Directory.GetCreationTimeUtc(left) < DateTime.UtcNow.AddHours(-1)) DeleteDirectory(left);
        return Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), DirectoryPrefix + Guid.NewGuid().ToString("N"))).FullName;
    }

    /// <summary>Removes the directory, or on Windows what of it the system lets go.</summary>
    private static void DeleteDirectory(string dir)
    {
        try
        {
            Directory.Delete(dir, recursive: true);
        }
        catch (Exception ex) when (OperatingSystem.IsWindows() && ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    [Fact]
    public async Task ASavedAssemblyOfTheSmpKernelBootsEveryCpu()
    {
        Assert.SkipUnless(LinearMemory.IsGuardSupported, "address space cannot be reserved here");
        string dir = CreateDirectory();
        try
        {
            string kernelPath = Path.Combine(dir, "unkernel.wasm");
            File.Copy(KernelOrSkip(), kernelPath);
            byte[] bundle = File.ReadAllBytes(kernelPath);
            byte[]? patched = KernelPatch.SmpKernelFromBundle(bundle);
            Assert.SkipWhen(patched is null, "this kernel file carries no SMP kernel");
            var smp = WasmModule.Parse(patched);

            // The SMP kernel's assembly has a place of its own next to the kernel file, beside the UP kernel's
            string assembly = KernelAssembly.GetSmpPath(kernelPath);
            Assert.Equal(Path.Combine(dir, "unkernel.smp.cil.dll"), assembly);
            Assert.Equal(Path.Combine(dir, "unkernel.cil.dll"), KernelAssembly.GetPath(kernelPath));
            Assert.Equal(KernelAssemblyStatus.Missing, KernelAssembly.Check(smp, assembly));
            await KernelAssembly.SaveAsync(smp, assembly, cancellationToken: Token);
            Assert.Equal(KernelAssemblyStatus.Current, KernelAssembly.Check(smp, assembly));
            Assert.True(KernelAssembly.IsSplit(assembly));
            // It is that kernel's and no other's
            Assert.Equal(KernelAssemblyStatus.Stale, KernelAssembly.Check(WasmModule.Parse(bundle), assembly));

            // Several CPUs: every CPU's copy of the kernel is a load of the assembly, nothing is compiled
            await using (var m = LinuxMachine.Create(new LinuxMachineOptions { KernelPath = kernelPath, MemoryMiB = 128, Cpus = 2, CpuEngine = GuestCpuEngine.Interpreter }))
            {
                await m.StartAsync(Token);
                Assert.True(m.Timings!.Precompiled);
                var r = await m.ExecuteAsync("sh", ["-c", "nproc; " + Workload], new GuestProcessOptions { Timeout = TimeSpan.FromMinutes(3) }, Token);
                Assert.Equal(0, r.ExitCode);
                Assert.Equal("2\n9004500500\naarch64\n", r.StandardOutput);
                Assert.Equal(2, m.CpusStarted);
            }
            // Both CPUs loaded the one file. No copy of it is made, as one is of a precompiled image for each CPU
            // after the first: this is CIL, which the JIT compiles for every load, and it lies next to the kernel
            Assert.Equal(["unkernel.smp.cil.dll", "unkernel.wasm"], Directory.GetFiles(dir).Select(Path.GetFileName).Order());

            // One CPU runs the UP kernel, which has no assembly here: it is compiled, the SMP kernel's is not its
            await using (var up = LinuxMachine.Create(new LinuxMachineOptions { KernelPath = kernelPath, MemoryMiB = 128, CpuEngine = GuestCpuEngine.Interpreter }))
            {
                await up.StartAsync(Token);
                Assert.False(up.Timings!.Precompiled);
                Assert.Equal(1, up.Cpus);
            }

            // And the UP kernel's assembly is not the SMP kernel's: with only that one, several CPUs compile. (In a
            // directory of its own: Windows does not delete the file of an assembly that the process has loaded)
            string upKernelPath = Path.Combine(Directory.CreateDirectory(Path.Combine(dir, "up")).FullName, "unkernel.wasm");
            File.Copy(kernelPath, upKernelPath);
            await KernelAssembly.SaveAsync(WasmModule.Parse(bundle), KernelAssembly.GetPath(upKernelPath), cancellationToken: Token);
            await using (var m = LinuxMachine.Create(new LinuxMachineOptions { KernelPath = upKernelPath, MemoryMiB = 128, Cpus = 2, CpuEngine = GuestCpuEngine.Interpreter }))
            {
                await m.StartAsync(Token);
                Assert.False(m.Timings!.Precompiled);
                Assert.Equal(2, m.Cpus);
            }
        }
        finally
        {
            DeleteDirectory(dir);
        }
    }

    [Fact]
    public void AFileThatIsNotAnAssemblyIsInvalid()
    {
        var kernel = WasmModule.Parse(File.ReadAllBytes(KernelOrSkip()));
        string bogus = Path.Combine(Path.GetTempPath(), $"rulidot-test-{Guid.NewGuid():N}.cil.dll");
        File.WriteAllText(bogus, "not an assembly");
        try
        {
            Assert.Equal(KernelAssemblyStatus.Invalid, KernelAssembly.Check(kernel, bogus));
        }
        finally
        {
            File.Delete(bogus);
        }
    }

    [Fact]
    public async Task StartupRechecksAnAssemblyReplacedAfterTheMetadataRead()
    {
        string repository = RepositoryKernelOrSkip();
        string saved = KernelAssembly.GetPath(repository);
        var kernel = WasmModule.Parse(File.ReadAllBytes(repository));
        Assert.SkipUnless(KernelAssembly.Check(kernel, saved) == KernelAssemblyStatus.Current, "Requires a current saved kernel");
        string dir = CreateDirectory();
        try
        {
            string path = Path.Combine(dir, "unkernel.wasm");
            File.Copy(repository, path);
            string candidate = KernelAssembly.GetPath(path);
            File.WriteAllText(candidate, "incomplete");
            await using var machine = LinuxMachine.Create(new LinuxMachineOptions { KernelPath = path, MemoryMiB = 128 });
            File.Copy(saved, candidate, overwrite: true);
            await machine.StartAsync(Token);
            Assert.True(machine.Timings!.Precompiled);
            Assert.True(machine.GuestCpuIsOfTheKernelsAssembly);
        }
        finally
        {
            DeleteDirectory(dir);
        }
    }

    private static string RepositoryKernelOrSkip()
    {
        string? kernelPath = null;
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null && kernelPath is null; dir = dir.Parent)
        {
            string candidate = Path.Combine(dir.FullName, "kernel", "unkernel.wasm");
            if (File.Exists(candidate)) kernelPath = candidate;
        }
        Assert.SkipWhen(kernelPath is null, "the repository's kernel/unkernel.wasm was not found");
        return kernelPath;
    }

    /// <summary>
    /// The repository's kernel/unkernel.cil.dll goes stale with any change to Rulidot.Runtime: then the kernel is
    /// compiled at start-up, as without it, until eng/update-kernel saves it again. Reported as a skip, not a failure.
    /// </summary>
    [Fact]
    public void TheRepositorysKernelAssemblyIsCurrent()
    {
        string kernelPath = RepositoryKernelOrSkip();
        var status = KernelAssembly.Check(WasmModule.Parse(File.ReadAllBytes(kernelPath)), KernelAssembly.GetPath(kernelPath));
        Assert.SkipWhen(status == KernelAssemblyStatus.Stale,
            $"kernel/unkernel.cil.dll is stale (Rulidot.Runtime changed, compiler source {WasmCompiler.CompilerSourceHash[..12]}): run eng/update-kernel to save it again");
        Assert.Equal(KernelAssemblyStatus.Current, status);
    }

    /// <summary>
    /// The repository's saved kernel assembly keeps the kernel's module (eng/update-kernel), so that a process
    /// that has the assembly linked into it starts without reading the kernel file: the kept module is known for
    /// the file's, has the initramfs, the command line and the data, and not the SMP kernel's patch. Skipped
    /// where the assembly is stale, as <see cref="TheRepositorysKernelAssemblyIsCurrent"/> is.
    /// </summary>
    [Fact]
    public void TheRepositorysKernelAssemblyKeepsTheKernelsModule()
    {
        string kernelPath = RepositoryKernelOrSkip();
        string saved = KernelAssembly.GetPath(kernelPath);
        var kernel = WasmModule.Parse(File.ReadAllBytes(kernelPath));
        Assert.SkipWhen(KernelAssembly.Check(kernel, saved) != KernelAssemblyStatus.Current, "kernel/unkernel.cil.dll is not current: run eng/update-kernel to save it again");
        var context = new System.Runtime.Loader.AssemblyLoadContext("kept kernel module", isCollectible: true);
        try
        {
            var kept = WasmCompiler.OpenKeptModule(context.LoadFromAssemblyPath(saved), out int savedFrom);
            Assert.SkipWhen(kept is null, "kernel/unkernel.cil.dll keeps no module: run eng/update-kernel to save it again");
            Assert.Equal(kernel.Length, savedFrom);
            Assert.Equal(WasmCompiler.GetIdentity(kernel), WasmCompiler.GetIdentity(kept!));
            Assert.False(kept!.HasCode);
            Assert.Equal(KernelHost.GetBundledBoot(kernel).CommandLine, KernelHost.GetBundledBoot(kept).CommandLine);
            Assert.True(KernelHost.GetBundledBoot(kernel).Initrd.AsSpan().SequenceEqual(KernelHost.GetBundledBoot(kept).Initrd));
            Assert.Equal(kernel.Data.Count, kept.Data.Count);
            for (int i = 0; i < kernel.Data.Count; i++) Assert.True(kernel.Data[i].Data.Span.SequenceEqual(kept.Data[i].Data.Span));
            Assert.NotNull(kernel.GetCustomSection(KernelPatch.SmpPatchSection));
            Assert.Null(kept.GetCustomSection(KernelPatch.SmpPatchSection));
            Assert.True(new FileInfo(saved).Length < new FileInfo(kernelPath).Length * 3 / 2);
        }
        finally
        {
            context.Unload();
        }
    }

    /// <summary>
    /// Without a kernel file a machine runs with the kernel's saved assembly alone, which keeps the kernel's
    /// module: the one beside where the file would be, of one CPU and (the SMP kernel's assembly) of two. Nothing
    /// is compiled, and where neither file is there, there is no kernel. On copies of the repository's assemblies;
    /// skipped where those are stale.
    /// </summary>
    [Fact]
    public async Task AMachineRunsWithItsSavedAssemblyAloneWhereThereIsNoKernelFile()
    {
        string repository = RepositoryKernelOrSkip();
        var kernel = WasmModule.Parse(File.ReadAllBytes(repository));
        Assert.SkipWhen(KernelAssembly.Check(kernel, KernelAssembly.GetPath(repository)) != KernelAssemblyStatus.Current, "kernel/unkernel.cil.dll is not current: run eng/update-kernel to save it again");
        Assert.SkipUnless(System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported, "a process that loads assemblies");
        string dir = CreateDirectory();
        try
        {
            string kernelPath = Path.Combine(dir, "unkernel.wasm");
            Assert.False(LinuxMachine.IsKernelThere(kernelPath));
            Assert.Throws<FileNotFoundException>(() => LinuxMachine.Create(new LinuxMachineOptions { KernelPath = kernelPath }));
            File.Copy(KernelAssembly.GetPath(repository), KernelAssembly.GetPath(kernelPath));
            Assert.True(LinuxMachine.IsKernelThere(kernelPath));
            Assert.False(File.Exists(kernelPath));

            await using (var m = LinuxMachine.Create(new LinuxMachineOptions { KernelPath = kernelPath, MemoryMiB = 128 }))
            {
                await m.StartAsync(Token);
                Assert.True(m.Timings!.Precompiled);
                var r = await m.ExecuteAsync("sh", ["-c", "nproc; " + Workload], new GuestProcessOptions { Timeout = TimeSpan.FromMinutes(3) }, Token);
                Assert.Equal(0, r.ExitCode);
                Assert.Equal("1\n9004500500\naarch64\n", r.StandardOutput);
            }
            // (a kernel whose functions are whole is not what the assembly holds, and there is nothing to compile it of)
            await using (var whole = LinuxMachine.Create(new LinuxMachineOptions { KernelPath = kernelPath, MemoryMiB = 128, SplitKernelFunctions = false }))
                await Assert.ThrowsAsync<FileNotFoundException>(() => whole.StartAsync(Token));

            string smp = KernelAssembly.GetSmpPath(repository);
            if (File.Exists(smp) && KernelPatch.SmpKernelFromBundle(File.ReadAllBytes(repository)) is { } patched
                && KernelAssembly.Check(WasmModule.Parse(patched), smp) == KernelAssemblyStatus.Current)
            {
                File.Copy(smp, KernelAssembly.GetSmpPath(kernelPath));
                await using var two = LinuxMachine.Create(new LinuxMachineOptions { KernelPath = kernelPath, MemoryMiB = 128, Cpus = 2 });
                await two.StartAsync(Token);
                Assert.True(two.Timings!.Precompiled);
                var r = await two.ExecuteAsync("nproc", [], new GuestProcessOptions { Timeout = TimeSpan.FromMinutes(3) }, Token);
                Assert.Equal("2\n", r.StandardOutput);
            }
        }
        finally
        {
            DeleteDirectory(dir);
        }
    }

    /// <summary>
    /// What a saved assembly's metadata says is noted beside the precompiled images for the next process
    /// (<see cref="KernelAssembly.Prime"/>): a note is written where the file had to be read, taken in place of
    /// reading the file where it is of the file as it is, and passed over where it is of another file or time.
    /// </summary>
    [Fact]
    public void WhatASavedAssemblySaysIsNotedForTheNextProcess()
    {
        string kernelPath = RepositoryKernelOrSkip();
        string saved = KernelAssembly.GetPath(kernelPath);
        Assert.SkipWhen(!File.Exists(saved), $"{saved} is missing");
        var kernel = WasmModule.Parse(File.ReadAllBytes(kernelPath));
        var expected = KernelAssembly.Check(kernel, saved);
        var directory = Directory.CreateTempSubdirectory("rulidot-notes-");
        try
        {
            // (copies: a file this process has not asked about yet)
            string Copy(string name)
            {
                string copy = Path.Combine(directory.FullName, name);
                File.Copy(saved, copy);
                return copy;
            }
            string notes = Path.Combine(directory.FullName, "kernels");

            // Read, and noted
            string first = Copy("first.cil.dll");
            KernelAssembly.Prime(first, notes);
            string note = Assert.Single(Directory.GetFiles(notes, "saved-*.txt"));
            string[] lines = File.ReadAllLines(note);
            Assert.Equal(7, lines.Length);
            Assert.StartsWith(first + "|", lines[1]);
            Assert.Equal(expected, KernelAssembly.Check(kernel, first));
            Assert.Equal(KernelAssembly.CpuSources(saved) ?? "", lines[5]);
            Assert.Equal(KernelAssembly.ModuleSources(saved) ?? "", lines[6]);

            // A note of the file as it is stands for the file: here one that says another kernel's ID
            string second = Copy("second.cil.dll");
            var file = new FileInfo(second);
            string key = $"{file.FullName}|{file.Length}|{file.LastWriteTimeUtc.Ticks}";
            string noteOfSecond = Path.Combine(notes, $"saved-{Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(key)))[..32]}.txt");
            File.WriteAllLines(noteOfSecond, [lines[0], key, new string('0', 64), lines[3], lines[4], lines[5], lines[6]]);
            KernelAssembly.Prime(second, notes);
            Assert.Equal(KernelAssemblyStatus.Stale, KernelAssembly.Check(kernel, second));

            // A note that is of the file at another time is passed over, and written anew
            string third = Copy("third.cil.dll");
            file = new FileInfo(third);
            key = $"{file.FullName}|{file.Length}|{file.LastWriteTimeUtc.Ticks}";
            string noteOfThird = Path.Combine(notes, $"saved-{Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(key)))[..32]}.txt");
            File.WriteAllLines(noteOfThird, [lines[0], $"{file.FullName}|{file.Length}|{file.LastWriteTimeUtc.Ticks - 1}", new string('0', 64), lines[3], lines[4], lines[5], lines[6]]);
            KernelAssembly.Prime(third, notes);
            Assert.Equal(expected, KernelAssembly.Check(kernel, third));
            Assert.Equal(key, File.ReadAllLines(noteOfThird)[1]);

            // No file, no note; and a directory that cannot be made is no error
            KernelAssembly.Prime(Path.Combine(directory.FullName, "none.cil.dll"), notes);
            Assert.Equal(3, Directory.GetFiles(notes, "saved-*.txt").Length);
            string blocked = Path.Combine(directory.FullName, "blocked");
            File.WriteAllText(blocked, "a file where the directory would be");
            KernelAssembly.Prime(Copy("fourth.cil.dll"), Path.Combine(blocked, "kernels"));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    /// <summary>
    /// What identifies a kernel file's bytes is noted beside the precompiled images for the next process
    /// (<see cref="KernelFile.Identify"/>): the bytes are hashed and a note is written where there is none of the
    /// file as it is, and the note stands for the bytes where there is one, so that a start reads of the file what
    /// it takes and no more (the kernel's code stays in the file).
    /// </summary>
    [Fact]
    public void WhatAKernelFileIsIsNotedForTheNextProcess()
    {
        string kernelPath = RepositoryKernelOrSkip();
        byte[] bytes = File.ReadAllBytes(kernelPath);
        string expected = WasmCompiler.GetCompilationId(WasmModule.Parse(bytes));
        var directory = Directory.CreateTempSubdirectory("rulidot-notes-");
        try
        {
            string notes = Path.Combine(directory.FullName, "kernels");
            string copy = Path.Combine(directory.FullName, "unkernel.wasm");
            File.Copy(kernelPath, copy);
            var file = new FileInfo(copy);
            string key = $"{file.FullName}|{file.Length}|{file.LastWriteTimeUtc.Ticks}|smp=False";
            // (a module of the same bytes that says how much of them was read)
            long read = 0;
            WasmModule Opened()
            {
                read = 0;
                return WasmModule.Open(bytes.Length, (offset, into) =>
                {
                    Interlocked.Add(ref read, into.Length);
                    bytes.AsSpan(offset, into.Length).CopyTo(into);
                });
            }

            // Hashed, and noted
            var first = WasmModule.OpenFile(copy, file.Length, file.LastWriteTimeUtc);
            KernelFile.Identify(first, key, notes);
            string note = Assert.Single(Directory.GetFiles(notes, "file-*.txt"));
            string[] lines = File.ReadAllLines(note);
            Assert.Equal(5, lines.Length);
            Assert.Equal(key, lines[1]);
            Assert.Equal(WasmCompiler.CompilerSourceHash, lines[3]);
            Assert.Equal(expected, lines[4]);
            Assert.Equal(expected, WasmCompiler.GetCompilationId(first));

            // The note stands for the bytes: a start reads the parts it takes, which are less than half of the file
            var second = Opened();
            _ = KernelHost.GetBundledBoot(second);
            long opened = read;
            KernelFile.Identify(second, key, notes);
            Assert.Equal(expected, WasmCompiler.GetCompilationId(second));
            Assert.Equal(opened, read);
            Assert.True(opened < bytes.Length / 2, $"{opened} of {bytes.Length} bytes were read");

            // A note by another build of the compiler holds for the bytes: the ID is made anew, and noted
            File.WriteAllLines(note, [lines[0], key, lines[2], "another compiler", new string('0', 64)]);
            var third = Opened();
            opened = read;
            KernelFile.Identify(third, key, notes);
            Assert.Equal(expected, WasmCompiler.GetCompilationId(third));
            Assert.Equal(opened, read);
            Assert.Equal(lines, File.ReadAllLines(note));

            // A note is believed for the file as it is (the same path, length and time), whatever the bytes are
            File.WriteAllLines(note, [lines[0], key, lines[2], lines[3], new string('0', 64)]);
            var fourth = Opened();
            KernelFile.Identify(fourth, key, notes);
            Assert.Equal(new string('0', 64), WasmCompiler.GetCompilationId(fourth));
            File.WriteAllLines(note, lines);

            // The file at another time has no note: its bytes are hashed, all of them, and it gets one
            var fifth = Opened();
            KernelFile.Identify(fifth, $"{file.FullName}|{file.Length}|{file.LastWriteTimeUtc.Ticks + 1}|smp=False", notes);
            Assert.Equal(expected, WasmCompiler.GetCompilationId(fifth));
            Assert.Equal(bytes.Length, read);
            Assert.Equal(2, Directory.GetFiles(notes, "file-*.txt").Length);

            // A note that is not one is passed over; and a directory that cannot be made is no error
            File.WriteAllText(note, "something else");
            var sixth = Opened();
            KernelFile.Identify(sixth, key, notes);
            Assert.Equal(expected, WasmCompiler.GetCompilationId(sixth));
            Assert.Equal(lines, File.ReadAllLines(note));
            string blocked = Path.Combine(directory.FullName, "blocked");
            File.WriteAllText(blocked, "a file where the directory would be");
            var seventh = Opened();
            KernelFile.Identify(seventh, key, Path.Combine(blocked, "kernels"));
            Assert.Equal(expected, WasmCompiler.GetCompilationId(seventh));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    /// <summary>
    /// The names of the kernel's functions that are found in the name section's bytes, as the few that a host asks
    /// for are, are the names its saved assembly's methods have: every function's, each asked of a module whose
    /// names nobody has parsed.
    /// </summary>
    [Fact]
    public void TheKernelsFunctionsAreFoundByTheNamesTheirMethodsHave()
    {
        string kernelPath = RepositoryKernelOrSkip();
        byte[] bytes = File.ReadAllBytes(kernelPath);
        var parsed = WasmModule.Parse(bytes);
        var table = new FunctionNames(parsed);
        // (the table, made: a compiler's)
        for (int i = 0; i < 40; i++) _ = table[i];
        var opened = WasmModule.Open(bytes);
        int found = 0;
        for (int i = 0; i < parsed.TotalFunctionCount; i += 16)
        {
            // (a few of each: the first that are asked for are found in the bytes)
            var names = new FunctionNames(opened);
            for (int j = i; j < Math.Min(i + 16, parsed.TotalFunctionCount); j++, found++) Assert.Equal(table[j], names[j]);
        }
        Assert.Equal(parsed.TotalFunctionCount, found);
        // The functions a host calls have names of their own, which are their exports' here
        var start = parsed.Exports.Single(e => e.Name == "_start");
        Assert.Equal("_start", new FunctionNames(WasmModule.Open(bytes))[start.Index]);
    }

    /// <summary>
    /// The kernel's CPU for guest code (kernel/cpu) is one with the kernel: the repository's saved assemblies hold
    /// its type, built from the sources this checkout has (eng/update-kernel puts it there), and a machine on the
    /// saved assembly runs guest code by that one.
    /// </summary>
    [Fact]
    public async Task TheRepositorysKernelAssembliesHoldTheKernelsCpu()
    {
        string kernelPath = RepositoryKernelOrSkip();
        string beside = Path.Combine(AppContext.BaseDirectory, "Rulidot.Kernel.Cpu.dll");
        string? sources = KernelAssembly.CpuSources(beside);
        Assert.True(sources is not null, "the kernel's CPU as this checkout builds it is not beside the tests");
        foreach (string assembly in new[] { KernelAssembly.GetPath(kernelPath), KernelAssembly.GetSmpPath(kernelPath) })
        {
            if (!File.Exists(assembly)) continue;
            string? held = KernelAssembly.CpuSources(assembly);
            Assert.True(held is not null, $"{Path.GetFileName(assembly)} does not hold the kernel's CPU: run eng/update-kernel");
            Assert.SkipWhen(held != sources, $"{Path.GetFileName(assembly)} holds the kernel's CPU as of other sources (kernel/cpu changed): run eng/update-kernel to put the two together again");
        }
        var status = KernelAssembly.Check(WasmModule.Parse(File.ReadAllBytes(kernelPath)), KernelAssembly.GetPath(kernelPath));
        Assert.SkipWhen(status != KernelAssemblyStatus.Current, "kernel/unkernel.cil.dll is not current: run eng/update-kernel");

        await using var machine = BootedMachine.CreateOrSkip(o => o);
        await machine.StartAsync(TestContext.Current.CancellationToken);
        var result = await machine.ExecuteAsync("sh", ["-c", "echo $((6 * 7))"], new GuestProcessOptions { Timeout = TimeSpan.FromMinutes(2) }, TestContext.Current.CancellationToken);
        Assert.Equal("42", result.StandardOutput.Trim());
        Assert.True(machine.GuestCpuIsOfTheKernelsAssembly, $"guest code ran by {machine.GuestCodeRunner}, which is not the CPU in the kernel's assembly");
    }

    /// <summary>
    /// The kernel is linked at 64 KiB and has nothing below (CONFIG_KERNEL_START), which the compiler of its code is
    /// told (<see cref="WasmCompilerOptions.UnusedLowMemory"/>): the host reads it off where the module's data
    /// begins, the active segments of the kernel of one CPU and what the SMP kernel's start function places.
    /// </summary>
    [Fact]
    public void TheKernelsLeaveTheirFirst64KiBUnused()
    {
        string kernelPath = RepositoryKernelOrSkip();
        byte[] bundle = File.ReadAllBytes(kernelPath);
        var kernel = WasmModule.Parse(bundle);
        Assert.Equal(65536ul, kernel.GetLowestDataAddress());
        Assert.Equal(65536, KernelHost.UnusedLowMemoryOf(kernel));
        byte[]? smp = KernelPatch.SmpKernelFromBundle(bundle);
        Assert.SkipWhen(smp is null, "the repository's kernel carries no SMP kernel");
        var smpKernel = WasmModule.Parse(smp);
        Assert.DoesNotContain(smpKernel.Data, d => d.Mode == SegmentMode.Active);
        Assert.Equal(65536, KernelHost.UnusedLowMemoryOf(smpKernel));
    }

    /// <summary>The same for kernel/unkernel.smp.cil.dll, the assembly of the SMP kernel that the kernel file carries.</summary>
    [Fact]
    public void TheRepositorysSmpKernelAssemblyIsCurrent()
    {
        string kernelPath = RepositoryKernelOrSkip();
        byte[]? smp = KernelPatch.SmpKernelFromBundle(File.ReadAllBytes(kernelPath));
        Assert.SkipWhen(smp is null, "the repository's kernel carries no SMP kernel");
        var status = KernelAssembly.Check(WasmModule.Parse(smp), KernelAssembly.GetSmpPath(kernelPath));
        Assert.SkipWhen(status == KernelAssemblyStatus.Missing, "kernel/unkernel.smp.cil.dll has not been saved: run eng/update-kernel");
        Assert.SkipWhen(status == KernelAssemblyStatus.Stale,
            $"kernel/unkernel.smp.cil.dll is stale (Rulidot.Runtime changed, compiler source {WasmCompiler.CompilerSourceHash[..12]}): run eng/update-kernel to save it again");
        Assert.Equal(KernelAssemblyStatus.Current, status);
    }
}

extern alias rulic;
using System.Buffers.Binary;
using System.CommandLine;
using System.Net.Sockets;
using System.Text;
using Microsoft.Win32.SafeHandles;
using Rulidot.Containers.Bundles;
using rulic::Rulidot.Containers.Cli;
using Rulidot.Containers.Registry;
using Rulidot.Containers.Sandboxes;

namespace Rulidot.Containers.Test;

/// <summary>A bundle's file, read and written, without a machine (docs/bundles.md, The file).</summary>
public sealed class BundleFileTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("rulidot-bundle-file-").FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private string Write(string name, byte[] bytes)
    {
        string path = Path.Combine(_directory, name);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private static SafeFileHandle Open(string path) => File.OpenHandle(path, FileMode.Open, FileAccess.Read);

    [Fact]
    public void AFileWithoutAFooterIsNoBundle()
    {
        string path = Write("plain", [0x7F, (byte)'E', (byte)'L', (byte)'F', .. new byte[200]]);
        using var file = Open(path);
        Assert.Null(BundleFile.Find(file));
        Assert.Equal(ExecutableKind.Elf, BundleFile.KindOf(file));
        Assert.Equal((200L + 4, -1L), BundleFile.StubOf(file));
        Assert.Null(ContainerBundle.TryOpen(path));
    }

    [Fact]
    public void TheFooterSaysWhereThePayloadIs()
    {
        var footer = new BundleFooter(BundleFile.Format, 100, 160, 20);
        string path = Write("bundle", [.. new byte[180], .. BundleFile.WriteFooter(footer)]);
        using var file = Open(path);
        Assert.Equal(footer, BundleFile.Find(file));
        Assert.Equal(100, BundleFile.StubOf(file).Length);
    }

    [Fact]
    public void AFooterThatNamesPlacesOutsideTheFileIsRefused()
    {
        string path = Write("broken", [.. new byte[100], .. BundleFile.WriteFooter(new BundleFooter(BundleFile.Format, 50, 60, 1000))]);
        using var file = Open(path);
        Assert.Throws<InvalidDataException>(() => BundleFile.Find(file));
    }

    /// <summary>A PE image of a few headers and a body, with an attribute certificate table at its end when asked for.</summary>
    private static byte[] Pe(int body, int certificate)
    {
        const int peAt = 0x80, optional = peAt + 24, directories = optional + 112;
        byte[] bytes = new byte[0x200 + body + certificate];
        bytes[0] = (byte)'M';
        bytes[1] = (byte)'Z';
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(0x3C), peAt);
        "PE\0\0"u8.CopyTo(bytes.AsSpan(peAt));
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(peAt + 20), 240);     // SizeOfOptionalHeader
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(optional), 0x20B);   // PE32+
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(directories - 4), 16); // NumberOfRvaAndSizes
        if (certificate > 0)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(directories + 32), (uint)(0x200 + body));
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(directories + 36), (uint)certificate);
            bytes.AsSpan(0x200 + body).Fill(0xCC);
        }
        return bytes;
    }

    [Fact]
    public void ASignedPeStubIsTakenWithoutItsSignature()
    {
        string path = Write("signed.exe", Pe(1000, 256));
        using var file = Open(path);
        Assert.Equal(ExecutableKind.Pe, BundleFile.KindOf(file));
        var (length, entry) = BundleFile.StubOf(file);
        Assert.Equal(0x200 + 1000, length);
        Assert.Equal(0x80 + 24 + 112 + 32, entry);
    }

    [Fact]
    public void ABundleSignedAfterItWasMadeIsFoundBeforeItsSignature()
    {
        // The stub, the payload and the footer, then a certificate table that a signing tool appended and named
        byte[] stub = Pe(1000, 0);
        var footer = new BundleFooter(BundleFile.Format, stub.Length, stub.Length + 16, 16);
        byte[] bytes = [.. stub, .. new byte[32], .. BundleFile.WriteFooter(footer), .. new byte[256]];
        int table = stub.Length + 32 + BundleFile.FooterLength;
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(0x80 + 24 + 112 + 32), (uint)table);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(0x80 + 24 + 112 + 36), 256);
        string path = Write("signed-bundle.exe", bytes);
        using var file = Open(path);
        Assert.Equal(table, BundleFile.PayloadEnd(file));
        Assert.Equal(footer, BundleFile.Find(file));
    }

    [Fact]
    public void TheMachinesListenersAreReadFromItsTcpTable()
    {
        const string table = """
              sl  local_address rem_address   st tx_queue rx_queue tr tm->when retrnsmt   uid  timeout inode
               0: 00000000:0050 00000000:0000 0A 00000000:00000000 00:00000000 00000000     0        0 120 1 0000000000000000 100 0 0 10 0
               1: 0100007F:1F90 00000000:0000 0A 00000000:00000000 00:00000000 00000000     0        0 121 1 0000000000000000 100 0 0 10 0
               2: 0100007F:8B4A 0100007F:0050 06 00000000:00000000 03:0000176D 00000000     0        0 0 3 0000000000000000
               3: 0F02000A:C350 0202000A:0050 01 00000000:00000000 00:00000000 00000000     0        0 122 1 0000000000000000 20 4 30 10 -1
            """;
        Assert.Equal([80, 8080], Sandbox.ParseListeners(table).Order());
        Assert.Empty(Sandbox.ParseListeners(""));
    }

    [Fact]
    public void MachOExecutablesAreKnown()
    {
        string path = Write("macho", [0xCF, 0xFA, 0xED, 0xFE, .. new byte[100]]);
        using var file = Open(path);
        Assert.Equal(ExecutableKind.MachO, BundleFile.KindOf(file));
    }

    [Fact]
    public async Task LayersInOneFileReadAsLayersInFilesOfTheirOwn()
    {
        byte[][] layers = [[.. Enumerable.Range(0, 5000).Select(i => (byte)i)], [.. Enumerable.Range(0, 4096).Select(i => (byte)(i * 7))], [1, 2, 3]];
        string[] paths = [.. layers.Select((l, i) => Write($"layer{i}.erofs", l))];
        long[] offsets = LayerDisk.Layout(layers.Select(l => (long)l.Length));
        Assert.Equal([0L, 8192, 12288], offsets);
        // One file: some bytes before the layers, then each at its offset
        const int start = 65536;
        byte[] one = new byte[start + offsets[^1] + layers[^1].Length + 100];
        for (int i = 0; i < layers.Length; i++) layers[i].CopyTo(one, start + offsets[i]);
        string onePath = Write("one", one);

        using var separate = new LayerDisk(paths, 1 << 20);
        var handle = Open(onePath);
        using var together = new LayerDisk([.. layers.Select((l, i) => (handle, start + offsets[i], (long)l.Length))], [handle], 1 << 20);
        Assert.Equal(separate.Capacity, together.Capacity);
        Assert.Equal(separate.Offsets, together.Offsets);
        foreach (var (offset, length) in ((long, int)[])[(0, 4096), (4096, 8192), (4000, 9000), (12288, 4096), (1 << 19, 512)])
        {
            byte[] a = new byte[length], b = new byte[length];
            await separate.ReadAsync(offset, a, TestContext.Current.CancellationToken);
            await together.ReadAsync(offset, b, TestContext.Current.CancellationToken);
            Assert.Equal(a, b);
        }
    }
}

/// <summary>A bundle's options as a run reads them: its own, the environment's, the command line's (docs/bundles.md, Arguments).</summary>
public sealed class BundleSettingsTests
{
    private static BundleManifest Manifest(BundleRuntimeOptions runtime = BundleRuntimeOptions.All, IReadOnlyList<string>? command = null, params string[] options) => new()
    {
        Name = "test",
        Image = new BundleImage { Reference = "x", Id = "sha256:0" },
        Options = options,
        Command = command,
        RuntimeOptions = runtime,
    };

    private static Func<string, string?> Environment(params (string Name, string Value)[] variables)
        => name => variables.FirstOrDefault(v => v.Name == name).Value;

    [Fact]
    public void TheRunsOptionsGoOverTheBundles()
    {
        var manifest = Manifest(BundleRuntimeOptions.All, null,
            "--publish", "8080:80", "--publish", "53:53/udp", "--env", "A=1", "--env", "C=1", "--volume", "data:/data", "--memory", "512m", "--hypervisor", "auto");
        var settings = BundleSettings.Resolve(manifest, ["--rulidot", "-e", "A=3", "-m", "2g", "-v", "other:/data/", "--", "x", "y"],
            Environment(("RULIDOT_BUNDLE_OPTIONS", "-p 9090:80 -e 'B=two words' --cpus 2"), ("RULIDOT_HYPERVISOR", "off")));

        var spec = settings.Spec;
        Assert.Equal(["x", "y"], spec.Command);
        Assert.Equal(new Dictionary<string, string> { ["A"] = "3", ["B"] = "two words", ["C"] = "1" }, spec.Environment);
        Assert.Equal([new PortBinding(53, 53, null, "udp"), new PortBinding(80, 9090)], spec.Ports.OrderBy(p => p.ContainerPort));
        Assert.Equal(2048, spec.MemoryMiB);
        Assert.Equal(2, spec.Cpus);
        Assert.Equal(ContainerMount.Volume("other", "/data/"), Assert.Single(spec.Mounts));
        // RULIDOT_HYPERVISOR over the bundle's own
        Assert.Equal(Host.GuestCpuHypervisor.Off, settings.Hypervisor);
        Assert.Null(settings.Interactive);
        Assert.Null(settings.Tty);
    }

    [Fact]
    public void EveryArgumentIsTheContainersButAFirstReservedWord()
    {
        var manifest = Manifest(BundleRuntimeOptions.All, ["default"]);
        Assert.Equal(["ls", "--rulidot", "-l"], BundleSettings.Resolve(manifest, ["ls", "--rulidot", "-l"], Environment()).Spec.Command);
        Assert.Equal(["default"], BundleSettings.Resolve(manifest, [], Environment()).Spec.Command);
        // Options and no arguments, or no -- at all: the bundle's command
        Assert.Equal(["default"], BundleSettings.Resolve(manifest, ["--rulidot", "-m", "1g", "--"], Environment()).Spec.Command);
        Assert.Equal(["default"], BundleSettings.Resolve(manifest, ["--rulidot", "--info"], Environment()).Spec.Command);
        Assert.True(BundleSettings.Resolve(manifest, ["--rulidot", "--info"], Environment()).Info);
        // The word itself, as the container's first argument
        Assert.Equal(["--rulidot"], BundleSettings.Resolve(manifest, ["--rulidot", "--", "--rulidot"], Environment()).Spec.Command);
    }

    [Fact]
    public void ABundleMadeClosedTakesNoOptionsWhereItRuns()
    {
        var env = Manifest(BundleRuntimeOptions.Env);
        var settings = BundleSettings.Resolve(env, ["--rulidot", "-m", "2g"], Environment(("RULIDOT_BUNDLE_OPTIONS", "--cpus 2")));
        Assert.Equal(["--rulidot", "-m", "2g"], settings.Spec.Command);
        Assert.Equal(2, settings.Spec.Cpus);

        var none = Manifest(BundleRuntimeOptions.None);
        settings = BundleSettings.Resolve(none, ["--rulidot", "-m", "2g"], Environment(("RULIDOT_BUNDLE_OPTIONS", "--cpus 2")));
        Assert.Equal(["--rulidot", "-m", "2g"], settings.Spec.Command);
        Assert.Null(settings.Spec.Cpus);
    }

    [Fact]
    public void WhatABundleCannotDoIsRefused()
    {
        var manifest = Manifest();
        Assert.Contains("--restart", Assert.Throws<FormatException>(() => BundleSettings.Resolve(manifest, ["--rulidot", "--restart", "always"], Environment())).Message);
        Assert.Contains("--name", Assert.Throws<FormatException>(() => BundleSettings.Resolve(manifest, ["--rulidot", "--name", "x"], Environment())).Message);
        Assert.Contains("--network", Assert.Throws<FormatException>(() => BundleSettings.Resolve(manifest, ["--rulidot", "--network", "app"], Environment())).Message);
        Assert.Contains("RULIDOT_BUNDLE_OPTIONS", Assert.Throws<FormatException>(() => BundleSettings.Resolve(manifest, [], Environment(("RULIDOT_BUNDLE_OPTIONS", "--bogus")))).Message);
        Assert.Contains("--hypervisor", Assert.Throws<FormatException>(() => BundleSettings.Resolve(manifest, ["--rulidot", "--hypervisor", "fast"], Environment())).Message);
    }

    [Fact]
    public void HostPathsAreReadWhereTheBundleRuns()
    {
        string work = "./rulidot-bundle-work-" + Guid.NewGuid().ToString("N");
        var manifest = Manifest(BundleRuntimeOptions.All, null, "--volume", work + ":/work", "--mount", "type=bind,source=conf,target=/etc/app,relative-to=exe");
        // As it is made: kept as written, and nothing made
        var made = BundleSettings.Resolve(manifest, [], Environment(), validating: true).Spec.Mounts;
        Assert.Equal([work, "conf"], made.Select(m => m.Source));
        Assert.False(Directory.Exists(work));
        // As it runs: from the current directory (made, as Docker makes it), and from the executable's
        try
        {
            var run = BundleSettings.Resolve(manifest, [], Environment()).Spec.Mounts;
            Assert.Equal(Path.GetFullPath(work), run[0].Source);
            Assert.True(Directory.Exists(work));
            Assert.Equal(Path.GetFullPath("conf", Path.GetDirectoryName(System.Environment.ProcessPath)!), run[1].Source);
        }
        finally
        {
            if (Directory.Exists(work)) Directory.Delete(work);
        }
    }

    [Fact]
    public void VariablesAreTheHostsByNameAndByPattern()
    {
        System.Environment.SetEnvironmentVariable("RULIDOT_BUNDLE_TEST_ONE", "1");
        System.Environment.SetEnvironmentVariable("RULIDOT_BUNDLE_TEST_TWO", "2");
        try
        {
            var manifest = Manifest(BundleRuntimeOptions.All, null, "--env", "RULIDOT_BUNDLE_TEST_ONE", "--env", "RULIDOT_BUNDLE_TEST_T*", "--env", "MISSING_ONE");
            var env = BundleSettings.Resolve(manifest, [], Environment()).Spec.Environment;
            Assert.Equal(new Dictionary<string, string> { ["RULIDOT_BUNDLE_TEST_ONE"] = "1", ["RULIDOT_BUNDLE_TEST_TWO"] = "2" }, env);
            // * is every variable but those that mean something else in the guest
            var all = BundleSettings.Resolve(Manifest(BundleRuntimeOptions.All, null, "--env", "*"), [], Environment()).Spec.Environment;
            Assert.DoesNotContain("PATH", all.Keys);
            Assert.DoesNotContain("RULIDOT_BUNDLE_TEST_ONE", all.Keys);
        }
        finally
        {
            System.Environment.SetEnvironmentVariable("RULIDOT_BUNDLE_TEST_ONE", null);
            System.Environment.SetEnvironmentVariable("RULIDOT_BUNDLE_TEST_TWO", null);
        }
    }

    [Fact]
    public void TemplatesAreOffUnlessTheBundleOrTheRunAsksForThem()
    {
        Assert.False(BundleSettings.Resolve(Manifest(), [], Environment()).Templates);
        Assert.True(BundleSettings.Resolve(Manifest(BundleRuntimeOptions.All, null, "--templates"), [], Environment()).Templates);
        Assert.True(BundleSettings.Resolve(Manifest(), [], Environment(("RULIDOT_BUNDLE_OPTIONS", "--templates"))).Templates);
        Assert.True(BundleSettings.Resolve(Manifest(), ["--rulidot", "--templates"], Environment()).Templates);
        // A run's over the bundle's, either way
        Assert.False(BundleSettings.Resolve(Manifest(BundleRuntimeOptions.All, null, "--templates"), ["--rulidot", "--templates=false"], Environment()).Templates);
        Assert.False(BundleSettings.Resolve(Manifest(BundleRuntimeOptions.All, null, "--templates"), [], Environment(("RULIDOT_BUNDLE_OPTIONS", "--templates=false"))).Templates);
        // (an option the bundle did not give is not a run's to unset)
        Assert.True(BundleSettings.Resolve(Manifest(BundleRuntimeOptions.All, null, "--templates"), ["--rulidot", "-m", "1g"], Environment()).Templates);
    }

    [Fact]
    public void WhatTheBundleTakesOfTheHostIsItsOwnBindsAndVariables()
    {
        var manifest = Manifest(BundleRuntimeOptions.All, null, "-v", "..:/data", "-v", "./foo:/foo", "-v", "kept:/kept", "--tmpfs", "/t",
            "--mount", "type=bind,source=conf,target=/conf,readonly,relative-to=exe", "-e", "RULIDOT_UNSET_TEST_*", "-e", "RULIDOT_UNSET_TEST", "-e", "A=1");
        var settings = BundleSettings.Resolve(manifest, [], Environment(), createMissing: false);
        Assert.Equal(["..:/data", "./foo:/foo", "type=bind,source=conf,target=/conf,readonly,relative-to=exe", "RULIDOT_UNSET_TEST_*", "RULIDOT_UNSET_TEST"],
            settings.HostAccess.Select(a => a.Written));
        Assert.Equal(Path.GetFullPath(".."), settings.HostAccess[0].Mount!.Source);
        // (nothing was made: ./foo is to be made only once it is allowed)
        Assert.False(Directory.Exists("foo"));
        // At a run: the host path now, at a glance; as the bundle is made: as written
        Assert.Equal($"{Path.GetFullPath("..")} -> /data (read-write)", settings.HostAccess[0].Describe(atRun: true));
        Assert.Equal($"{Path.GetFullPath("foo")} -> /foo (read-write, will be created)", settings.HostAccess[1].Describe(atRun: true));
        Assert.EndsWith("-> /conf (read-only, will be created)", settings.HostAccess[2].Describe(atRun: true));
        Assert.Equal("env RULIDOT_UNSET_TEST_* (none set)", settings.HostAccess[3].Describe(atRun: true));
        Assert.Equal("env RULIDOT_UNSET_TEST (not set)", settings.HostAccess[4].Describe(atRun: true));
        Assert.Equal(".. -> /data (read-write)", settings.HostAccess[0].Describe(atRun: false));
        Assert.Equal("conf -> /conf (read-only)", settings.HostAccess[2].Describe(atRun: false));
        Assert.Equal("env RULIDOT_UNSET_TEST_*", settings.HostAccess[3].Describe(atRun: false));
        // The variables there are, by name only
        Assert.Equal("env HOME", new BundleHostAccess("HOME", null, ["HOME"]).Describe(atRun: true));
        Assert.Equal("env AWS_* (AWS_REGION, AWS_PROFILE)", new BundleHostAccess("AWS_*", null, ["AWS_REGION", "AWS_PROFILE"]).Describe(atRun: true));
        Assert.False(settings.AllowHostAccess);
    }

    [Fact]
    public void WhatTheRunGivesIsNotTheBundlesToAskFor()
    {
        var manifest = Manifest(BundleRuntimeOptions.All, null, "-v", "..:/data", "-v", "./foo:/foo", "-e", "TOKEN", "--allow-host-access");
        // The run's own binds and variables are its own; one on the bundle's target, or a value for its variable, replaces the bundle's
        var settings = BundleSettings.Resolve(manifest, ["--rulidot", "-v", ".:/mine", "-v", "vol:/data", "-e", "TOKEN=given"], Environment(), createMissing: false);
        Assert.Equal(["./foo:/foo"], settings.HostAccess.Select(a => a.Written));
        // A bundle cannot allow itself; the run can
        Assert.False(settings.AllowHostAccess);
        Assert.True(BundleSettings.Resolve(manifest, ["--rulidot", "--allow-host-access"], Environment(), createMissing: false).AllowHostAccess);
        Assert.True(BundleSettings.Resolve(manifest, [], Environment(("RULIDOT_BUNDLE_OPTIONS", "--allow-host-access")), createMissing: false).AllowHostAccess);
    }

    [Fact]
    public void PortsCanBeWhatTheContainerListensOn()
    {
        var settings = BundleSettings.Resolve(Manifest(BundleRuntimeOptions.All, null, "-p", "auto", "-p", "8080:80"), [], Environment());
        Assert.Equal(System.Net.IPAddress.Loopback, settings.PublishListening);
        Assert.Equal([new PortBinding(80, 8080)], settings.Spec.Ports);
        Assert.Equal(System.Net.IPAddress.Any, BundleSettings.Resolve(Manifest(BundleRuntimeOptions.All, null, "-p", "auto:0.0.0.0"), [], Environment()).PublishListening);
        Assert.Null(BundleSettings.Resolve(Manifest(), [], Environment()).PublishListening);
        Assert.Throws<FormatException>(() => BundleSettings.Resolve(Manifest(BundleRuntimeOptions.All, null, "-p", "auto:nowhere"), [], Environment()));
    }

    [Fact]
    public void AnEntrypointOfSeveralWordsIsAJsonArray()
    {
        var settings = BundleSettings.Resolve(Manifest(BundleRuntimeOptions.All, null, "--entrypoint", """["git", "-c", "safe.directory=*"]"""), ["status"], Environment());
        Assert.Equal(["git", "-c", "safe.directory=*"], settings.Spec.Entrypoint);
        Assert.Equal(["status"], settings.Spec.Command);
        Assert.Equal(["sh"], BundleSettings.Resolve(Manifest(BundleRuntimeOptions.All, null, "--entrypoint", "sh"), [], Environment()).Spec.Entrypoint);
    }

    [Fact]
    public void TheEnvironmentsOptionsAreSplitAsAShellSplitsThem()
    {
        Assert.Equal(["-v", @"C:\data:/data", "-e", "A=b c", "-e", "D='e'"], BundleSettings.SplitCommandLine(@"-v C:\data:/data  -e 'A=b c' -e ""D='e'"""));
        Assert.Throws<FormatException>(() => BundleSettings.SplitCommandLine("-e 'A"));
    }

    [Fact]
    public void TheOptionsABundleIsMadeWithAreKeptAsTheyWereWritten()
    {
        var flags = new ContainerFlags { Bundle = true };
        var command = flags.AddTo(new Command("bundle"), detachable: false);
        var parse = command.Parse(["nginx", "-p", "8080:80", "-e", "A=1", "--env", "B", "-v", ".:/work", "-i=false", "-t", "--name", "web", "--", "-g", "x"]);
        Assert.Empty(parse.Errors);
        var words = BundleCommands.Serialize(parse, [.. flags.ContainerOptions]);
        // (in the order they were written)
        Assert.Equal(["--publish", "8080:80", "--env", "A=1", "--env", "B", "--volume", ".:/work", "--interactive=false", "--tty"], words);
        Assert.Equal(["-g", "x"], parse.GetValue(flags.Command)!);

        var settings = BundleSettings.Resolve(Manifest(BundleRuntimeOptions.All, null, [.. words]), [], Environment(), validating: true);
        Assert.False(settings.Interactive);
        Assert.True(settings.Tty);
        Assert.Equal(".", Assert.Single(settings.Spec.Mounts).Source);
    }
}

/// <summary>
/// Bundles made of <see cref="TestImage"/> and run in this process's machines (skipped without the kernel): the
/// image's layers read from the bundle's own file. The stub is rulic's application host beside the tests: it is never
/// run here.
/// </summary>
public sealed class BundleTests : IAsyncLifetime
{
    private readonly string _directory = Directory.CreateTempSubdirectory("rulidot-bundle-test-").FullName;
    private readonly FakeRegistry _registry = new();
    private ContainerEngine _engine = null!;

    private string Store => Path.Combine(_directory, "store");
    private string Cache => Path.Combine(_directory, "cache");
    private string Data => Path.Combine(_directory, "data");
    private static string Stub => TestImage.Helper.FileName;
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        Assert.SkipWhen(LinuxMachine.FindKernel() is null, "unkernel.wasm was not found (kernel/unkernel.wasm, or run eng/fetch-unkernel)");
        (await TestImage.BuildAsync()).Push(_registry, "test/busybox", "1");
        _engine = await ContainerEngine.OpenAsync(new ContainerEngineOptions
        {
            StoreDirectory = Store,
            HttpClient = _registry.CreateClient(),
            Credentials = new NoCredentials(),
        });
        await _engine.Images.PullAsync(TestImage.Reference, cancellationToken: Token);
    }

    public async ValueTask DisposeAsync()
    {
        if (_engine is not null) await _engine.DisposeAsync();
        try { Directory.Delete(_directory, recursive: true); } catch (IOException) { }
    }

    private Task<ContainerBundle> MakeAsync(string name = "box", IReadOnlyList<string>? options = null)
        => ContainerBundle.WriteAsync(_engine, TestImage.Reference, new BundleOptions { Name = name, Options = options ?? [] }, Stub, Path.Combine(_directory, name + ".exe"), Token);

    private BundleRunOptions Run => new() { CacheDirectory = Cache, DataDirectory = Data };

    private static ContainerSpec Spec(params string[] command) => new() { Image = "", Command = command, MemoryMiB = 256 };

    /// <summary>Runs a bundle's container to its end: its exit code, standard output and standard error.</summary>
    private async Task<(int ExitCode, string Output, string Error)> RunAsync(ContainerBundle bundle, ContainerSpec spec, string? input = null, BundleRunOptions? run = null)
    {
        await using var container = await bundle.StartAsync(spec with { OpenStdin = input is not null }, run ?? Run, Token);
        var output = new MemoryStream();
        var error = new MemoryStream();
        var copies = Task.WhenAll(container.StandardOutput.CopyToAsync(output, Token), container.StandardError.CopyToAsync(error, Token));
        if (input is not null)
        {
            await container.StandardInput.WriteAsync(Encoding.UTF8.GetBytes(input), Token);
            await container.StandardInput.DisposeAsync();
        }
        var exit = await container.Exited.WaitAsync(TimeSpan.FromMinutes(2), Token);
        await copies.WaitAsync(TimeSpan.FromSeconds(10), Token);
        return (exit.ExitCode, Encoding.UTF8.GetString(output.ToArray()), Encoding.UTF8.GetString(error.ToArray()));
    }

    [Fact]
    public async Task ABundleIsItsStubThenTheImage()
    {
        var bundle = await MakeAsync(options: ["--publish", "8080:80"]);
        Assert.Equal(new FileInfo(Stub).Length, bundle.StubLength);
        Assert.Equal(await File.ReadAllBytesAsync(Stub, Token), (await File.ReadAllBytesAsync(bundle.FilePath, Token))[..(int)bundle.StubLength]);
        Assert.Equal("box", bundle.Manifest.Name);
        Assert.Equal("registry.test/test/busybox:1", bundle.Manifest.Image.Reference);
        Assert.Equal(_engine.Images.Get(TestImage.Reference).Id, bundle.Manifest.Image.Id);
        Assert.Equal(["sh"], bundle.Manifest.Image.Config.Cmd);
        Assert.Equal(2, bundle.Manifest.Layers.Count);
        Assert.Equal(["--publish", "8080:80"], bundle.Manifest.Options);
        Assert.All(bundle.Manifest.Layers, l => Assert.Equal(0, (l.Offset - bundle.Manifest.Layers[0].Offset) % LayerDisk.Alignment));
        Assert.Equal(0, bundle.Manifest.Layers[0].Offset % BundleFile.SectionAlignment);
        Assert.Empty(await bundle.VerifyAsync(Token));
        if (!OperatingSystem.IsWindows()) Assert.True(File.GetUnixFileMode(bundle.FilePath).HasFlag(UnixFileMode.UserExecute));

        // A bundle made of a bundle has the same stub
        var again = await ContainerBundle.WriteAsync(_engine, TestImage.Reference, new BundleOptions { Name = "again" }, bundle.FilePath, Path.Combine(_directory, "again"), Token);
        Assert.Equal(bundle.StubLength, again.StubLength);

        // A layer that changed is told
        using (var file = new FileStream(bundle.FilePath, FileMode.Open, FileAccess.Write))
        {
            file.Position = bundle.Manifest.Layers[1].Offset + 10;
            file.WriteByte(0xFF);
        }
        Assert.Equal([1], await bundle.VerifyAsync(Token));
    }

    [Fact]
    public async Task RunsTheContainerWithItsStreamsAndExitCode()
    {
        var bundle = await MakeAsync("Hello.World");
        var (code, output, error) = await RunAsync(bundle, Spec("sh", "-c", "echo out $FROM_IMAGE $(hostname); echo err >&2; cat; ls /etc/kept; ls /etc/removed 2>&1; exit 3"), input: "from stdin\n");
        Assert.Equal(3, code);
        // (the image's root: both layers, the second's whiteout over the first's file)
        Assert.Equal(["out image hello-world", "from stdin", "/etc/kept", "ls: /etc/removed: No such file or directory"], output.TrimEnd().Split('\n'));
        Assert.Equal("err\n", error);
        // The run's own directory is gone with it; its machine booted, and nothing else is in the cache
        Assert.Empty(Directory.EnumerateDirectories(Path.Combine(Cache, "runs")));
        Assert.False(Directory.Exists(Path.Combine(Cache, "templates")));
    }

    [Fact]
    public async Task ResumesItsMachineFromATemplateWhenAskedTo()
    {
        var bundle = await MakeAsync();
        var run = Run with { SandboxTemplates = true };
        // The first run makes the template (and the grown disk) in the cache, the second resumes it
        Assert.Equal((0, "one\n", ""), await RunAsync(bundle, Spec("echo", "one"), run: run));
        string templates = Path.Combine(Cache, "templates");
        Assert.Single(Directory.EnumerateFiles(templates, "*.kwsnap"));
        Assert.Single(Directory.EnumerateFiles(templates, "disk-*.kwsparse"));
        var written = File.GetLastWriteTimeUtc(Directory.EnumerateFiles(templates, "*.kwsnap").Single());
        Assert.Equal((0, "two\n", ""), await RunAsync(bundle, Spec("echo", "two"), run: run));
        Assert.Equal(written, File.GetLastWriteTimeUtc(Directory.EnumerateFiles(templates, "*.kwsnap").Single()));
        Assert.Empty(Directory.EnumerateDirectories(Path.Combine(Cache, "runs")));
    }

    [Fact]
    public async Task KeepsVolumesInItsDataDirectoryAndMountsHostDirectories()
    {
        var bundle = await MakeAsync();
        string host = Directory.CreateDirectory(Path.Combine(_directory, "host")).FullName;
        await File.WriteAllTextAsync(Path.Combine(host, "note"), "from the host\n", Token);
        var spec = Spec("sh", "-c", "cat /work/note; cat /keep/count 2>/dev/null || echo none; echo kept >> /keep/count; echo out > /work/written; echo > /anonymous/x")
            with { Mounts = [ContainerMount.Bind(host, "/work"), ContainerMount.Volume("keep", "/keep"), ContainerMount.Volume(null, "/anonymous")] };

        var first = await RunAsync(bundle, spec);
        Assert.Equal((0, "from the host\nnone\n"), (first.ExitCode, first.Output));
        var second = await RunAsync(bundle, spec);
        Assert.Equal((0, "from the host\nkept\n"), (second.ExitCode, second.Output));
        Assert.Equal("out\n", await File.ReadAllTextAsync(Path.Combine(host, "written"), Token));
        Assert.True(File.Exists(Path.Combine(Data, "volumes", "keep", "volume.img")));
        Assert.Single(Directory.EnumerateDirectories(Path.Combine(Data, "volumes")));
    }

    [Fact]
    public async Task PublishesPortsAndStops()
    {
        var bundle = await MakeAsync();
        await using var container = await bundle.StartAsync(Spec("nc", "-lk", "-p", "8080", "-e", "echo", "hello from the bundle")
            with { Ports = [new PortBinding(8080, 0, "127.0.0.1")] }, Run, Token);
        var port = Assert.Single(container.Ports);
        Assert.Equal((8080, "tcp", "127.0.0.1", 0), (port.ContainerPort, port.Protocol, port.HostIp, port.RequestedHostPort));
        string reply = "";
        for (int attempt = 0; attempt < 50 && reply.Length == 0; attempt++)
        {
            try
            {
                using var client = new TcpClient();
                await client.ConnectAsync("127.0.0.1", port.HostPort, Token);
                using var reader = new StreamReader(client.GetStream());
                reply = await reader.ReadLineAsync(Token) ?? "";
            }
            catch (IOException) { }
            catch (SocketException) { }
            if (reply.Length == 0) await Task.Delay(100, Token);
        }
        Assert.Equal("hello from the bundle", reply);

        // Its stop signal, then SIGKILL after the time
        await container.StopAsync(TimeSpan.FromSeconds(1), Token);
        var exit = await container.Exited.WaitAsync(TimeSpan.FromSeconds(30), Token);
        Assert.Contains(exit.ExitCode, (int[])[128 + 15, 128 + 9]);
    }

    [Fact]
    public async Task PublishesWhatTheContainerListensOnAsItListens()
    {
        var bundle = await MakeAsync();
        var changes = new System.Collections.Concurrent.BlockingCollection<(BundlePort Port, bool Published)>();
        // A server that comes up after a while, answers once, and goes away
        await using var container = await bundle.StartAsync(Spec("sh", "-c", "sleep 0.5; nc -l -p 8081 -e echo hello once; sleep 30"),
            Run with { PublishListening = System.Net.IPAddress.Loopback, ListeningChanged = (port, published) => changes.Add((port, published)) }, Token);
        Assert.Empty(container.Ports);

        Assert.True(changes.TryTake(out var opened, 30_000, Token));
        Assert.True(opened.Published);
        Assert.Equal((8081, "tcp", "127.0.0.1"), (opened.Port.ContainerPort, opened.Port.Protocol, opened.Port.HostIp));
        Assert.Equal(opened.Port, Assert.Single(container.Ports));
        using (var client = new TcpClient())
        {
            await client.ConnectAsync("127.0.0.1", opened.Port.HostPort, Token);
            using var reader = new StreamReader(client.GetStream());
            Assert.Equal("hello once", await reader.ReadLineAsync(Token));
        }

        Assert.True(changes.TryTake(out var closed, 30_000, Token));
        Assert.Equal((opened.Port, false), closed);
        Assert.Empty(container.Ports);
        await Assert.ThrowsAnyAsync<SocketException>(async () =>
        {
            using var client = new TcpClient();
            await client.ConnectAsync("127.0.0.1", opened.Port.HostPort, Token);
        });
    }

    [Fact]
    public async Task AVolumeIsOneRunsAtATime()
    {
        var bundle = await MakeAsync();
        var spec = Spec("sleep", "30") with { Mounts = [ContainerMount.Volume("only", "/only")] };
        await using var first = await bundle.StartAsync(spec, Run, Token);
        await Assert.ThrowsAsync<VolumeInUseException>(() => bundle.StartAsync(spec, Run, Token));
        // The failed start left nothing behind but the running one's directory
        Assert.Single(Directory.EnumerateDirectories(Path.Combine(Cache, "runs")));
    }
}

/// <summary>A run's consent to what the bundle takes of the host (docs/bundles.md, Mounts), without a machine.</summary>
public sealed class BundleConsentTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("rulidot-bundle-consent-").FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private string Users => Path.Combine(_directory, "user");

    /// <summary>A bundle's file of a stub that is no program and a layer that is no image, with these options: enough to be opened.</summary>
    private ContainerBundle Make(string name, params string[] options)
    {
        byte[] stub = [0x7F, (byte)'E', (byte)'L', (byte)'F', .. new byte[60]];
        byte[] layer = new byte[4096];
        var manifest = new BundleManifest
        {
            Name = name,
            Image = new BundleImage { Reference = "registry.test/x:1", Id = "sha256:" + new string('0', 64) },
            Layers = [new BundleSection(stub.Length, layer.Length, "")],
            Options = options,
        };
        byte[] json = BundleJson.Write(manifest);
        int manifestAt = stub.Length + layer.Length;
        byte[] file = [.. stub, .. layer, .. json, .. new byte[(16 - json.Length % 16) % 16], .. BundleFile.WriteFooter(new BundleFooter(BundleFile.Format, stub.Length, manifestAt, json.Length))];
        string path = Path.Combine(_directory, name + ".exe");
        File.WriteAllBytes(path, file);
        return ContainerBundle.Open(path);
    }

    private static BundleSettings Settings(ContainerBundle bundle, params string[] args)
        => BundleSettings.Resolve(bundle.Manifest, args, _ => null, createMissing: false);

    private bool Check(ContainerBundle bundle, BundleSettings settings, string? answer, out string told, Func<string, string?>? environment = null)
    {
        var output = new StringWriter();
        bool allowed = BundleConsent.Check(bundle, settings, environment ?? (_ => null), answer is null ? null : new StringReader(answer + "\n"), output, Users);
        told = output.ToString();
        return allowed;
    }

    [Fact]
    public void ABundleThatTakesNothingOfTheHostIsNotAskedAbout()
    {
        var bundle = Make("quiet", "-v", "kept:/data", "-e", "A=1");
        Assert.True(Check(bundle, Settings(bundle), answer: null, out string told));
        Assert.Empty(told);
    }

    [Fact]
    public void WithoutATerminalItIsRefusedAndToldHowToAllowIt()
    {
        var bundle = Make("tool", "-v", "..:/data");
        Assert.False(Check(bundle, Settings(bundle), answer: null, out string told));
        Assert.Equal([
            "tool wants access to:",
            $"  {Path.GetFullPath("..")} -> /data (read-write)",
            "tool: not allowed (no terminal to ask). Allow with --rulidot --allow-host-access or RULIDOT_BUNDLE_ALLOW_HOST_ACCESS=1"],
            told.TrimEnd().Split(System.Environment.NewLine));
        Assert.False(File.Exists(BundleConsent.RecordPath(bundle, Users)));
        // Allowed by the run, without asking
        Assert.True(Check(bundle, Settings(bundle, "--rulidot", "--allow-host-access"), answer: null, out _));
        Assert.True(Check(bundle, Settings(bundle), answer: null, out _, name => name == "RULIDOT_BUNDLE_ALLOW_HOST_ACCESS" ? "1" : null));
    }

    [Fact]
    public void ATerminalsAnswerAllowsItOnceOrForGood()
    {
        var bundle = Make("tool", "-v", "..:/data", "-e", "TOKEN");
        Assert.False(Check(bundle, Settings(bundle), answer: "", out string told));
        Assert.Contains("Allow? [y]es, [a]lways, [N]o: ", told);
        Assert.EndsWith("tool: not allowed" + System.Environment.NewLine, told);
        Assert.False(Check(bundle, Settings(bundle), answer: "n", out _));

        Assert.True(Check(bundle, Settings(bundle), answer: "y", out _));
        Assert.False(File.Exists(BundleConsent.RecordPath(bundle, Users)));

        Assert.True(Check(bundle, Settings(bundle), answer: "always", out _));
        Assert.True(File.Exists(BundleConsent.RecordPath(bundle, Users)));
        // Remembered: no question, even without a terminal
        Assert.True(Check(bundle, Settings(bundle), answer: null, out told));
        Assert.Empty(told);
        // A bundle of the same name that asks for something else is another bundle
        var other = Make("tool", "-v", "/:/host");
        Assert.NotEqual(bundle.ManifestDigest, other.ManifestDigest);
        Assert.False(Check(other, Settings(other), answer: null, out _));
    }

    [Fact]
    public void WhatIsRememberedIsInTheUsersDirectoryNotTheBundles()
    {
        var bundle = Make("tool", "-v", ".:/work");
        string record = BundleConsent.RecordPath(bundle, Users);
        Assert.StartsWith(Path.Combine(Users, ".allowed") + Path.DirectorySeparatorChar, record);
        Assert.DoesNotContain(Path.GetDirectoryName(bundle.FilePath)! + Path.DirectorySeparatorChar + "tool.data", record);
    }
}

using System.Formats.Tar;
using System.Globalization;
using System.Net;
using System.Reflection;
using System.Text;
using Rulidot.Containers.Images;
using Rulidot.Devices;
using Rulidot.Host;
using Rulidot.Networking;

namespace Rulidot.Containers.Sandboxes;

/// <summary>How a sandbox's machine is made.</summary>
internal sealed record SandboxOptions
{
    /// <summary>The container's disk (made from the kernel's data disk template when missing).</summary>
    public required string DiskPath { get; init; }
    public long DiskSize { get; init; } = SandboxDefaults.DiskSize;
    public string? KernelPath { get; init; }
    public int MemoryMiB { get; init; } = SandboxDefaults.MemoryMiB;
    public int Cpus { get; init; } = 1;
    public bool Precompile { get; init; } = true;
    public Action<KernelPrecompileProgress>? PrecompileProgress { get; init; }
    public Action<string>? Log { get; init; }
    public GuestCpuHypervisor Hypervisor { get; init; }
    public GuestCpuHypervisorMode HypervisorMode { get; init; }

    /// <summary>The engine's templates, for the machine to resume from one instead of booting; null: it boots.</summary>
    public SandboxTemplates? Templates { get; init; }

    /// <summary>The volumes' disks, attached after the container's (wdb, wdc, ...; made from the template when missing).</summary>
    public IReadOnlyList<string> Volumes { get; init; } = [];

    /// <summary>
    /// The erofs images of the image's layers, lowest first (<see cref="ImageService.GetLayerImagesAsync"/>), attached
    /// as one disk after the volumes' for the container's root; none: the root is unpacked on the container's disk.
    /// </summary>
    public IReadOnlyList<string> Layers { get; init; } = [];

    /// <summary>
    /// The image's layers as stretches of one file instead of <see cref="Layers"/> (a bundle's, in its executable):
    /// the file and each layer's position and length in it, lowest first. Attached as <see cref="Layers"/> are.
    /// </summary>
    public (string File, IReadOnlyList<(long Position, long Length)> Layers)? LayersInFile { get; init; }

    /// <summary>The machine network's transport (owned by the sandbox); default: this machine's sockets.</summary>
    public INetworkBackend? NetworkBackend { get; init; }
}

/// <summary>A mount in the container: tmpfs, a host directory or file (bind), or a volume (by its index in <see cref="SandboxOptions.Volumes"/>).</summary>
internal sealed record SandboxMount(ContainerMountType Type, string Target, bool ReadOnly, string? HostPath = null, int Volume = -1, string? TmpfsOptions = null);

internal static class SandboxDefaults
{
    /// <summary>A container's memory when it asks for none: images like PostgreSQL need more than a bare machine's 256 MiB.</summary>
    public const int MemoryMiB = 1024;

    /// <summary>A container's disk (sparse: it takes what is written).</summary>
    public const long DiskSize = 16L << 30;

    /// <summary>
    /// The size of the disk of an image's layers where sandboxes resume from templates, whatever the layers take of
    /// it (the rest reads as zeros): a template's placeholder for that disk is of one shape then, and the images
    /// share the template.
    /// </summary>
    public const long LayersCapacity = 1L << 40;
}


/// <summary>
/// A container's Linux machine: the bundled kernel on its base root (<c>kw.root=base</c>), the container's disk at
/// <c>/data</c>, a user-mode network of its own, and the agent that makes the container's root at <c>/data/rootfs</c>
/// (the image's layers under an overlay, or unpacked there) and runs the container's processes in namespaces with
/// that root: rulidoc, rulidot-container (the c is runc's), the low-level part of the container runtime, a program
/// of the guest's (<c>Agent/rulidoc.c</c>), and <c>Agent/agent.sh</c> for what goes by tar.
/// </summary>
/// <remarks>
/// What the agent does before the container's process starts (the disks mounted, the hosts written, the mounts
/// listed, the root made) is collected as it is asked for (<see cref="SetupAsync"/>, <see cref="MountAsync"/>, the
/// disks of <see cref="BootAsync"/>) and done in one call of the agent when the root is asked for
/// (<see cref="PrepareRootAsync"/>): every call is a process that the host starts in the guest, a millisecond and
/// more in a machine that has just been resumed.
/// </remarks>
internal sealed class Sandbox : IAsyncDisposable
{
    private const string Busybox = "/bin/busybox";
    private const string AgentPath = "/run/kw-ctr/agent";
    private const string Rulidoc = "/run/kw-ctr/rulidoc";
    private const string VolumeLabel = "kwvol";

    /// <summary>
    /// The host port on which the container's main process (the agent's <c>start</c>) tells the host what the host
    /// would otherwise start a process of the agent's for, a line each: <c>init PID</c> once the container's init
    /// runs its command (or has ended without), <c>ended</c> once the init has ended, and <c>synced</c> once the
    /// guest's file systems are synced after that, before the main process ends (<c>HOST_PORT</c> in
    /// <c>Agent/rulidoc.c</c>).
    /// </summary>
    internal const uint AgentPort = 1021;

    /// <summary>
    /// The vsock port on which the agent kept running in a sandbox template listens (<c>rulidoc serve</c>,
    /// <c>SERVE_PORT</c> in <c>Agent/rulidoc.c</c>): a machine resumed from the template is asked there, on kwtty's
    /// protocol, for what the sandbox runs in it, and its agent runs its own commands without an exec.
    /// </summary>
    internal const uint ServePort = 1024;

    // RULIDOT_RESIDENT_AGENT=0: a machine resumed from a template is asked through kwtty, as a booted one is
    private static readonly bool s_serve = Environment.GetEnvironmentVariable("RULIDOT_RESIDENT_AGENT") != "0";

    /// <summary>How long a sync of the guest's file systems may take at a container's end.</summary>
    public static readonly TimeSpan SyncTimeout = TimeSpan.FromSeconds(30);

    // rulidoc signal's exit code when the process has ended already
    private const int SignalEnded = 3;

    private static readonly Lazy<(string Agent, byte[] Rulidoc)> Scripts = new(() => (ReadScript("agent.sh"), ReadResource("rulidoc")));

    // What PrepareRootAsync does in one call of the agent, collected as it is asked for: the container's disk to
    // mount (a machine resumed from a template), its volumes' disks, the setup and the mounts
    private string? _dataDevice;
    private readonly List<(string Device, int Index, bool Fresh, string Name)> _volumes = [];
    private (string Hostname, string? Address, IReadOnlyList<string> ExtraHosts)? _setup;
    private string? _mountLines;
    private bool _prepared;
    // The disks that are made beside the machine (DeferredDisk): what failed in making one is the start's failure
    private readonly List<Task> _making = [];

    private readonly LinuxMachine _machine;
    // Whether the machine's resident agent is asked (ServePort): in a machine resumed from a template, until it does
    // not answer; a booted machine is asked through kwtty
    private volatile bool _served;
    private readonly NetStack _network;
    private readonly INetworkBackend? _backend;
    private readonly IBlockDevice[] _disks;
    private readonly (string Device, long[] Offsets)? _layers;
    private readonly List<PortForward> _forwards = [];
    private readonly List<UdpPortForward> _udpForwards = [];
    private readonly List<GuestMount> _mounts = [];

    // What the main process tells (StartAsync, HearMainAsync): the init's PID (null: none was told), the command's
    // end, that the guest synced after it, and the telling itself, which ends once the main process has
    private readonly TaskCompletionSource<int?> _initPid = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private volatile bool _synced;
    private Task? _told;

    // The pages this machine writes as it starts, for a template that has no list of them yet (WrittenPagesRecorder)
    private WrittenPagesRecorder? _pages;

    private Sandbox(LinuxMachine machine, NetStack network, INetworkBackend? backend, IBlockDevice[] disks, (string, long[])? layers)
    {
        _machine = machine;
        _network = network;
        _backend = backend;
        _disks = disks;
        _layers = layers;
    }

    public LinuxMachine Machine => _machine;

    /// <summary>The container's main process, once started.</summary>
    public GuestProcess? Main { get; private set; }

    /// <summary>The guest PID of the container's init (PID 1 in its namespace), once started.</summary>
    public int? InitPid { get; private set; }

    /// <summary>
    /// Completes once the container's command has ended, and every process of its PID namespace with it: what its
    /// main process says before it syncs the guest's file systems and ends as the command did (a stop has nothing
    /// left to signal then), or the main process's end.
    /// </summary>
    public Task CommandEnded => _ended.Task;

    /// <summary>The ports forwarded from the host, by container port.</summary>
    public IReadOnlyList<PortForward> Forwards
    {
        get { lock (_forwards) return [.. _forwards]; }
    }

    /// <summary>
    /// Makes a sandbox's machine and waits for its agent: booted, or, with <see cref="SandboxOptions.Templates"/>,
    /// resumed from the template of its shape (<see cref="SandboxTemplates"/>), which the first sandbox of a shape
    /// makes. A template that cannot be made or resumed is no error: the machine boots.
    /// </summary>
    public static async Task<Sandbox> BootAsync(SandboxOptions options, CancellationToken cancellationToken)
    {
        var disks = new List<IBlockDevice>();
        Sandbox? sandbox = null;
        try
        {
            string kernel = options.KernelPath ?? LinuxMachine.FindKernel()
                ?? throw new FileNotFoundException("unkernel.wasm was not found: set RULIDOT_KERNEL, reference the Rulidot.Kernel package (kernel/unkernel.wasm beside the application), or run from the repository (kernel/unkernel.wasm)");
            bool hasLayers = options.Layers.Count > 0 || options.LayersInFile is not null;
            int maxVolumes = hasLayers ? 14 : 15;
            if (options.Volumes.Count > maxVolumes)
                throw new ContainerException($"a container has at most {maxVolumes} volumes (a machine has 16 disks{(hasLayers ? ", and its image's layers take one" : "")})");
            bool newDisk = !File.Exists(options.DiskPath);
            bool[] fresh = [.. options.Volumes.Select(v => !File.Exists(v))];
            var templates = options.Templates;
            // (with templates, a disk of one size whatever the image's layers take: the template's placeholder is of that shape)
            long layersCapacity = templates is null ? 0 : SandboxDefaults.LayersCapacity;
            LayerDisk? layerDisk = options.Layers.Count > 0 ? new LayerDisk(options.Layers, layersCapacity)
                : options.LayersInFile is var (layerFile, inFile) ? OpenLayersInFile(layerFile, inFile, layersCapacity)
                : null;
            if (layerDisk is not null) disks.Add(layerDisk);

            // The template is read (or made) while the disks are: it is known by the disks' shapes, which are known
            // before the disks are there
            (string Key, Task<KernelSnapshot> Template)? template = null;
            if (templates is not null)
            {
                IBlockDevice[] shapes =
                [
                    ShapeOfDisk(options.DiskPath, options.DiskSize),
                    .. options.Volumes.Select(v => ShapeOfDisk(v, SandboxDefaults.DiskSize)),
                    .. layerDisk is null ? (IBlockDevice[])[] : [PlaceholderBlockDevice.For(layerDisk)],
                ];
                template = TemplateOf(templates, kernel, options, shapes);
                // (the threads of the machine that resumes it are started while the disks are made: a restore wants
                // one for every task of the template at once)
                _ = template.Value.Template.ContinueWith(t => KernelHost.PrepareRestore(t.Result, options.Hypervisor, KernelOptions.DefaultTaskStackSize),
                    CancellationToken.None, TaskContinuationOptions.OnlyOnRanToCompletion | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }

            // New disks are made of the template as a guest has grown it once, where the engine keeps such things
            KwsparseImage? grown = null, grownVolume = null;
            if (templates is not null)
            {
                if (newDisk) grown = await GrownAsync(templates, kernel, options.DiskSize, options, cancellationToken);
                if (fresh.Contains(true))
                    grownVolume = options.DiskSize == SandboxDefaults.DiskSize && grown is not null ? grown : await GrownAsync(templates, kernel, SandboxDefaults.DiskSize, options, cancellationToken);
            }
            // New disks are made beside the machine where that is resumed from a template: the resumed machine
            // asks nothing of its disks until the agent mounts them, and what it asks then waits for the files
            // (DeferredDisk). A machine that boots reads its disks' labels at once.
            Task<FileBlockDevice>? making = null;
            var makingVolumes = new Task<FileBlockDevice>?[fresh.Length];
            if (newDisk && templates is not null)
            {
                string path = options.DiskPath;
                long size = options.DiskSize;
                making = Task.Run(() =>
                {
                    DataDisk.Create(kernel, path, size, grown: grown);
                    StartTrace.Mark("sandbox: the container's disk made");
                    return new FileBlockDevice(path);
                });
            }
            else if (newDisk) DataDisk.Create(kernel, options.DiskPath, options.DiskSize, grown: grown);
            for (int i = 0; i < fresh.Length; i++)
            {
                if (!fresh[i]) continue;
                string volume = options.Volumes[i];
                if (templates is null) DataDisk.Create(kernel, volume, SandboxDefaults.DiskSize, VolumeLabel, grownVolume);
                else
                {
                    makingVolumes[i] = Task.Run(() =>
                    {
                        DataDisk.Create(kernel, volume, SandboxDefaults.DiskSize, VolumeLabel, grownVolume);
                        return new FileBlockDevice(volume);
                    });
                }
            }
            StartTrace.Mark("sandbox: disks made");

            // /dev/wda is the container's disk, then its volumes', then the image's layers'
            int at = 0;
            disks.Insert(at++, making is null ? new FileBlockDevice(options.DiskPath) : new DeferredDisk(options.DiskSize, making));
            for (int i = 0; i < options.Volumes.Count; i++)
                disks.Insert(at++, makingVolumes[i] is { } volume ? new DeferredDisk(SandboxDefaults.DiskSize, volume) : new FileBlockDevice(options.Volumes[i]));
            (string, long[])? layers = layerDisk is null ? null : ($"/dev/wd{(char)('a' + disks.Count - 1)}", [.. layerDisk.Offsets]);
            StartTrace.Mark("sandbox: disks open");
            if (templates is not null)
            {
                // (the disks as they are, should one not be of the shape that was expected of it)
                var actual = TemplateOf(templates, kernel, options, [.. disks]);
                if (actual.Key != template!.Value.Key) template = actual;
                sandbox = await ResumeAsync(templates, template.Value.Key, template.Value.Template, kernel, options, [.. disks], layers, cancellationToken);
            }
            sandbox ??= await StartAsync(kernel, options, [.. disks], layers, template: null, cancellationToken);
            StartTrace.Mark("sandbox: agent ready");
            sandbox._pages?.Step();
            // The volumes' disks, to be mounted in the machine (the container's init binds them into its root), and
            // the disks still being made, which the agent's mounting them waits for
            for (int i = 0; i < fresh.Length; i++)
                sandbox._volumes.Add(($"/dev/wd{(char)('b' + i)}", i, fresh[i], Path.GetFileName(Path.GetDirectoryName(options.Volumes[i])) ?? i.ToString()));
            if (making is not null) sandbox._making.Add(making);
            foreach (var volume in makingVolumes)
                if (volume is not null) sandbox._making.Add(volume);
            return sandbox;
        }
        catch
        {
            if (sandbox is not null)
            {
                await sandbox._machine.DisposeAsync();
                sandbox._network.Dispose();
            }
            foreach (var disk in disks) disk.Dispose();
            options.NetworkBackend?.Dispose();
            throw;
        }
    }

    /// <summary>A disk of the layers that are stretches of one file, which is opened once for all of them.</summary>
    private static LayerDisk OpenLayersInFile(string path, IReadOnlyList<(long Position, long Length)> layers, long minimumCapacity)
    {
        var file = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, FileOptions.RandomAccess);
        try
        {
            return new LayerDisk([.. layers.Select(l => (file, l.Position, l.Length))], [file], minimumCapacity);
        }
        catch
        {
            file.Dispose();
            throw;
        }
    }

    /// <summary>The image of a new disk that needs no growing (<see cref="SandboxTemplates.GrownDiskAsync"/>); null when none could be made: the disk is the template then, and its first mount grows it.</summary>
    private static async Task<KwsparseImage?> GrownAsync(SandboxTemplates templates, string kernel, long size, SandboxOptions options, CancellationToken cancellationToken)
    {
        try
        {
            return await templates.GrownDiskAsync(kernel, size, () => DataDisk.GrowAsync(kernel, size, options)).WaitAsync(cancellationToken);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            options.Log?.Invoke($"no grown data disk could be made ({e.Message}): new disks are grown when they are first mounted");
            return null;
        }
    }

    private static LinuxMachineOptions MachineOptions(string kernel, SandboxOptions options, IBlockDevice[] disks, NetStack network, KernelSnapshot? template) => new()
    {
        KernelPath = kernel,
        MemoryMiB = options.MemoryMiB,
        Cpus = options.Cpus,
        ExtraCommandLine = "kw.root=base",
        Disks = disks,
        Network = network,
        Precompile = options.Precompile,
        PrecompilerOptions = new KernelPrecompilerOptions { Progress = options.PrecompileProgress },
        ConsoleCaptureLimit = 64 * 1024,
        Log = options.Log,
        // (how the guest's code is run is the machine's own: a template made with a virtual machine resumes without one, and the other way)
        Hypervisor = options.Hypervisor,
        HypervisorMode = options.HypervisorMode,
        // (a resumed machine has the template's memory, CPUs and command line, which are these: its key says so)
        Restore = template,
    };

    /// <summary>
    /// A sandbox's machine with the agent in it and the container's disk on <c>/data</c>: booted, or resumed from a
    /// template, whose machine booted without the disk (the agent mounts it then, as the base's init does at a boot).
    /// </summary>
    private static async Task<Sandbox> StartAsync(string kernel, SandboxOptions options, IBlockDevice[] disks, (string, long[])? layers, KernelSnapshot? template, CancellationToken cancellationToken)
    {
        var network = new NetStack(new NetStackOptions { HostLoopback = true, Backend = options.NetworkBackend });
        LinuxMachine? machine = null;
        try
        {
            machine = LinuxMachine.Create(MachineOptions(kernel, options, disks, network, template));
            var sandbox = new Sandbox(machine, network, options.NetworkBackend, disks, layers);
            StartTrace.Mark("sandbox: machine created");
            await machine.StartAsync(cancellationToken);
            StartTrace.Mark("sandbox: machine started");
            // (a machine resumed from a template booted without the container's disk: the agent mounts it, as the
            // base's init does at a boot)
            if (template is null) await InstallAgentAsync(machine, cancellationToken);
            else
            {
                sandbox._dataDevice = "/dev/wda";
                sandbox._served = s_serve;
            }
            return sandbox;
        }
        catch
        {
            if (machine is not null) await machine.DisposeAsync();
            network.Dispose();
            throw;
        }
    }

    /// <summary>The shape of a container's or a volume's disk: of the file as it is, or as it will be made.</summary>
    private static PlaceholderBlockDevice ShapeOfDisk(string path, long sizeWhenNew)
    {
        var file = new FileInfo(path);
        return new PlaceholderBlockDevice((file.Exists ? file.Length : sizeWhenNew) / 512 * 512, readOnly: false, BlockDeviceFeatures.Flush);
    }

    /// <summary>The template of a sandbox with disks of these shapes, being read or made (<see cref="SandboxTemplates.GetAsync"/>), and its key.</summary>
    private static (string Key, Task<KernelSnapshot> Template) TemplateOf(SandboxTemplates templates, string kernel, SandboxOptions options, IBlockDevice[] shapes)
    {
        string key = SandboxTemplates.Key(kernel, options.MemoryMiB, options.Cpus, shapes);
        return (key, templates.GetAsync(key, () => MakeTemplateAsync(kernel, options, shapes)));
    }

    /// <summary>
    /// The sandbox resumed from the template of its shape; null when it could not be (the caller boots it then): a
    /// template is a shortcut, and nothing depends on there being one.
    /// </summary>
    private static async Task<Sandbox?> ResumeAsync(SandboxTemplates templates, string key, Task<KernelSnapshot> made, string kernel, SandboxOptions options, IBlockDevice[] disks, (string, long[])? layers, CancellationToken cancellationToken)
    {
        KernelSnapshot template;
        try
        {
            template = await made.WaitAsync(cancellationToken);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            templates.Remove(key);
            options.Log?.Invoke($"no sandbox template could be made ({e.Message}): the machine boots");
            return null;
        }
        try
        {
            var sandbox = await StartAsync(kernel, options, disks, layers, template, cancellationToken);
            templates.CountResumed();
            if (template.Memory.WrittenPages.IsEmpty) sandbox._pages = new WrittenPagesRecorder(sandbox._machine, templates, key, template);
            return sandbox;
        }
        catch (Exception e) when (e is SnapshotException or ContainerException or GuestProcessException or TimeoutException or InvalidOperationException)
        {
            // (of another kernel build behind the same file, say: the next sandbox of the shape makes it anew)
            templates.Remove(key);
            options.Log?.Invoke($"the sandbox template could not be resumed ({e.Message}): the machine boots");
            return null;
        }
    }

    /// <summary>
    /// A template: a machine of the sandbox's shape, with a placeholder in the place of each of its disks and a network
    /// of its own, booted up to where the agent is in it, then saved and stopped.
    /// </summary>
    private static async Task<KernelSnapshot> MakeTemplateAsync(string kernel, SandboxOptions options, IBlockDevice[] shapes)
    {
        StartTrace.Mark("sandbox: making a template");
        using var network = new NetStack(new NetStackOptions { HostLoopback = true });
        IBlockDevice[] placeholders = [.. shapes.Select(PlaceholderBlockDevice.For)];
        await using var machine = LinuxMachine.Create(MachineOptions(kernel, options, placeholders, network, template: null));
        await machine.StartAsync(CancellationToken.None);
        await InstallAgentAsync(machine, CancellationToken.None);
        // The agent kept running in it, listening for the host: a machine resumed from it asks the agent there, not
        // kwtty, which forks and execs the agent for each of its commands, two before the container's command runs
        ThrowIfFailed(await machine.ExecuteAsync(Rulidoc, ["serve", ServePort.ToString(CultureInfo.InvariantCulture)], Root()), "starting the resident agent");
        // A machine of more than one CPU runs on after the snapshot, until a program has run in it, and is stopped then
        // as any machine is. Stopped at the consistent point, or as soon as the kernel lets its other CPUs go on, they
        // wait in a loop that its tear-down does not end, which gives up after 10 s with them spinning (a first
        // container of the shape took that much longer, and an application with the kernel linked in, which has
        // its one SMP kernel back only from a machine taken apart, could not resume the template). The snapshot is
        // the same: it is taken at the consistent point either way, and the template's file caches are dropped (its
        // disks are placeholders)
        var snapshot = await machine.SnapshotAsync(new SnapshotOptions { Stop = options.Cpus <= 1 });
        if (options.Cpus > 1) await machine.ExecuteAsync(Busybox, ["true"], Root());
        return snapshot;
    }

    private static async Task InstallAgentAsync(LinuxMachine machine, CancellationToken cancellationToken)
    {
        var (agent, rulidoc) = Scripts.Value;
        var result = await machine.ExecuteAsync(Busybox, ["sh", "-c", "mkdir -p /run/kw-ctr && cat > /run/kw-ctr/agent"],
            Root(Encoding.UTF8.GetBytes(agent), TimeSpan.FromMinutes(2)), cancellationToken);
        ThrowIfFailed(result, "installing the agent");
        result = await machine.ExecuteAsync(Busybox, ["sh", "-c", $"cat > {Rulidoc}.new && chmod 755 {Rulidoc}.new && mv {Rulidoc}.new {Rulidoc}"], Root(rulidoc), cancellationToken);
        ThrowIfFailed(result, "installing the agent");
    }

    private static byte[] ReadResource(string name)
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("agent/" + name)
            ?? throw new InvalidOperationException($"the agent's {name} is not in the assembly");
        var bytes = new byte[stream.Length];
        stream.ReadExactly(bytes);
        return bytes;
    }

    private static string ReadScript(string name)
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("agent/" + name)
            ?? throw new InvalidOperationException($"the agent's {name} is not in the assembly");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd().Replace("\r\n", "\n");
    }

    private static GuestProcessOptions Root(ReadOnlyMemory<byte> input = default, TimeSpan? timeout = null)
        => new() { User = "root", WorkingDirectory = "/", StandardInput = input, Timeout = timeout ?? TimeSpan.FromSeconds(60) };

    private Task<GuestExecResult> AgentAsync(string[] args, ReadOnlyMemory<byte> input = default, CancellationToken cancellationToken = default, TimeSpan? timeout = null)
        => ExecuteAsync(Busybox, ["sh", AgentPath, .. args], Root(input, timeout), cancellationToken);

    // A program run in the machine: by the resident agent in a machine resumed from a template (ServePort), else
    // through kwtty, and through kwtty from then on where the agent does not answer (its connection refused: nothing
    // was run)
    private async Task<GuestProcess> SpawnAsync(string file, string[] args, GuestProcessOptions options, CancellationToken cancellationToken)
    {
        if (_served)
        {
            try { return await _machine.SpawnAsync(file, args, options with { ServerPort = ServePort }, cancellationToken); }
            catch (GuestProcessException e) when (e.Code == "ECONNREFUSED") { NotServed(); }
        }
        return await _machine.SpawnAsync(file, args, options, cancellationToken);
    }

    private async Task<GuestExecResult> ExecuteAsync(string file, string[] args, GuestProcessOptions options, CancellationToken cancellationToken = default)
    {
        if (_served)
        {
            try { return await _machine.ExecuteAsync(file, args, options with { ServerPort = ServePort }, cancellationToken); }
            catch (GuestProcessException e) when (e.Code == "ECONNREFUSED") { NotServed(); }
        }
        return await _machine.ExecuteAsync(file, args, options, cancellationToken);
    }

    /// <summary>Whether the machine's resident agent is asked (a machine resumed from a template, until it does not answer).</summary>
    internal bool AsksTheResidentAgent => _served;

    /// <summary>Asks the machine's resident agent from now on (for tests: a booted machine has none unless one is started).</summary>
    internal void AskTheResidentAgent() => _served = true;

    private void NotServed()
    {
        _served = false;
        StartTrace.Mark("sandbox: no resident agent answered: kwtty");
    }

    private static void ThrowIfFailed(GuestExecResult result, string what)
    {
        if (result.ExitCode == 0) return;
        string detail = (result.StandardError.Trim() is { Length: > 0 } e ? e : result.StandardOutput.Trim());
        throw new ContainerException($"{what} failed ({(result.ExitCode is { } c ? $"exit code {c}" : $"signal {result.Status.Signal}")}){(detail.Length > 0 ? ": " + detail : "")}");
    }

    /// <summary>
    /// Writes the container's hosts, hostname and resolv.conf; its <paramref name="address"/> (on its primary network)
    /// is its hostname's in the hosts file, and the machine's too, on its loopback, so that the container can bind it.
    /// </summary>
    public async Task SetupAsync(string hostname, IReadOnlyList<string> extraHosts, string? address, CancellationToken cancellationToken)
    {
        _setup = (hostname, address, [.. extraHosts]);
        if (_prepared) await PrepareAsync(root: null, cancellationToken);
    }

    /// <summary>
    /// Makes the container's mounts: host directories over 9p (a file's directory, for a file), then the list the
    /// container's init mounts from (tmpfs, binds, volumes).
    /// </summary>
    public async Task MountAsync(IReadOnlyList<SandboxMount> mounts, CancellationToken cancellationToken)
    {
        var lines = new StringBuilder();
        for (int i = 0; i < mounts.Count; i++)
        {
            var mount = mounts[i];
            string options = mount.ReadOnly ? "ro" : "rw";
            switch (mount.Type)
            {
                case ContainerMountType.Tmpfs:
                    lines.Append($"tmpfs\t-\t{mount.Target}\t{(mount.TmpfsOptions is { Length: > 0 } o ? o : "rw,nosuid,nodev")}{(mount.ReadOnly ? ",ro" : "")}\n");
                    break;
                case ContainerMountType.Bind:
                    string host = Path.GetFullPath(mount.HostPath!);
                    bool file = File.Exists(host);
                    string guest = $"/run/kw-ctr/bind/{i}";
                    try { _mounts.Add(await _machine.MountAsync(file ? Path.GetDirectoryName(host)! : host, guest, mount.ReadOnly, cancellationToken)); }
                    catch (GuestMountException e) { throw new ContainerException($"mounting {host}: {e.Message}", e); }
                    lines.Append($"bind\t{(file ? guest + "/" + Path.GetFileName(host) : guest)}\t{mount.Target}\t{options}\n");
                    break;
                case ContainerMountType.Volume:
                    lines.Append($"volume\t/run/kw-ctr/vol/{mount.Volume}\t{mount.Target}\t{options}\n");
                    break;
            }
        }
        _mountLines = lines.ToString();
        if (_prepared) await PrepareAsync(root: null, cancellationToken);
    }

    /// <summary>
    /// What was collected for the agent (the container's disk, the volumes' disks, the setup, the mounts) and the
    /// root's step, in one call of the agent (<c>rulidoc prepare</c>); what it said of the root.
    /// </summary>
    private async Task<string> PrepareAsync(string? root, CancellationToken cancellationToken)
    {
        var steps = new StringBuilder();
        if (_dataDevice is { } data) steps.Append($"data\t{data}\n");
        foreach (var (device, index, fresh, _) in _volumes) steps.Append($"volume\t{device}\t{index}\t{(fresh ? 1 : 0)}\n");
        if (_setup is var (hostname, address, extraHosts))
        {
            steps.Append($"setup\t{hostname}\t{address}\n");
            foreach (string line in extraHosts) steps.Append($"host\t{line.ReplaceLineEndings(" ")}\n");
        }
        if (_mountLines is { } mounts)
            foreach (string line in mounts.Split('\n', StringSplitOptions.RemoveEmptyEntries)) steps.Append($"mount\t{line}\n");
        if (root is not null) steps.Append(root).Append('\n');
        _dataDevice = null;
        _volumes.Clear();
        _setup = null;
        _mountLines = null;
        _prepared = true;
        GuestExecResult result;
        try
        {
            result = await ExecuteAsync(Rulidoc, ["prepare"], Root(Encoding.UTF8.GetBytes(steps.ToString()), TimeSpan.FromMinutes(2)), cancellationToken);
        }
        finally
        {
            // (the disks are there by now, the agent having mounted them, or their making failed, which is what failed)
            var making = _making.ToArray();
            _making.Clear();
            foreach (var task in making) await task;
        }
        StartTrace.Mark("sandbox: prepared");
        _pages?.Step();
        if (result.ExitCode == 0) return result.StandardOutput.Trim();
        string detail = result.StandardError.Trim();
        string what = result.ExitCode switch
        {
            10 => "mounting the container's disk",
            11 => "mounting a volume",
            12 => "setting the container up",
            13 => "writing the container's mounts",
            14 => "mounting the image's layers",
            _ => "preparing the container",
        };
        throw new ContainerException($"{what} failed (exit code {result.ExitCode}){(detail.Length > 0 ? ": " + detail : "")}");
    }

    /// <summary>Extracts a tar into a directory of the container's root (the container not running: its root at <c>/data/rootfs</c>).</summary>
    public async Task ExtractAsync(string path, Stream tar, CancellationToken cancellationToken)
    {
        await using var process = await SpawnAsync(Busybox, ["sh", AgentPath, "extract", path], Root() with { Timeout = null }, cancellationToken);
        var stderr = new MemoryStream();
        var copyErr = process.StandardError.CopyToAsync(stderr, cancellationToken);
        var copyOut = process.StandardOutput.CopyToAsync(Stream.Null, cancellationToken);
        Exception? writeError = null;
        try
        {
            await using (process.StandardInput) await tar.CopyToAsync(process.StandardInput, 1 << 20, cancellationToken);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            writeError = e;
        }
        var status = await process.Exited.WaitAsync(cancellationToken);
        await Task.WhenAll(copyErr, copyOut);
        if (status.ExitCode != 0) throw new ContainerException($"copying into {path}: {Encoding.UTF8.GetString(stderr.ToArray()).Trim()}");
        if (writeError is not null) throw new ContainerException($"copying into {path}: {writeError.Message}", writeError);
    }

    /// <summary>A path's tar from the container's root (not running), written to <paramref name="destination"/>.</summary>
    public async Task ArchiveAsync(string path, Stream destination, CancellationToken cancellationToken)
    {
        await using var process = await SpawnAsync(Busybox, ["sh", AgentPath, "archive", path], Root() with { Timeout = null }, cancellationToken);
        await process.StandardInput.DisposeAsync();
        var stderr = new MemoryStream();
        await Task.WhenAll(process.StandardOutput.CopyToAsync(destination, cancellationToken), process.StandardError.CopyToAsync(stderr, cancellationToken));
        var status = await process.Exited.WaitAsync(cancellationToken);
        if (status.ExitCode == 3 && stderr.Length == 0) throw new ContainerPathNotFoundException(path);
        if (status.ExitCode != 0) throw new ContainerException($"copying {path}: {Encoding.UTF8.GetString(stderr.ToArray()).Trim()}");
    }

    /// <summary>A path's stat line (<c>SIZE MODE-HEX MTIME</c>, then the link target) in the container's root (not running).</summary>
    public async Task<string> StatAsync(string path, CancellationToken cancellationToken)
    {
        var result = await AgentAsync(["stat", path], cancellationToken: cancellationToken);
        if (result.ExitCode != 0) throw new ContainerPathNotFoundException(path);
        return result.StandardOutput;
    }

    /// <summary>
    /// Makes the container's root: mounts the image's layers (<see cref="SandboxOptions.Layers"/>) under the overlay
    /// whose upper directory is on the container's disk, or unpacks them into the root on that disk, unless they were
    /// unpacked from this image before (as they were for the containers made before layers were shared).
    /// </summary>
    /// <returns>Whether the root was made now (not the disk's from before).</returns>
    public async Task<bool> PrepareRootAsync(ImageService images, ContainerImage image, CancellationToken cancellationToken)
    {
        string root = _layers is var (device, offsets) ? $"root\t{image.Id}\t{device}\t{string.Join('\t', offsets)}" : $"root\t{image.Id}";
        switch (await PrepareAsync(root, cancellationToken))
        {
            case "kept": return false;
            case "made": return true;
            case "no-layers": throw new ContainerException("the container's root is its image's layers, which its machine does not have");
            case "unpack": break;
            case var other: throw new ContainerException($"preparing the container's root: the agent said \"{other}\"");
        }
        foreach (var layer in image.Layers)
        {
            // OCI whiteouts: what the layer removes from those below goes before it is unpacked, the whiteout files after
            var whiteouts = ReadWhiteouts(images, layer);
            if (whiteouts.Before.Length > 0)
                ThrowIfFailed(await AgentAsync(["whiteouts"], Encoding.UTF8.GetBytes(whiteouts.Before), cancellationToken, TimeSpan.FromMinutes(10)), "applying a layer's whiteouts");

            await using (var process = await SpawnAsync(Busybox, ["sh", AgentPath, "unpack"], Root(), cancellationToken))
            {
                var stderr = new MemoryStream();
                var copyErr = process.StandardError.CopyToAsync(stderr, cancellationToken);
                var copyOut = process.StandardOutput.CopyToAsync(Stream.Null, cancellationToken);
                Exception? writeError = null;
                try
                {
                    await using (var tar = images.OpenLayerTar(layer))
                    await using (process.StandardInput)
                        await tar.CopyToAsync(process.StandardInput, 1 << 20, cancellationToken);
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    // tar may have ended early: its exit status and message say why
                    writeError = e;
                }
                var status = await process.Exited.WaitAsync(cancellationToken);
                await Task.WhenAll(copyErr, copyOut);
                if (status.ExitCode != 0)
                    throw new ContainerException($"unpacking layer {layer.Digest[7..19]} failed: {Encoding.UTF8.GetString(stderr.ToArray()).Trim()}");
                if (writeError is not null)
                    throw new ContainerException($"unpacking layer {layer.Digest[7..19]} failed: {writeError.Message}", writeError);
            }

            if (whiteouts.After.Length > 0)
                ThrowIfFailed(await AgentAsync(["whiteouts"], Encoding.UTF8.GetBytes(whiteouts.After), cancellationToken, TimeSpan.FromMinutes(10)), "removing a layer's whiteout files");
        }
        ThrowIfFailed(await AgentAsync(["mark", image.Id], cancellationToken: cancellationToken), "finishing the root");
        return true;
    }

    /// <summary>
    /// Makes the container's root of the image's layers (<see cref="SandboxOptions.Layers"/> or
    /// <see cref="SandboxOptions.LayersInFile"/>) under the overlay whose upper directory is on the container's disk,
    /// or keeps the one the disk has of this image from before. There is no unpacking here: a machine without the
    /// image's layers is refused.
    /// </summary>
    public async Task PrepareLayersRootAsync(string imageId, CancellationToken cancellationToken)
    {
        if (_layers is not var (device, offsets)) throw new InvalidOperationException("the machine has no disk of the image's layers");
        switch (await PrepareAsync($"root\t{imageId}\t{device}\t{string.Join('\t', offsets)}", cancellationToken))
        {
            case "kept" or "made": return;
            case var other: throw new ContainerException($"preparing the container's root: the agent said \"{other}\"");
        }
    }

    /// <summary>A layer's whiteouts as agent lines: <c>d PATH</c> and <c>o DIR</c> before it is unpacked, <c>r PATH</c> after.</summary>
    private static (string Before, string After) ReadWhiteouts(ImageService images, ImageLayer layer)
    {
        var before = new StringBuilder();
        var after = new StringBuilder();
        using var tar = images.OpenLayerTar(layer);
        using var reader = new TarReader(tar);
        while (reader.GetNextEntry(copyData: false) is { } entry)
        {
            string name = entry.Name;
            while (name.StartsWith("./", StringComparison.Ordinal)) name = name[2..];
            name = name.TrimStart('/');
            int slash = name.TrimEnd('/').LastIndexOf('/');
            string dir = slash < 0 ? "" : name[..slash];
            string file = slash < 0 ? name : name[(slash + 1)..];
            if (!file.StartsWith(".wh.", StringComparison.Ordinal) || name.Contains('\n')) continue;
            if (file == ".wh..wh..opq") before.Append("o ").Append(dir.Length == 0 ? "." : dir).Append('\n');
            else if (!file.StartsWith(".wh..wh.", StringComparison.Ordinal))
                before.Append("d ").Append(dir.Length == 0 ? "" : dir + "/").Append(file[4..]).Append('\n');
            after.Append("r ").Append(name).Append('\n');
        }
        return (before.ToString(), after.ToString());
    }

    /// <summary>Forwards a host port to a port of the container (0 picks a free one).</summary>
    public PortForward Forward(int hostPort, int containerPort, IPAddress bindAddress)
    {
        var forward = _machine.ForwardPort(hostPort, containerPort, bindAddress);
        lock (_forwards) _forwards.Add(forward);
        return forward;
    }

    /// <summary>Stops forwarding a host port that <see cref="Forward"/> forwarded.</summary>
    public void Unforward(PortForward forward)
    {
        lock (_forwards) _forwards.Remove(forward);
        forward.Dispose();
    }

    /// <summary>
    /// The TCP ports something in the machine listens on (its network namespace, which is the container's): from
    /// <c>/proc/net/tcp</c>, by a process of the guest's.
    /// </summary>
    public async Task<IReadOnlySet<int>> ListeningPortsAsync(CancellationToken cancellationToken)
    {
        var result = await _machine.ExecuteAsync(Busybox, ["cat", "/proc/net/tcp"], Root(timeout: TimeSpan.FromSeconds(10)), cancellationToken);
        ThrowIfFailed(result, "reading the machine's listeners");
        return ParseListeners(result.StandardOutput);
    }

    /// <summary>The local ports of the sockets in state LISTEN (<c>0A</c>) of a <c>/proc/net/tcp</c>.</summary>
    internal static IReadOnlySet<int> ParseListeners(string table)
    {
        var ports = new HashSet<int>();
        foreach (string line in table.Split('\n').Skip(1))
        {
            // sl local_address rem_address st ...: 0: 00000000:0050 00000000:0000 0A ...
            string[] fields = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length < 4 || fields[3] != "0A") continue;
            int colon = fields[1].IndexOf(':');
            if (colon > 0 && int.TryParse(fields[1].AsSpan(colon + 1), System.Globalization.NumberStyles.HexNumber, null, out int port) && port is > 0 and <= 65535)
                ports.Add(port);
        }
        return ports;
    }

    /// <summary>
    /// A UDP flow into the guest's <paramref name="port"/> from <paramref name="source"/> (another container's address
    /// on a network and its port, as the guest sees it); null when that flow is open already.
    /// </summary>
    public INetworkDatagramSocket? OpenInboundUdp(IPEndPoint source, int port, INetworkDatagramEvents events)
        => _network.OpenInboundUdp(source, port, events);

    /// <summary>Forwards a host UDP port to a UDP port of the container (0 picks a free one), through its machine's network stack.</summary>
    public UdpPortForward ForwardUdp(int hostPort, int containerPort, IPAddress bindAddress)
    {
        var forward = _machine.ForwardUdpPort(hostPort, containerPort, bindAddress);
        _udpForwards.Add(forward);
        return forward;
    }

    /// <summary>Starts the container's main process, on pipes or on a terminal of its own.</summary>
    public async Task<GuestProcess> StartAsync(string hostname, ExecSpec exec, GuestTerminal? terminal, CancellationToken cancellationToken)
    {
        if (Main is not null) throw new InvalidOperationException("the container's main process has started already");
        // It connects first thing, to tell this host what it would otherwise ask the agent in a process of its own
        var listener = (_machine.Vsock ?? throw new InvalidOperationException("a container's machine needs its vsock device")).Listen(AgentPort);
        try
        {
            Main = await SpawnAsync(Rulidoc, ["start", hostname, .. exec.ToArguments()], Root() with { Timeout = null, Terminal = terminal }, cancellationToken);
        }
        catch
        {
            listener.Close();
            throw;
        }
        _told = HearMainAsync(listener, Main.Exited);
        // Started once its init runs the container's command (after its mounts, and a new volume's copy-up), as
        // docker start returns once exec can run in it; not if it ended before
        var runs = TimeSpan.FromMinutes(10);
        try { await Task.WhenAny(_initPid.Task, Main.Exited).WaitAsync(runs, cancellationToken); }
        catch (TimeoutException) { throw new TimeoutException($"the container's command did not start within {runs.TotalSeconds:F0} s"); }
        if (_initPid.Task.IsCompleted) InitPid = _initPid.Task.Result;
        if (_pages is { } pages)
        {
            pages.Step();
            _ = KeepPagesAsync(pages);
        }
        return Main;
    }

    // The pages the command's start writes too, if it ends soon (WrittenPagesRecorder), and the list kept
    private async Task KeepPagesAsync(WrittenPagesRecorder pages)
    {
        await Task.WhenAny(_ended.Task, Task.Delay(WrittenPagesRecorder.CommandTime));
        if (_ended.Task.IsCompleted) pages.Step(WrittenPagesRecorder.MostOfTheCommand);
        pages.Keep();
    }

    // What the main process tells, until it ends (Agent/rulidoc.c's start): its init's PID, the command's end, and
    // that the guest synced after it
    private async Task HearMainAsync(VsockListener listener, Task exited)
    {
        VsockConnection? connection = null;
        try
        {
            // (one that ended without connecting has nothing to tell)
            var accept = listener.AcceptAsync();
            await Task.WhenAny(accept, exited);
            if (!accept.IsCompleted || await accept is not { } accepted) return;
            connection = accepted;
            listener.Close();
            using var reader = new StreamReader(connection.AsStream(), Encoding.ASCII);
            while (await reader.ReadLineAsync() is { } line)
            {
                if (line.StartsWith("init ", StringComparison.Ordinal) && int.TryParse(line.AsSpan(5), out int pid)) _initPid.TrySetResult(pid);
                else if (line == "ended") _ended.TrySetResult();
                else if (line == "synced") _synced = true;
            }
        }
        catch (Exception e) when (e is VsockException or IOException or ObjectDisposedException)
        {
            // the machine ended
        }
        finally
        {
            listener.Close();
            if (connection is not null) await connection.DisposeAsync();
            _initPid.TrySetResult(null);
            _ended.TrySetResult();
        }
    }

    /// <summary>Starts another process in the running container (<c>docker exec</c>), on pipes or on a terminal of its own.</summary>
    public Task<GuestProcess> ExecAsync(ExecSpec exec, GuestTerminal? terminal, CancellationToken cancellationToken)
    {
        if (InitPid is not { } pid) throw new ContainerException("the container is not running");
        return SpawnAsync(Rulidoc, ["exec", pid.ToString(), .. exec.ToArguments()], Root() with { Timeout = null, Terminal = terminal }, cancellationToken);
    }

    /// <summary>Sends a signal to the container's init.</summary>
    public async Task SignalAsync(string signal, CancellationToken cancellationToken)
    {
        if (InitPid is not { } pid || Main is null || Main.Exited.IsCompleted || CommandEnded.IsCompleted) return;
        string name = signal.StartsWith("SIG", StringComparison.OrdinalIgnoreCase) ? signal[3..] : signal;
        GuestExecResult result;
        try
        {
            result = await ExecuteAsync(Rulidoc, ["signal", name.ToUpperInvariant(), pid.ToString()], Root(), cancellationToken);
        }
        catch (Exception e) when (e is GuestProcessException or InvalidOperationException or ObjectDisposedException
            && (Main.Exited.IsCompleted || _machine.State != LinuxMachineState.Running))
        {
            return; // the signal ended it, and its machine was stopped before the agent's answer came
        }
        // (an init that has ended just now: its main process says so, and ends after it)
        if (result.ExitCode is not (0 or SignalEnded) && !Main.Exited.IsCompleted)
            throw new ContainerException($"sending SIG{name} failed: {result.StandardError.Trim()}");
    }

    /// <summary>Flushes the container's disk (before the machine is stopped, which does not shut the guest down).</summary>
    public async Task SyncAsync()
    {
        // The main process syncs the guest's file systems itself once the container's init has ended, and says so
        // before it ends: what it told is all there once its connection has closed, which it does as it ends
        if (_told is { } told && Main is { Exited.IsCompleted: true })
        {
            try { await told.WaitAsync(TimeSpan.FromSeconds(5)); }
            catch (TimeoutException) { }
            if (_synced) return;
        }
        try
        {
            if (_machine.State == LinuxMachineState.Running)
                await ExecuteAsync(Busybox, ["sync"], Root(timeout: SyncTimeout));
        }
        catch (Exception e) when (e is GuestProcessException or TimeoutException or InvalidOperationException)
        {
        }
    }

    public async ValueTask DisposeAsync()
    {
        // (what was recorded is kept now, before the machine and its memory go)
        _pages?.Keep();
        PortForward[] forwards;
        lock (_forwards)
        {
            forwards = [.. _forwards];
            _forwards.Clear();
        }
        foreach (var forward in forwards) forward.Dispose();
        foreach (var forward in _udpForwards) forward.Dispose();
        _udpForwards.Clear();
        _mounts.Clear();
        await _machine.DisposeAsync();
        foreach (var disk in _disks) disk.Dispose();
        _network.Dispose();
        _backend?.Dispose();
    }
}

/// <summary>A process to run in a container: what the agent's exec.sh takes.</summary>
/// <param name="Command">The program and its arguments (the program looked up in the environment's PATH).</param>
/// <param name="Environment">The environment, exactly (<c>NAME=VALUE</c>).</param>
/// <param name="WorkingDirectory">The working directory.</param>
/// <param name="User">Docker's user: name, UID, name:group or UID:GID; empty for root.</param>
internal sealed record ExecSpec(IReadOnlyList<string> Command, IReadOnlyList<string> Environment, string WorkingDirectory, string User)
{
    public string[] ToArguments() => [WorkingDirectory, User, Environment.Count.ToString(), .. Environment, "--", .. Command];
}

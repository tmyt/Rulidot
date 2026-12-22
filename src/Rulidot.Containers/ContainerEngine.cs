using Rulidot.Containers.Images;
using Rulidot.Containers.Registry;
using Rulidot.Containers.Store;
using Rulidot.Host;

namespace Rulidot.Containers;

/// <summary>How an engine is set up.</summary>
public sealed record ContainerEngineOptions
{
    /// <summary>Where images, containers and volumes are kept. Default: <see cref="ContainerEngine.DefaultStoreDirectory"/>.</summary>
    public string? StoreDirectory { get; init; }

    /// <summary>The HTTP client registries are reached with; default: one shared, without a time-out.</summary>
    public HttpClient? HttpClient { get; init; }

    /// <summary>Where registry credentials come from; default: <see cref="DockerConfigCredentials"/> (what <c>docker login</c> keeps).</summary>
    public IRegistryCredentialProvider? Credentials { get; init; }

    /// <summary>
    /// Registries that may be reached over plain HTTP when HTTPS fails, besides loopback ones (<c>localhost:5000</c>).
    /// Default: <c>RULIDOT_INSECURE_REGISTRIES</c>, separated by commas.
    /// </summary>
    public IReadOnlyList<string>? InsecureRegistries { get; init; }

    /// <summary>The kernel containers' machines run; default: <see cref="LinuxMachine.FindKernel"/>.</summary>
    public string? KernelPath { get; init; }

    /// <summary>Run the precompiled kernel (built once and cached; see <see cref="LinuxMachineOptions.Precompile"/>). Default: true.</summary>
    public bool Precompile { get; init; } = true;

    /// <summary>What precompiling the kernel (the first time) reports.</summary>
    public Action<KernelPrecompileProgress>? PrecompileProgress { get; init; }

    /// <summary>
    /// Whether containers' machines run the guest's code in a virtual machine of the host's hypervisor (see
    /// <see cref="LinuxMachineOptions.Hypervisor"/>; their helper processes are told so). Default: what the
    /// environment variable RULIDOT_HYPERVISOR says where the machine runs, else off. On Windows the platform gives the
    /// memory of a process to one virtual machine at a time: of the containers that run at once in one process (without
    /// <see cref="SandboxHelper"/>), the first has it. On macOS they share one, with 64 processors for all of them.
    /// </summary>
    public GuestCpuHypervisor Hypervisor { get; init; }

    /// <summary>With <see cref="Hypervisor"/>: latency or efficiency (<see cref="LinuxMachineOptions.HypervisorMode"/>). Default: RULIDOT_HYPERVISOR_MODE, else latency.</summary>
    public GuestCpuHypervisorMode HypervisorMode { get; init; }

    /// <summary>
    /// Make containers' roots of their image's layers, shared: each layer an erofs image (made as the image is pulled),
    /// mounted read-only under an overlay whose upper directory is on the container's disk, instead of unpacking the
    /// layers onto each container's disk. Containers made before keep the root they have. Default: true, unless
    /// <c>RULIDOT_CONTAINERS_SHARED_LAYERS=0</c>.
    /// </summary>
    public bool ShareImageLayers { get; init; } = Environment.GetEnvironmentVariable("RULIDOT_CONTAINERS_SHARED_LAYERS") is not ("0" or "false");

    /// <summary>
    /// Resume containers' machines from a template instead of booting each: the first container of a shape (the
    /// kernel, the memory, the CPUs, the number of volumes) boots a machine with placeholders for its disks, which is
    /// saved in the store with the agent in it (<c>templates/</c>, some 20 MiB a shape), and every container of that
    /// shape resumes it with its own disks, which takes a third of the time of a boot in a process that has run
    /// machines and a smaller part still in one that has not. The machines of one template share what the base's
    /// boot had made up (docs/containers.md, Templates); the kernel's random generator is seeded anew in each.
    /// Default: true, unless <c>RULIDOT_CONTAINERS_TEMPLATES=0</c>.
    /// </summary>
    public bool SandboxTemplates { get; init; } = Environment.GetEnvironmentVariable("RULIDOT_CONTAINERS_TEMPLATES") is not ("0" or "false");

    /// <summary>The machines' messages (boot, devices).</summary>
    public Action<string>? Log { get; init; }

    /// <summary>
    /// The program that runs a container's machine in a helper process of its own (one that calls
    /// <see cref="ContainerSandboxHelper.RunAsync"/>), so that containers outlive this process and other processes
    /// on the store can stop, kill, exec in and attach to them. Default: none, containers run in this process.
    /// </summary>
    public SandboxHelperCommand? SandboxHelper { get; init; }

    /// <summary>
    /// With <see cref="SandboxHelper"/>, how many helper processes to keep ready for the next containers (0: none, a
    /// helper is started for each container): each has booted a machine and taken it apart, so that its container
    /// takes the loaded kernel (as the containers of one process do), and one whose container has stopped comes back
    /// for another. The helpers kept ready end with the engine; those with a container end once it stops.
    /// </summary>
    public int WarmSandboxHelpers { get; init; }

    /// <summary>
    /// With <see cref="SandboxHelper"/>, start a helper process as the engine is opened, for the first container
    /// this engine starts: the helper's process starts, opens the store and loads the kernel while that container
    /// is still being made. For an engine that is opened to start a container at once (a command that runs one);
    /// the helper ends with the engine when no container took it. Default: false.
    /// </summary>
    public bool PrelaunchSandboxHelper { get; init; }
}

/// <summary>
/// Containers on Rulidot: OCI images pulled into a store, run as containers each in a Linux machine of its own
/// (see docs/containers.md). Several engines (in this process or others, such as the daemon) may share a store.
/// </summary>
public sealed class ContainerEngine : IAsyncDisposable
{
    private readonly Lazy<string?> _kernelRelease;
    private readonly StoreTrash _trash;

    private ContainerEngine(string storeDirectory, ImageService images, ContainerEngineOptions options)
    {
        StoreDirectory = storeDirectory;
        Images = images;
        Volumes = new VolumeService(storeDirectory, _trash = new StoreTrash(storeDirectory));
        Networks = new NetworkService(storeDirectory);
        Containers = new ContainerService(storeDirectory, images, Volumes, Networks, options, _trash);
        _kernelRelease = new(() => Sandboxes.SandboxKernel.Release(options.KernelPath ?? LinuxMachine.FindKernel()));
    }

    /// <summary>The release of the kernel the containers run (what <c>uname -r</c> says in them), from its banner; null when the kernel is not found.</summary>
    public string? KernelRelease => _kernelRelease.Value;

    /// <summary>The store's directory.</summary>
    public string StoreDirectory { get; }

    /// <summary>The images.</summary>
    public ImageService Images { get; }

    /// <summary>The containers.</summary>
    public ContainerService Containers { get; }

    /// <summary>The volumes.</summary>
    public VolumeService Volumes { get; }

    /// <summary>The networks.</summary>
    public NetworkService Networks { get; }

    /// <summary>
    /// <c>RULIDOT_CONTAINERS_DIR</c>, else the user's data directory: <c>%LOCALAPPDATA%\Rulidot\containers</c> on
    /// Windows, <c>$XDG_DATA_HOME/rulidot/containers</c> or <c>~/.local/share/rulidot/containers</c> elsewhere.
    /// </summary>
    public static string DefaultStoreDirectory
    {
        get
        {
            if (Environment.GetEnvironmentVariable("RULIDOT_CONTAINERS_DIR") is { Length: > 0 } dir) return Path.GetFullPath(dir);
            if (OperatingSystem.IsWindows())
                return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Rulidot", "containers");
            string data = Environment.GetEnvironmentVariable("XDG_DATA_HOME") is { Length: > 0 } xdg
                ? xdg
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share");
            return Path.Combine(data, "rulidot", "containers");
        }
    }

    /// <summary>Opens the store (creating it when there is none).</summary>
    public static Task<ContainerEngine> OpenAsync(ContainerEngineOptions? options = null, CancellationToken cancellationToken = default)
    {
        options ??= new ContainerEngineOptions();
        Host.StartTrace.Mark("engine: opening");
        string store = Path.GetFullPath(options.StoreDirectory ?? DefaultStoreDirectory);
        Directory.CreateDirectory(store);
        var insecure = options.InsecureRegistries
            ?? (Environment.GetEnvironmentVariable("RULIDOT_INSECURE_REGISTRIES") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var registry = new RegistryClient(options.HttpClient, options.Credentials ?? new DockerConfigCredentials(), insecure);
        return Task.FromResult(new ContainerEngine(store, new ImageService(store, registry, options.ShareImageLayers), options));
    }

    /// <summary>Kills the containers this process runs (their machines cannot outlive it); those in helper processes go on.</summary>
    public async ValueTask DisposeAsync()
    {
        Containers.ShutDown();
        await Containers.FlushTemplatesAsync();
        await Containers.DisposeHelperPoolAsync();
        await Containers.DetachAllAsync();
        await Containers.CancelRestartsAsync();
        foreach (var container in Containers.List().Where(c => Containers.GetRunning(c.Id) is not null))
            await Containers.Get(container.Id).DisposeAsync();
        // What this process removed is deleted before it ends (a helper's, once it has reported the exit)
        await _trash.Emptied;
    }
}

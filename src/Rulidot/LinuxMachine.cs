using System.Text;
using Rulidot.Devices;
using Rulidot.Host;
using Rulidot.Networking;
using Rulidot.Runtime.Wasm;

namespace Rulidot;

/// <summary>Receives console output. Called on a kernel thread.</summary>
public delegate void ConsoleOutputHandler(ReadOnlySpan<byte> data);

/// <summary>The state of a <see cref="LinuxMachine"/>.</summary>
public enum LinuxMachineState
{
    /// <summary>Created but not started.</summary>
    Created,
    /// <summary>Precompiling or compiling the kernel and starting it.</summary>
    Starting,
    /// <summary>The kernel is running.</summary>
    Running,
    /// <summary>A stop was requested.</summary>
    Stopping,
    /// <summary>Ended by power off, halt or restart, or stopped by the host.</summary>
    Stopped,
    /// <summary>Ended by a panic, a trap, a host error or a failed start.</summary>
    Faulted,
}

public sealed record LinuxMachineOptions
{
    /// <summary>The kernel (unkernel.wasm, vmlinux, or vmlinux32.wasm of at most 4 GiB of memory). When null, <see cref="LinuxMachine.FindKernel"/> looks for one.</summary>
    public string? KernelPath { get; init; }
    /// <summary>
    /// Guest memory in MiB: up to 1 TiB with the bundled kernel, whose memory is a memory64 one, and 4 GiB with a
    /// kernel lowered to a 32-bit memory (vmlinux32.wasm). The host's memory is taken as the guest touches it.
    /// </summary>
    public int MemoryMiB { get; init; } = 256;
    /// <summary>The kernel command line. When null, the bundled one is used.</summary>
    public string? CommandLine { get; init; }
    /// <summary>Parameters appended to the command line (the given one or the bundled one), such as <c>kw.wayland=1</c>.</summary>
    public string? ExtraCommandLine { get; init; }
    /// <summary>The initramfs. Null uses the bundled one; an empty array means none.</summary>
    public byte[]? Initrd { get; init; }
    /// <summary>The console size.</summary>
    public (int Columns, int Rows)? ConsoleSize { get; init; } = (80, 24);
    /// <summary>Console output (raw bytes).</summary>
    public ConsoleOutputHandler? ConsoleOutput { get; init; }
    /// <summary>
    /// The maximum number of characters of console output kept for <see cref="LinuxMachine.ConsoleText"/> and
    /// <see cref="LinuxMachine.WaitForConsoleOutputAsync"/>. 0 disables the capture.
    /// </summary>
    public int ConsoleCaptureLimit { get; init; } = 1024 * 1024;
    /// <summary>Host errors (panics, traps, fatal errors). The exit reason is also in <see cref="LinuxMachine.ExitResult"/>.</summary>
    public Action<string>? Log { get; init; }
    /// <summary>Verbose host diagnostics.</summary>
    public Action<string>? Trace { get; init; }
    /// <summary>
    /// A distro image file (an erofs or ext4 file system labelled kwroot, see <see cref="DistroImages"/>), attached
    /// read-only as the first disk. The bundled base initramfs mounts it under an overlay root and runs its init;
    /// changes to the root go to the data disk when there is one, else to memory.
    /// </summary>
    public string? DistroImage { get; init; }
    /// <summary>Disks attached after the distro image. The caller keeps ownership and disposes them.</summary>
    public IReadOnlyList<IBlockDevice> Disks { get; init; } = [];
    /// <summary>
    /// The persistent data disk (an ext4 file system labelled kwdata, mounted at /data), attached last. A missing file
    /// is created from the kernel's bundled template.
    /// </summary>
    public string? DataDiskPath { get; init; }
    /// <summary>Offer the vsock device, which <see cref="LinuxMachine.ExecuteAsync"/> and <see cref="LinuxMachine.SpawnAsync"/> need.</summary>
    public bool EnableVsock { get; init; } = true;
    /// <summary>
    /// Use the guest kernel's TCP relay for <see cref="LinuxMachine.ConnectGuestAsync"/> and port forwards
    /// once kwtty has answered. Older kernels keep using kwtty CONNECT. On by default; set RULIDOT_KERNEL_RELAY=0 to opt out.
    /// </summary>
    public bool EnableKernelTcpRelay { get; init; } = Environment.GetEnvironmentVariable("RULIDOT_KERNEL_RELAY") != "0";
    /// <summary>
    /// Offer kwshm (/dev/kwshm in the guest, <see cref="LinuxMachine.Shm"/> on the host): guest shmem files read and
    /// written in place. The guest's Wayland relay passes its apps' buffers to the host through it. Off by default.
    /// </summary>
    public bool EnableShm { get; init; }
    /// <summary>
    /// Offer a virtual keyboard, relative mouse and absolute pointer as Linux evdev devices.
    /// Send events through <see cref="LinuxMachine.Input"/>. Off by default.
    /// </summary>
    public bool EnableInput { get; init; }
    /// <summary>
    /// Offer a virtio-gpu device with this display (/dev/dri/card0 and renderD128 in the guest,
    /// <see cref="LinuxMachine.Gpu"/> on the host): KMS for the guest's programs on one scanout. The guest renders in
    /// software, or with <see cref="VirtioGpuOptions.Virgl"/>, where the host can, on the host's OpenGL. Null, the
    /// default, for none.
    /// </summary>
    public VirtioGpuOptions? Gpu { get; init; }
    /// <summary>
    /// Offer rlcdev: character devices of the guest (<c>/dev/NAME</c>) whose open, read, write, ioctl, poll and close
    /// <see cref="ManagedDevice"/>s answer (<see cref="LinuxMachine.ManagedDevices"/>; docs/managed-devices.md). The
    /// nodes of <see cref="ManagedDevicesOptions.Devices"/> are there before the guest's init runs. Null, the default,
    /// offers nothing. The kernel needs the rlcdev driver; a machine with managed devices cannot be in a snapshot yet.
    /// </summary>
    public ManagedDevicesOptions? ManagedDevices { get; init; }
    /// <summary>
    /// Offer a virtio balloon for free page reporting (on by default; <see cref="LinuxMachine.FreePageReporting"/>):
    /// the guest's kernel tells the host which of its memory is free, and the host gives the physical memory behind it
    /// back to the operating system. Without it, memory the guest used once stays in this process's working set while
    /// the machine runs, up to <see cref="MemoryMiB"/>, though the guest has freed it.
    /// </summary>
    public bool FreePageReporting { get; init; } = true;
    /// <summary>
    /// The guest's Ethernet device, e.g. <c>new NetStack(new NetStackOptions { HostLoopback = true })</c> (a user-mode
    /// NAT: the guest is 10.0.2.15 and reaches what this process can reach). Null for no network. The caller keeps
    /// ownership and disposes it.
    /// </summary>
    public INetworkDevice? Network { get; init; }
    /// <summary>
    /// Offer a sound card (<see cref="LinuxMachine.Sound"/>; docs/sound.md): ALSA card 0 (<c>hw:0,0</c>) and OSS
    /// <c>/dev/dsp</c> in the guest, whose playback goes to <see cref="SoundOptions.Output"/> (the host's speakers
    /// from Rulidot.Audio's <c>HostAudio.OpenOutput</c>, a WAV file, code of the application's) and whose capture,
    /// with <see cref="SoundOptions.Input"/>, comes from it. Null, the default, for none. The caller keeps ownership
    /// of the sink and source and disposes them.
    /// </summary>
    public SoundOptions? Sound { get; init; }
    /// <summary>
    /// How the kernel's CPU engine (kernel/cpu, docs/guest-cpu-engine.md) runs the guest's code: by its interpreter
    /// alone, with blocks of hot code as CIL, or with blocks as machine code of its own. Default: the best this
    /// process can have. One that it cannot have gives way to the next, and the log says so
    /// (<see cref="LinuxMachine.GuestCodeRunner"/> tells what runs).
    /// </summary>
    public GuestCpuEngine CpuEngine { get; init; }
    /// <summary>
    /// Whether the kernel's CPU runs the guest's code in a virtual machine of the host's hypervisor: off, auto (where
    /// this process can have one, and the log says why not where it cannot), or required (the machine does not start
    /// without one). It is for Windows on x64 with the Windows Hypervisor Platform turned on and Linux on x64 with
    /// KVM (/dev/kvm that the user may open), with machine code (<see cref="CpuEngine"/>); and, with the guest's code
    /// unchanged, for Windows on arm64 with the same platform (from Windows 11 24H2 on; one machine of a process at a
    /// time) and for macOS on Apple silicon (Hypervisor.framework), where the process's executable is signed with the
    /// entitlement <c>com.apple.security.hypervisor</c>. Default: what the environment variable RULIDOT_HYPERVISOR
    /// says, else off.
    /// </summary>
    public GuestCpuHypervisor Hypervisor { get; init; }
    /// <summary>
    /// With <see cref="Hypervisor"/>: latency (the virtual machine's processor stays in it and takes a core of the
    /// host's beside the kernel's while the guest runs: the fastest) or efficiency (microseconds for each of the guest's
    /// system calls and faults, and no core waits). Default: RULIDOT_HYPERVISOR_MODE, else latency.
    /// </summary>
    public GuestCpuHypervisorMode HypervisorMode { get; init; }
    /// <summary>
    /// The kernel's functions that are too large for CoreCLR's JIT to optimize are compiled in several methods:
    /// see <see cref="KernelOptions.SplitKernelFunctions"/>. On by default. False
    /// runs the kernel with every function whole (to compare): a saved assembly (<see cref="UseKernelAssembly"/>) is
    /// only used then if it was saved so. A precompiled kernel (<see cref="Precompile"/>) has whole functions
    /// either way: crossgen2 optimizes them whatever their size.
    /// </summary>
    public bool SplitKernelFunctions { get; init; } = true;
    /// <summary>
    /// The guest's CPUs (1 to <see cref="KernelHost.MaxCpus"/>). One, the default, runs the bundle's UP kernel. More
    /// run its SMP kernel, which the bundle carries as a patch: every CPU is an instance of that kernel on one
    /// shared memory with threads of its own, so the guest's programs run at the same time, on as many of the
    /// host's processors. A kernel file without the patch runs on one CPU (unless it is an SMP kernel itself).
    /// </summary>
    public int Cpus { get; init; } = 1;
    /// <summary>
    /// Wake a guest task's thread on the processor of the task that hands over to it (Linux; ignored elsewhere): see
    /// <see cref="KernelOptions.PlaceTasks"/>. On by default.
    /// </summary>
    public bool PlaceTasks { get; init; } = true;
    /// <summary>
    /// Run the kernel precompiled to native code (ReadyToRun, see <see cref="KernelPrecompiler"/>) instead of compiling
    /// it to CIL at start-up: guest code runs a few percent faster (a tenth right after the start), and the kernel starts without
    /// compiling. The image is cached; when it is missing, <see cref="LinuxMachine.StartAsync"/> builds it first (about
    /// ten seconds, and crossgen2 is downloaded the first time). If that fails, the kernel is compiled at start-up.
    /// Off by default, so that nothing is built or downloaded unasked.
    /// </summary>
    public bool Precompile { get; init; }
    /// <summary>
    /// Run the kernel's saved assembly (<see cref="KernelAssembly"/>: <c>unkernel.cil.dll</c> next to the kernel, as
    /// the repository's <c>kernel/</c> has; <c>unkernel.smp.cil.dll</c> for the SMP kernel of several
    /// <see cref="Cpus"/>, every one of which runs a copy of it) instead of compiling the kernel to CIL at start-up,
    /// when it is current. On by default.
    /// </summary>
    public bool UseKernelAssembly { get; init; } = true;
    /// <summary>Where precompiled kernels are kept, where crossgen2 comes from, progress.</summary>
    public KernelPrecompilerOptions? PrecompilerOptions { get; init; }
    /// <summary>
    /// Run the guest on a guarded memory: address space is reserved behind it (8 GiB, inaccessible), and the kernel's
    /// code accesses memory without bounds checks, which is markedly faster. An access out
    /// of bounds (a bug in the kernel or in generated code) then stops the whole process with an access violation,
    /// where a checked access ends the machine with a trap (<see cref="ExitKind.Trap"/>). False checks every access;
    /// so does a process that cannot reserve the address space.
    /// </summary>
    public bool GuardedMemory { get; init; } = true;
    /// <summary>
    /// Resume this snapshot (<see cref="LinuxMachine.SnapshotAsync"/>) instead of booting. It needs the same kernel, the
    /// same disks unchanged (<see cref="DistroImage"/>, <see cref="Disks"/> and <see cref="DataDiskPath"/> as they were;
    /// <see cref="KernelSnapshot.DistroDisk"/> names the distro image) and the same devices (<see cref="EnableVsock"/>,
    /// <see cref="Network"/> with the same MAC, <see cref="EnableShm"/>, <see cref="EnableInput"/>, <see cref="FreePageReporting"/>, <see cref="Sound"/> with or
    /// without its <see cref="SoundOptions.Input"/>; no <see cref="Gpu"/>), and runs on the
    /// snapshot's CPUs: <see cref="Cpus"/>, <see cref="MemoryMiB"/>, <see cref="CommandLine"/>,
    /// <see cref="ExtraCommandLine"/> and <see cref="Initrd"/> do not apply. <see cref="LinuxMachine.StartAsync"/> fails
    /// with a <see cref="SnapshotException"/> naming what does not match. Mounts survive, given their file systems again
    /// (<see cref="RestoreMounts"/>); programs and port forwards of the old machine do not (their vsock connections are
    /// reset in the guest), nor do the guest's TCP connections.
    /// </summary>
    public KernelSnapshot? Restore { get; init; }
    /// <summary>
    /// With <see cref="Restore"/>: the file system for each mount the snapshot has (<see cref="VsockSnapshot.Mounts"/>), by
    /// guest path and read-only as it was: a host directory (<c>new HostMount(directory, guestPath)</c>) or a
    /// <see cref="ManagedFileSystem"/> (<c>new HostMount(fileSystem, guestPath)</c>). Each continues where it was, with
    /// the guest's open files opened again on it by path (what a <see cref="ManagedFile"/> held is not in the snapshot:
    /// the file system keeps what it needs), and is in <see cref="LinuxMachine.Mounts"/> once the machine started. A
    /// restore without one for each mount of the snapshot, or with one for a path the snapshot has nothing mounted at,
    /// is refused (<see cref="LinuxMachine.MountAsync(string, string, bool, CancellationToken)"/> mounts more).
    /// </summary>
    public IReadOnlyList<HostMount> RestoreMounts { get; init; } = [];

    /// <summary>
    /// Host commands: methods of the host that the guest runs as programs (<see cref="HostCommand"/>), served from the
    /// start. Their names are in the guest's /run/kw/bin once its kwtty answers (<see cref="LinuxMachine.SpawnAsync"/>
    /// and <see cref="LinuxMachine.ExecuteAsync"/> wait for that: <see cref="HostCommandTable.Ready"/>), and their paths
    /// from the first process on where the initramfs can carry a link (in the base shell's root, or under a directory
    /// that the kw layer above a distro's root has, such as /usr/bin or /usr/local/bin), else from the first sync.
    /// With <see cref="Restore"/>, what the snapshot's guest had is replaced by these. Needs <see cref="EnableVsock"/>.
    /// <see cref="LinuxMachine.Commands"/> adds and removes commands while the machine runs.
    /// </summary>
    public IReadOnlyList<HostCommand> Commands { get; init; } = [];
}

/// <summary>Statistics of the running kernel.</summary>
/// <param name="TaskSwitches">Switches from one guest task to another.</param>
/// <param name="TaskThreads">Host threads started for tasks (a dead task's thread runs the next new task).</param>
/// <param name="Idles">Times the kernel had nothing to run and waited for an event.</param>
/// <param name="TasksStarted">Tasks started: the guest's processes and threads, and the kernel's own threads.</param>
public sealed record LinuxMachineStatistics(long TaskSwitches, int TaskThreads, long Idles, int TasksStarted = 0);

/// <summary>
/// A virtual machine that runs the unkernel Linux kernel (Wasm) compiled to CIL.
/// An instance can be started only once.
/// </summary>
public sealed class LinuxMachine : IAsyncDisposable
{
    private readonly LinuxMachineOptions _options;
    private readonly WasmModule _module;
    // The module is the SMP kernel that the kernel file carries as a patch, not the file's own kernel: its saved
    // assembly is the other one next to the file (KernelAssembly.GetSmpPath)
    private readonly bool _patched;
    private readonly KernelHost _host;
    private readonly TaskCompletionSource<ExitResult> _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private ExitResult? _exitResult; // (under _lock: there from the last change of the state on, before _completion has it)
    private readonly Lock _lock = new();
    private LinuxMachineState _state = LinuxMachineState.Created;
    private Task? _starting;
    private bool _completed;

    // Captured console output (positions count characters from the start of the output)
    private readonly StringBuilder _console = new();
    private readonly Decoder _decoder = Encoding.UTF8.GetDecoder();
    private long _consoleBase;
    private long _readPosition;
    private TaskCompletionSource _consoleChanged = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private readonly List<IBlockDevice> _ownedDisks = [];

    private LinuxMachine(string kernelPath, LinuxMachineOptions options)
    {
        _options = options;
        KernelPath = kernelPath;
        if (options.Commands.Count > 0 && !options.EnableVsock)
            throw new HostCommandException("ENODEV", "host commands need the vsock device (LinuxMachineOptions.EnableVsock)");
        if (options.Commands.GroupBy(c => c.Name, StringComparer.Ordinal).FirstOrDefault(g => g.Count() > 1) is { } twice)
            throw new ArgumentException($"two host commands are named {twice.Key}", nameof(options));
        // A restored machine runs on the snapshot's CPUs (each task is held on the CPU it ran on)
        int cpus = options.Restore?.Cpus ?? options.Cpus;
        StartTrace.Mark("machine: to be made");
        var kernel = ParsedKernel.For(kernelPath, options);
        StartTrace.Mark("machine: kernel parsed");
        _patched = kernel.Patched;
        foreach (string message in kernel.Traces) options.Trace?.Invoke(message);
        foreach (string message in kernel.Logs) options.Log?.Invoke(message);
        var module = _module = kernel.Module;
        KernelTcpRelayEnabled = options.EnableKernelTcpRelay && module.Exports.Any(e => e.Name == "kw_tcp_relay_v1");
        var disks = new List<IBlockDevice>();
        try
        {
            if (options.DistroImage is { } distro)
            {
                var image = new FileBlockDevice(distro, readOnly: true) { SnapshotKind = "distro" };
                _ownedDisks.Add(image);
                disks.Add(image);
            }
            disks.AddRange(options.Disks);
            if (options.DataDiskPath is { } data)
            {
                if (!File.Exists(data) && options.Restore is not null)
                    throw new SnapshotException($"snapshot: the data disk {data} does not exist");
                if (!File.Exists(data))
                {
                    var template = KernelHost.GetBundledDataDiskTemplate(module)
                        ?? throw new InvalidOperationException($"the data disk {data} does not exist and the kernel has no data disk template to create it from");
                    KwsparseImage.Parse(template).WriteImageFile(data);
                }
                var disk = new FileBlockDevice(data);
                _ownedDisks.Add(disk);
                disks.Add(disk);
            }
        }
        catch
        {
            foreach (var d in _ownedDisks) d.Dispose();
            throw;
        }

        _host = new KernelHost(module, new KernelOptions
        {
            MemoryMiB = options.MemoryMiB,
            Cpus = cpus,
            CommandLine = options.CommandLine,
            ExtraCommandLine = options.ExtraCommandLine,
            Initrd = WithBootLinks(module, options),
            ConsoleSize = options.ConsoleSize,
            ConsoleOutput = OnConsoleOutput,
            Log = options.Log ?? (_ => { }),
            Trace = options.Trace,
            Disks = disks,
            EnableVsock = options.EnableVsock,
            EnableShm = options.EnableShm,
            EnableInput = options.EnableInput,
            FreePageReporting = options.FreePageReporting,
            Gpu = options.Gpu,
            ManagedDevices = options.ManagedDevices,
            Network = options.Network,
            Sound = options.Sound,
            CpuEngine = options.CpuEngine,
            Hypervisor = options.Hypervisor,
            HypervisorMode = options.HypervisorMode,
            SplitKernelFunctions = options.SplitKernelFunctions,
            PlaceTasks = options.PlaceTasks,
            GuardedMemory = options.GuardedMemory,
            Restore = options.Restore,
            RestoreMounts = options.RestoreMounts,
        });
        Commands = new HostCommandTable(this, _host.Vsock, options.Log);
        try
        {
            Commands.Initialize(options.Commands, options.Restore?.Devices.Vsock);
        }
        catch
        {
            _host.Dispose();
            foreach (var d in _ownedDisks) d.Dispose();
            throw;
        }
        _host.CommandSnapshots = Commands.Save;
    }

    /// <summary>
    /// The initramfs to boot: the given or bundled one, with the boot links of the commands' paths appended
    /// (<see cref="HostCommandTable.BuildBootLinks"/>). A restore unpacks none.
    /// </summary>
    private static byte[]? WithBootLinks(WasmModule module, LinuxMachineOptions options)
    {
        if (options.Restore is not null || !options.Commands.Any(c => c.Paths.Count > 0) || options.Initrd is { Length: 0 }) return options.Initrd;
        var bundled = KernelHost.GetBundledBoot(module);
        if ((options.Initrd ?? bundled.Initrd) is not { Length: > 0 } initrd) return options.Initrd;
        // The base shell's root is the initramfs; a distro's is an overlay with the initramfs's kw layer above it
        string cmdline = $"{options.CommandLine ?? bundled.CommandLine} {options.ExtraCommandLine}";
        bool baseRoot = options.DistroImage is null || cmdline.Split(' ', StringSplitOptions.RemoveEmptyEntries).Contains("kw.root=base");
        if (HostCommandTable.BuildBootLinks(initrd, options.Commands, baseRoot, out var linked) is not { } links) return options.Initrd;
        options.Trace?.Invoke($"[host] host commands: links at boot for {string.Join(", ", linked)}");
        // The next archive starts on a 4-byte boundary (the kernel skips the zeros between archives)
        return [.. initrd, .. new byte[(4 - initrd.Length % 4) % 4], .. links];
    }

    /// <summary>Loads the kernel (<see cref="StartAsync"/> compiles and starts it).</summary>
    public static LinuxMachine Create(LinuxMachineOptions? options = null)
    {
        options ??= new LinuxMachineOptions();
        string path = options.KernelPath ?? FindKernel()
            ?? throw new FileNotFoundException("unkernel.wasm was not found: set LinuxMachineOptions.KernelPath or RULIDOT_KERNEL, reference the Rulidot.Kernel package (kernel/unkernel.wasm beside the application), or run from the repository (kernel/unkernel.wasm)");
        return new LinuxMachine(path, options);
    }

    /// <summary>
    /// Finds the default kernel: the RULIDOT_KERNEL environment variable, then kernel/unkernel.wasm (the
    /// repository's, or the one the Rulidot.Kernel package lays beside the application) or artifacts/unkernel.wasm in
    /// the current directory or the application directory or any of their parents. Where there is no kernel file but
    /// the kernel's saved assembly (unkernel.cil.dll, which keeps the kernel's module), the kernel file's name
    /// beside it: a machine of that path runs with the assembly alone (<see cref="IsKernelThere"/>). Where there is
    /// neither and the process has the kernel linked into it with its module (Native AOT), where the file would be
    /// beside the application: a machine of that path runs the linked kernel as it is.
    /// </summary>
    public static string? FindKernel()
    {
        if (Environment.GetEnvironmentVariable("RULIDOT_KERNEL") is { Length: > 0 } env && File.Exists(env)) return env;
        string? alone = null;
        foreach (var baseDir in new[] { Environment.CurrentDirectory, AppContext.BaseDirectory })
        {
            for (var dir = new DirectoryInfo(baseDir); dir is not null; dir = dir.Parent)
            {
                foreach (var folder in (ReadOnlySpan<string>)["kernel", "artifacts"])
                {
                    var candidate = Path.Combine(dir.FullName, folder, "unkernel.wasm");
                    if (File.Exists(candidate)) return candidate;
                    // (the kernel's saved assembly without the kernel file: it keeps the kernel's module, and a
                    // machine runs with it alone. The name is the kernel file's all the same; a file is preferred.)
                    if (alone is null && File.Exists(KernelAssembly.GetPath(candidate))) alone = candidate;
                }
            }
        }
        return alone ?? (KernelHost.LinkedModule() is not null ? Path.Combine(AppContext.BaseDirectory, "kernel", "unkernel.wasm") : null);
    }

    /// <summary>
    /// Whether a machine can be made of the kernel at <paramref name="kernelPath"/>: the kernel file is there, or
    /// its saved assembly beside it, which keeps the kernel's module (<see cref="KernelAssembly.GetPath"/>), or
    /// the process has the kernel linked into it with its module.
    /// </summary>
    public static bool IsKernelThere(string kernelPath)
        => File.Exists(kernelPath) || File.Exists(KernelAssembly.GetPath(kernelPath)) || KernelHost.LinkedModule() is not null;

    public string KernelPath { get; }

    public LinuxMachineState State
    {
        get { lock (_lock) return _state; }
    }

    /// <summary>
    /// Raised when the state changes (on any thread). The last one, Stopped or Faulted, is raised before
    /// <see cref="Completion"/> completes, with <see cref="ExitResult"/> already there.
    /// </summary>
    public event EventHandler<LinuxMachineState>? StateChanged;

    /// <summary>Completes when the kernel exits, once <see cref="StateChanged"/> has said so.</summary>
    public Task<ExitResult> Completion => _completion.Task;

    /// <summary>How the kernel exited; null while it has not.</summary>
    public ExitResult? ExitResult
    {
        get { lock (_lock) return _exitResult; }
    }

    /// <summary>The kernel banner (linux_banner). Available once started.</summary>
    public string? Banner => _host.Banner;

    /// <summary>Where the start-up time went. Available once started.</summary>
    public BootTimings? Timings => _host.Timings;

    public LinuxMachineStatistics Statistics => new(_host.TaskSwitches, _host.TaskThreads, _host.Idles, _host.TasksStarted);

    /// <summary>What runs the guest's code, in a few words, for a log: "the guest CPU engine, x64 code" (or arm64). Known once the machine has started.</summary>
    public string GuestCodeRunner => _host.GuestCodeRunner;

    /// <summary>
    /// Whether the kernel's CPU for guest code is the one in the kernel's own assembly (the saved assembly holds
    /// both: eng/update-kernel), and not of an assembly beside the application. Known once the kernel has started.
    /// </summary>
    public bool GuestCpuIsOfTheKernelsAssembly => _host.GuestCpuIsOfTheKernelsAssembly;

    /// <summary>What the kernel's CPU engine counts, by the names its side gives them ("instructions", "blocks", ...: kernel/cpu).</summary>
    public IReadOnlyDictionary<string, long>? GuestCpuCounters => _host.GuestCpuCounters;

    /// <summary>What the kernel's CPU engine did, as its side words it for a log.</summary>
    public IReadOnlyList<string>? GuestCpuReport => _host.GuestCpuReport;

    /// <summary>
    /// The pages of the guest's memory that this process has written so far (page numbers, in pages of
    /// <see cref="Environment.SystemPageSize"/>, in order): for <see cref="SnapshotMemory.WrittenPages"/> of the
    /// snapshot that the machine was restored from, which has the next machine restored from it write them ahead of
    /// its guest. Null where the system does not tell (Linux tells).
    /// </summary>
    public int[]? GetWrittenMemoryPages() => _host.GetWrittenMemoryPages();

    /// <summary>The guest's CPUs: one unless the kernel is an SMP kernel (<see cref="LinuxMachineOptions.Cpus"/>).</summary>
    public int Cpus => _host.Cpus;

    /// <summary>The CPUs the kernel has brought up so far.</summary>
    public int CpusStarted => _host.CpusStarted;

    /// <summary>Whether the started machine runs on a guarded memory, without bounds checks (<see cref="LinuxMachineOptions.GuardedMemory"/>).</summary>
    public bool GuardedMemory => _host.GuardedMemory;

    /// <summary>
    /// Starts the kernel: compiled to CIL (or its saved assembly, <see cref="KernelAssembly"/>, when it is current), or precompiled (<see cref="LinuxMachineOptions.Precompile"/>, building the
    /// image first when it is not cached). Completes once the kernel is running (it does not wait for a shell). Only
    /// building the precompiled image can be cancelled.
    /// </summary>
    public Task StartAsync(CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            if (_state != LinuxMachineState.Created) throw new InvalidOperationException($"the machine is {_state}");
            _starting = StartCoreAsync(cancellationToken);
            return _starting;
        }
    }

    private async Task StartCoreAsync(CancellationToken cancellationToken)
    {
        SetState(LinuxMachineState.Starting);
        StartTrace.Mark("machine: starting");
        Task<ExitResult> exited;
        try
        {
            string? precompiled = await ChooseKernelAssemblyAsync(_module, KernelPath, _patched, _options, build: true, cancellationToken).ConfigureAwait(false);
            StartTrace.Mark("machine: kernel assembly chosen");
            // Task.Run would unwrap and wait for the inner task (the kernel's exit); StartNew waits only for compile and start
            exited = await Task.Factory.StartNew(() => _host.StartAsync(precompiled), cancellationToken,
                TaskCreationOptions.DenyChildAttach, TaskScheduler.Default).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _host.Stop("start failed");
            Complete(new ExitResult(ExitResult.CodeFatal, ex.Message, ExitKind.Fatal, ex));
            throw;
        }

        if (_host.RestoredMounts.Count > 0)
        {
            var server = _host.FileServer;
            lock (_mountLock)
            {
                foreach (var export in _host.RestoredMounts)
                    _mounts.Add(new GuestMount(this, server, export, export.GuestPath!));
            }
        }
        lock (_lock)
        {
            if (_state == LinuxMachineState.Starting) _state = LinuxMachineState.Running;
        }
        Commands.OnStarted();
        StateChanged?.Invoke(this, LinuxMachineState.Running);
        if (_host.ManagedDevices is { } devices && _host.Vsock is { } vsock) _ = WatchManagedDevicesAsync(devices, vsock);
        _ = exited.ContinueWith(t => Complete(t.Result), CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    /// <summary>
    /// The assembly a machine of these options runs its kernel from, or null when the kernel is compiled at its
    /// start: the kernel compiled to CIL ahead of time (the repository's kernel/unkernel.cil.dll) when it is current,
    /// or with <see cref="LinuxMachineOptions.Precompile"/> the precompiled image, which is built first when it is
    /// not cached and <paramref name="build"/> says so.
    /// </summary>
    private static async Task<string?> ChooseKernelAssemblyAsync(WasmModule module, string kernelPath, bool patched, LinuxMachineOptions options, bool build, CancellationToken cancellationToken)
    {
        // (a process that can load no assembly runs the kernel that is linked into it, which the host finds itself)
        if (!System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported) return null;
        string assemblyPath = patched ? KernelAssembly.GetSmpPath(kernelPath) : KernelAssembly.GetPath(kernelPath);
        // (with the precompiled kernel the saved assembly is asked about but not loaded: what it says is noted where the images are)
        if (options.Precompile && options.UseKernelAssembly)
            KernelAssembly.Prime(assemblyPath, Path.Combine(KernelPrecompiler.CacheRoot(options.PrecompilerOptions), "kernels"));
        var assemblyStatus = options.UseKernelAssembly ? KernelAssembly.Check(module, assemblyPath, options.GuardedMemory) : KernelAssemblyStatus.Missing;
        string? saved = assemblyStatus == KernelAssemblyStatus.Current ? assemblyPath : null;
        // It runs as it was saved: with the kernel's huge functions split, normally (SplitKernelFunctions)
        string? precompiled = saved is not null && (options.SplitKernelFunctions || !KernelAssembly.IsSplit(saved)) ? saved : null;
        if (build && assemblyStatus is KernelAssemblyStatus.Stale or KernelAssemblyStatus.Invalid)
            options.Trace?.Invoke($"[host] {assemblyPath} is not of this kernel and compiler (eng/update-kernel saves it again); compiling the kernel");
        if (!options.Precompile) return precompiled;
        var precompilerOptions = (options.PrecompilerOptions ?? new KernelPrecompilerOptions()) with
        {
            GuardedMemory = options.GuardedMemory,
            KernelAssemblyPath = options.PrecompilerOptions?.KernelAssemblyPath ?? saved,
        };
        if (!build) return KernelPrecompiler.FindCached(module, precompilerOptions) ?? precompiled;
        try
        {
            return await KernelPrecompiler.PrecompileAsync(module, precompilerOptions, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            options.Log?.Invoke($"[host] the kernel cannot be precompiled ({ex.Message}); {(precompiled is null ? "compiling it at start-up" : $"running {precompiled}")}");
            return precompiled;
        }
    }

    /// <summary>
    /// Loads the kernel that a machine of these options will run, ahead of the machine's start and on other threads:
    /// the kernel file is parsed, and its saved assembly, or with <see cref="LinuxMachineOptions.Precompile"/> its
    /// precompiled image when that is in the cache (it is not built here), is loaded. The first machine of the
    /// process with these options then starts with all of that done, a tenth of a second sooner in a new process.
    /// For a process that knows it will run a machine and has something else to do first; a machine that is
    /// disposed leaves its kernel for the next anyway, and nothing is loaded then. What cannot be loaded here is left
    /// to the machine's start to report.
    /// </summary>
    public static Task PreloadKernelAsync(LinuxMachineOptions? options = null)
    {
        options ??= new LinuxMachineOptions();
        return Task.Run(async () =>
        {
            try
            {
                if ((options.KernelPath ?? FindKernel()) is not { } path || !IsKernelThere(path)) return;
                var kernel = ParsedKernel.For(path, options);
                StartTrace.Mark("machine: kernel parsed ahead");
                if (await ChooseKernelAssemblyAsync(kernel.Module, path, kernel.Patched, options, build: false, CancellationToken.None).ConfigureAwait(false) is { } assembly)
                    await KernelHost.PreloadAsync(kernel.Module, assembly).ConfigureAwait(false);
                StartTrace.Mark("machine: kernel loaded ahead");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or BadImageFormatException or Rulidot.Runtime.Wasm.WasmFormatException)
            {
            }
        });
    }

    /// <summary>
    /// Saves the running machine (<see cref="KernelHost.SnapshotAsync"/>): the kernel parks every task and the host
    /// copies the guest's memory and seals the disks at the point where all the guest's state is in memory. Without
    /// <see cref="SnapshotOptions.Stop"/> or <see cref="SnapshotOptions.Commit"/> the machine runs on, and its next write
    /// to a disk makes the snapshot unrestorable with that disk; with either, it stops after the snapshot
    /// (<see cref="LinuxMachineState.Stopped"/>). <see cref="KernelSnapshot.SaveAsync"/> writes it to a file, and
    /// <see cref="LinuxMachineOptions.Restore"/> resumes it in a new machine.
    /// </summary>
    /// <exception cref="InvalidOperationException">The machine is not running, or a snapshot is in progress.</exception>
    /// <exception cref="NotSupportedException">The machine cannot be in a snapshot (a graphics card, managed devices, or a kernel without kw_resume).</exception>
    /// <exception cref="SnapshotException">The snapshot failed (a disk that cannot be in one, a task that did not park, I/O in flight); the machine runs on.</exception>
    public Task<KernelSnapshot> SnapshotAsync(SnapshotOptions? options = null, CancellationToken cancellationToken = default)
    {
        if (State != LinuxMachineState.Running) throw new InvalidOperationException($"snapshot: the machine is {State}");
        return _host.SnapshotAsync(options, cancellationToken);
    }

    /// <summary>Stops the kernel and waits for it to end (the guest does not shut down cleanly).</summary>
    public async Task<ExitResult> StopAsync()
    {
        Task? starting;
        lock (_lock)
        {
            switch (_state)
            {
                case LinuxMachineState.Created:
                    _state = LinuxMachineState.Stopped;
                    starting = null;
                    break;
                case LinuxMachineState.Stopped or LinuxMachineState.Faulted:
                    return _completion.Task.Result;
                default:
                    starting = _starting;
                    break;
            }
        }

        if (starting is null)
        {
            Complete(new ExitResult(ExitResult.CodePowerOff, "stopped before start", ExitKind.Stopped));
            return await _completion.Task.ConfigureAwait(false);
        }

        SetState(LinuxMachineState.Stopping);
        try
        {
            await starting.ConfigureAwait(false);
        }
        catch
        {
            // A failed start is already reflected in Completion
        }
        _host.Stop("stopped by the host");
        return await _completion.Task.ConfigureAwait(false);
    }

    /// <summary>
    /// Stops the machine if it runs and takes it apart: once its threads have unwound, its memory is freed and its
    /// compiled kernel is kept for the next machine of the process (<see cref="KernelHost.TearDownAsync"/>), so a
    /// process that runs machine after machine does not grow, and the next machine starts without loading the kernel.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        if (!_completion.Task.IsCompleted) await StopAsync().ConfigureAwait(false);
        // Handlers of host commands see Aborted; they hold nothing of the machine but their context
        await Commands.DrainAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        await _host.TearDownAsync().ConfigureAwait(false);
        _host.Dispose();
        // A request still running fails with EIO; the kernel is gone anyway
        foreach (var d in _ownedDisks) d.Dispose();
    }

    /// <summary>The machine has been taken apart by <see cref="DisposeAsync"/>: its memory is freed and its kernel kept for the next machine.</summary>
    public bool IsTornDown => _host.IsTornDown;

    /// <summary>
    /// The compiled kernels of this process: loaded, taken again by a machine from one that was disposed, and kept for
    /// the next machine (<see cref="KernelHost.ReuseStatistics"/>).
    /// </summary>
    public static KernelReuseStatistics KernelReuse => KernelHost.ReuseStatistics;

    /// <summary>
    /// A kernel file as machines run it, parsed once per process: the file's own kernel or the SMP kernel it carries
    /// (<see cref="LinuxMachineOptions.Cpus"/>, or a restored snapshot's CPUs). A machine's compiled kernel is
    /// bound to the module it was parsed into, and kept for the next machine of the same module, so machines share
    /// the module as well as the time and the memory its parse takes. A file that changes is parsed again.
    /// </summary>
    private sealed record ParsedKernel(WasmModule Module, bool Patched, string[] Traces, string[] Logs)
    {
        private const int Kept = 4;
        private static readonly Lock s_lock = new();
        private static readonly List<(string Key, ParsedKernel Kernel)> s_parsed = [];

        public static ParsedKernel For(string path, LinuxMachineOptions options)
        {
            bool smp = (options.Restore?.Cpus ?? options.Cpus) > 1;
            // An application with the kernel linked in (Native AOT) runs a machine of more than one CPU on the SMP
            // kernel linked beside it (eng/update-kernel saves the two of one kernel file): where the kernel file, or
            // the lack of one, is the linked kernel's, as the UP kernel's parse tells
            if (smp && !System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported && KernelHost.LinkedModule() is { } linked)
            {
                var up = For(path, options, smp: false);
                if (!ReferenceEquals(up.Module, linked)
                    && Rulidot.Runtime.Compilation.WasmCompiler.GetIdentity(up.Module).PieceDigests != Rulidot.Runtime.Compilation.WasmCompiler.GetIdentity(linked).PieceDigests)
                    throw new InvalidDataException($"{path} is not the kernel that is linked into this application, which runs that kernel only");
                return new ParsedKernel(KernelHost.LinkedSmpModule()
                    ?? throw new NotSupportedException("this application has its kernel linked in (Native AOT) and no SMP kernel beside it: it runs machines of one CPU"), true, [], []);
            }
            return For(path, options, smp);
        }

        private static ParsedKernel For(string path, LinuxMachineOptions options, bool smp)
        {
            // What identifies the file's kernel is noted where the precompiled kernels are, for a process that was
            // asked for one of those or that runs the kernel linked into it: the others compile or load for longer
            // than hashing the file takes, and keep nothing where nobody asked them to
            string? notes = options.Precompile || !System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported
                ? Path.Combine(KernelPrecompiler.CacheRoot(options.PrecompilerOptions), "kernels") : null;
            lock (s_lock)
            {
                for (bool again = false; ; again = true)
                {
                    var file = new FileInfo(path);
                    // (without a kernel file the kernel is its saved assembly's, or the one linked in: FromAssemblyAlone)
                    var named = file.Exists ? file : new FileInfo(smp && File.Exists(KernelAssembly.GetSmpPath(path)) ? KernelAssembly.GetSmpPath(path) : KernelAssembly.GetPath(path));
                    string key = named.Exists ? $"{named.FullName}|{named.Length}|{named.LastWriteTimeUtc.Ticks}|smp={smp}" : $"{file.FullName}|linked|smp={smp}";
                    if (s_parsed.FindIndex(p => p.Key == key) is var found and >= 0) return s_parsed[found].Kernel;
                    ParsedKernel kernel;
                    // Linked and precompiled kernels have their own metadata notes.
                    var reader = notes is null && options.UseKernelAssembly && file.Exists && Environment.ProcessorCount > 1
                        ? KernelAssembly.ReadAhead(smp ? KernelAssembly.GetSmpPath(file.FullName) : KernelAssembly.GetPath(file.FullName))
                        : null;
                    try
                    {
                        kernel = Parse(file, smp, key, notes, options);
                    }
                    catch (IOException) when (!again && new FileInfo(path) is { Exists: true } now && (now.Length != file.Length || now.LastWriteTimeUtc != file.LastWriteTimeUtc))
                    {
                        // (the file was replaced between its being found and its being read: the one that is there now)
                        continue;
                    }
                    finally { reader?.Join(); }
                    if (s_parsed.Count == Kept) s_parsed.RemoveAt(0);
                    s_parsed.Add((key, kernel));
                    return kernel;
                }
            }
        }

        // The file's own kernel is opened: what a start takes of it is read and parsed (the sections that say what
        // the module is, its data, the initramfs when the host asks for it), and its code and its names stay in the
        // file until a compiler or a trace asks for them, which a process that has the kernel compiled never does
        // (WasmModule.OpenFile; 12 MB read and 14,000 functions parsed took 9 ms of every process's first start).
        // The SMP kernel is the file's kernel patched, which takes all of the file.
        private static ParsedKernel Parse(FileInfo file, bool smp, string key, string? notes, LinuxMachineOptions options)
        {
            bool patched = false;
            List<string> traces = [];
            WasmModule module;
            if (!file.Exists) return FromAssemblyAlone(file.FullName, smp, options);
            // The kernel's assembly keeps its module: when the file is noted as the kernel that the assembly a
            // start would load was saved from, nothing of the file is read (and the assembly is loaded by then)
            if (notes is not null && KernelFile.Noted(key, notes) is { } noted)
            {
                if (KernelHost.LinkedModule(file.Length, noted.Digests) is { } linked && !smp) return new ParsedKernel(linked, false, [], []);
                if (noted.CompilationId is { } id && System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported)
                {
                    foreach (bool smpAssembly in (ReadOnlySpan<bool>)(smp ? [true, false] : [false]))
                    {
                        if (KernelToLoad(id, file.FullName, smpAssembly, options) is not { } assembly || KernelHost.KeptModule(assembly) is not { } kept
                            || Rulidot.Runtime.Compilation.WasmCompiler.GetIdentity(kept).PieceDigests != noted.Digests) continue;
                        bool isSmp = smp && IsSmpKernel(kept);
                        return new ParsedKernel(kept, isSmp, smp && !isSmp ? [$"[host] {file.FullName} carries no SMP kernel"] : [], []);
                    }
                }
            }
            if (smp)
            {
                // The SMP kernel of the bundle: its kernel patched, with the bundle's initramfs, command line and data disk
                byte[] kernel = ReadWhole(file.FullName);
                if (KernelPatch.SmpKernelFromBundle(kernel) is { } patchedKernel)
                {
                    kernel = patchedKernel;
                    patched = true;
                }
                else traces.Add($"[host] {file.FullName} carries no SMP kernel");
                module = WasmModule.Open(kernel);
            }
            else module = WasmModule.OpenFile(file.FullName, file.Length, file.LastWriteTimeUtc);
            if (notes is not null) KernelFile.Identify(module, key, notes);
            return new ParsedKernel(module, patched, [.. traces], []);
        }

        private static bool IsSmpKernel(WasmModule kernel) => kernel.Imports.Any(i => i.Module == "unkernel" && i.Name == "wasm_cpu_start");

        // No kernel file: the kernel that is linked into the application, or the saved assembly beside where the
        // file would be, each with the module it keeps. What there is to compile is not there: the assembly is to
        // be this build's, for the memory and the functions that were asked for.
        private static ParsedKernel FromAssemblyAlone(string kernelPath, bool smp, LinuxMachineOptions options)
        {
            if (KernelHost.LinkedModule() is { } linked) return new ParsedKernel(linked, false, [], []);
            bool smpAssembly = smp && File.Exists(KernelAssembly.GetSmpPath(kernelPath));
            string saved = smpAssembly ? KernelAssembly.GetSmpPath(kernelPath) : KernelAssembly.GetPath(kernelPath);
            if (!File.Exists(saved))
                throw new FileNotFoundException($"the kernel was not found: neither {kernelPath} nor its saved assembly {saved}", kernelPath);
            if (options.Precompile && options.UseKernelAssembly)
                KernelAssembly.Prime(saved, Path.Combine(KernelPrecompiler.CacheRoot(options.PrecompilerOptions), "kernels"));
            string id = KernelAssembly.CompilationIdOf(saved)
                ?? throw new InvalidDataException($"{kernelPath} is not there, and {saved} is no saved kernel assembly");
            if (KernelToLoad(id, kernelPath, smpAssembly, options) is not { } assembly)
                throw new FileNotFoundException($"{kernelPath} is not there, and its saved assembly {saved} is not what these options run (the memory, the functions' split or the use of it): the kernel's code would have to be compiled", kernelPath);
            var kept = KernelHost.KeptModule(assembly)
                ?? throw new FileNotFoundException($"{kernelPath} is not there, and its saved assembly {saved} keeps no module of this build's (eng/update-kernel saves it with one)", kernelPath);
            bool isSmp = smp && IsSmpKernel(kept);
            return new ParsedKernel(kept, isSmp, smp && !isSmp ? [$"[host] {saved} is no SMP kernel"] : [], []);
        }

        // What a start of these options loads of the kernel of a compilation ID without building anything (as
        // ChooseKernelAssemblyAsync finds it), where that needs nothing of the kernel's code: null where the
        // code would be compiled, when the machine starts or for an image that is not built yet.
        private static string? KernelToLoad(string id, string kernelPath, bool smpAssembly, LinuxMachineOptions options)
        {
            string assemblyPath = smpAssembly ? KernelAssembly.GetSmpPath(kernelPath) : KernelAssembly.GetPath(kernelPath);
            if (options.Precompile && options.UseKernelAssembly)
                KernelAssembly.Prime(assemblyPath, Path.Combine(KernelPrecompiler.CacheRoot(options.PrecompilerOptions), "kernels"));
            string? saved = options.UseKernelAssembly && KernelAssembly.Check(id, assemblyPath, options.GuardedMemory) == KernelAssemblyStatus.Current ? assemblyPath : null;
            string? loadable = saved is not null && (options.SplitKernelFunctions || !KernelAssembly.IsSplit(saved)) ? saved : null;
            if (!options.Precompile) return loadable;
            var precompilerOptions = (options.PrecompilerOptions ?? new KernelPrecompilerOptions()) with
            {
                GuardedMemory = options.GuardedMemory,
                KernelAssemblyPath = options.PrecompilerOptions?.KernelAssemblyPath ?? saved,
            };
            if (KernelPrecompiler.FindCached(id, precompilerOptions) is { } image) return image;
            return KernelPrecompiler.FromSaved(id, precompilerOptions) is not null ? loadable : null;
        }

        // The file into a new array, a share of it on each of a few threads: most of reading 12 MB that the system
        // has in its cache is the array's memory being given its pages, which threads are given side by side
        // (6 ms on one thread, 2 on four; every process that runs a machine reads its kernel once)
        private static byte[] ReadWhole(string path)
        {
            using var file = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            long length = RandomAccess.GetLength(file);
            byte[] bytes = GC.AllocateUninitializedArray<byte>(checked((int)length));
            const int Least = 2 << 20;
            int shares = (int)Math.Clamp(length / Least, 1, Math.Min(Environment.ProcessorCount, 4));
            int each = (int)((length + shares - 1) / shares);
            Shares.Run(shares, share =>
            {
                int from = share * each, to = (int)Math.Min(length, from + (long)each);
                while (from < to)
                {
                    int read = RandomAccess.Read(file, bytes.AsSpan(from, to - from), from);
                    if (read == 0) throw new EndOfStreamException($"{path} is shorter than it was");
                    from += read;
                }
            });
            return bytes;
        }
    }

    // ---- Guest programs ----

    /// <summary>The host's end of vsock (host CID 2, guest CID 3), or null when it is disabled.</summary>
    public VsockHost? Vsock => _host.Vsock;

    /// <summary>The host's end of kwshm, or null when it is disabled (<see cref="LinuxMachineOptions.EnableShm"/>).</summary>
    public ShmDevice? Shm => _host.Shm;

    /// <summary>Virtual evdev devices, or null unless <see cref="LinuxMachineOptions.EnableInput"/> was set.</summary>
    public VirtualInput? Input => _host.Input;

    /// <summary>
    /// What free page reporting gave back to the operating system so far, or null without it
    /// (<see cref="LinuxMachineOptions.FreePageReporting"/>).
    /// </summary>
    public FreePageReportingStatistics? FreePageReporting => _host.FreePageReporting;

    /// <summary>The virtio-gpu device, or null when the guest is offered none (<see cref="LinuxMachineOptions.Gpu"/>).</summary>
    public VirtioGpu? Gpu => _host.Gpu;

    /// <summary>
    /// The sound card's host side (its streams' state and counters), or null when the guest is offered none
    /// (<see cref="LinuxMachineOptions.Sound"/>).
    /// </summary>
    public SoundDevice? Sound => _host.Sound;

    /// <summary>
    /// The guest's nodes served by this machine (<see cref="ManagedDeviceCollection.AddAsync(ManagedDeviceDefinition, CancellationToken)"/>
    /// adds one while it runs), or null without <see cref="LinuxMachineOptions.ManagedDevices"/>.
    /// </summary>
    public ManagedDeviceCollection? ManagedDevices => _host.ManagedDevices;

    /// <summary>
    /// Tells <see cref="ManagedDevices"/> when the guest's user space is up without its driver: the guest's kwtty
    /// server taking a connection means init has run, and built-in drivers bind during the initcalls before it, so a
    /// kernel whose rlcdev has not started by then has none. Nothing is tried once the driver has started.
    /// </summary>
    private async Task WatchManagedDevicesAsync(ManagedDeviceCollection devices, VsockHost vsock)
    {
        var ended = _completion.Task;
        try
        {
            if (await Task.WhenAny(vsock.Ready, devices.Ready, ended).ConfigureAwait(false) != vsock.Ready || !vsock.Ready.IsCompletedSuccessfully) return;
            while (!devices.Ready.IsCompleted && !ended.IsCompleted)
            {
                try
                {
                    var connection = await vsock.ConnectAsync(Kwtty.Port, TimeSpan.FromSeconds(30)).ConfigureAwait(false);
                    connection.Close();
                    devices.UserSpaceStarted();
                    return;
                }
                catch (VsockException ex) when (ex.Code == "ECONNREFUSED")
                {
                    // Not listening yet: the guest boots
                    await Task.WhenAny(Task.Delay(100), devices.Ready, ended).ConfigureAwait(false);
                }
            }
        }
        catch (Exception ex)
        {
            _options.Trace?.Invoke($"[host] managed devices: the guest's user space was not seen ({ex.Message})");
        }
    }

    internal bool KernelTcpRelayEnabled { get; }

    private VsockHost RequireVsock()
        => _host.Vsock ?? throw new InvalidOperationException("guest programs need the vsock device (LinuxMachineOptions.EnableVsock)");

    /// <summary>The machine's host commands (<see cref="LinuxMachineOptions.Commands"/>): add and remove them while it runs.</summary>
    public HostCommandTable Commands { get; }

    /// <summary>
    /// Starts <paramref name="file"/> (looked up in PATH unless it contains '/') in the guest on pipes, through the
    /// guest's kwtty server. Waits for the server while the guest boots (<see cref="GuestProcessOptions.ConnectTimeout"/>),
    /// and for the host commands the machine started with (<see cref="HostCommandTable.Ready"/>).
    /// </summary>
    /// <exception cref="GuestProcessException">The program could not be started (EREMOTE carries the guest's message).</exception>
    /// <exception cref="HostCommandException">The host commands the machine started with could not be put into the guest (thrown to the calls that waited for them).</exception>
    public Task<GuestProcess> SpawnAsync(string file, IEnumerable<string>? args = null, GuestProcessOptions? options = null, CancellationToken cancellationToken = default)
    {
        if (State is not (LinuxMachineState.Starting or LinuxMachineState.Running)) throw new InvalidOperationException($"the machine is {State}");
        var vsock = RequireVsock();
        string[] argv = [.. args ?? []];
        options ??= new GuestProcessOptions();
        if (Commands.Ready.IsCompleted) return GuestProcess.StartAsync(vsock, file, argv, options, cancellationToken);
        return WaitThenSpawnAsync();

        async Task<GuestProcess> WaitThenSpawnAsync()
        {
            await Commands.WaitReadyAsync(cancellationToken).ConfigureAwait(false);
            return await GuestProcess.StartAsync(vsock, file, argv, options, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary><see cref="SpawnAsync"/> without waiting for the host commands (for the machine's own work in the guest).</summary>
    private Task<GuestProcess> SpawnCoreAsync(string file, IEnumerable<string>? args, GuestProcessOptions options, CancellationToken cancellationToken)
    {
        if (State is not (LinuxMachineState.Starting or LinuxMachineState.Running)) throw new InvalidOperationException($"the machine is {State}");
        return GuestProcess.StartAsync(RequireVsock(), file, [.. args ?? []], options, cancellationToken);
    }

    /// <summary>
    /// Connects to a TCP port on the guest's 127.0.0.1 over vsock, with no network device needed.
    /// See <see cref="LinuxMachineOptions.EnableKernelTcpRelay"/>.
    /// </summary>
    /// <exception cref="GuestProcessException">ECONNREFUSED if nothing listens there, ETIMEDOUT if the connection timed out.</exception>
    public async Task<GuestSocket> ConnectGuestAsync(int port, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        if (State is not (LinuxMachineState.Starting or LinuxMachineState.Running)) throw new InvalidOperationException($"the machine is {State}");
        var vsock = RequireVsock();
        await Commands.WaitReadyAsync(cancellationToken).ConfigureAwait(false);
        var connectTimeout = timeout ?? TimeSpan.FromSeconds(60);
        // The kernel listens before init brings loopback up. Let kwtty wait out the boot as usual.
        // Once a relay request is sent, even a lost reply may mean a TCP connection was made.
        if (KernelTcpRelayEnabled && Volatile.Read(ref vsock.TtyAnswered) != 0)
            return await KernelTcpRelay.ConnectAsync(vsock, port, connectTimeout, cancellationToken).ConfigureAwait(false);
        VsockConnection connection;
        Kwtty.FrameReader reader;
        Kwtty.OpenedInfo opened;
        try
        {
            (connection, reader, opened) = await Kwtty.OpenSessionAsync(vsock, Kwtty.EncodeConnect(port), connectTimeout, cancellationToken).ConfigureAwait(false);
        }
        catch (GuestProcessException ex) when (ex.Code == "EREMOTE" && ex.Message.IndexOf(':') is > 0 and var colon && ex.Message[..colon].All(char.IsAsciiLetterUpper))
        {
            // "ECONNREFUSED: connect to 127.0.0.1:80: ..."
            throw new GuestProcessException(ex.Message[..colon], ex.Message, ex);
        }
        if ((opened.Features & Kwtty.FeatureConnect) == 0)
        {
            connection.Reset();
            throw new GuestProcessException("EREMOTE", "kwtty: the guest does not support CONNECT");
        }
        return new GuestSocket(connection, reader.TakeRest());
    }

    /// <summary>
    /// Listens on <paramref name="hostPort"/> (on 127.0.0.1 unless <paramref name="bindAddress"/> says otherwise; 0 picks
    /// a free port) and forwards each connection to the guest's 127.0.0.1:<paramref name="guestPort"/>.
    /// </summary>
    public PortForward ForwardPort(int hostPort, int guestPort, System.Net.IPAddress? bindAddress = null)
    {
        RequireVsock();
        return new PortForward(this, new System.Net.IPEndPoint(bindAddress ?? System.Net.IPAddress.Loopback, hostPort), guestPort, _options.Log);
    }

    /// <summary>
    /// Listens for UDP on <paramref name="hostPort"/> (on 127.0.0.1 unless <paramref name="bindAddress"/> says otherwise;
    /// 0 picks a free port) and forwards the datagrams to the guest's <paramref name="guestPort"/> on its network
    /// (10.0.2.15), from the gateway: it needs <see cref="LinuxMachineOptions.Network"/> to be a
    /// <see cref="Networking.NetStack"/> (see <see cref="Networking.UdpPortForward"/>).
    /// </summary>
    public Networking.UdpPortForward ForwardUdpPort(int hostPort, int guestPort, System.Net.IPAddress? bindAddress = null)
    {
        if (_options.Network is not Networking.NetStack stack)
            throw new InvalidOperationException("UDP is forwarded through the machine's NetStack, and it has none");
        return new Networking.UdpPortForward(stack, new System.Net.IPEndPoint(bindAddress ?? System.Net.IPAddress.Loopback, hostPort), guestPort, _options.Log);
    }

    private readonly Lock _mountLock = new();
    private readonly List<GuestMount> _mounts = [];

    /// <summary>
    /// The file systems mounted in the guest: by <see cref="MountAsync(string, string, bool, CancellationToken)"/> and
    /// <see cref="MountAsync(ManagedFileSystem, string, bool, CancellationToken)"/>, and those a restore continued
    /// (<see cref="LinuxMachineOptions.RestoreMounts"/>).
    /// </summary>
    public IReadOnlyList<GuestMount> Mounts
    {
        get { lock (_mountLock) return [.. _mounts]; }
    }

    internal void Unmounted(GuestMount mount)
    {
        lock (_mountLock) _mounts.Remove(mount);
    }

    /// <summary>
    /// Mounts the host directory <paramref name="hostDirectory"/> at <paramref name="guestPath"/> in the guest (9P2000.L
    /// over vsock, served by this host; the guest's <c>kwbox 9p</c> mounts it, creating the directory if needed).
    /// Symlinks in it are shown as symlinks and never followed on the host. Waits for the guest while it boots.
    /// </summary>
    /// <exception cref="GuestMountException">The guest could not mount it (its message says why).</exception>
    public async Task<GuestMount> MountAsync(string hostDirectory, string guestPath, bool readOnly = false, CancellationToken cancellationToken = default)
    {
        CheckGuestPath(guestPath);
        RequireVsock();
        return await MountCoreAsync(new HostDirectoryFileSystem(hostDirectory), guestPath, readOnly, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Mounts <paramref name="fileSystem"/> at <paramref name="guestPath"/> in the guest (9P2000.L over vsock, as a host
    /// directory is; the guest's <c>kwbox 9p</c> mounts it, creating the directory if needed): every lookup, listing,
    /// open, read, write and change a guest program makes below it is answered by <paramref name="fileSystem"/>
    /// (docs/managed-file-systems.md). Read-only answers every change with EROFS before the file system sees it. One
    /// file system may be mounted several times, in one machine or several. Waits for the guest while it boots.
    /// </summary>
    /// <remarks>
    /// A snapshot keeps the mount (when no request of it is in flight); a restore is given the file system again
    /// (<see cref="LinuxMachineOptions.RestoreMounts"/>).
    /// </remarks>
    /// <exception cref="GuestMountException">The guest could not mount it (its message says why).</exception>
    public async Task<GuestMount> MountAsync(ManagedFileSystem fileSystem, string guestPath, bool readOnly = false, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(fileSystem);
        CheckGuestPath(guestPath);
        RequireVsock();
        return await MountCoreAsync(fileSystem, guestPath, readOnly, cancellationToken).ConfigureAwait(false);
    }

    private static void CheckGuestPath(string guestPath)
    {
        ArgumentNullException.ThrowIfNull(guestPath);
        if (!guestPath.StartsWith('/') || guestPath.Contains('\0')) throw new ArgumentException($"bad guest path {guestPath}", nameof(guestPath));
    }

    private async Task<GuestMount> MountCoreAsync(ManagedFileSystem fileSystem, string guestPath, bool readOnly, CancellationToken cancellationToken)
    {
        var server = _host.FileServer;
        var export = server.Add(fileSystem, readOnly, guestPath);
        try
        {
            string[] args = readOnly ? ["9p", export.Name, guestPath, "ro"] : ["9p", export.Name, guestPath];
            var r = await ExecuteCoreAsync("/usr/bin/kwbox", args, new GuestProcessOptions { User = "root", Timeout = TimeSpan.FromSeconds(60) }, cancellationToken).ConfigureAwait(false);
            if (r.ExitCode != 0)
            {
                // kw9p's last line is "kw9p: what: text (errno N)"
                string text = (r.StandardError.Length > 0 ? r.StandardError : r.StandardOutput).Trim().Split('\n')[^1];
                throw new GuestMountException($"mount {guestPath}: {text}");
            }
        }
        catch (Exception ex) when (ex is not GuestMountException)
        {
            server.Remove(export);
            throw new GuestMountException($"mount {guestPath}: {ex.Message}", ex);
        }
        catch
        {
            server.Remove(export);
            throw;
        }
        var mount = new GuestMount(this, server, export, guestPath);
        lock (_mountLock) _mounts.Add(mount);
        return mount;
    }

    /// <summary>Runs a guest program to completion and collects its output and exit status.</summary>
    /// <exception cref="TimeoutException">It ran longer than <see cref="GuestProcessOptions.Timeout"/> (it was killed).</exception>
    public Task<GuestExecResult> ExecuteAsync(string file, IEnumerable<string>? args = null, GuestProcessOptions? options = null, CancellationToken cancellationToken = default)
        => ExecuteCoreAsync(file, args, options, cancellationToken, waitForCommands: true);

    /// <summary><see cref="ExecuteAsync"/>; the machine's own work in the guest does not wait for the host commands.</summary>
    internal async Task<GuestExecResult> ExecuteCoreAsync(string file, IEnumerable<string>? args, GuestProcessOptions? options, CancellationToken cancellationToken, bool waitForCommands = false)
    {
        options ??= new GuestProcessOptions();
        await using var process = await (waitForCommands ? SpawnAsync(file, args, options, cancellationToken) : SpawnCoreAsync(file, args, options, cancellationToken)).ConfigureAwait(false);
        var stdout = new MemoryStream();
        var stderr = new MemoryStream();
        var copyOut = process.StandardOutput.CopyToAsync(stdout, cancellationToken);
        var copyErr = process.StandardError.CopyToAsync(stderr, cancellationToken);
        await using (process.StandardInput.ConfigureAwait(false))
        {
            if (!options.StandardInput.IsEmpty) await process.StandardInput.WriteAsync(options.StandardInput, cancellationToken).ConfigureAwait(false);
        }
        GuestExitStatus status;
        try
        {
            status = await process.Exited.WaitAsync(options.Timeout ?? Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            try { await process.KillAsync("KILL", CancellationToken.None).ConfigureAwait(false); } catch (Exception) { }
            throw new TimeoutException($"{file} did not finish within {options.Timeout!.Value.TotalSeconds:F0} s (killed)");
        }
        await Task.WhenAll(copyOut, copyErr).ConfigureAwait(false);
        return new GuestExecResult(status, stdout.ToArray(), stderr.ToArray());
    }

    // ---- Console ----

    /// <summary>Types into the console. Enter is "\r".</summary>
    public void SendConsoleInput(string text) => _host.SendInput(text);

    /// <summary>Types raw bytes into the console.</summary>
    public void SendConsoleInput(ReadOnlySpan<byte> data) => _host.SendInput(data);

    /// <summary>Tells the guest that the console was resized.</summary>
    public void ResizeConsole(int columns, int rows) => _host.SetConsoleSize(columns, rows);

    /// <summary>The captured console output (at most <see cref="LinuxMachineOptions.ConsoleCaptureLimit"/> characters).</summary>
    public string ConsoleText
    {
        get { lock (_lock) return _console.ToString(); }
    }

    /// <summary>
    /// Waits until <paramref name="text"/> appears in the console output after the read position.
    /// Returns the output from the read position to the end of the match and moves the read position past the match.
    /// </summary>
    /// <exception cref="TimeoutException">The text did not appear in time.</exception>
    /// <exception cref="InvalidOperationException">The machine exited before the text appeared.</exception>
    public async Task<string> WaitForConsoleOutputAsync(string text, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(text);
        if (_options.ConsoleCaptureLimit <= 0) throw new InvalidOperationException("console capture is disabled (ConsoleCaptureLimit = 0)");
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (timeout != Timeout.InfiniteTimeSpan) cts.CancelAfter(timeout);

        long scanFrom = -1;
        while (true)
        {
            Task changed;
            lock (_lock)
            {
                long end = _consoleBase + _console.Length;
                long from = Math.Max(Math.Max(_readPosition, scanFrom), _consoleBase);
                int start = (int)(from - _consoleBase);
                int index = _console.ToString(start, _console.Length - start).IndexOf(text, StringComparison.Ordinal);
                if (index >= 0)
                {
                    int readStart = (int)(Math.Max(_readPosition, _consoleBase) - _consoleBase);
                    int matchEnd = start + index + text.Length;
                    _readPosition = _consoleBase + matchEnd;
                    return _console.ToString(readStart, matchEnd - readStart);
                }
                if (_completion.Task.IsCompleted)
                    throw new InvalidOperationException($"the machine exited ({_completion.Task.Result.Reason}) before \"{text}\" appeared on the console");
                scanFrom = Math.Max(_readPosition, end - text.Length + 1);
                changed = _consoleChanged.Task;
            }

            try
            {
                await changed.WaitAsync(cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException($"\"{text}\" did not appear on the console within {timeout.TotalSeconds:F0} s");
            }
        }
    }

    /// <summary>Moves the read position to the end of the output so far.</summary>
    public void SkipConsoleOutput()
    {
        lock (_lock) _readPosition = _consoleBase + _console.Length;
    }

    private void OnConsoleOutput(ReadOnlySpan<byte> data)
    {
        _options.ConsoleOutput?.Invoke(data);
        int limit = _options.ConsoleCaptureLimit;
        if (limit <= 0) return;

        TaskCompletionSource changed;
        lock (_lock)
        {
            int n = _decoder.GetCharCount(data, flush: false);
            Span<char> chars = n <= 512 ? stackalloc char[n] : new char[n];
            _decoder.GetChars(data, chars, flush: false);
            _console.Append(chars);
            if (_console.Length > limit)
            {
                int drop = _console.Length - limit;
                _console.Remove(0, drop);
                _consoleBase += drop;
            }
            changed = _consoleChanged;
            _consoleChanged = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        changed.TrySetResult();
    }

    // ---- State ----

    private void Complete(ExitResult result)
    {
        var state = result.Kind is ExitKind.Halt or ExitKind.Stopped ? LinuxMachineState.Stopped : LinuxMachineState.Faulted;
        TaskCompletionSource changed;
        lock (_lock)
        {
            if (_completed) return;
            _completed = true;
            _state = state;
            _exitResult = result;
            changed = _consoleChanged;
            _consoleChanged = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        Commands.Shutdown();
        // Whoever waits for the end has been told of it by then: a continuation of Completion runs on another
        // thread, and read the states said so far before this one was among them. (A handler that throws does not
        // keep the others from learning of the end: the exception is this caller's, as before.)
        try
        {
            StateChanged?.Invoke(this, state);
        }
        finally
        {
            _completion.TrySetResult(result);
            changed.TrySetResult(); // wake console waiters so that they see the exit
        }
    }

    private void SetState(LinuxMachineState state)
    {
        lock (_lock)
        {
            if (_state is LinuxMachineState.Stopped or LinuxMachineState.Faulted) return;
            _state = state;
        }
        StateChanged?.Invoke(this, state);
    }
}

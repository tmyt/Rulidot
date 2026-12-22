using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using Rulidot.Containers.Images;
using Rulidot.Containers.Store;
using Rulidot.Containers.Sandboxes;
using Rulidot.Host;
using Rulidot.Networking;

namespace Rulidot.Containers.Bundles;

/// <summary>What <see cref="ContainerBundle.WriteAsync"/> writes into a bundle besides the image.</summary>
public sealed record BundleOptions
{
    /// <summary>The bundle's name (letters, digits, <c>_ . -</c>): its messages', its hostname's, its data directory's.</summary>
    public required string Name { get; init; }

    /// <summary>The options of <c>rulic run</c>, as they are to be read when the bundle runs (<c>["--publish", "8080:80"]</c>).</summary>
    public IReadOnlyList<string> Options { get; init; } = [];

    /// <summary>The command it runs when it is given no arguments; null: the image's.</summary>
    public IReadOnlyList<string>? Command { get; init; }

    /// <summary>What a run may change of the options.</summary>
    public BundleRuntimeOptions RuntimeOptions { get; init; } = BundleRuntimeOptions.All;

    /// <summary>Where its volumes are kept: <c>user</c>, <c>exe</c> or a path (from the executable's directory).</summary>
    public string DataDirectory { get; init; } = "user";

    /// <summary>The Rulidot that makes it, as the manifest records it.</summary>
    public string? Rulidot { get; init; }
}

/// <summary>How a bundle's container is run (what is not the container's: where its things are kept, its machine's code).</summary>
public sealed record BundleRunOptions
{
    /// <summary>Where its volumes are; default: what the bundle says (<see cref="BundleManifest.DataDirectory"/>).</summary>
    public string? DataDirectory { get; init; }

    /// <summary>Where a run's own disk, the machines' templates and the grown disks are kept; default: <c>bundles</c> in Rulidot's cache directory.</summary>
    public string? CacheDirectory { get; init; }

    /// <summary>The kernel; default: the one linked into this process, else <see cref="LinuxMachine.FindKernel"/>.</summary>
    public string? KernelPath { get; init; }

    /// <summary>Run the precompiled kernel (where it is not linked in).</summary>
    public bool Precompile { get; init; } = true;

    /// <summary>What precompiling the kernel (the first time) reports.</summary>
    public Action<KernelPrecompileProgress>? PrecompileProgress { get; init; }

    /// <inheritdoc cref="ContainerEngineOptions.Hypervisor"/>
    public GuestCpuHypervisor Hypervisor { get; init; }

    /// <inheritdoc cref="ContainerEngineOptions.HypervisorMode"/>
    public GuestCpuHypervisorMode HypervisorMode { get; init; }

    /// <summary>
    /// Resume the container's machine from a template instead of booting it (as
    /// <see cref="ContainerEngineOptions.SandboxTemplates"/> does for a store's containers): the first run of a shape
    /// boots a machine, saves it in <see cref="CacheDirectory"/> (<c>templates/</c>, some 25 MB, and the grown disk's
    /// image, 9 MB) and resumes it, and the next runs resume it. Default: false, the machine boots, and nothing is
    /// kept in the cache beyond a run.
    /// </summary>
    public bool SandboxTemplates { get; init; }

    /// <summary>
    /// Publish the image's exposed ports that are not published otherwise, on 127.0.0.1, each under its own number
    /// where it is free, else its number plus 8000 (below 1024), else a free one (docs/bundles.md, Ports).
    /// </summary>
    public bool PublishAll { get; init; }

    /// <summary>
    /// Publish what the container listens on (TCP), as it starts and stops listening, on this address (null: not),
    /// each port by the rule of <see cref="PublishAll"/>: <c>-p auto</c> (docs/bundles.md, Ports). The machine's
    /// listeners are read every 20 ms in the container's first second, every 100 ms to its tenth, then every second.
    /// </summary>
    public IPAddress? PublishListening { get; init; }

    /// <summary>A port was published (true) or no longer is (false) as the container listened (<see cref="PublishListening"/>).</summary>
    public Action<BundlePort, bool>? ListeningChanged { get; init; }

    /// <summary>The machine's messages.</summary>
    public Action<string>? Log { get; init; }
}

/// <summary>A port of a bundle's container published on the host.</summary>
/// <param name="ContainerPort">The container's port.</param>
/// <param name="Protocol"><c>tcp</c> or <c>udp</c>.</param>
/// <param name="HostIp">The address it is listened on.</param>
/// <param name="HostPort">The port it is listened on.</param>
/// <param name="RequestedHostPort">The port that was asked for (0: any), which <see cref="HostPort"/> differs from where it was not to be had.</param>
public sealed record BundlePort(int ContainerPort, string Protocol, string HostIp, int HostPort, int RequestedHostPort);

/// <summary>
/// An OCI image and its container runtime as one executable (docs/bundles.md): a Native AOT <c>rulic</c> with the
/// image's layers after it, and a manifest of what it runs. Run, it is <c>rulic run --rm</c> of the image with the
/// options it was made with, in its own process, its layers read in place from its own file.
/// </summary>
public sealed class ContainerBundle
{
    private const int LongestManifest = 16 << 20;

    private readonly BundleFooter _footer;

    private ContainerBundle(string path, BundleFooter footer, BundleManifest manifest, long length, string manifestDigest)
    {
        FilePath = path;
        _footer = footer;
        Manifest = manifest;
        Length = length;
        ManifestDigest = manifestDigest;
    }

    /// <summary>
    /// The SHA-256 of the bundle's manifest as it is in the file (hexadecimal): what tells this bundle from another, its
    /// options and its image's layers (by their digests) included, for what is remembered of it (a run's consent to
    /// what it takes from the host).
    /// </summary>
    public string ManifestDigest { get; }

    /// <summary>
    /// The user's directory of bundles' things (<c>%LOCALAPPDATA%\Rulidot\bundles</c>, <c>~/.local/share/rulidot/bundles</c>):
    /// each bundle's data directory by its name (by default), and what is remembered of bundles, which is never where a
    /// bundle says (its data directory may be beside it).
    /// </summary>
    public static string UserDirectory => BundleNames.UserDirectory;

    /// <summary>The bundle's file.</summary>
    public string FilePath { get; }

    /// <summary>What it holds and how it runs.</summary>
    public BundleManifest Manifest { get; }

    /// <summary>Its file's length.</summary>
    public long Length { get; }

    /// <summary>The length of the executable it is made of (the stub), the bytes before its payload.</summary>
    public long StubLength => _footer.PayloadOffset;

    /// <summary>
    /// Where the bundle's volumes are kept: as <paramref name="setting"/> says (<c>user</c>, <c>exe</c>, or a path from the
    /// executable's directory), or by default as the bundle says (<see cref="BundleManifest.DataDirectory"/>).
    /// </summary>
    public string GetDataDirectory(string? setting = null) => BundleNames.DataDirectory(Manifest, FilePath, setting);

    /// <summary>The bundle that this process's executable is, or null when it is no bundle.</summary>
    /// <exception cref="InvalidDataException">The executable has a bundle's footer, but what it names is not a bundle that can be read.</exception>
    public static ContainerBundle? OfCurrentProcess()
    {
        if (Environment.ProcessPath is not { } path) return null;
        try
        {
            return TryOpen(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>The bundle in <paramref name="path"/>, or null when the file is none.</summary>
    /// <exception cref="InvalidDataException">The file has a bundle's footer, but what it names is not a bundle that can be read.</exception>
    public static ContainerBundle? TryOpen(string path)
    {
        using var file = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (BundleFile.Find(file) is not { } footer) return null;
        if (footer.Format != BundleFile.Format)
            throw new InvalidDataException($"{path} is a bundle of format {footer.Format}, which this Rulidot does not read (it reads {BundleFile.Format})");
        if (footer.ManifestLength > LongestManifest) throw new InvalidDataException($"{path}: the bundle's manifest is {footer.ManifestLength} bytes long");
        byte[] json = new byte[footer.ManifestLength];
        if (RandomAccess.Read(file, json, footer.ManifestOffset) != json.Length) throw new InvalidDataException($"{path}: the bundle's manifest is cut short");
        BundleManifest manifest;
        try
        {
            manifest = BundleJson.Parse(json);
        }
        catch (JsonException e)
        {
            throw new InvalidDataException($"{path}: the bundle's manifest cannot be read: {e.Message}", e);
        }
        foreach (var layer in manifest.Layers)
            if (layer.Offset < footer.PayloadOffset || layer.Length <= 0 || layer.Offset + layer.Length > footer.ManifestOffset)
                throw new InvalidDataException($"{path}: a layer of the bundle is not in its payload");
        if (manifest.Layers.Count == 0) throw new InvalidDataException($"{path}: the bundle has no layers");
        return new ContainerBundle(Path.GetFullPath(path), footer, manifest, RandomAccess.GetLength(file), Convert.ToHexStringLower(ManagedSha256.HashData(json)));
    }

    /// <summary>The bundle in <paramref name="path"/>.</summary>
    /// <exception cref="InvalidDataException">The file is no bundle, or not one that can be read.</exception>
    public static ContainerBundle Open(string path) => TryOpen(path) ?? throw new InvalidDataException($"{path} is not a bundle");

    /// <summary>The layers whose content is not what the manifest says (by their numbers, lowest 0): none for a bundle that is whole.</summary>
    public async Task<IReadOnlyList<int>> VerifyAsync(CancellationToken cancellationToken = default)
    {
        var wrong = new List<int>();
        using var file = File.OpenHandle(FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, FileOptions.SequentialScan);
        byte[] buffer = new byte[1 << 20];
        for (int i = 0; i < Manifest.Layers.Count; i++)
        {
            var layer = Manifest.Layers[i];
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            for (long done = 0; done < layer.Length;)
            {
                int n = await RandomAccess.ReadAsync(file, buffer.AsMemory(0, (int)Math.Min(buffer.Length, layer.Length - done)), layer.Offset + done, cancellationToken);
                if (n == 0) break;
                hash.AppendData(buffer, 0, n);
                done += n;
            }
            if (!Convert.ToHexStringLower(hash.GetHashAndReset()).Equals(layer.Sha256, StringComparison.OrdinalIgnoreCase)) wrong.Add(i);
        }
        return wrong;
    }

    // ---- Making one ----

    /// <summary>
    /// Writes a bundle of an image of the engine's store: <paramref name="stubPath"/> (a Native AOT <c>rulic</c>, or a
    /// bundle, whose stub is taken), then the image's layers as erofs images (made now where the store has none), then
    /// the manifest, then the footer. The file is written beside <paramref name="outputPath"/> and moved there.
    /// </summary>
    /// <exception cref="ImageNotFoundException">The store has no such image.</exception>
    /// <exception cref="NotSupportedException">A layer cannot be an erofs image, or the stub is a Mach-O executable (macOS: not yet).</exception>
    /// <exception cref="InvalidDataException">The stub is not an executable.</exception>
    public static async Task<ContainerBundle> WriteAsync(ContainerEngine engine, string image, BundleOptions options, string stubPath, string outputPath, CancellationToken cancellationToken = default)
    {
        if (!BundleNames.IsValid(options.Name))
            throw new FormatException($"invalid bundle name \"{options.Name}\": only [a-zA-Z0-9][a-zA-Z0-9_.-] are allowed");
        var found = engine.Images.Get(image);
        var config = engine.Images.GetConfig(found).Config ?? new ContainerConfig();
        var layers = await engine.Images.GetLayerImagesAsync(found, null, cancellationToken)
            ?? throw new NotSupportedException($"{image}: a layer of the image cannot be made an erofs image (a hard link to a file of a layer below), which a bundle needs");
        if (layers.Count == 0) throw new NotSupportedException($"{image}: the image has no layers");

        string output = Path.GetFullPath(outputPath);
        string temporary = Path.Combine(Path.GetDirectoryName(output)!, $".{Path.GetFileName(output)}.{Guid.NewGuid():N}.tmp");
        try
        {
            using (var stub = File.OpenHandle(stubPath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
            {
                switch (BundleFile.KindOf(stub))
                {
                    case ExecutableKind.MachO:
                        throw new NotSupportedException($"{stubPath} is a macOS executable: bundles for macOS are not made yet (their signature covers the file to its end; docs/bundles.md, The file)");
                    case ExecutableKind.Unknown:
                        throw new InvalidDataException($"{stubPath} is not an executable (ELF or PE) to make a bundle of");
                }
                var (stubLength, certificateEntry) = BundleFile.StubOf(stub);
                await using var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 1 << 16, FileOptions.Asynchronous);
                byte[] buffer = new byte[1 << 20];
                await CopyAsync(stub, 0, stubLength, file, buffer, null, cancellationToken);
                if (certificateEntry >= 0)
                {
                    // The stub's signature is not in the bundle: its table's entry is emptied, as if it had never been signed
                    file.Position = certificateEntry;
                    await file.WriteAsync(new byte[8], cancellationToken);
                    file.Position = file.Length;
                }

                // The layers, laid out as a disk of layers is, from a section boundary
                long disk = BundleFile.Align(file.Length, BundleFile.SectionAlignment);
                long[] lengths = [.. layers.Select(l => new FileInfo(l).Length)];
                long[] offsets = LayerDisk.Layout(lengths);
                var sections = new List<BundleSection>();
                for (int i = 0; i < layers.Count; i++)
                {
                    await PadAsync(file, disk + offsets[i], cancellationToken);
                    using var layer = File.OpenHandle(layers[i], FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, FileOptions.SequentialScan);
                    using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                    long at = file.Position;
                    await CopyAsync(layer, 0, lengths[i], file, buffer, hash, cancellationToken);
                    sections.Add(new BundleSection(at, lengths[i], Convert.ToHexStringLower(hash.GetHashAndReset())));
                }

                var manifest = new BundleManifest
                {
                    Name = options.Name,
                    Created = DateTimeOffset.UtcNow,
                    Rulidot = options.Rulidot,
                    Image = new BundleImage
                    {
                        Reference = ReferenceOf(image, found),
                        Id = found.Id,
                        RepoDigests = found.RepoDigests,
                        Created = found.Created,
                        Pulled = found.Pulled,
                        Config = config,
                        ConfigJson = engine.Images.GetConfigBytes(found),
                    },
                    Layers = sections,
                    Options = options.Options,
                    Command = options.Command,
                    RuntimeOptions = options.RuntimeOptions,
                    DataDirectory = options.DataDirectory,
                };
                byte[] json = BundleJson.Write(manifest);
                await PadAsync(file, BundleFile.Align(file.Position, 16), cancellationToken);
                long manifestOffset = file.Position;
                await file.WriteAsync(json, cancellationToken);
                await PadAsync(file, BundleFile.Align(file.Position, 16), cancellationToken);
                await file.WriteAsync(BundleFile.WriteFooter(new BundleFooter(BundleFile.Format, stubLength, manifestOffset, json.Length)), cancellationToken);
                await file.FlushAsync(cancellationToken);
                file.Flush(flushToDisk: true);
            }
            if (!OperatingSystem.IsWindows())
            {
                const UnixFileMode executable = UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;
                var mode = File.GetUnixFileMode(stubPath) | UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
                File.SetUnixFileMode(temporary, mode | (mode & (UnixFileMode.GroupRead | UnixFileMode.OtherRead)) switch
                {
                    UnixFileMode.GroupRead | UnixFileMode.OtherRead => executable,
                    UnixFileMode.GroupRead => UnixFileMode.GroupExecute,
                    UnixFileMode.OtherRead => UnixFileMode.OtherExecute,
                    _ => 0,
                });
            }
            File.Move(temporary, output, overwrite: true);
        }
        catch
        {
            try { File.Delete(temporary); } catch (IOException) { }
            throw;
        }
        return Open(output);
    }

    // The reference as given, fully qualified, or the image's first tag when it was given by its ID
    private static string ReferenceOf(string given, ContainerImage image)
    {
        try
        {
            string parsed = ImageReference.Parse(given).ToString();
            if (image.RepoTags.Contains(parsed) || image.RepoDigests.Contains(parsed)) return parsed;
        }
        catch (Exception e) when (e is FormatException or ArgumentException)
        {
        }
        return image.RepoTags.FirstOrDefault() ?? image.RepoDigests.FirstOrDefault() ?? image.Id;
    }

    private static async Task CopyAsync(Microsoft.Win32.SafeHandles.SafeFileHandle from, long offset, long length, FileStream to, byte[] buffer, IncrementalHash? hash, CancellationToken cancellationToken)
    {
        for (long done = 0; done < length;)
        {
            int n = await RandomAccess.ReadAsync(from, buffer.AsMemory(0, (int)Math.Min(buffer.Length, length - done)), offset + done, cancellationToken);
            if (n == 0) throw new IOException("a file ended before its length while it was copied into the bundle");
            hash?.AppendData(buffer, 0, n);
            await to.WriteAsync(buffer.AsMemory(0, n), cancellationToken);
            done += n;
        }
    }

    private static async Task PadAsync(FileStream file, long to, CancellationToken cancellationToken)
    {
        long gap = to - file.Position;
        if (gap > 0) await file.WriteAsync(new byte[gap], cancellationToken);
    }

    // ---- Running it ----

    /// <summary>
    /// Starts the bundle's container, as <c>rulic run --rm</c> would start one of its image with
    /// <paramref name="spec"/>: in a machine of this process, its root the image's layers read from the bundle's file,
    /// its own disk a file of the run's that goes with it, its volumes in the bundle's data directory. The spec's
    /// <see cref="ContainerSpec.Image"/>, name, labels, restart policy, health check and networks other than
    /// <c>bridge</c> and <c>none</c> do not apply to a bundle.
    /// </summary>
    public async Task<BundleContainer> StartAsync(ContainerSpec spec, BundleRunOptions? run = null, CancellationToken cancellationToken = default)
    {
        run ??= new BundleRunOptions();
        int region = StartWithoutCollections.Begin();
        var config = Manifest.Image.Config;
        var resolved = ContainerConfigs.Resolve(spec, config);
        int memory = spec.MemoryMiB ?? SandboxDefaults.MemoryMiB;
        if (memory < 128) throw new ArgumentOutOfRangeException(nameof(spec), "a container has at least 128 MiB of memory");
        int cpus = spec.Cpus ?? 1;
        if (cpus is < 1 or > 16) throw new ArgumentOutOfRangeException(nameof(spec), "a container has 1 to 16 CPUs");
        bool isolated = spec.NetworkMode switch
        {
            null or "" or "bridge" or "default" => false,
            "none" => true,
            var other => throw new NotSupportedException($"--network {other}: a bundle's container is on the machine's own network (bridge) or on none"),
        };
        foreach (var port in spec.Ports)
        {
            if (port.Protocol.ToLowerInvariant() is not ("tcp" or "udp"))
                throw new NotSupportedException($"{port.ContainerPort}/{port.Protocol}: only TCP and UDP ports are published");
            if (port.ContainerPort is < 1 or > 65535 || port.HostPort is < 0 or > 65535) throw new FormatException($"invalid port {port.ContainerPort}");
        }
        string hostname = spec.Hostname ?? BundleNames.Hostname(Manifest.Name);
        spec.ConsoleSize?.Validate("console size");

        string cache = run.CacheDirectory ?? Path.Combine(DistroImages.DefaultCacheDirectory, "bundles");
        var runDirectory = BundleRunDirectory.Create(Path.Combine(cache, "runs"));
        string data = run.DataDirectory ?? GetDataDirectory();
        var named = new VolumeService(data, new StoreTrash(data));
        var anonymous = new VolumeService(runDirectory.Path, new StoreTrash(runDirectory.Path));
        var locks = new List<FileStream>();
        var templates = run.SandboxTemplates ? Templates(Path.Combine(cache, "templates"), run.Log) : null;
        Sandbox? sandbox = null;
        try
        {
            // The mounts: host directories as they are, volumes in the bundle's data directory (anonymous ones with the run)
            var volumes = new List<string>();
            var mounts = new List<SandboxMount>();
            var targets = new HashSet<string>(StringComparer.Ordinal);
            foreach (var mount in spec.Mounts)
            {
                string target = mount.Target.Length > 1 ? mount.Target.TrimEnd('/') : mount.Target;
                if (!target.StartsWith('/') || target == "/" || target.AsSpan().IndexOfAny("\t\n\0") >= 0 || target.Split('/').Contains(".."))
                    throw new FormatException($"invalid mount target \"{mount.Target}\": an absolute path other than /");
                if (!targets.Add(target)) throw new FormatException($"duplicate mount point: {target}");
                switch (mount.Type)
                {
                    case ContainerMountType.Bind:
                        string host = Path.GetFullPath(mount.Source ?? throw new FormatException($"a bind mount on {target} needs a host path"));
                        if (!Directory.Exists(host) && !File.Exists(host)) throw new ContainerException($"invalid mount config: bind source path does not exist: {host}");
                        mounts.Add(new SandboxMount(ContainerMountType.Bind, target, mount.ReadOnly, host));
                        break;
                    case ContainerMountType.Volume:
                        var service = mount.Source is null ? anonymous : named;
                        var volume = await service.CreateAsync(mount.Source, null, anonymous: mount.Source is null, cancellationToken);
                        string disk = service.DiskPath(volume.Name);
                        int index = volumes.IndexOf(disk);
                        if (index < 0)
                        {
                            try { locks.Add(new FileStream(service.LockPath(volume.Name), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None)); }
                            catch (IOException) { throw new VolumeInUseException($"volume {volume.Name} is in use by another run of {Manifest.Name} (a volume is a disk: one running container at a time)"); }
                            volumes.Add(disk);
                            index = volumes.Count - 1;
                        }
                        mounts.Add(new SandboxMount(ContainerMountType.Volume, target, mount.ReadOnly, Volume: index));
                        break;
                    case ContainerMountType.Tmpfs:
                        if (mount.TmpfsOptions?.AsSpan().IndexOfAny("\t\n\0") >= 0) throw new FormatException($"invalid tmpfs options for {target}");
                        mounts.Add(new SandboxMount(ContainerMountType.Tmpfs, target, mount.ReadOnly, TmpfsOptions: mount.TmpfsOptions));
                        break;
                }
            }

            string kernel = run.KernelPath ?? (KernelHost.LinkedModule() is not null
                // (the linked kernel, by a path where no file is: a bundle runs the kernel it carries, wherever it is run)
                ? Path.Combine(AppContext.BaseDirectory, ".rulidot-linked-kernel", "unkernel.wasm")
                // (a Native AOT process runs no other: it can neither load nor compile a kernel)
                : !System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported
                    ? throw new NotSupportedException("this bundle has no kernel linked into it: it was made of a rulic published with Native AOT without the kernel "
                        + "(-p:RulidotAot=true links it in): make it again of a rulic that has it (a release's, or one published so)")
                : LinuxMachine.FindKernel() ?? throw new FileNotFoundException("unkernel.wasm was not found, and the kernel is not linked into this program"));
            StartTrace.Mark("bundle: starting");
            sandbox = await Sandbox.BootAsync(new SandboxOptions
            {
                DiskPath = Path.Combine(runDirectory.Path, "rw.img"),
                KernelPath = kernel,
                MemoryMiB = memory,
                Cpus = cpus,
                Precompile = run.Precompile,
                PrecompileProgress = run.PrecompileProgress,
                Log = run.Log,
                Hypervisor = run.Hypervisor,
                HypervisorMode = run.HypervisorMode,
                Templates = templates,
                Volumes = volumes,
                LayersInFile = (FilePath, [.. Manifest.Layers.Select(l => (l.Offset, l.Length))]),
                NetworkBackend = new BundleNetworkBackend(isolated),
            }, cancellationToken);
            StartTrace.Mark("bundle: sandbox booted");
            await sandbox.SetupAsync(hostname, spec.ExtraHosts, null, cancellationToken);
            await sandbox.MountAsync(mounts, cancellationToken);
            await sandbox.PrepareLayersRootAsync(Manifest.Image.Id, cancellationToken);
            StartTrace.Mark("bundle: root prepared");

            var ports = Publish(sandbox, spec.Ports, run.PublishAll ? config.ExposedPorts?.Keys ?? [] : []);

            var env = new List<string>(resolved.Env);
            if (!env.Any(e => e.StartsWith("HOSTNAME=", StringComparison.Ordinal))) env.Add("HOSTNAME=" + hostname);
            if (spec.Tty && !env.Any(e => e.StartsWith("TERM=", StringComparison.Ordinal))) env.Add("TERM=xterm");
            var terminal = spec.Tty ? spec.ConsoleSize ?? TerminalSize.Default : null;
            var main = await sandbox.StartAsync(hostname, new ExecSpec(resolved.Args, env, resolved.WorkingDir, resolved.User),
                terminal is null ? null : new GuestTerminal(terminal.Columns, terminal.Rows), cancellationToken);
            StartTrace.Mark("bundle: main process started");
            if (!spec.OpenStdin) await main.StandardInput.DisposeAsync();
            return new BundleContainer(sandbox, main, resolved.StopSignal, spec.StopTimeout ?? TimeSpan.FromSeconds(10), ports, run,
                cleanUp: async () =>
                {
                    foreach (var held in locks) held.Dispose();
                    runDirectory.Dispose();
                    if (templates is not null) await templates.FlushAsync();
                },
                region);
        }
        catch
        {
            StartWithoutCollections.End(region);
            if (sandbox is not null) await sandbox.DisposeAsync();
            foreach (var held in locks) held.Dispose();
            runDirectory.Dispose();
            throw;
        }
    }

    // The templates a process has read or made, by their directory: one process runs one bundle's container at a
    // time, and a template saved meanwhile is flushed when it ends
    private static readonly Lock s_templatesLock = new();
    private static (string Directory, SandboxTemplates Templates)? s_templatesOf;
    private static SandboxTemplates Templates(string directory, Action<string>? log)
    {
        lock (s_templatesLock)
        {
            if (s_templatesOf is var (kept, templates) && kept == directory) return templates;
            var made = new SandboxTemplates(directory, log);
            s_templatesOf = (directory, made);
            return made;
        }
    }

    /// <summary>Publishes the ports asked for (<c>-p</c>, Docker's meaning) and then the exposed ones by the bundle's rule (<c>-P</c>).</summary>
    private static List<BundlePort> Publish(Sandbox sandbox, IReadOnlyList<PortBinding> asked, IEnumerable<string> exposed)
    {
        var ports = new List<BundlePort>();
        foreach (var binding in asked)
        {
            var address = binding.HostIp is { Length: > 0 } ip ? IPAddress.Parse(ip) : IPAddress.Any;
            try
            {
                ports.Add(new BundlePort(binding.ContainerPort, binding.Protocol.ToLowerInvariant(), address.ToString(), Forward(sandbox, binding.Protocol, binding.HostPort, binding.ContainerPort, address), binding.HostPort));
            }
            catch (SocketException e)
            {
                throw new ContainerException($"Bind for {address}:{binding.HostPort} failed: {(e.SocketErrorCode == SocketError.AddressAlreadyInUse ? "port is already allocated" : e.Message)}", e);
            }
        }
        foreach (string spec in exposed)
        {
            int slash = spec.IndexOf('/');
            string protocol = slash < 0 ? "tcp" : spec[(slash + 1)..].ToLowerInvariant();
            if (!int.TryParse(slash < 0 ? spec : spec[..slash], out int port) || port is < 1 or > 65535 || protocol is not ("tcp" or "udp")) continue;
            if (ports.Any(p => p.ContainerPort == port && p.Protocol == protocol)) continue;
            ports.Add(ForwardByRule(sandbox, protocol, port, IPAddress.Loopback, out _));
        }
        return ports;
    }

    /// <summary>A port forwarded under its own number where it is free, else its number plus 8000 (below 1024), else a free one.</summary>
    /// <param name="tcp">The TCP port's forward (null for UDP).</param>
    internal static BundlePort ForwardByRule(Sandbox sandbox, string protocol, int port, IPAddress address, out PortForward? tcp)
    {
        int[] candidates = port < 1024 ? [port, port + 8000, 0] : [port, 0];
        foreach (int candidate in candidates)
        {
            try
            {
                if (protocol == "tcp")
                {
                    tcp = sandbox.Forward(candidate, port, address);
                    return new BundlePort(port, protocol, address.ToString(), tcp.LocalEndPoint.Port, port);
                }
                tcp = null;
                return new BundlePort(port, protocol, address.ToString(), sandbox.ForwardUdp(candidate, port, address).LocalEndPoint.Port, port);
            }
            catch (SocketException) when (candidate != 0)
            {
            }
        }
        throw new UnreachableException();
    }

    private static int Forward(Sandbox sandbox, string protocol, int hostPort, int containerPort, IPAddress address)
        => protocol.Equals("udp", StringComparison.OrdinalIgnoreCase)
            ? sandbox.ForwardUdp(hostPort, containerPort, address).LocalEndPoint.Port
            : sandbox.Forward(hostPort, containerPort, address).LocalEndPoint.Port;
}

/// <summary>A bundle's container, running in this process (<see cref="ContainerBundle.StartAsync"/>).</summary>
public sealed class BundleContainer : IAsyncDisposable
{
    private readonly Sandbox _sandbox;
    private readonly GuestProcess _main;
    private readonly string _stopSignal;
    private readonly TimeSpan _stopTimeout;
    private readonly Func<Task> _cleanUp;
    private readonly int _region;
    private readonly List<BundlePort> _ports;
    private readonly CancellationTokenSource _watching = new();
    private readonly Task _watch;
    private int _disposed;

    internal BundleContainer(Sandbox sandbox, GuestProcess main, string stopSignal, TimeSpan stopTimeout, IReadOnlyList<BundlePort> ports, BundleRunOptions run, Func<Task> cleanUp, int region)
    {
        _sandbox = sandbox;
        _main = main;
        _stopSignal = stopSignal;
        _stopTimeout = stopTimeout;
        _cleanUp = cleanUp;
        _region = region;
        _ports = [.. ports];
        Exited = WaitAsync();
        _watch = run.PublishListening is { } address ? WatchListeningAsync(address, run.ListeningChanged, run.Log, _watching.Token) : Task.CompletedTask;
    }

    /// <summary>
    /// Publishes the ports the container listens on as they come, and stops publishing those it no longer listens on
    /// (<see cref="BundleRunOptions.PublishListening"/>); the ports published otherwise are left as they are.
    /// </summary>
    private async Task WatchListeningAsync(IPAddress address, Action<BundlePort, bool>? changed, Action<string>? log, CancellationToken cancellationToken)
    {
        var forwarded = new Dictionary<int, (PortForward Forward, BundlePort Port)>();
        var since = Stopwatch.StartNew();
        while (!cancellationToken.IsCancellationRequested && !Exited.IsCompleted)
        {
            var wait = since.Elapsed < TimeSpan.FromSeconds(1) ? TimeSpan.FromMilliseconds(20)
                : since.Elapsed < TimeSpan.FromSeconds(10) ? TimeSpan.FromMilliseconds(100)
                : TimeSpan.FromSeconds(1);
            try
            {
                await Task.Delay(wait, cancellationToken);
                var listening = await _sandbox.ListeningPortsAsync(cancellationToken);
                foreach (int port in listening.Order())
                {
                    if (forwarded.ContainsKey(port)) continue;
                    lock (_ports) if (_ports.Any(p => p.ContainerPort == port && p.Protocol == "tcp")) continue;
                    var published = ContainerBundle.ForwardByRule(_sandbox, "tcp", port, address, out var forward);
                    forwarded[port] = (forward!, published);
                    lock (_ports) _ports.Add(published);
                    changed?.Invoke(published, true);
                }
                foreach (var (port, (forward, published)) in forwarded.Where(f => !listening.Contains(f.Key)).ToList())
                {
                    _sandbox.Unforward(forward);
                    forwarded.Remove(port);
                    lock (_ports) _ports.Remove(published);
                    changed?.Invoke(published, false);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception e) when (e is ContainerException or GuestProcessException or TimeoutException or InvalidOperationException or ObjectDisposedException)
            {
                // (the machine ends, or a read failed: the next one may not)
                if (Exited.IsCompleted) return;
                log?.Invoke($"reading what the container listens on: {e.Message}");
            }
        }
    }

    /// <summary>The main process's standard input (closed already unless the container keeps it open).</summary>
    public Stream StandardInput => _main.StandardInput;

    /// <summary>The main process's standard output (with a terminal, its standard error too).</summary>
    public Stream StandardOutput => _main.StandardOutput;

    /// <summary>The main process's standard error (nothing with a terminal).</summary>
    public Stream StandardError => _main.StandardError;

    /// <summary>Whether the main process runs on a terminal.</summary>
    public bool IsTerminal => _main.IsTerminal;

    /// <summary>The ports published on the host, as they are now.</summary>
    public IReadOnlyList<BundlePort> Ports
    {
        get { lock (_ports) return [.. _ports]; }
    }

    /// <summary>The main process's end: its exit code, or 128 + the signal that ended it.</summary>
    public Task<ContainerExitStatus> Exited { get; }

    private async Task<ContainerExitStatus> WaitAsync()
    {
        // The main process ends after the command, once it has synced the disks: as long as a sync may take
        using var settled = new CancellationTokenSource();
        async Task OutlivesTheCommandAsync()
        {
            await _sandbox.CommandEnded.WaitAsync(settled.Token);
            await Task.Delay(Sandbox.SyncTimeout, settled.Token);
        }
        try
        {
            var outlives = OutlivesTheCommandAsync();
            var first = await Task.WhenAny(_main.Exited, _sandbox.Machine.Completion, outlives);
            var status = first == _main.Exited ? await _main.Exited
                : first == outlives ? throw new ContainerException($"its main process did not end within {Sandbox.SyncTimeout.TotalSeconds:F0} s of its command (syncing the disks)")
                : throw new ContainerException($"the container's machine ended: {_sandbox.Machine.ExitResult?.Reason}");
            return new ContainerExitStatus(status.ShellExitCode, status.Signal);
        }
        finally
        {
            settled.Cancel();
            StartWithoutCollections.End(_region);
        }
    }

    /// <summary>Sends a signal to the container's main process (PID 1 of its namespace).</summary>
    public Task SignalAsync(string signal, CancellationToken cancellationToken = default) => _sandbox.SignalAsync(signal, cancellationToken);

    /// <summary>Stops the container: its stop signal, then SIGKILL after <paramref name="timeout"/> (default: its stop timeout), then its machine.</summary>
    public async Task StopAsync(TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        if (Exited.IsCompleted) return;
        try { await SignalAsync(_stopSignal, cancellationToken); }
        catch (ContainerException) { }
        if (await ExitsWithinAsync(timeout ?? _stopTimeout, cancellationToken)) return;
        try { await SignalAsync("SIGKILL", cancellationToken); }
        catch (ContainerException) { }
        if (!await ExitsWithinAsync(TimeSpan.FromSeconds(5), cancellationToken)) await _sandbox.Machine.StopAsync();
    }

    // (its command's end is the container's: its main process only syncs the disks after it, which no stop cuts short)
    private async Task<bool> ExitsWithinAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        try
        {
            await Task.WhenAny(Exited, _sandbox.CommandEnded).WaitAsync(timeout, cancellationToken);
            return true;
        }
        catch (TimeoutException)
        {
            return false;
        }
    }

    /// <summary>Resizes the main process's terminal.</summary>
    public Task ResizeAsync(TerminalSize size, CancellationToken cancellationToken = default)
        => _main.ResizeAsync(size.Validate("terminal size").Columns, size.Rows, cancellationToken);

    /// <summary>
    /// Ends the container's machine (stopping it first where it still runs: its stop signal, a second, SIGKILL),
    /// syncs and lets go of its volumes, and removes what the run had: its disk, its anonymous volumes.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _watching.Cancel();
        try { await _watch; }
        catch (Exception) { }
        try
        {
            if (!Exited.IsCompleted) await StopAsync(TimeSpan.FromSeconds(1));
            await _sandbox.SyncAsync();
        }
        catch (Exception)
        {
        }
        finally
        {
            await _sandbox.DisposeAsync();
            await _cleanUp();
        }
    }
}

/// <summary>A run's own directory (its disk, its anonymous volumes), held by a lock while it runs and removed after; those of runs that were killed are removed by the next.</summary>
internal sealed class BundleRunDirectory : IDisposable
{
    private readonly FileStream _lock;

    private BundleRunDirectory(string path, FileStream held)
    {
        Path = path;
        _lock = held;
    }

    public string Path { get; }

    public static BundleRunDirectory Create(string runs)
    {
        Directory.CreateDirectory(runs);
        RemoveStale(runs);
        string path = System.IO.Path.Combine(runs, $"{Environment.ProcessId}-{Convert.ToHexStringLower(HostRandom.GetBytes(4))}");
        Directory.CreateDirectory(path);
        return new BundleRunDirectory(path, new FileStream(System.IO.Path.Combine(path, "run.lock"), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None));
    }

    // A run's directory whose lock nobody holds is one whose process ended without removing it
    private static void RemoveStale(string runs)
    {
        foreach (string directory in Directory.EnumerateDirectories(runs))
        {
            try
            {
                string held = System.IO.Path.Combine(directory, "run.lock");
                if (!File.Exists(held))
                {
                    // (a directory just made, whose lock is not there yet, is left alone)
                    if (DateTime.UtcNow - Directory.GetCreationTimeUtc(directory) > TimeSpan.FromMinutes(10)) Directory.Delete(directory, recursive: true);
                    continue;
                }
                using (new FileStream(held, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
                Directory.Delete(directory, recursive: true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // (it runs)
            }
        }
    }

    public void Dispose()
    {
        _lock.Dispose();
        try { Directory.Delete(Path, recursive: true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}

/// <summary>A bundle's names: its own, its hostname, its data directory.</summary>
internal static partial class BundleNames
{
    [System.Text.RegularExpressions.GeneratedRegex("^[a-zA-Z0-9][a-zA-Z0-9_.-]*$")]
    private static partial System.Text.RegularExpressions.Regex NamePattern();

    public static bool IsValid(string name) => name.Length is > 0 and <= 128 && NamePattern().IsMatch(name);

    /// <summary>The user's directory of bundles' things (<see cref="ContainerBundle.UserDirectory"/>).</summary>
    public static string UserDirectory
    {
        get
        {
            if (OperatingSystem.IsWindows())
                return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Rulidot", "bundles");
            string data = Environment.GetEnvironmentVariable("XDG_DATA_HOME") is { Length: > 0 } xdg && Path.IsPathRooted(xdg)
                ? xdg
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share");
            return Path.Combine(data, "rulidot", "bundles");
        }
    }

    /// <summary>A hostname of the bundle's name: lower case, letters, digits and hyphens, at most 63.</summary>
    public static string Hostname(string name)
    {
        var text = new System.Text.StringBuilder();
        foreach (char c in name.ToLowerInvariant()) text.Append(char.IsAsciiLetterOrDigit(c) ? c : '-');
        string hostname = text.ToString().Trim('-');
        if (hostname.Length > 63) hostname = hostname[..63].TrimEnd('-');
        return hostname.Length > 0 ? hostname : "bundle";
    }

    /// <summary>
    /// Where a bundle's volumes are: <c>user</c>, the user's data directory by the bundle's name
    /// (<c>%LOCALAPPDATA%\Rulidot\bundles\NAME</c>, <c>~/.local/share/rulidot/bundles/NAME</c>); <c>exe</c>,
    /// <c>NAME.data</c> beside the executable; or a path, from the executable's directory.
    /// </summary>
    public static string DataDirectory(BundleManifest manifest, string bundlePath, string? setting)
    {
        setting ??= manifest.DataDirectory;
        string beside = Path.GetDirectoryName(Path.GetFullPath(bundlePath))!;
        switch (setting)
        {
            case "user" or "":
                return Path.Combine(UserDirectory, manifest.Name);
            case "exe":
                return Path.Combine(beside, manifest.Name + ".data");
            default:
                return Path.GetFullPath(setting, beside);
        }
    }
}


namespace Rulidot.Bench;

/// <summary>A subject made ready: built, its executables found, its store chosen (docs/benchmarks.md, Subjects).</summary>
public sealed class Subject
{
    public required SubjectSpec Spec { get; init; }
    public required IDriver Driver { get; init; }
    public string Id => Spec.Id;
    public string Label => Spec.Label ?? Spec.Id;
    /// <summary>Rulidot: the checkout it was built from (null for released executables); others: Spec.Checkout.</summary>
    public string? Checkout { get; init; }
    /// <summary>Rulidot: the commit (with "+dirty" for a working tree that has changes).</summary>
    public string? Commit { get; init; }
    /// <summary>The CLI that boots a machine (rulidot; cs-linux's CLI).</summary>
    public string? Cli { get; init; }
    /// <summary>The CLI that runs containers (rulic; golinux; cslinux).</summary>
    public string? ContainerCli { get; init; }
    /// <summary>Where its commands run (Rulidot: its checkout, so that it finds its own kernel).</summary>
    public required string WorkingDirectory { get; init; }
    /// <summary>Its container store (RULIDOT_CONTAINERS_DIR).</summary>
    public string? Store { get; init; }
    public string Version { get; init; } = "";
    public string BuildDescription { get; init; } = "";

    public int? Cpus => Spec.Cpus;

    /// <summary>The environment every command of the subject gets.</summary>
    public Dictionary<string, string?> Environment()
    {
        var env = new Dictionary<string, string?>(Driver.Environment(this));
        foreach (var (k, v) in Spec.Env) env[k] = v;
        return env;
    }
}

/// <summary>A container to run (docs/benchmarks.md, Subjects: drivers).</summary>
public sealed record ContainerRun
{
    public required string Image { get; init; }
    public IReadOnlyList<string> Command { get; init; } = [];
    public IReadOnlyList<GuestMount> Mounts { get; init; } = [];
    public IReadOnlyDictionary<string, string> Env { get; init; } = new Dictionary<string, string>();
    public int? MemoryMiB { get; init; }
    public int? Cpus { get; init; }
    public IReadOnlyList<string> Publish { get; init; } = [];
    public string? Network { get; init; }
    public string? NetworkAlias { get; init; }
    public string? Name { get; init; }
    public bool Detach { get; init; }
    public string? Entrypoint { get; init; }
}

/// <summary>A command in the base system (or a distro image) of the CLI that boots a machine.</summary>
public sealed record BaseRun
{
    public required string Command { get; init; }
    public string Distro { get; init; } = "none";
    public IReadOnlyList<GuestMount> Mounts { get; init; } = [];
    public int? MemoryMiB { get; init; }
    public int? Cpus { get; init; }
    public bool Network { get; init; }
    public string? DataDisk { get; init; }
    public string? User { get; init; }
    public bool Verbose { get; init; }
    public int? TimeoutSeconds { get; init; }
}

/// <summary>bind (Source a host directory), volume (anonymous) or tmpfs.</summary>
public sealed record GuestMount(string Kind, string? Source, string Target, bool ReadOnly);

/// <summary>What an implementation's CLI is asked, and what it cannot do.</summary>
public interface IDriver
{
    string Implementation { get; }
    Task<Subject> PrepareAsync(SubjectSpec spec, Context context, CancellationToken cancel);
    IReadOnlyDictionary<string, string?> Environment(Subject subject);
    /// <summary>Why the subject cannot run the workload, or null.</summary>
    string? CannotRun(Subject subject, Workload workload);
    ProcessSpec Pull(Subject subject, string image);
    ProcessSpec Container(Subject subject, ContainerRun run);
    /// <summary>Null: the implementation has no command for its base system.</summary>
    ProcessSpec? Base(Subject subject, BaseRun run);
    /// <summary>Starts a container in the background; the result stops it.</summary>
    Task<IAsyncDisposable> StartAsync(Subject subject, ContainerRun run, CancellationToken cancel);
    ProcessSpec? CreateNetwork(Subject subject, string name);
    ProcessSpec? RemoveNetwork(Subject subject, string name);
    /// <summary>The in-process start-up program (docs/perf/startup), or null.</summary>
    ProcessSpec? InProcessStartup(Subject subject, Context context);
}

public static class Drivers
{
    public static IDriver For(string implementation, bool needCli) => implementation switch
    {
        "rulidot" => new RulidotDriver(needCli),
        "go-linux" => new GoLinuxDriver(),
        "cs-linux" => new CsLinuxDriver(),
        _ => throw new BenchException($"unknown implementation {implementation} (rulidot, go-linux or cs-linux)"),
    };

    public static string MemoryArg(int mib) => mib % 1024 == 0 ? $"{mib / 1024}g" : $"{mib}m";

    public static string Exe(string name) => OperatingSystem.IsWindows() ? name + ".exe" : name;

    /// <summary>-v's argument: HOST:TARGET[:ro]; a host directory of Windows keeps its drive letter.</summary>
    public static string VolumeArg(GuestMount m) => m.Kind switch
    {
        "bind" => $"{m.Source}:{m.Target}{(m.ReadOnly ? ":ro" : "")}",
        "volume" => m.Target,
        _ => throw new BenchException($"no -v for a {m.Kind} mount"),
    };
}

/// <summary>A container started in the background and stopped by a command (rulic rm -f).</summary>
sealed class StoppedByCommand(ProcessSpec stop, string? name) : IAsyncDisposable
{
    public string? Name { get; } = name;

    public async ValueTask DisposeAsync()
        => await ProcessRunner.RunAsync(stop, TimeSpan.FromSeconds(60), CancellationToken.None, sampleEvery: TimeSpan.FromSeconds(5));
}

/// <summary>A container whose CLI keeps running in the foreground: stopped by SIGINT, then killed with its tree.</summary>
sealed class StoppedBySignal(Task<ProcessResult> running, Func<int?> pid, TimeSpan grace) : IAsyncDisposable
{
    public async ValueTask DisposeAsync()
    {
        // (SIGINT by kill(1), as Ctrl+C would; Windows has no such signal for another console's process: it is killed)
        if (pid() is int p && !OperatingSystem.IsWindows())
            await ProcessRunner.RunAsync(new ProcessSpec("kill", ["-INT", p.ToString(System.Globalization.CultureInfo.InvariantCulture)]), TimeSpan.FromSeconds(10), CancellationToken.None);
        if (await Task.WhenAny(running, Task.Delay(grace)) != running && pid() is int q)
        {
            try { System.Diagnostics.Process.GetProcessById(q).Kill(entireProcessTree: true); } catch (ArgumentException) { } catch (InvalidOperationException) { }
        }
        try { await running.WaitAsync(TimeSpan.FromSeconds(30)); } catch (Exception) { }
    }
}

/// <summary>Rulidot: builds of a checkout (or released executables), rulidot and rulic.</summary>
public sealed class RulidotDriver(bool needCli = true) : IDriver
{
    public string Implementation => "rulidot";

    public async Task<Subject> PrepareAsync(SubjectSpec spec, Context context, CancellationToken cancel)
    {
        var repo = context.Repo;
        string? checkout, commit;
        string? cli = null, rulic = null;
        string workdir, description;
        if (spec.Build.StartsWith("exe:", StringComparison.Ordinal))
        {
            string dir = Path.GetFullPath(spec.Build[4..]);
            cli = FirstExisting(dir, "rulidot", "Rulidot.Cli");
            rulic = FirstExisting(dir, "rulic");
            checkout = null;
            commit = null;
            // (outside every checkout: the CLI prefers a kernel/ above the current directory to the one it carries)
            workdir = Path.Combine(Path.GetTempPath(), "rulidot-bench-cwd");
            Directory.CreateDirectory(workdir);
            description = $"released executables in {dir}";
        }
        else
        {
            (checkout, commit) = await Builds.CheckoutAsync(context, spec.Build, cancel);
            workdir = checkout;
            if (needCli || spec.Engine.StartsWith("hypervisor", StringComparison.Ordinal))
            {
                (cli, rulic) = await Builds.BuildAsync(context, checkout, spec.Executable, cancel);
                description = spec.Executable switch
                {
                    "single-file" => "single file (-p:RulidotSingleFile=true)",
                    "aot" => "Native AOT (-p:RulidotAot=true)",
                    _ => "Release build, the app's own executable",
                } + (spec.Precompile && spec.Executable != "aot" ? ", --precompile" : "");
            }
            else description = spec.Executable == "aot" ? "NetworkBench, Native AOT" : "NetworkBench, CoreCLR";
        }
        if (spec.Executable == "aot" && spec.Engine is "il") throw new BenchException($"{spec.Id}: a Native AOT build cannot run the il engine");
        if (spec.Engine.StartsWith("hypervisor", StringComparison.Ordinal)) CheckHypervisor(spec, context.Host, cli!, rulic!);
        string store = Path.Combine(repo.Stores, Slug(spec.Id + "-" + (commit ?? spec.Build)));
        Directory.CreateDirectory(store);
        return new Subject
        {
            Spec = spec,
            Driver = this,
            Checkout = checkout,
            Commit = commit,
            Cli = cli,
            ContainerCli = rulic,
            WorkingDirectory = workdir,
            Store = store,
            Version = commit ?? spec.Version ?? spec.Build,
            BuildDescription = description,
        };
    }

    static string FirstExisting(string dir, params string[] names)
    {
        foreach (var n in names)
            if (File.Exists(Path.Combine(dir, Drivers.Exe(n)))) return Path.Combine(dir, Drivers.Exe(n));
        throw new BenchException($"none of {string.Join(", ", names)} in {dir}");
    }

    static string Slug(string s) => new(s.Select(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' ? c : '_').ToArray());

    static void CheckHypervisor(SubjectSpec spec, HostInfo host, string cli, string rulic)
    {
        if (host.Os == "linux" && !host.Kvm) throw new BenchException($"{spec.Id}: no /dev/kvm on this host");
        if (host.Os == "linux" && host.Architecture != "x64") throw new BenchException($"{spec.Id}: the hypervisor on Linux is KVM on x64");
        if (host.Os == "macos")
        {
            foreach (var exe in new[] { cli, rulic })
            {
                // (Directory.Build.targets signs the executable ad hoc with eng/hypervisor.entitlements)
                var info = new System.Diagnostics.ProcessStartInfo("codesign") { RedirectStandardOutput = true, RedirectStandardError = true };
                foreach (var a in new[] { "-d", "--entitlements", "-", exe }) info.ArgumentList.Add(a);
                using var p = System.Diagnostics.Process.Start(info)!;
                string text = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
                p.WaitForExit();
                if (!text.Contains("com.apple.security.hypervisor", StringComparison.Ordinal))
                    throw new BenchException($"{spec.Id}: {exe} has no com.apple.security.hypervisor entitlement (eng/hypervisor.entitlements)");
            }
        }
    }

    public IReadOnlyDictionary<string, string?> Environment(Subject s)
    {
        var env = new Dictionary<string, string?>
        {
            ["RULIDOT_CONTAINERS_DIR"] = s.Store,
            ["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1",
        };
        switch (s.Spec.Engine)
        {
            case "interpreter": env["RULIDOT_CPU_BACKEND"] = "none"; break;
            case "il": env["RULIDOT_CPU_BACKEND"] = "il"; break;
            case "jit" or "default": env["RULIDOT_CPU_BACKEND"] = null; break;
            case "hypervisor-latency" or "hypervisor-efficiency":
                env["RULIDOT_CPU_BACKEND"] = null;
                env["RULIDOT_HYPERVISOR"] = "required";
                env["RULIDOT_HYPERVISOR_MODE"] = s.Spec.Engine["hypervisor-".Length..];
                break;
            default: throw new BenchException($"{s.Id}: unknown engine {s.Spec.Engine} for Rulidot");
        }
        return env;
    }

    public string? CannotRun(Subject s, Workload w) => null;

    ProcessSpec Spec(Subject s, string? exe, List<string> args) => new(exe ?? throw new BenchException($"{s.Id}: CLI was not built"), args)
        { WorkingDirectory = s.WorkingDirectory, Env = s.Environment() };

    public ProcessSpec Pull(Subject s, string image) => Spec(s, s.ContainerCli, ["pull", image]);

    List<string> RunArgs(ContainerRun run)
    {
        var a = new List<string> { "run" };
        a.Add(run.Detach ? "-d" : "--rm");
        if (run.Name is { } n) a.AddRange(["--name", n]);
        if (run.MemoryMiB is int m) a.AddRange(["-m", Drivers.MemoryArg(m)]);
        if (run.Cpus is int c) a.AddRange(["--cpus", c.ToString()]);
        foreach (var (k, v) in run.Env) a.AddRange(["-e", $"{k}={v}"]);
        foreach (var mount in run.Mounts)
        {
            if (mount.Kind == "tmpfs") a.AddRange(["--tmpfs", mount.Target]);
            else a.AddRange(["-v", Drivers.VolumeArg(mount)]);
        }
        foreach (var p in run.Publish) a.AddRange(["-p", p]);
        if (run.Network is { } net) a.AddRange(["--network", net]);
        if (run.NetworkAlias is { } alias) a.AddRange(["--network-alias", alias]);
        if (run.Entrypoint is { } e) a.AddRange(["--entrypoint", e]);
        a.Add(run.Image);
        a.AddRange(run.Command);
        return a;
    }

    public ProcessSpec Container(Subject s, ContainerRun run) => Spec(s, s.ContainerCli, RunArgs(run));

    public ProcessSpec? Base(Subject s, BaseRun run)
    {
        if (s.Cli is null) return null;
        var a = new List<string>();
        if (s.Spec.Precompile && s.Spec.Executable != "aot") a.Add("--precompile");
        a.AddRange(["--distro", run.Distro]);
        if (!run.Network) a.Add("--no-net");
        if (run.MemoryMiB is int m) a.AddRange(["--mem", m.ToString()]);
        if ((run.Cpus ?? s.Cpus) is int c and > 1) a.AddRange(["--cpus", c.ToString()]);
        if (run.DataDisk is { } d) a.AddRange(["--data", d, "--snapshot"]);
        if (run.User is { } u) a.AddRange(["--user", u]);
        foreach (var mount in run.Mounts)
        {
            if (mount.Kind != "bind") throw new BenchException($"the base system takes host directories only, not {mount.Kind}");
            a.AddRange(["--mount", $"{mount.Source}:{mount.Target}{(mount.ReadOnly ? ":ro" : "")}"]);
        }
        if (run.Verbose) a.Add("-v");
        if (run.TimeoutSeconds is int t) a.AddRange(["--timeout", t.ToString()]);
        a.AddRange(["--exec", run.Command]);
        return Spec(s, s.Cli, a);
    }

    public async Task<IAsyncDisposable> StartAsync(Subject s, ContainerRun run, CancellationToken cancel)
    {
        string name = run.Name ?? "bench-" + Guid.NewGuid().ToString("n")[..8];
        var r = await ProcessRunner.RunAsync(Container(s, run with { Detach = true, Name = name }), TimeSpan.FromMinutes(5), cancel);
        if (!r.Ok) throw new BenchException($"{s.Id}: the container did not start:\n{ProcessRunner.Tail(r.Stderr + r.Stdout, 10)}");
        return new StoppedByCommand(Spec(s, s.ContainerCli, ["rm", "-f", name]), name);
    }

    public ProcessSpec? CreateNetwork(Subject s, string name) => Spec(s, s.ContainerCli, ["network", "create", name]);
    public ProcessSpec? RemoveNetwork(Subject s, string name) => Spec(s, s.ContainerCli, ["network", "rm", name]);

    public ProcessSpec? InProcessStartup(Subject s, Context context)
    {
        if (s.Checkout is null) return null;
        string program = Path.Combine(s.Checkout, "docs", "perf", "startup", "rulidot-startup.cs");
        if (!File.Exists(program)) return null;
        if (s.Spec.Executable == "aot")
        {
            // The Native AOT build of the same program (EnsureStartupAsync), without --precompile, as docs/perf measured
            // it; run from three directories below the checkout, where the program looks for ../../../kernel
            string dir = StartupAotDirectory(s);
            return Spec(s, Path.Combine(dir, "publish", Drivers.Exe("startup")), []) with { WorkingDirectory = dir };
        }
        var args = new List<string> { "run", "--file", program, "-c", "Release" };
        if (s.Spec.Precompile) args.AddRange(["--", "--precompile"]);
        return Spec(s, "dotnet", args);
    }

    static string StartupAotDirectory(Subject s) => Path.Combine(s.Checkout!, "artifacts", "bench", "startup-aot");

    /// <summary>For a Native AOT subject, docs/perf/startup/rulidot-startup.cs (without its #: lines) published as a
    /// Native AOT project that imports eng/LinkedKernel.targets (docs/perf/README.md, The nine configurations); once for
    /// each commit.</summary>
    public static async Task EnsureStartupAsync(Subject s, Context context, CancellationToken cancel)
    {
        if (s.Spec.Executable != "aot" || s.Checkout is null) return;
        string dir = StartupAotDirectory(s);
        string marker = Path.Combine(dir, "commit");
        string exe = Path.Combine(dir, "publish", Drivers.Exe("startup"));
        if (File.Exists(exe) && File.Exists(marker) && (File.ReadAllText(marker) == s.Commit || context.Options.NoBuild)) return;
        Directory.CreateDirectory(dir);
        string source = Path.Combine(s.Checkout, "docs", "perf", "startup", "rulidot-startup.cs");
        File.WriteAllLines(Path.Combine(dir, "Program.cs"), File.ReadAllLines(source).Where(l => !l.StartsWith("#:", StringComparison.Ordinal)));
        string rulidot = Path.Combine(s.Checkout, "src", "Rulidot", "Rulidot.csproj");
        string linked = Path.Combine(s.Checkout, "eng", "LinkedKernel.targets");
        File.WriteAllText(Path.Combine(dir, "startup.csproj"), $$"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <OutputType>Exe</OutputType>
                <AssemblyName>startup</AssemblyName>
                <ImplicitUsings>enable</ImplicitUsings>
              </PropertyGroup>
              <ItemGroup>
                <ProjectReference Include="{{rulidot}}" />
              </ItemGroup>
              <Import Project="{{linked}}" />
            </Project>
            """);
        context.Log($"{s.Id}: publishing the in-process start-up program with Native AOT");
        await Builds.DotnetAsync(context, dir, cancel, "publish", Path.Combine(dir, "startup.csproj"), "-c", "Release", "-r", context.Host.Rid, "-o", Path.Combine(dir, "publish"));
        File.WriteAllText(marker, s.Commit ?? "");
    }
}

/// <summary>go-linux (docs/perf: golinux run; no command for the base system). Built outside the suite and given as an
/// executable.</summary>
public sealed class GoLinuxDriver : IDriver
{
    public string Implementation => "go-linux";

    public Task<Subject> PrepareAsync(SubjectSpec spec, Context context, CancellationToken cancel) => Task.FromResult(Others.Prepare(this, spec, context));

    public IReadOnlyDictionary<string, string?> Environment(Subject s) => new Dictionary<string, string?>();

    public string? CannotRun(Subject s, Workload w) => w.Kind == "base" ? "go-linux's CLI has no command for its base system"
        : w.Handler is "redis-net" ? "networks between containers are not known to work on go-linux" : Others.CannotMount(w);

    public ProcessSpec Pull(Subject s, string image) => Others.Spec(s, ["pull", image]);

    public ProcessSpec Container(Subject s, ContainerRun run) => Others.Spec(s, Others.RunArgs(run, []));

    public ProcessSpec? Base(Subject s, BaseRun run) => null;

    public Task<IAsyncDisposable> StartAsync(Subject s, ContainerRun run, CancellationToken cancel) => Others.StartAsync(s, Container(s, run with { Detach = false }), TimeSpan.FromSeconds(2));

    public ProcessSpec? CreateNetwork(Subject s, string name) => null;
    public ProcessSpec? RemoveNetwork(Subject s, string name) => null;

    public ProcessSpec? InProcessStartup(Subject s, Context context)
        // (docs/perf/startup/golinux-startup.go built as its comment says, into the checkout given)
        => s.Spec.Checkout is { } dir && File.Exists(Path.Combine(dir, Drivers.Exe("gobench")))
            ? new ProcessSpec(Path.Combine(dir, Drivers.Exe("gobench")), []) { WorkingDirectory = dir } : null;
}

/// <summary>cs-linux (docs/perf: cslinux run --jit=MODE; the base system with cslinux --jit=MODE -c). Built outside the
/// suite and given as an executable.</summary>
public sealed class CsLinuxDriver : IDriver
{
    public string Implementation => "cs-linux";

    public Task<Subject> PrepareAsync(SubjectSpec spec, Context context, CancellationToken cancel)
    {
        if (spec.Engine is not ("none" or "region" or "block")) throw new BenchException($"{spec.Id}: cs-linux's engine is none, region or block");
        return Task.FromResult(Others.Prepare(this, spec, context));
    }

    public IReadOnlyDictionary<string, string?> Environment(Subject s) => new Dictionary<string, string?>();

    public string? CannotRun(Subject s, Workload w) => w.Kind == "base" && (w.Distro != "none" || w.Mounts.Count > 0) ? "cs-linux's base system has no distro images or mounts here"
        : w.Handler is "redis-net" ? "networks between containers are not known to work on cs-linux" : Others.CannotMount(w);

    public ProcessSpec Pull(Subject s, string image) => Others.Spec(s, ["pull", image]);

    public ProcessSpec Container(Subject s, ContainerRun run) => Others.Spec(s, Others.RunArgs(run, [$"--jit={s.Spec.Engine}"]));

    public ProcessSpec? Base(Subject s, BaseRun run) => Others.Spec(s, [$"--jit={s.Spec.Engine}", "-c", run.Command]);

    // (cs-linux does not stop on one SIGINT: SIGKILL 2 s later, as docs/perf did)
    public Task<IAsyncDisposable> StartAsync(Subject s, ContainerRun run, CancellationToken cancel) => Others.StartAsync(s, Container(s, run with { Detach = false }), TimeSpan.FromSeconds(2));

    public ProcessSpec? CreateNetwork(Subject s, string name) => null;
    public ProcessSpec? RemoveNetwork(Subject s, string name) => null;

    public ProcessSpec? InProcessStartup(Subject s, Context context)
    {
        // (docs/perf/startup/cslinux-startup.cs with its #:project pointed at the checkout given; see its comment)
        if (s.Spec.Checkout is not { } dir) return null;
        string program = Path.Combine(dir, "cslinux-startup.cs");
        return File.Exists(program) ? new ProcessSpec("dotnet", ["run", "--file", program, "-c", "Release", "--", s.Spec.Engine]) { WorkingDirectory = dir } : null;
    }
}

static class Others
{
    /// <summary>What go-linux and cs-linux are not known to do: volumes and tmpfs (only host directories are).</summary>
    public static string? CannotMount(Workload w)
        => w.Mounts.Values.FirstOrDefault(m => m is "volume:" or "tmpfs:") is { } m ? $"{m[..^1]} mounts are not known to work here" : null;

    public static Subject Prepare(IDriver driver, SubjectSpec spec, Context context)
    {
        string exe = Path.GetFullPath(spec.Build);
        if (!File.Exists(exe)) throw new BenchException($"{spec.Id}: no executable {exe} (build {spec.Implementation} first; its build is not the suite's)");
        string workdir = Path.Combine(Path.GetTempPath(), "rulidot-bench-cwd");
        Directory.CreateDirectory(workdir);
        return new Subject
        {
            Spec = spec,
            Driver = driver,
            Checkout = spec.Checkout,
            Cli = exe,
            ContainerCli = exe,
            WorkingDirectory = workdir,
            Version = spec.Version ?? "?",
            BuildDescription = $"{exe}",
        };
    }

    public static ProcessSpec Spec(Subject s, List<string> args) => new(s.ContainerCli!, args) { WorkingDirectory = s.WorkingDirectory, Env = s.Environment() };

    /// <summary>run with the memory in MiB (-m 1024), as docs/perf ran go-linux and cs-linux.</summary>
    public static List<string> RunArgs(ContainerRun run, IEnumerable<string> extra)
    {
        var a = new List<string> { "run" };
        a.AddRange(extra);
        if (run.MemoryMiB is int m) a.AddRange(["-m", m.ToString()]);
        if (run.Cpus is int c) a.AddRange(["--cpus", c.ToString()]);
        foreach (var (k, v) in run.Env) a.AddRange(["-e", $"{k}={v}"]);
        foreach (var mount in run.Mounts)
        {
            if (mount.Kind != "bind") throw new BenchException($"{mount.Kind} mounts are not known to work here");
            a.AddRange(["-v", Drivers.VolumeArg(mount)]);
        }
        foreach (var p in run.Publish) a.AddRange(["-p", p]);
        if (run.Entrypoint is { } e) a.AddRange(["--entrypoint", e]);
        a.Add(run.Image);
        a.AddRange(run.Command);
        return a;
    }

    public static Task<IAsyncDisposable> StartAsync(Subject s, ProcessSpec spec, TimeSpan grace)
    {
        int? pid = null;
        var running = ProcessRunner.RunAsync(spec, TimeSpan.FromHours(4), CancellationToken.None,
            onLine: null, sampleEvery: TimeSpan.FromSeconds(1), started: p => pid = p);
        return Task.FromResult<IAsyncDisposable>(new StoppedBySignal(running, () => pid, grace));
    }
}

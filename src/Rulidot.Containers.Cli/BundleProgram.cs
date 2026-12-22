using System.CommandLine;
using System.CommandLine.Parsing;
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using Rulidot.Containers.Bundles;
using Rulidot.Host;

namespace Rulidot.Containers.Cli;

/// <summary>
/// The options a bundle's run reads (docs/bundles.md, Arguments): <c>rulic run</c>'s, with a bundle's meaning
/// (<see cref="ContainerFlags.Bundle"/>), and the bundle's own (its machine's, where its data is, what it tells of
/// itself). One instance parses one list of them: the bundle's, the environment's, or the command line's.
/// </summary>
internal sealed class BundleRunFlags
{
    public BundleRunFlags(bool validating = false, bool createMissing = true)
    {
        Flags = new ContainerFlags { Bundle = true, Validating = validating, CreateMissing = createMissing };
        Command = Flags.AddOptionsTo(new Command("bundle"), detachable: true);
        foreach (Option option in (Option[])[Hypervisor, HypervisorMode, Templates, DataDirectory, AllowHostAccess, Info, Help, Version, Licenses, Verify, Verbose])
            Command.Options.Add(option);
    }

    public ContainerFlags Flags { get; }

    /// <summary>The options (no arguments: what is the container's is split off before, at <c>--</c>).</summary>
    public Command Command { get; }

    public readonly Option<string?> Hypervisor = new("--hypervisor")
    {
        Description = "Run the guest's code in a virtual machine of the host's hypervisor: off, auto or required (default: RULIDOT_HYPERVISOR, else off)",
        HelpName = "off|auto|required",
    };
    public readonly Option<string?> HypervisorMode = new("--hypervisor-mode") { Description = "With a hypervisor: latency or efficiency", HelpName = "latency|efficiency" };
    public readonly Option<bool> Templates = TemplatesOption();
    public readonly Option<string?> DataDirectory = new("--data-dir") { Description = "Where its volumes are kept, for this run" };

    /// <summary>
    /// <c>--templates</c>, a bundle's when it is made and when it runs: resume the machine from a template in the cache
    /// instead of booting it (<see cref="BundleRunOptions.SandboxTemplates"/>); off unless asked for.
    /// </summary>
    public static Option<bool> TemplatesOption() => new("--templates")
    {
        Description = "Resume its machine from a template kept in the cache (made by the first run: some 35 MB) instead of booting it; "
            + "--templates=false: boot it (the default)",
    };
    public readonly Option<bool> AllowHostAccess = new("--allow-host-access")
    {
        Description = "Allow the bundle's host access (its host paths and variables) without asking",
    };
    public readonly Option<bool> Info = new("--info") { Description = "Tell what the bundle is and what it runs" };
    public readonly Option<bool> Help = new("--help") { Description = "Show this" };
    public readonly Option<bool> Version = new("--version") { Description = "Show the bundle's and Rulidot's versions" };
    public readonly Option<bool> Licenses = new("--licenses") { Description = "Show the licenses of Rulidot and of the Linux kernel in it" };
    public readonly Option<bool> Verify = new("--verify") { Description = "Check the image's layers against the manifest" };
    public readonly Option<bool> Verbose = new("--verbose") { Description = "Show the machine's messages" };

    /// <summary>Parses a list of options; what cannot be a bundle's is refused.</summary>
    /// <param name="where">Where they come from, for the message (<c>--rulidot</c>, <c>RULIDOT_BUNDLE_OPTIONS</c>).</param>
    /// <exception cref="FormatException">An option is unknown, has no value, or is not a bundle's.</exception>
    public ParseResult Parse(IReadOnlyList<string> options, string where)
    {
        var parse = Command.Parse(options);
        if (parse.Errors.Count > 0) throw new FormatException($"{where}: {string.Join("; ", parse.Errors.Select(e => e.Message))}");
        foreach (var option in Flags.NotInBundles.Append(Flags.Name).Append(Flags.Pull))
            if (parse.GetResult(option) is { Implicit: false })
                throw new FormatException($"{where}: {option.Name} is not for a bundle (it has no store, no name of its own, and no restarts)");
        if (parse.GetValue(Flags.Network) is { } networks && networks.Any(n => n is not ("bridge" or "none" or "default")))
            throw new FormatException($"{where}: --network bridge or none (a bundle's container is on its machine's own network)");
        return parse;
    }
}

/// <summary>What a bundle's run is to do, its options laid over each other (the bundle's, the environment's, the command line's).</summary>
internal sealed record BundleSettings
{
    public required ContainerSpec Spec { get; init; }
    public bool? Interactive { get; init; }
    public bool? Tty { get; init; }
    public bool PublishAll { get; init; }
    public bool Templates { get; init; }
    public System.Net.IPAddress? PublishListening { get; init; }
    public GuestCpuHypervisor Hypervisor { get; init; }
    public GuestCpuHypervisorMode HypervisorMode { get; init; }
    public string? DataDirectory { get; init; }
    public bool Info { get; init; }
    public bool Help { get; init; }
    public bool Version { get; init; }
    public bool Licenses { get; init; }
    public bool Verify { get; init; }
    public bool Verbose { get; init; }

    /// <summary>What the bundle's own options take of the host (not the run's), which a run asks before it mounts or passes (<see cref="BundleConsent"/>).</summary>
    public IReadOnlyList<BundleHostAccess> HostAccess { get; init; } = [];

    /// <summary>The run allows <see cref="HostAccess"/> without asking: <c>--allow-host-access</c> of the environment or the command line, never of the bundle.</summary>
    public bool AllowHostAccess { get; init; }

    /// <summary>The words the first argument is to be for the runtime's options to be read from the command line.</summary>
    public const string Reserved = "--rulidot";

    /// <summary>The environment variable of the runtime's options.</summary>
    public const string Variable = "RULIDOT_BUNDLE_OPTIONS";

    /// <summary>
    /// The settings of a run of <paramref name="manifest"/> with these arguments: the bundle's options, then the
    /// environment's (<see cref="Variable"/>, <c>RULIDOT_HYPERVISOR</c>), then the command line's when the first
    /// argument is <see cref="Reserved"/> (options up to <c>--</c>, the container's arguments after it), as
    /// <see cref="BundleManifest.RuntimeOptions"/> allows. Every other argument is the container's command's.
    /// </summary>
    /// <param name="validating">Check the options alone, as a bundle is made: host paths kept as written.</param>
    /// <param name="createMissing">Make a bind's host directory that is missing; false resolves host paths and makes nothing (what a run would mount, to be asked first).</param>
    public static BundleSettings Resolve(BundleManifest manifest, IReadOnlyList<string> args, Func<string, string?> environment, bool validating = false, bool createMissing = true)
    {
        var layers = new List<(BundleRunFlags Flags, ParseResult Parse)>();
        void Add(IReadOnlyList<string> options, string where)
        {
            var flags = new BundleRunFlags(validating, createMissing);
            layers.Add((flags, flags.Parse(options, where)));
        }
        Add(manifest.Options, "the bundle's options");

        if (manifest.RuntimeOptions != BundleRuntimeOptions.None)
        {
            var fromEnvironment = new List<string>();
            if (environment("RULIDOT_HYPERVISOR") is { Length: > 0 } hypervisor) fromEnvironment.AddRange(["--hypervisor", hypervisor]);
            if (environment("RULIDOT_HYPERVISOR_MODE") is { Length: > 0 } mode) fromEnvironment.AddRange(["--hypervisor-mode", mode]);
            if (environment(Variable) is { Length: > 0 } text) fromEnvironment.AddRange(SplitCommandLine(text));
            if (fromEnvironment.Count > 0) Add(fromEnvironment, Variable);
        }

        IReadOnlyList<string> command = args;
        if (manifest.RuntimeOptions == BundleRuntimeOptions.All && args is [Reserved, ..])
        {
            int dashes = args.ToList().IndexOf("--", 1);
            Add(dashes < 0 ? [.. args.Skip(1)] : [.. args.Take(dashes).Skip(1)], Reserved);
            command = dashes < 0 ? [] : [.. args.Skip(dashes + 1)];
        }
        return Merge(layers, command.Count > 0 ? command : manifest.Command);
    }

    /// <summary>
    /// The layers' options, each over the ones before: an option of the same kind replaces another (<c>-p</c> by the
    /// container's port, <c>-e</c> by the name, <c>-v</c>, <c>--mount</c> and <c>--tmpfs</c> by the target, the rest
    /// whole); hosts are added.
    /// </summary>
    private static BundleSettings Merge(List<(BundleRunFlags Flags, ParseResult Parse)> layers, IReadOnlyList<string>? command)
    {
        var environment = new Dictionary<string, string>(StringComparer.Ordinal);
        var ports = new List<PortBinding>();
        // (with the bundle's own words for a bind of its own: what a run is to ask for)
        var mounts = new List<(ContainerMount Mount, string? Written)>();
        var variables = new List<(string Written, List<string> Present)>();
        bool allowHostAccess = false;
        var hosts = new List<string>();
        IReadOnlyList<string>? entrypoint = null;
        string? workdir = null, user = null, hostname = null, stopSignal = null, network = null, dataDirectory = null;
        int? memory = null, cpus = null;
        TimeSpan? stopTimeout = null;
        bool? interactive = null, tty = null;
        System.Net.IPAddress? listening = null;
        bool templates = false;
        bool publishAll = false, info = false, help = false, version = false, licenses = false, verify = false, verbose = false;
        var hypervisor = GuestCpuHypervisor.Default;
        var hypervisorMode = GuestCpuHypervisorMode.Default;
        for (int layer = 0; layer < layers.Count; layer++)
        {
            var (flags, parse) = layers[layer];
            var spec = flags.Flags.ToSpec(null, parse);
            string[] envWords = parse.GetValue(flags.Flags.Env) ?? [];
            if (layer == 0)
            {
                // The host's variables the bundle passes by name or pattern (-e NAME, -e 'AWS_*'), and those of them there are now
                var given = envWords.Where(w => w.Contains('=')).Select(w => w[..w.IndexOf('=')]).ToHashSet(StringComparer.Ordinal);
                foreach (string word in envWords.Where(w => !w.Contains('=')).Distinct())
                    variables.Add((word, [.. spec.Environment.Keys.Where(k => !given.Contains(k) && ContainerFlags.MatchesPattern(k, word)).Order(StringComparer.Ordinal)]));
            }
            else
            {
                // (a variable the run gives a value of is not the host's)
                foreach (string word in envWords.Where(w => w.Contains('=')))
                {
                    string name = word[..word.IndexOf('=')];
                    foreach (var (_, present) in variables) present.Remove(name);
                    variables.RemoveAll(v => v.Written == name);
                }
                allowHostAccess |= parse.GetValue(flags.AllowHostAccess);
            }
            foreach (var (key, value) in spec.Environment) environment[key] = value;
            foreach (var port in spec.Ports)
            {
                ports.RemoveAll(p => p.ContainerPort == port.ContainerPort && p.Protocol == port.Protocol);
                ports.Add(port);
            }
            // (spec.Mounts are -v's, then --mount's, then --tmpfs's, each in its order)
            string[] written = [.. parse.GetValue(flags.Flags.Volume) ?? [], .. parse.GetValue(flags.Flags.Mount) ?? [], .. parse.GetValue(flags.Flags.Tmpfs) ?? []];
            for (int i = 0; i < spec.Mounts.Count; i++)
            {
                var mount = spec.Mounts[i];
                mounts.RemoveAll(m => Target(m.Mount) == Target(mount));
                mounts.Add((mount, layer == 0 && mount.Type == ContainerMountType.Bind && i < written.Length ? written[i] : null));
            }
            foreach (string host in spec.ExtraHosts) if (!hosts.Contains(host)) hosts.Add(host);
            if (parse.GetResult(flags.Flags.Entrypoint) is { Implicit: false }) entrypoint = spec.Entrypoint;
            workdir = spec.WorkingDirectory ?? workdir;
            user = spec.User ?? user;
            hostname = spec.Hostname ?? hostname;
            stopSignal = spec.StopSignal ?? stopSignal;
            stopTimeout = spec.StopTimeout ?? stopTimeout;
            memory = spec.MemoryMiB ?? memory;
            cpus = spec.Cpus ?? cpus;
            network = spec.NetworkMode ?? network;
            if (parse.GetResult(flags.Flags.Interactive) is { Implicit: false }) interactive = parse.GetValue(flags.Flags.Interactive);
            if (parse.GetResult(flags.Flags.Tty) is { Implicit: false }) tty = parse.GetValue(flags.Flags.Tty);
            publishAll |= parse.GetValue(flags.Flags.PublishAll);
            if (parse.GetResult(flags.Templates) is { Implicit: false }) templates = parse.GetValue(flags.Templates);
            foreach (string publish in parse.GetValue(flags.Flags.Publish) ?? [])
                if (ContainerFlags.IsAutomatic(publish)) listening = ContainerFlags.AutomaticAddress(publish);
            if (parse.GetValue(flags.Hypervisor) is { } h) hypervisor = ParseEnum<GuestCpuHypervisor>(h, "--hypervisor", "off, auto or required");
            if (parse.GetValue(flags.HypervisorMode) is { } m) hypervisorMode = ParseEnum<GuestCpuHypervisorMode>(m, "--hypervisor-mode", "latency or efficiency");
            if (parse.GetValue(flags.DataDirectory) is { Length: > 0 } d) dataDirectory = flags.Flags.Validating ? d : Path.GetFullPath(d);
            info |= parse.GetValue(flags.Info);
            help |= parse.GetValue(flags.Help);
            version |= parse.GetValue(flags.Version);
            licenses |= parse.GetValue(flags.Licenses);
            verify |= parse.GetValue(flags.Verify);
            verbose |= parse.GetValue(flags.Verbose);
        }
        return new BundleSettings
        {
            Spec = new ContainerSpec
            {
                Image = "",
                Entrypoint = entrypoint,
                Command = command,
                Environment = environment,
                WorkingDirectory = workdir,
                User = user,
                Hostname = hostname,
                ExtraHosts = hosts,
                Ports = ports,
                Mounts = [.. mounts.Select(m => m.Mount)],
                StopSignal = stopSignal,
                StopTimeout = stopTimeout,
                MemoryMiB = memory,
                Cpus = cpus,
                NetworkMode = network,
            },
            Interactive = interactive,
            Tty = tty,
            PublishAll = publishAll,
            Templates = templates,
            PublishListening = listening,
            Hypervisor = hypervisor,
            HypervisorMode = hypervisorMode,
            DataDirectory = dataDirectory,
            Info = info,
            Help = help,
            Version = version,
            Licenses = licenses,
            Verify = verify,
            Verbose = verbose,
            HostAccess =
            [
                .. mounts.Where(m => m.Written is not null).Select(m => new BundleHostAccess(m.Written!, m.Mount, [])),
                .. variables.Select(v => new BundleHostAccess(v.Written, null, v.Present)),
            ],
            AllowHostAccess = allowHostAccess,
        };

        static string Target(ContainerMount mount) => mount.Target.Length > 1 ? mount.Target.TrimEnd('/') : mount.Target;
    }

    private static T ParseEnum<T>(string text, string option, string allowed) where T : struct, Enum
        => Enum.TryParse(text, ignoreCase: true, out T value) && !int.TryParse(text, out _) && !value.Equals(default(T))
            ? value
            : throw new FormatException($"{option} {text}: {allowed}");

    /// <summary>
    /// Words of an option string, as a shell splits them with neither variables nor escapes: whitespace between
    /// words, and quotes ('...' or "...") that keep what they hold in one. A backslash is a character (Windows' paths).
    /// </summary>
    public static List<string> SplitCommandLine(string text)
    {
        var words = new List<string>();
        var word = new StringBuilder();
        bool inWord = false;
        char quote = '\0';
        foreach (char c in text)
        {
            if (quote != '\0')
            {
                if (c == quote) quote = '\0';
                else word.Append(c);
            }
            else if (c is '\'' or '"')
            {
                quote = c;
                inWord = true;
            }
            else if (char.IsWhiteSpace(c))
            {
                if (inWord) words.Add(word.ToString());
                word.Clear();
                inWord = false;
            }
            else
            {
                word.Append(c);
                inWord = true;
            }
        }
        if (quote != '\0') throw new FormatException($"{Variable}: a quote is not closed");
        if (inWord) words.Add(word.ToString());
        return words;
    }
}

/// <summary>
/// The program that a bundle is (docs/bundles.md, Running one): rulic, when its own executable has a bundle's payload.
/// It runs the bundle's container in this process, with this process's arguments as the container's command's, its
/// standard streams (and terminal) as the container's, and the container's exit status as its own.
/// </summary>
internal static class BundleProgram
{
    /// <summary>What the bundle itself fails at, as <c>docker run</c> has it (126 and 127 are the container's: a command that cannot be run, or is not found).</summary>
    public const int Failed = 125;

    /// <summary>Runs the bundle this executable is, if it is one: its exit code, or null for rulic itself.</summary>
    public static async Task<int?> TryRunAsync(string[] args)
    {
        ContainerBundle? bundle;
        try
        {
            bundle = ContainerBundle.OfCurrentProcess();
        }
        catch (InvalidDataException e)
        {
            Console.Error.WriteLine($"{Path.GetFileNameWithoutExtension(Environment.ProcessPath)}: this bundle is damaged: {e.Message}");
            return Failed;
        }
        return bundle is null ? null : await RunAsync(bundle, args);
    }

    public static async Task<int> RunAsync(ContainerBundle bundle, string[] args)
    {
        string name = bundle.Manifest.Name;
        try
        {
            // First what the run would do, with nothing made (a bind's missing directory is made only once it is allowed)
            var settings = BundleSettings.Resolve(bundle.Manifest, args, Environment.GetEnvironmentVariable, createMissing: false);
            if (settings.Help)
            {
                WriteHelp(bundle);
                return 0;
            }
            if (settings.Version)
            {
                Console.WriteLine($"{name}: {bundle.Manifest.Image.Reference} ({bundle.Manifest.Image.Id[..Math.Min(19, bundle.Manifest.Image.Id.Length)]}), made by rulic {bundle.Manifest.Rulidot ?? "?"}");
                Console.WriteLine($"rulic {RulicVersion} on {RuntimeInformation.RuntimeIdentifier}");
                return 0;
            }
            if (settings.Licenses)
            {
                WriteLicenses();
                return 0;
            }
            if (settings.Info)
            {
                WriteInfo(bundle, settings);
                return 0;
            }
            if (settings.Verify)
            {
                var wrong = await bundle.VerifyAsync();
                if (wrong.Count == 0)
                {
                    Console.WriteLine($"{name}: the image's {bundle.Manifest.Layers.Count} layers are as they were bundled");
                    return 0;
                }
                Console.Error.WriteLine($"{name}: layers {string.Join(", ", wrong.Select(i => i + 1))} of {bundle.Manifest.Layers.Count} are not as they were bundled");
                return 1;
            }
            // What the bundle itself takes of the host, asked for before anything of it is mounted or made
            var terminal = !Console.IsInputRedirected && !Console.IsErrorRedirected ? Console.In : null;
            if (!BundleConsent.Check(bundle, settings, Environment.GetEnvironmentVariable, terminal, Console.Error)) return Failed;
            settings = BundleSettings.Resolve(bundle.Manifest, args, Environment.GetEnvironmentVariable);
            return await RunContainerAsync(bundle, settings);
        }
        catch (Exception e) when (e is FormatException or NotSupportedException or ContainerException or VolumeInUseException or IOException
            or UnauthorizedAccessException or ArgumentOutOfRangeException or GuestProcessException or InvalidDataException or SnapshotException or TimeoutException)
        {
            Console.Error.WriteLine($"{name}: {e.Message}");
            return Failed;
        }
        catch (OperationCanceledException)
        {
            return 130;
        }
    }

    private static async Task<int> RunContainerAsync(ContainerBundle bundle, BundleSettings settings)
    {
        string name = bundle.Manifest.Name;
        bool interactive = settings.Interactive ?? true;
        // A terminal when this process has one, in and out (a program looks; docker run is told with -it)
        bool tty = settings.Tty ?? (interactive && ConsoleTerminal.InputIsTerminal && ConsoleTerminal.OutputIsTerminal);
        var spec = settings.Spec with { OpenStdin = interactive, Tty = tty, ConsoleSize = tty ? ConsoleTerminal.Size : null };
        var run = new BundleRunOptions
        {
            DataDirectory = settings.DataDirectory,
            Hypervisor = settings.Hypervisor,
            HypervisorMode = settings.HypervisorMode,
            PublishAll = settings.PublishAll,
            SandboxTemplates = settings.Templates,
            PublishListening = settings.PublishListening,
            ListeningChanged = (port, published) => Console.Error.WriteLine(published
                ? $"{name}: port {port.ContainerPort} is at {port.HostIp}:{port.HostPort}"
                : $"{name}: port {port.ContainerPort} is no longer listened on ({port.HostIp}:{port.HostPort} is closed)"),
            Log = settings.Verbose ? message => Console.Error.WriteLine($"{name}: {message}") : null,
        };

        // Signals: before the container runs, they end the start; then they go to it (Ctrl+C: SIGINT, a second one
        // SIGKILL; SIGTERM: its stop signal, then SIGKILL; a console or terminal that closes (SIGHUP; Windows gives
        // 5 s): the same with less time)
        using var starting = new CancellationTokenSource();
        BundleContainer? container = null;
        int interrupts = 0;
        void OnSignal(PosixSignalContext context)
        {
            context.Cancel = true;
            if (Volatile.Read(ref container) is not { } running)
            {
                starting.Cancel();
                return;
            }
            var signal = context.Signal;
            var proxied = Task.Run(async () =>
            {
                try
                {
                    if (signal == PosixSignal.SIGINT) await running.SignalAsync(Interlocked.Increment(ref interrupts) == 1 ? "SIGINT" : "SIGKILL");
                    else await running.StopAsync(signal == PosixSignal.SIGHUP ? TimeSpan.FromSeconds(3) : null);
                }
                catch (Exception) { }
            });
            // A console that closes on Windows ends the process once this returns (and within 5 s): the stop is waited for here
            if (signal == PosixSignal.SIGHUP)
            {
                try { proxied.Wait(TimeSpan.FromSeconds(4.5)); }
                catch (Exception) { }
            }
        }
        using var sigint = PosixSignalRegistration.Create(PosixSignal.SIGINT, OnSignal);
        using var sigterm = PosixSignalRegistration.Create(PosixSignal.SIGTERM, OnSignal);
        using var sighup = PosixSignalRegistration.Create(PosixSignal.SIGHUP, OnSignal);

        await using var started = await bundle.StartAsync(spec, run, starting.Token);
        Volatile.Write(ref container, started);
        foreach (var port in started.Ports.Where(p => p.RequestedHostPort != 0 && p.HostPort != p.RequestedHostPort))
            Console.Error.WriteLine($"{name}: port {port.ContainerPort}{(port.Protocol == "tcp" ? "" : "/" + port.Protocol)} is at {port.HostIp}:{port.HostPort}");

        var stdout = PumpAsync(started.StandardOutput, Console.OpenStandardOutput(), started);
        var stderr = PumpAsync(started.StandardError, Console.OpenStandardError(), started);
        using var terminal = tty
            ? TerminalAttachment.Start(interactive ? started.StandardInput : null, size => started.ResizeAsync(size), [])
            : null;
        if (!tty && interactive) PumpStdin(started.StandardInput);
        var exit = await started.Exited;
        try { await Task.WhenAll(stdout, stderr).WaitAsync(TimeSpan.FromSeconds(5)); }
        catch (Exception) { }
        return exit.ExitCode;
    }

    /// <summary>Copies the container's output to this process's as it comes; a reader that is gone is SIGPIPE for the container, as it would be for a program.</summary>
    private static async Task PumpAsync(Stream from, Stream to, BundleContainer container)
    {
        byte[] buffer = new byte[16384];
        bool broken = false;
        try
        {
            int n;
            while ((n = await from.ReadAsync(buffer)) > 0)
            {
                if (broken) continue;
                try
                {
                    await to.WriteAsync(buffer.AsMemory(0, n));
                    await to.FlushAsync();
                }
                catch (IOException)
                {
                    broken = true;
                    try { await container.SignalAsync("SIGPIPE"); }
                    catch (Exception) { }
                }
            }
        }
        catch (Exception) { }
    }

    /// <summary>Copies this process's stdin to the container's, closing it at the end.</summary>
    private static void PumpStdin(Stream input) => _ = Task.Run(async () =>
    {
        try
        {
            await using var console = Console.OpenStandardInput();
            await console.CopyToAsync(input);
        }
        catch (Exception) { }
        finally
        {
            try { await input.DisposeAsync(); } catch (Exception) { }
        }
    });

    private static string RulicVersion => typeof(BundleProgram).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "unknown";

    private static void WriteHelp(ContainerBundle bundle)
    {
        string name = bundle.Manifest.Name;
        string program = Path.GetFileName(Environment.ProcessPath) ?? name;
        var help = new StringBuilder();
        help.AppendLine(CultureInfo.InvariantCulture, $"{name}: {bundle.Manifest.Image.Reference} as a program (rulic bundle; Rulidot runs its linux/arm64 container in this process)");
        help.AppendLine();
        help.AppendLine("Usage:");
        help.AppendLine(CultureInfo.InvariantCulture, $"  {program} [ARG...]                            the container, with ARG... as its command's arguments");
        if (bundle.Manifest.RuntimeOptions == BundleRuntimeOptions.All)
            help.AppendLine(CultureInfo.InvariantCulture, $"  {program} {BundleSettings.Reserved} [OPTION...] [-- ARG...]   the same with options, over the bundle's own");
        if (bundle.Manifest.RuntimeOptions != BundleRuntimeOptions.None)
            help.AppendLine(CultureInfo.InvariantCulture, $"  {BundleSettings.Variable}=\"OPTION...\"            options from the environment, over the bundle's own");
        help.AppendLine();
        help.AppendLine("Options (rulic run's, and the bundle's):");
        foreach (var option in new BundleRunFlags().Command.Options)
        {
            if (new BundleRunFlags().Flags.NotInBundles.Any(o => o.Name == option.Name) || option.Name is "--name" or "--pull") continue;
            string names = string.Join(", ", option.Aliases.Order().Append(option.Name));
            string value = option.ValueType == typeof(bool) ? "" : " " + (option.HelpName ?? "VALUE");
            help.AppendLine(CultureInfo.InvariantCulture, $"  {names + value,-34} {option.Description}");
        }
        Console.Write(help.ToString());
    }

    private static void WriteInfo(ContainerBundle bundle, BundleSettings settings)
    {
        var manifest = bundle.Manifest;
        var image = manifest.Image;
        var config = image.Config;
        long layers = manifest.Layers.Sum(l => l.Length);
        var text = new StringBuilder();
        void Line(string label, string? value)
        {
            if (value is { Length: > 0 }) text.AppendLine(CultureInfo.InvariantCulture, $"{label + ":",-17} {value}");
        }
        static string Megabytes(long bytes) => (bytes / 1e6).ToString("F1", CultureInfo.InvariantCulture) + " MB";
        static string Words(IEnumerable<string> words) => string.Join(' ', words.Select(w => w.Length == 0 || w.Any(char.IsWhiteSpace) || w.Contains('"') ? "\"" + w.Replace("\"", "\\\"") + "\"" : w));
        Line("Bundle", manifest.Name);
        Line("Image", image.Reference);
        Line("Image ID", image.Id);
        Line("Digests", string.Join(", ", image.RepoDigests));
        Line("Built", image.Created?.ToString("u", CultureInfo.InvariantCulture));
        Line("Pulled", image.Pulled.ToString("u", CultureInfo.InvariantCulture));
        Line("Made", $"{manifest.Created.ToString("u", CultureInfo.InvariantCulture)} by rulic {manifest.Rulidot ?? "?"}");
        Line("Size", $"{Megabytes(bundle.Length)} (Rulidot {Megabytes(bundle.StubLength)}, the image's {manifest.Layers.Count} layers {Megabytes(layers)})");
        IReadOnlyList<string> entrypoint = settings.Spec.Entrypoint ?? config.Entrypoint ?? [];
        IReadOnlyList<string> command = settings.Spec.Entrypoint is not null ? manifest.Command ?? [] : manifest.Command ?? config.Cmd ?? [];
        Line("Runs", Words([.. entrypoint, .. command]));
        Line("Arguments", entrypoint.Count > 0 ? $"after {Words(entrypoint)}" : "the command and its arguments");
        Line("Options", Words(manifest.Options));
        Line("Variables", string.Join(", ", settings.Spec.Environment.Keys.Order(StringComparer.Ordinal)));
        Line("Ports", string.Join(", ", settings.Spec.Ports.Select(p => $"{(p.HostIp is { } ip ? ip + ":" : "")}{(p.HostPort == 0 ? "" : p.HostPort + ":")}{p.ContainerPort}/{p.Protocol}")
            .Concat(settings.PublishAll ? [$"the image's ({string.Join(", ", config.ExposedPorts?.Keys ?? [])}) on 127.0.0.1"] : [])
            .Concat(settings.PublishListening is { } listening ? [$"what it listens on, on {listening}"] : [])));
        Line("Mounts", string.Join(", ", settings.Spec.Mounts.Select(m => $"{m.Type.ToString().ToLowerInvariant()} {m.Source ?? ""}{(m.Source is null ? "" : " ")}on {m.Target}{(m.ReadOnly ? " (ro)" : "")}")));
        Line("Image volumes", string.Join(", ", config.Volumes?.Keys ?? []));
        Line("Data", settings.DataDirectory ?? bundle.GetDataDirectory());
        if (settings.HostAccess.Count > 0)
        {
            Line("Host access", BundleConsent.RememberedAt(bundle) is not null
                ? $"allowed always (to be asked again, delete {BundleConsent.RecordPath(bundle)})"
                : "asked before it runs");
            foreach (var access in settings.HostAccess) text.AppendLine(CultureInfo.InvariantCulture, $"{"",-17} {access.Describe(atRun: true)}");
        }
        Line("Templates", settings.Templates
            ? "on: its machine is resumed from a template in the cache, which the first run makes"
            : "off: its machine boots (--templates resumes one from the cache instead)");
        Line("Runtime options", manifest.RuntimeOptions switch
        {
            BundleRuntimeOptions.All => $"{BundleSettings.Variable} and {BundleSettings.Reserved} ... -- as the first arguments",
            BundleRuntimeOptions.Env => BundleSettings.Variable,
            _ => "none",
        });
        if (settings.Spec.Mounts.Any(m => m.Type == ContainerMountType.Bind && m.Source is "/" or "\\") || manifest.Options.Contains("*"))
            text.AppendLine("Note: it sees all of the host's files, or all of its environment variables");
        Console.Write(text.ToString());
    }

    private static void WriteLicenses()
    {
        var assembly = typeof(BundleProgram).Assembly;
        foreach (string notice in (string[])["LICENSE", "THIRD-PARTY.md", "COPYING", "SOURCE.md"])
        {
            using var stream = assembly.GetManifestResourceStream("notices/" + notice);
            if (stream is null) continue;
            Console.WriteLine($"==== {notice} ====");
            using var reader = new StreamReader(stream);
            Console.WriteLine(reader.ReadToEnd().TrimEnd());
            Console.WriteLine();
        }
    }
}

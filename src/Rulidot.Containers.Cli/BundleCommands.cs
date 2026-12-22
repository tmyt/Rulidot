using System.CommandLine;
using System.CommandLine.Parsing;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using Rulidot.Containers.Bundles;
using Rulidot.Containers.Images;

namespace Rulidot.Containers.Cli;

/// <summary><c>rulic bundle</c>: an image and Rulidot as one executable (docs/bundles.md, Making one).</summary>
internal static class BundleCommands
{
    public static Command Bundle()
    {
        var flags = new ContainerFlags { Bundle = true };
        var command = flags.AddTo(new Command("bundle",
            "Make an executable of an image that runs its container as rulic run --rm would, with these options as its defaults "
            + "and its arguments as the container's command's (options may follow IMAGE; a command goes after --)"), detachable: false);
        var output = new Option<string>("--output", "-o") { Description = "The executable to write", Required = true };
        var stub = new Option<string?>("--stub") { Description = "The rulic executable (Native AOT) to make it of: another platform's, from its release (default: this one)" };
        var runtimeOptions = new Option<string?>("--runtime-options")
        {
            Description = $"What a run may change: all ({BundleSettings.Variable}, and {BundleSettings.Reserved} ... -- as its first arguments), env, or none",
            HelpName = "all|env|none",
        };
        var dataDirectory = new Option<string?>("--data-dir")
        {
            Description = "Where its volumes are kept: user (the user's data directory, by its name; default), exe (NAME.data beside it), or a path from its directory",
            HelpName = "user|exe|PATH",
        };
        var hypervisor = new Option<string?>("--hypervisor") { Description = "Its machine's: off, auto or required (default: RULIDOT_HYPERVISOR where it runs, else off)", HelpName = "off|auto|required" };
        var hypervisorMode = new Option<string?>("--hypervisor-mode") { Description = "Its machine's with a hypervisor: latency or efficiency", HelpName = "latency|efficiency" };
        var templates = BundleRunFlags.TemplatesOption();
        foreach (Option option in (Option[])[output, stub, runtimeOptions, dataDirectory, hypervisor, hypervisorMode, templates]) command.Options.Add(option);
        flags.Name.Description = "The bundle's name: its messages', its hostname's, its data directory's (default: the output's name)";

        command.SetAction((parse, cancellationToken) => Cli.RunAsync(async engine =>
        {
            foreach (var option in flags.NotInBundles)
                if (parse.GetResult(option) is { Implicit: false })
                    throw new FormatException($"{option.Name} is not for a bundle (it has no store, no name of its own, and no restarts)");
            string outputPath = parse.GetValue(output)!;
            string name = parse.GetValue(flags.Name) ?? Path.GetFileNameWithoutExtension(outputPath);
            var runtime = parse.GetValue(runtimeOptions) switch
            {
                null or "all" => BundleRuntimeOptions.All,
                "env" => BundleRuntimeOptions.Env,
                "none" => BundleRuntimeOptions.None,
                var other => throw new FormatException($"--runtime-options {other}: all, env or none"),
            };
            string data = parse.GetValue(dataDirectory) is { Length: > 0 } d ? d : "user";

            // What a run reads: the container's options as they were written, and the machine's; an --env-file is read
            // now, its lines the bundle's -e (before the others, which go over them as they would)
            var options = new List<string>();
            foreach (string file in parse.GetValue(flags.EnvFile) ?? [])
                foreach (string line in File.ReadAllLines(file))
                    if (line.Trim() is { Length: > 0 } entry && !entry.StartsWith('#')) options.AddRange(["--env", line]);
            options.AddRange(Serialize(parse, [.. flags.ContainerOptions.Where(o => o != flags.EnvFile), hypervisor, hypervisorMode, templates]));
            string[] containerCommand = parse.GetValue(flags.Command) ?? [];
            var manifest = new BundleManifest
            {
                Name = name,
                Image = new BundleImage { Reference = "", Id = "" },
                Options = options,
                Command = containerCommand.Length > 0 ? containerCommand : null,
                RuntimeOptions = runtime,
                DataDirectory = data,
            };
            // Checked now as a run reads them (host paths kept as written, nothing made)
            var settings = BundleSettings.Resolve(manifest, [], _ => null, validating: true);

            string stubPath = parse.GetValue(stub) ?? OwnExecutable();
            await flags.EnsureImageAsync(engine, parse, cancellationToken);
            string image = parse.GetValue(flags.Image)!;
            var bundle = await ContainerBundle.WriteAsync(engine, image, new BundleOptions
            {
                Name = name,
                Options = options,
                Command = manifest.Command,
                RuntimeOptions = runtime,
                DataDirectory = data,
                Rulidot = typeof(BundleCommands).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion,
            }, stubPath, outputPath, cancellationToken);
            Summarize(bundle, settings);
            return 0;
        }, cancellationToken));
        return command;
    }

    /// <summary>The options given of <paramref name="kept"/>, as words that parse to the same values (<c>--publish 8080:80</c>).</summary>
    internal static List<string> Serialize(ParseResult parse, IReadOnlyCollection<Option> kept)
    {
        var words = new List<string>();
        foreach (var result in parse.CommandResult.Children.OfType<OptionResult>())
        {
            var option = result.Option;
            if (!kept.Contains(option) || result.Implicit) continue;
            if (option.ValueType == typeof(bool))
            {
                words.Add(result.Tokens.Count == 0 ? option.Name : $"{option.Name}={result.Tokens[0].Value}");
                continue;
            }
            foreach (var token in result.Tokens)
            {
                words.Add(option.Name);
                words.Add(token.Value);
            }
        }
        return words;
    }

    /// <summary>This executable, as a bundle's stub: rulic built with Native AOT, which runs with nothing beside it.</summary>
    private static string OwnExecutable()
    {
        if (RuntimeFeature.IsDynamicCodeSupported || Environment.ProcessPath is not { } path)
            throw new NotSupportedException("this rulic runs on the .NET runtime (the framework-dependent tool) and cannot be a bundle's executable: "
                + "use rulic as a Native AOT executable (a release's archive, or the .NET tool where it has one), or give one with --stub");
        if (Rulidot.Host.KernelHost.LinkedModule() is null)
            throw new NotSupportedException(NoLinkedKernel("this rulic"));
        return path;
    }

    /// <summary>What to say of a Native AOT rulic without the kernel linked into it, which runs no machine.</summary>
    internal static string NoLinkedKernel(string what)
        => $"{what} was published with Native AOT but has no kernel linked into it, and so runs no machine: publish rulic with the kernel linked in "
            + "(dotnet publish src/Rulidot.Containers.Cli -c Release -r RID -p:RulidotAot=true; eng/publish-binary.sh), or use a release's";

    /// <summary>What the bundle is, and what its maker should know.</summary>
    private static void Summarize(ContainerBundle bundle, BundleSettings settings)
    {
        var manifest = bundle.Manifest;
        var config = manifest.Image.Config;
        static string Megabytes(long bytes) => (bytes / 1e6).ToString("F1", CultureInfo.InvariantCulture) + " MB";
        Console.WriteLine($"{bundle.FilePath}: {manifest.Image.Reference} ({manifest.Image.Id[7..Math.Min(19, manifest.Image.Id.Length)]}) as {manifest.Name}, "
            + $"{Megabytes(bundle.Length)} (the image's layers {Megabytes(manifest.Layers.Sum(l => l.Length))})");
        var notes = new List<string>();
        foreach (string volume in config.Volumes?.Keys ?? [])
            if (!settings.Spec.Mounts.Any(m => m.Target.TrimEnd('/') == volume.TrimEnd('/')))
                notes.Add($"{volume} is not kept between runs (-v NAME:{volume} keeps it)");
        if (manifest.Options.Select((word, i) => (word, i)).Any(w => w.word == "--env" && w.i + 1 < manifest.Options.Count && manifest.Options[w.i + 1].Contains('=')))
            notes.Add("-e values are stored in the file as plain text");
        if (manifest.Options.Contains("*")) notes.Add("-e '*' passes almost all of the host's variables");
        notes.Add("the image's software keeps its own licenses");
        foreach (string note in notes) Console.WriteLine($"  note: {note}");

        // What it takes of the host where it runs, which a run asks for before it mounts or passes any of it
        if (settings.HostAccess.Count > 0)
        {
            Console.WriteLine("  host access (asked before it runs):");
            foreach (var access in settings.HostAccess) Console.WriteLine($"    {access.Describe(atRun: false)}");
        }
    }
}

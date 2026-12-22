namespace Rulidot.Bench;

/// <summary>Rulidot's builds: the working tree, another commit in a worktree of its own (kept by commit), or a
/// checkout given (docs/benchmarks.md, The check before a commit).</summary>
public static class Builds
{
    /// <summary>Environment for a dotnet command started by the runner: what `dotnet run` of the runner set for MSBuild
    /// is not the child's.</summary>
    public static readonly IReadOnlyDictionary<string, string?> DotnetEnv = new Dictionary<string, string?>
    {
        ["MSBUILD_EXE_PATH"] = null,
        ["MSBuildExtensionsPath"] = null,
        ["MSBuildSDKsPath"] = null,
        ["MSBuildLoadMicrosoftTargetsReadOnly"] = null,
        ["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1",
        ["DOTNET_NOLOGO"] = "1",
    };

    public static async Task<string> GitAsync(string dir, CancellationToken cancel, params string[] args)
        => (await ProcessRunner.OutputAsync(new ProcessSpec("git", args) { WorkingDirectory = dir }, TimeSpan.FromMinutes(10), cancel)).Trim();

    /// <summary>The checkout of a build (worktree, git:REV, dir:PATH) and its commit.</summary>
    public static async Task<(string Checkout, string Commit)> CheckoutAsync(Context context, string build, CancellationToken cancel)
    {
        var repo = context.Repo;
        if (build == "worktree") return (repo.Root, await CommitAsync(repo.Root, cancel));
        if (build.StartsWith("dir:", StringComparison.Ordinal))
        {
            string dir = Path.GetFullPath(build[4..]);
            if (!File.Exists(Path.Combine(dir, "kernel", "unkernel.wasm"))) throw new BenchException($"{dir} is not a checkout of Rulidot");
            return (dir, await CommitAsync(dir, cancel));
        }
        if (build.StartsWith("git:", StringComparison.Ordinal))
        {
            string sha = await GitAsync(repo.Root, cancel, "rev-parse", "--verify", build[4..] + "^{commit}");
            string dir = Path.Combine(repo.Builds, sha[..12]);
            if (!File.Exists(Path.Combine(dir, "kernel", "unkernel.wasm")))
            {
                context.Log($"checking out {build[4..]} ({sha[..12]}) in {dir}");
                await GitAsync(repo.Root, cancel, "worktree", "prune");
                if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
                Directory.CreateDirectory(repo.Builds);
                await GitAsync(repo.Root, cancel, "worktree", "add", "--detach", dir, sha);
            }
            return (dir, sha);
        }
        throw new BenchException($"unknown build {build} (worktree, git:REV, dir:CHECKOUT or exe:DIRECTORY)");
    }

    static readonly Dictionary<string, string> commits = [];

    /// <summary>The commit of a checkout, with "+dirty" where tracked files changed; once a run, so that every subject
    /// of one checkout names the same.</summary>
    static async Task<string> CommitAsync(string dir, CancellationToken cancel)
    {
        lock (commits) if (commits.TryGetValue(dir, out var known)) return known;
        string commit = await ReadCommitAsync(dir, cancel);
        lock (commits) commits[dir] = commit;
        return commit;
    }

    static async Task<string> ReadCommitAsync(string dir, CancellationToken cancel)
    {
        string sha = await GitAsync(dir, cancel, "rev-parse", "HEAD");
        string changes = await GitAsync(dir, cancel, "status", "--porcelain", "--untracked-files=no");
        return changes.Length > 0 ? sha + "+dirty" : sha;
    }

    static readonly Dictionary<string, Task<(string, string)>> built = [];

    /// <summary>Builds rulidot and rulic in a checkout and returns their executables (once a run for each checkout and
    /// kind of executable: subjects that differ in their engine share the build).</summary>
    public static Task<(string Cli, string Rulic)> BuildAsync(Context context, string checkout, string executable, CancellationToken cancel)
    {
        lock (built)
        {
            string key = checkout + "|" + executable;
            if (!built.TryGetValue(key, out var task) || task.IsFaulted) built[key] = task = BuildOnceAsync(context, checkout, executable, cancel);
            return task;
        }
    }

    static async Task<(string Cli, string Rulic)> BuildOnceAsync(Context context, string checkout, string executable, CancellationToken cancel)
    {
        // A commit's worktree does not change: built once, then kept (the marker says so)
        bool fixedCommit = checkout.StartsWith(context.Repo.Builds, StringComparison.Ordinal);
        string marker = Path.Combine(checkout, "artifacts", "bench", $".built-{executable}");
        bool skip = context.Options.NoBuild || (fixedCommit && File.Exists(marker));
        var tools = new[] { ("src/Rulidot.Cli/Rulidot.Cli.csproj", "Rulidot.Cli"), ("src/Rulidot.Containers.Cli/Rulidot.Containers.Cli.csproj", "rulic") };
        var found = new List<string>();
        foreach (var (project, exe) in tools)
        {
            string projectPath = Path.Combine(checkout, project);
            string output;
            if (executable == "apphost")
            {
                if (!skip) await DotnetAsync(context, checkout, cancel, "build", projectPath, "-c", "Release");
                output = FindBuilt(Path.Combine(Path.GetDirectoryName(projectPath)!, "bin", "Release"), exe)
                    ?? throw new BenchException($"no {exe} under {Path.GetDirectoryName(projectPath)}/bin/Release (build it, or leave out --no-build)");
            }
            else
            {
                string dir = Path.Combine(checkout, "artifacts", "bench", "publish", executable, exe);
                string property = executable switch
                {
                    "single-file" => "-p:RulidotSingleFile=true",
                    "aot" => "-p:RulidotAot=true",
                    _ => throw new BenchException($"unknown executable {executable} (apphost, single-file or aot)"),
                };
                if (!skip) await DotnetAsync(context, checkout, cancel, "publish", projectPath, "-c", "Release", "-r", context.Host.Rid, property, "-o", dir);
                output = Path.Combine(dir, Drivers.Exe(exe));
                if (!File.Exists(output)) throw new BenchException($"no {output}");
            }
            found.Add(output);
        }
        if (fixedCommit && !skip)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(marker)!);
            File.WriteAllText(marker, DateTime.UtcNow.ToString("O"));
        }
        return (found[0], found[1]);
    }

    /// <summary>eng/a64x of a checkout (Linux), for the counts by part.</summary>
    public static async Task<string?> BuildA64xAsync(Context context, string checkout, CancellationToken cancel)
    {
        string project = Path.Combine(checkout, "eng", "a64x", "a64x.csproj");
        if (!File.Exists(project) || !OperatingSystem.IsLinux()) return null;
        string marker = Path.Combine(checkout, "artifacts", "bench", ".built-a64x");
        bool fixedCommit = checkout.StartsWith(context.Repo.Builds, StringComparison.Ordinal);
        string bin = Path.Combine(checkout, "eng", "a64x", "bin", "Release");
        string? Built() => Directory.Exists(bin) ? Directory.GetFiles(bin, "a64x.dll", SearchOption.AllDirectories).FirstOrDefault() : null;
        // (built even with --no-build when it has never been)
        if ((!context.Options.NoBuild && !(fixedCommit && File.Exists(marker))) || Built() is null)
        {
            await DotnetAsync(context, checkout, cancel, "build", project, "-c", "Release");
            if (fixedCommit) { Directory.CreateDirectory(Path.GetDirectoryName(marker)!); File.WriteAllText(marker, ""); }
        }
        return Built();
    }

    static string? FindBuilt(string binRelease, string exe)
    {
        if (!Directory.Exists(binRelease)) return null;
        // (bin/Release/net10.0/ now; whatever the target framework of the commit is)
        return Directory.GetDirectories(binRelease, "net*").Order().Select(d => Path.Combine(d, Drivers.Exe(exe))).LastOrDefault(File.Exists);
    }

    public static async Task DotnetAsync(Context context, string dir, CancellationToken cancel, params string[] args)
    {
        context.Log($"dotnet {string.Join(' ', args.Select(a => Path.IsPathRooted(a) ? Path.GetRelativePath(dir, a) : a))}  (in {dir})");
        var spec = new ProcessSpec("dotnet", [.. args, "-nologo", "-v", "q"]) { WorkingDirectory = dir, Env = DotnetEnv };
        var r = await ProcessRunner.RunAsync(spec, TimeSpan.FromMinutes(60), cancel, sampleEvery: TimeSpan.FromSeconds(10));
        if (!r.Ok) throw new BenchException($"dotnet {args[0]} failed in {dir}:\n{ProcessRunner.Tail(r.Stdout + r.Stderr, 30)}");
    }
}

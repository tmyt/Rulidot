using System.Diagnostics;
using System.Globalization;

namespace Rulidot.Bench;

/// <summary>Runs workloads on subjects in turns (docs/benchmarks.md, Running).</summary>
public sealed class Runner(Context context, IReadOnlyList<Subject> subjects, IReadOnlyList<Workload> workloads, ResultsWriter results, int rounds)
{
    readonly HashSet<(string Subject, string Image)> pulled = [];

    public async Task RunAsync(CancellationToken cancel)
    {
        var network = subjects.Where(s => workloads.Any(w => w.Handler == "network" && CannotRun(s, w) is null));
        foreach (var s in network.DistinctBy(s => (s.Checkout, s.Spec.Executable == "aot")))
            await NetworkBench.BuildAsync(context, s, cancel);
        if (!context.Options.NoPull) await PullAsync(cancel);
        if (!context.Options.NoWarmup) await WarmUpAsync(cancel);
        var clock = Stopwatch.StartNew();
        foreach (var w in workloads)
        {
            var able = new List<Subject>();
            foreach (var s in subjects)
            {
                if (CannotRun(s, w) is { } why)
                {
                    context.Log($"{w.Id} · {s.Id}: not run ({why})");
                    results.Add(new Sample { Subject = s.Id, Workload = w.Id, Revision = w.Revision, Step = "*", Error = $"unsupported: {why}" });
                }
                else able.Add(s);
            }
            if (able.Count == 0) continue;
            int workloadRounds = Math.Min(rounds, w.Rounds ?? rounds);
            for (int r = 1; r <= workloadRounds; r++)
            {
                // A rotating order: round r starts with the r-th subject (eng/browser-bench/run.sh)
                var order = able.Skip((r - 1) % able.Count).Concat(able.Take((r - 1) % able.Count));
                foreach (var s in order)
                    for (int k = 1; k <= w.Repeat; k++)
                        await RunOnceAsync(s, w, r, k, cancel);
            }
        }
        context.Log($"measured in {clock.Elapsed.TotalMinutes:F1} min");
    }

    string? CannotRun(Subject s, Workload w)
    {
        if (w.Implementations is { } impl && !impl.Contains(s.Spec.Implementation)) return $"{w.Id} is for {string.Join(", ", impl)}";
        if (w.Engines is { } engines && !engines.Contains(s.Spec.Engine == "default" ? "jit" : s.Spec.Engine)) return $"{w.Id} is for the {string.Join(", ", engines)} engine";
        if (w.Kind == "base" && s.Driver.Base(s, new BaseRun { Command = "true" }) is null) return "no command for the base system";
        if (w.Kind == "host" && w.Handler is "inproc" && s.Driver.InProcessStartup(s, context) is null) return "no in-process start-up program for it";
        if (w.Kind == "host" && w.Handler is "count-parts" or "start-containers" or "cpu-bench" or "network" && s.Checkout is null) return "needs a checkout";
        foreach (var mount in w.Mounts.Values)
            if (mount.StartsWith("env:", StringComparison.Ordinal) && string.IsNullOrEmpty(Environment.GetEnvironmentVariable(mount[4..])))
                return $"{mount[4..]} is not set";
        if (w.Options.TryGetValue("data", out var data) && !File.Exists(Source(data.GetString()!)))
            return $"no {Source(data.GetString()!)} (prepare it: dotnet run --project eng/bench -- prepare {string.Join(' ', w.Requires)})";
        return s.Driver.CannotRun(s, w);
    }

    async Task PullAsync(CancellationToken cancel)
    {
        var images = workloads.SelectMany(ImagesOf).Distinct().ToList();
        foreach (var s in subjects)
            foreach (var name in images)
            {
                if (!workloads.Any(w => ImagesOf(w).Contains(name) && CannotRun(s, w) is null)) continue;
                string reference = ImageRef(s, name);
                if (!pulled.Add((s.Id, reference))) continue;
                context.Log($"{s.Id}: pull {reference}");
                var r = await ProcessRunner.RunAsync(s.Driver.Pull(s, reference), TimeSpan.FromMinutes(30), cancel, sampleEvery: TimeSpan.FromSeconds(5));
                if (!r.Ok) context.Warn($"{s.Id}: pull {reference} failed:\n{ProcessRunner.Tail(r.Stderr + r.Stdout, 10)}");
            }
    }

    internal static bool NeedsContainer(Workload w) => w.Kind == "container" || (w.Kind == "host" && w.Handler != "network");

    static IEnumerable<string> ImagesOf(Workload w)
    {
        if (w.Image is { } i) yield return i;
        if (NeedsContainer(w)) yield return "alpine";
        if (w.Options.TryGetValue("images", out var more))
            foreach (var e in more.EnumerateArray()) yield return e.GetString()!;
    }

    /// <summary>The image's reference for a subject: pinned by digest for Rulidot, by tag where a CLI may not take a digest.</summary>
    public string ImageRef(Subject s, string name)
    {
        var image = context.Image(name);
        return s.Spec.Implementation == "rulidot" ? image.Pinned : image.Ref;
    }

    /// <summary>Before the measured runs (docs/benchmarks.md, Running: Warm-up): a container, the base system and the
    /// in-process start-up once each, so that a first run's single-file extraction, precompiled kernel or container
    /// template is not measured.</summary>
    async Task WarmUpAsync(CancellationToken cancel)
    {
        bool containers = workloads.Any(NeedsContainer);
        bool bases = workloads.Any(w => w.Kind == "base" || w.Handler is "count" or "alloc");
        bool inproc = workloads.Any(w => w.Handler == "inproc");
        foreach (var s in subjects)
        {
            if (containers)
            {
                context.Log($"{s.Id}: warm-up, a container");
                await WarmAsync(s, s.Driver.Container(s, new ContainerRun { Image = ImageRef(s, "alpine"), Command = ["true"] }), cancel);
            }
            if (bases && s.Driver.Base(s, new BaseRun { Command = "uname -r" }) is { } base_)
            {
                context.Log($"{s.Id}: warm-up, the base system");
                await WarmAsync(s, base_, cancel);
            }
            if (inproc) await RulidotDriver.EnsureStartupAsync(s, context, cancel);
            if (inproc && s.Driver.InProcessStartup(s, context) is { } program)
            {
                context.Log($"{s.Id}: warm-up, the in-process start-up");
                await WarmAsync(s, program with { Env = Merge(program.Env, Builds.DotnetEnv) }, cancel);
            }
            foreach (var w in workloads.Where(w => w.Handler == "network" && CannotRun(s, w) is null))
            {
                context.Log($"{s.Id}: warm-up, {w.Id}");
                await WarmAsync(s, NetworkBench.Command(context, s, w), cancel);
            }
        }
    }

    async Task WarmAsync(Subject s, ProcessSpec spec, CancellationToken cancel)
    {
        context.Verbose(spec.Display);
        var r = await ProcessRunner.RunAsync(spec, TimeSpan.FromMinutes(20), cancel, sampleEvery: TimeSpan.FromSeconds(1));
        if (!r.Ok) context.Warn($"{s.Id}: warm-up failed ({(r.TimedOut ? "timed out" : $"exit {r.ExitCode}")}):\n{ProcessRunner.Tail(r.Stderr + r.Stdout, 10)}");
    }

    static IReadOnlyDictionary<string, string?> Merge(IReadOnlyDictionary<string, string?> a, IReadOnlyDictionary<string, string?> b)
    {
        var d = new Dictionary<string, string?>(a);
        foreach (var (k, v) in b) d.TryAdd(k, v);
        return d;
    }

    async Task RunOnceAsync(Subject s, Workload w, int round, int repeat, CancellationToken cancel)
    {
        var temps = new List<string>();
        var clock = Stopwatch.StartNew();
        int before = results.Samples.Count;
        try
        {
            if (w.Kind == "host")
            {
                var handler = new Handlers(context, this, s, w, round, repeat);
                await handler.RunAsync(cancel);
            }
            else
            {
                // (a scaling workload: once for each number of CPUs, its values named after it)
                foreach (int? cpus in w.CpusSweep is { } sweep ? sweep.Select(c => (int?)c) : [null])
                {
                    var spec = w.Kind switch
                    {
                        "container" => s.Driver.Container(s, ContainerOf(s, w, temps, round) is var run && cpus is null ? run : run with { Cpus = cpus }),
                        "base" => s.Driver.Base(s, BaseOf(s, w, temps, round, extraEnv: null) is var b && cpus is null ? b : b with { Cpus = cpus })
                            ?? throw new BenchException("no base system"),
                        _ => throw new BenchException($"{w.Id}: unknown kind {w.Kind}"),
                    };
                    var r = await Execute(s, w, spec, cancel);
                    Record(s, w, round, repeat, r, GuestOutput.Parse(r.Stdout) is { Count: > 0 } lines ? lines : GuestOutput.Parse(r.Stderr),
                        cpus is null ? null : $"{cpus}cpu.");
                }
            }
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // (one run that fails is recorded as failed; the others go on)
            string message = e is BenchException ? e.Message : e.ToString();
            results.Add(new Sample { Subject = s.Id, Workload = w.Id, Revision = w.Revision, Step = "*", Round = round, Repeat = repeat, Error = message.Split('\n')[0] });
            context.Warn($"{w.Id} · {s.Id}: {message}");
        }
        finally
        {
            foreach (var t in temps) TryDelete(t);
        }
        var mine = results.Samples.Skip(before).ToList();
        int failed = mine.Count(x => x.Value is null);
        context.Log($"{w.Id} · {s.Id} · round {round}/{rounds}{(w.Repeat > 1 ? $" ({repeat}/{w.Repeat})" : "")}: {clock.Elapsed.TotalSeconds:F1} s, "
            + $"{mine.Count - failed} values{(failed > 0 ? $", {failed} failed" : "")}");
    }

    public async Task<ProcessResult> Execute(Subject s, Workload w, ProcessSpec spec, CancellationToken cancel, IReadOnlyDictionary<string, string?>? env = null)
    {
        if (env is not null) spec = spec with { Env = Merge(env, spec.Env) };
        context.Verbose(spec.Display);
        var timeout = TimeSpan.FromSeconds(w.Timeout * context.Options.TimeoutScale);
        Action<string>? echo = context.Options.Verbose ? line => Console.Error.WriteLine($"    | {line}") : null;
        return await ProcessRunner.RunAsync(spec, timeout, cancel, echo);
    }

    /// <summary>The values of a run: the guest's lines, the host's wall time, the process tree's memory.</summary>
    public void Record(Subject s, Workload w, int round, int repeat, ProcessResult r, IReadOnlyList<GuestLine> lines, string? stepPrefix = null)
    {
        string? failure = r.TimedOut ? "timeout" : r.ExitCode != 0 ? $"exit {r.ExitCode}" : null;
        foreach (var line in lines)
        {
            bool ok = line.Rc is null or 0;
            results.Add(new Sample
            {
                Subject = s.Id, Workload = w.Id, Revision = w.Revision, Step = stepPrefix + line.Name, Round = round, Repeat = repeat,
                Value = ok ? line.Value : null, Unit = line.Unit, Rc = line.Rc, Digest = line.Digest,
                Error = ok ? null : $"rc={line.Rc}" + (line.Detail.Count > 0 ? ": " + string.Join(" / ", line.Detail.TakeLast(3)) : ""),
            });
            if (!ok) context.Warn($"{w.Id} · {s.Id}: {line.Name} rc={line.Rc}\n    " + string.Join("\n    ", line.Detail));
        }
        if (failure is not null || (lines.Count == 0 && w.HostTime is null))
        {
            string why = failure ?? "printed no values";
            results.Add(new Sample { Subject = s.Id, Workload = w.Id, Revision = w.Revision, Step = "*", Round = round, Repeat = repeat, Rc = r.ExitCode, Error = why });
            context.Warn($"{w.Id} · {s.Id}: {why}\n{Indent(ProcessRunner.Tail(r.Stderr + "\n" + r.Stdout, 15))}");
        }
        if (w.HostTime is { } name && failure is null)
            results.Add(new Sample { Subject = s.Id, Workload = w.Id, Revision = w.Revision, Step = name, Round = round, Repeat = repeat, Value = Math.Round(r.Elapsed.TotalMilliseconds, 3), Unit = "ms" });
        if (stepPrefix is not null) return;
        results.Add(new Sample { Subject = s.Id, Workload = w.Id, Revision = w.Revision, Step = "host.ms", Round = round, Repeat = repeat, Value = Math.Round(r.Elapsed.TotalMilliseconds, 3), Unit = "ms", Error = failure });
        if (r.PeakTreeBytes > 0)
        {
            results.Add(new Sample { Subject = s.Id, Workload = w.Id, Revision = w.Revision, Step = "mem.peak", Round = round, Repeat = repeat, Value = Mib(r.PeakTreeBytes), Unit = "MiB" });
            results.Add(new Sample { Subject = s.Id, Workload = w.Id, Revision = w.Revision, Step = "mem.process", Round = round, Repeat = repeat, Value = Mib(r.PeakProcessBytes), Unit = "MiB" });
            results.Add(new Sample { Subject = s.Id, Workload = w.Id, Revision = w.Revision, Step = "mem.last", Round = round, Repeat = repeat, Value = Mib(r.LastTreeBytes), Unit = "MiB" });
        }
        if (r.PeakCommitBytes is long commit)
            results.Add(new Sample { Subject = s.Id, Workload = w.Id, Revision = w.Revision, Step = "mem.commit", Round = round, Repeat = repeat, Value = Mib(commit), Unit = "MiB" });
        MemoryMeasure ??= r.MemoryMeasure;
    }

    public string? MemoryMeasure { get; private set; }

    static double Mib(long bytes) => Math.Round(bytes / 1048576.0, 1);

    static string Indent(string s) => "    " + s.Replace("\n", "\n    ");

    /// <summary>The environment the guest's scripts read: the tier and the round.</summary>
    Dictionary<string, string> GuestEnv(Workload w, int round)
    {
        var env = new Dictionary<string, string>(w.Env)
        {
            ["BENCH_TIER"] = context.Options.Tier ?? "standard",
            ["BENCH_ROUND"] = round.ToString(CultureInfo.InvariantCulture),
        };
        return env;
    }

    public ContainerRun ContainerOf(Subject s, Workload w, List<string> temps, int round)
    {
        if (w.Image is null) throw new BenchException($"{w.Id}: no image");
        return new ContainerRun
        {
            Image = ImageRef(s, w.Image),
            Command = w.Command,
            Mounts = MountsOf(w, temps),
            Env = GuestEnv(w, round),
            MemoryMiB = s.Spec.Memory ?? w.Memory,
            Cpus = s.Cpus ?? w.Cpus,
        };
    }

    public BaseRun BaseOf(Subject s, Workload w, List<string> temps, int round, Dictionary<string, string>? extraEnv, bool verbose = false)
    {
        // (the base system's --exec has no -e: the environment goes in front of the command)
        var env = GuestEnv(w, round);
        if (extraEnv is not null) foreach (var (k, v) in extraEnv) env[k] = v;
        string exports = string.Concat(env.Select(e => $"export {e.Key}={ShellQuote(e.Value)}; "));
        return new BaseRun
        {
            Command = exports + string.Join(' ', w.Command.Select(ShellQuote)),
            Distro = w.Distro,
            Mounts = MountsOf(w, temps),
            MemoryMiB = s.Spec.Memory ?? w.Memory,
            Cpus = s.Cpus ?? w.Cpus,
            Network = w.Network,
            DataDisk = w.Options.TryGetValue("data", out var d) ? Source(d.GetString()!) : null,
            User = w.Options.TryGetValue("user", out var u) ? u.GetString() : null,
            Verbose = verbose,
            TimeoutSeconds = (int)(w.Timeout * context.Options.TimeoutScale),
        };
    }

    public static string ShellQuote(string s) => s.Length > 0 && s.All(c => char.IsAsciiLetterOrDigit(c) || "-_./:=@,+%".Contains(c)) ? s : $"'{s.Replace("'", "'\\''")}'";

    /// <summary>A path of the manifests: repo:PATH, input:NAME, env:VARIABLE.</summary>
    public string Source(string spec)
    {
        int colon = spec.IndexOf(':');
        string kind = colon < 0 ? "repo" : spec[..colon], rest = colon < 0 ? spec : spec[(colon + 1)..];
        return kind switch
        {
            "repo" => context.Repo.Path_(rest),
            "input" => Path.Combine(context.Repo.Inputs, rest),
            "env" => Environment.GetEnvironmentVariable(rest) is { Length: > 0 } v ? Path.GetFullPath(v) : throw new BenchException($"{rest} is not set"),
            _ => throw new BenchException($"unknown source {spec}"),
        };
    }

    List<GuestMount> MountsOf(Workload w, List<string> temps)
    {
        var mounts = new List<GuestMount>();
        foreach (var (target, spec) in w.Mounts)
        {
            if (spec is "temp:")
            {
                string dir = Path.Combine(context.Repo.Temp, Guid.NewGuid().ToString("n")[..12]);
                Directory.CreateDirectory(dir);
                temps.Add(dir);
                mounts.Add(new GuestMount("bind", dir, target, false));
            }
            else if (spec is "volume:") mounts.Add(new GuestMount("volume", null, target, false));
            else if (spec is "tmpfs:") mounts.Add(new GuestMount("tmpfs", null, target, false));
            else
            {
                string source = Source(spec);
                if (!Path.Exists(source)) throw new BenchException($"{w.Id}: no {source} (prepare it: dotnet run --project eng/bench -- prepare {string.Join(' ', w.Requires)})");
                mounts.Add(new GuestMount("bind", source, target, true));
            }
        }
        return mounts;
    }

    static void TryDelete(string dir)
    {
        try { Directory.Delete(dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}

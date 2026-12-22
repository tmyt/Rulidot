using System.Globalization;
using Rulidot.Bench;

// The benchmark suite's runner (docs/benchmarks.md). Commands:
//   check     the working tree against a commit (default HEAD), the check tier, five rounds
//   compare   the subjects of a file (default subjects/compare.json): Rulidot beside go-linux and cs-linux
//   run       any subjects and workloads
//   prepare   the inputs that are not images (tools, net-client, guest-apps, vp9, chromium, speedometer)
//   list      the workloads
//   report    a results directory's report again (--baseline ID)
//   publish   a results directory's summary into docs/perf/benchmark.json (--to FILE)

using var cancel = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cancel.Cancel(); };
try
{
    var options = Cli.Parse(args);
    if (options.Command is "" or "help" or "--help" or "-h") { Console.WriteLine(Cli.Usage); return 0; }
    var repo = Repo.Find();
    var context = new Context(repo, HostInfo.Read(), options);
    return options.Command switch
    {
        "list" => Commands.List(context),
        "prepare" => await Commands.PrepareAsync(context, cancel.Token),
        "run" or "check" or "compare" => await Commands.RunAsync(context, cancel.Token),
        "report" => Commands.ReportAgain(context),
        "publish" => Commands.Publish(context),
        _ => throw new BenchException($"unknown command {options.Command}\n\n{Cli.Usage}"),
    };
}
catch (BenchException e)
{
    Console.Error.WriteLine($"[bench] {e.Message}");
    return 2;
}
catch (OperationCanceledException)
{
    Console.Error.WriteLine("[bench] cancelled");
    return 130;
}

static class Cli
{
    public const string Usage = """
        dotnet run --project eng/bench -c Release -- COMMAND [OPTIONS]

        Commands:
          check                the working tree against a commit (--base, default HEAD): tier check, 5 rounds
          compare              the subjects of --subjects (default eng/bench/subjects/compare.json): tier standard, 3 rounds
          run                  the subjects of --subjects or --subject (default: the working tree), any tier
          prepare [INPUT...]   tools, net-client, guest-apps, vp9, chromium, speedometer (default: those the tier needs); --force
          list                 the workloads, by tier
          report DIR           a results directory's report again (--baseline ID)
          publish DIR          its summary into docs/perf/benchmark.json, keeping the charts (--to FILE; --force: leave
                               out the charts whose values the results do not have)

        Options:
          --tier check|standard|full    which workloads (each tier has those of the one before)
          --workloads A,B,...           only these workloads (ids, or sets: cpu, simd, os, ...)
          --rounds N                    rounds of every workload (the subjects in turns)
          --subjects FILE               subjects (a JSON file: {"subjects": [...]}; docs/benchmarks.md, Subjects)
          --subject K=V,K=V             one more subject: id=, implementation=, build=, engine=, executable=, ...
          --base REV                    check: the commit to compare with (default HEAD)
          --engines E,E                 check: the engines (default, jit, il, interpreter, hypervisor-latency, ...)
          --cpus N,N                    every subject once for each number of CPUs
          --baseline ID                 the subject the others are compared with (default the first)
          --no-build, --no-pull, --no-warmup
          --timeout-scale X             multiply every workload's timeout (slow hosts)
          --fail-on any|exact|none      check's exit status 1: on a time or an exact value worse beyond the noise, or a
                                        step that printed something else (any); on exact values and digests (exact)
          --out DIR                     the results directory (default artifacts/bench/results/TIME-HOST)
          -v, --verbose                 commands and what they print
        """;

    public static Options Parse(string[] args)
    {
        string command = args.Length > 0 ? args[0] : "";
        var positional = new List<string>();
        string? tier = null, subjectsFile = null, outDir = null, to = null, baseline = null;
        string baseRev = "HEAD";
        int? rounds = null;
        double scale = 1;
        bool noBuild = false, noPull = false, noWarmup = false, verbose = false, force = false;
        string failOn = "any";
        List<string> workloads = [], subjects = [], engines = [];
        List<int> cpus = [];
        for (int i = 1; i < args.Length; i++)
        {
            string a = args[i];
            string Next() => i + 1 < args.Length ? args[++i] : throw new BenchException($"{a} needs a value");
            static List<string> Split(string s) => [.. s.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)];
            switch (a)
            {
                case "--tier": tier = Next(); Workload.TierRank(tier); break;
                case "--workloads": workloads.AddRange(Split(Next())); break;
                case "--rounds": rounds = int.Parse(Next(), CultureInfo.InvariantCulture); break;
                case "--subjects": subjectsFile = Next(); break;
                case "--subject": subjects.Add(Next()); break;
                case "--base": baseRev = Next(); break;
                case "--engines": engines.AddRange(Split(Next())); break;
                case "--cpus": cpus.AddRange(Split(Next()).Select(c => int.Parse(c, CultureInfo.InvariantCulture))); break;
                case "--baseline": baseline = Next(); break;
                case "--no-build": noBuild = true; break;
                case "--no-pull": noPull = true; break;
                case "--no-warmup": noWarmup = true; break;
                case "--timeout-scale": scale = double.Parse(Next(), CultureInfo.InvariantCulture); break;
                case "--out": outDir = Next(); break;
                case "--to": to = Next(); break;
                case "--force": force = true; break;
                case "--fail-on": failOn = Next(); if (failOn is not ("any" or "exact" or "none")) throw new BenchException("--fail-on any|exact|none"); break;
                case "-v" or "--verbose": verbose = true; break;
                default:
                    if (a.StartsWith('-')) throw new BenchException($"unknown option {a}\n\n{Usage}");
                    positional.Add(a);
                    break;
            }
        }
        tier ??= command switch { "check" => "check", "compare" or "run" or "prepare" or "list" => "standard", _ => null };
        return new Options
        {
            Command = command, Positional = positional, Tier = tier, Workloads = workloads, Rounds = rounds, SubjectsFile = subjectsFile,
            Subjects = subjects, Base = baseRev, Engines = engines, CpusList = cpus, NoBuild = noBuild, NoPull = noPull,
            NoWarmup = noWarmup, Verbose = verbose, Out = outDir, To = to, Baseline = baseline, TimeoutScale = scale, Force = force, FailOn = failOn,
        };
    }
}

static class Commands
{
    static List<Workload> Selected(Context context)
    {
        var all = Context.LoadWorkloads(context.Repo);
        var o = context.Options;
        var chosen = all.Where(w => o.Workloads.Count > 0 ? o.Workloads.Contains(w.Id) || o.Workloads.Contains(w.Set) : w.InTier(o.Tier ?? "standard")).ToList();
        foreach (var name in o.Workloads)
            if (!all.Any(w => w.Id == name || w.Set == name)) throw new BenchException($"no workload or set {name} (list shows them)");
        var skipped = chosen.Where(w => w.Hosts is { } hosts && !hosts.Contains(context.Host.Os)).ToList();
        foreach (var w in skipped) context.Log($"{w.Id}: not on {context.Host.Os} (only {string.Join(", ", w.Hosts!)})");
        return [.. chosen.Except(skipped)];
    }

    public static int List(Context context)
    {
        var all = Context.LoadWorkloads(context.Repo);
        foreach (var tier in new[] { "check", "standard", "full" })
        {
            Console.WriteLine($"{tier}:");
            foreach (var w in all.Where(w => w.Tier == tier))
                Console.WriteLine($"  {w.Id,-18} {w.Set,-10} {w.Kind,-9} {w.Title}{(w.Requires.Length > 0 ? $" (needs {string.Join(", ", w.Requires)})" : "")}");
        }
        return 0;
    }

    static async Task<List<Subject>> SubjectsAsync(Context context, bool needCli, CancellationToken cancel)
    {
        var o = context.Options;
        var specs = new List<SubjectSpec>();
        if (o.Command == "check")
        {
            var engines = o.Engines.Count > 0 ? o.Engines : ["default"];
            foreach (var e in engines)
            {
                string suffix = engines.Count > 1 ? "." + e : "";
                specs.Add(new SubjectSpec { Id = "base" + suffix, Build = "git:" + o.Base, Engine = e, Label = $"{o.Base}{(suffix.Length > 0 ? $" ({e})" : "")}" });
                specs.Add(new SubjectSpec { Id = "work" + suffix, Build = "worktree", Engine = e, Label = $"working tree{(suffix.Length > 0 ? $" ({e})" : "")}" });
            }
        }
        string? file = o.SubjectsFile ?? (o.Command == "compare" ? Path.Combine(context.Repo.Bench, "subjects", "compare.json") : null);
        if (file is not null) specs.AddRange(Json.Load<SubjectsFile>(file).Subjects);
        foreach (var inline in o.Subjects) specs.Add(Inline(inline));
        if (specs.Count == 0) specs.Add(new SubjectSpec { Id = "work", Build = "worktree", Label = "working tree" });
        if (o.CpusList.Count > 0)
            specs = [.. specs.SelectMany(s => o.CpusList.Select(c => s with { Id = $"{s.Id}.{c}cpu", Cpus = c, Label = $"{s.Label ?? s.Id}, {c} CPUs" }))];
        var duplicate = specs.GroupBy(s => s.Id).FirstOrDefault(g => g.Count() > 1);
        if (duplicate is not null) throw new BenchException($"two subjects are {duplicate.Key}");
        var subjects = new List<Subject>();
        foreach (var given in specs)
        {
            try
            {
                var spec = given.Expanded();
                context.Log($"preparing {spec.Id} ({spec.Implementation}, {spec.Build}, {spec.Engine})");
                subjects.Add(await Drivers.For(spec.Implementation, needCli).PrepareAsync(spec, context, cancel));
            }
            catch (BenchException e) when (given.Optional)
            {
                context.Warn($"{given.Id} left out: {e.Message}");
            }
        }
        if (subjects.Count == 0) throw new BenchException("no subjects");
        return subjects;
    }

    static SubjectSpec Inline(string text)
    {
        var d = text.Split(',').Select(p => p.Split('=', 2)).ToDictionary(p => p[0].Trim(), p => p.Length > 1 ? p[1].Trim() : "");
        string Get(string k, string fallback) => d.TryGetValue(k, out var v) ? v : fallback;
        return new SubjectSpec
        {
            Id = Get("id", "subject"),
            Label = d.GetValueOrDefault("label"),
            Implementation = Get("implementation", "rulidot"),
            Build = Get("build", "worktree"),
            Engine = Get("engine", "default"),
            Executable = Get("executable", "apphost"),
            Precompile = Get("precompile", "true") != "false",
            Cpus = d.TryGetValue("cpus", out var c) ? int.Parse(c, CultureInfo.InvariantCulture) : null,
            Memory = d.TryGetValue("memory", out var m) ? int.Parse(m, CultureInfo.InvariantCulture) : null,
            Version = d.GetValueOrDefault("version"),
            Checkout = d.GetValueOrDefault("checkout"),
            Mode = d.GetValueOrDefault("mode"),
        };
    }

    public static async Task<int> PrepareAsync(Context context, CancellationToken cancel)
    {
        var names = context.Options.Positional.Count > 0 ? context.Options.Positional : Selected(context).SelectMany(w => w.Requires).Distinct().ToList();
        Subject? rulidot = null;
        if (Prepare.NeedsGuestCompiler(context, names, context.Options.Force) ||
            names.Any(n => n == "chromium" || (n == "vp9" && !OperatingSystem.IsLinux())))
            rulidot = await new RulidotDriver().PrepareAsync(new SubjectSpec { Id = "prepare", Build = "worktree" }, context, cancel);
        await Prepare.EnsureAsync(context, names, rulidot, context.Options.Force, cancel);
        context.Log($"prepared: {string.Join(", ", names)}");
        return 0;
    }

    public static async Task<int> RunAsync(Context context, CancellationToken cancel)
    {
        var o = context.Options;
        var host = context.Host;
        foreach (var warning in host.Warnings()) context.Warn(warning);
        var workloads = Selected(context);
        if (workloads.Count == 0) throw new BenchException("no workloads to run");
        var needs = workloads.SelectMany(w => w.Requires).Distinct().ToList();
        // A network-only run builds its own executable. Only the guest compiler fallback needs rulic.
        bool needCli = workloads.Any(w => w.Handler != "network") || Prepare.NeedsGuestCompiler(context, needs);
        var subjects = await SubjectsAsync(context, needCli, cancel);
        if (needs.Count > 0) await Prepare.EnsureAsync(context, needs, subjects.FirstOrDefault(s => s.Spec.Implementation == "rulidot" && s.Cli is not null), false, cancel);
        int rounds = o.Rounds ?? (o.Command == "check" ? 5 : 3);
        string started = DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        string dir = o.Out ?? Path.Combine(context.Repo.Results, $"{started}-{host.Name.ToLowerInvariant()}-{o.Command}");
        using var results = new ResultsWriter(dir);
        var meta = new Meta
        {
            Command = string.Join(' ', Environment.GetCommandLineArgs().Skip(1)),
            Started = DateTimeOffset.Now,
            Host = host,
            Tier = o.Tier ?? "standard",
            Rounds = rounds,
            Subjects = [.. subjects.Select(MetaOf)],
            Workloads = workloads.ToDictionary(w => w.Id, w => w.Revision),
            Inputs = Prepare.Identify(context, workloads),
        };
        results.WriteJson("meta.json", meta);
        context.Log($"{workloads.Count} workloads × {subjects.Count} subjects × {rounds} rounds → {Path.GetRelativePath(context.Repo.Root, dir)}");
        var runner = new Runner(context, subjects, workloads, results, rounds);
        try
        {
            await runner.RunAsync(cancel);
        }
        finally
        {
            meta.Finished = DateTimeOffset.Now;
            meta.MemoryMeasure = runner.MemoryMeasure;
            results.WriteJson("meta.json", meta);
        }
        string baseline = o.Baseline ?? subjects[0].Id;
        var report = new Report(results.Samples, workloads, meta.Subjects, baseline);
        string markdown = report.Markdown();
        string title = $"# Benchmarks: {o.Command} on {host.Name}\n\n{host.Cpu}, {host.Cores} cores, {host.OsDescription}; tier {meta.Tier}, {rounds} rounds; "
            + $"{(meta.Finished - meta.Started)?.TotalMinutes:F1} min.\n\n"
            + string.Concat(subjects.Select(s => $"- `{s.Id}`: {s.Label} — {s.Spec.Implementation} {s.Version}, {s.Spec.Engine}, {s.BuildDescription}\n")) + "\n";
        File.WriteAllText(Path.Combine(dir, "report.md"), title + markdown);
        results.WriteJson("summary.json", report.Summary(meta));
        Console.WriteLine();
        Console.WriteLine(title + markdown);
        context.Log($"results: {dir}");
        // check: a step slower beyond its threshold and the noise fails it (a git hook can use that); --fail-on exact
        // counts only the exact values and the digests, which a shared CI runner can tell
        bool worse = report.Changes.Any(c => c.Marked && c.Worse && c.Subject != baseline && (o.FailOn == "any" || c.Exact));
        bool failed = o.FailOn != "none" && (worse || report.DigestChanges.Count > 0);
        if (Environment.GetEnvironmentVariable("GITHUB_STEP_SUMMARY") is { Length: > 0 } summary) File.AppendAllText(summary, title + markdown);
        return o.Command == "check" && failed ? 1 : 0;
    }

    static MetaSubject MetaOf(Subject s) => new(s.Id, s.Label, s.Spec.Implementation, s.Spec.Engine, s.Spec.Executable, s.Version, s.BuildDescription,
        s.Spec.Env, s.Spec.Mode);

    public static int ReportAgain(Context context)
    {
        string dir = context.Options.Positional.FirstOrDefault() ?? throw new BenchException("report DIR");
        var meta = Json.Load<Meta>(Path.Combine(dir, "meta.json"));
        var samples = ResultsWriter.ReadRuns(dir);
        var workloads = Context.LoadWorkloads(context.Repo).Where(w => meta.Workloads.ContainsKey(w.Id)).ToList();
        var report = new Report(samples, workloads, meta.Subjects, context.Options.Baseline ?? meta.Subjects[0].Id);
        Console.WriteLine(report.Markdown());
        return 0;
    }

    public static int Publish(Context context)
    {
        string dir = context.Options.Positional.FirstOrDefault() ?? throw new BenchException("publish DIR");
        string target = context.Options.To ?? Path.Combine(context.Repo.Root, "docs", "perf", "benchmark.json");
        Report.Publish(dir, target, context.Options.Force, context.Warn);
        context.Log($"wrote {target}; draw the chart with: dotnet run docs/perf/make-chart.cs");
        return 0;
    }
}

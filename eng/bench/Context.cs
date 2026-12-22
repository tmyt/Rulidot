namespace Rulidot.Bench;

/// <summary>The command line's options (Program.Usage lists them).</summary>
public sealed record Options
{
    public string Command { get; init; } = "";
    public List<string> Positional { get; init; } = [];
    public string? Tier { get; init; }
    public List<string> Workloads { get; init; } = [];
    public int? Rounds { get; init; }
    public string? SubjectsFile { get; init; }
    public List<string> Subjects { get; init; } = [];
    public string Base { get; init; } = "HEAD";
    public List<string> Engines { get; init; } = [];
    public List<int> CpusList { get; init; } = [];
    public bool NoBuild { get; init; }
    public bool NoPull { get; init; }
    public bool NoWarmup { get; init; }
    public bool Verbose { get; init; }
    public string? Out { get; init; }
    public string? To { get; init; }
    public string? Baseline { get; init; }
    public double TimeoutScale { get; init; } = 1;
    public bool Force { get; init; }
    /// <summary>check's exit status: any (a time or an exact value worse, or a digest changed), exact (an exact value or a
    /// digest: what a shared CI runner can tell), none.</summary>
    public string FailOn { get; init; } = "any";
}

/// <summary>What every part of a run shares.</summary>
public sealed class Context(Repo repo, HostInfo host, Options options)
{
    public Repo Repo { get; } = repo;
    public HostInfo Host { get; } = host;
    public Options Options { get; } = options;
    public InputsFile Inputs { get; } = File.Exists(Path.Combine(repo.Bench, "inputs.json")) ? Json.Load<InputsFile>(Path.Combine(repo.Bench, "inputs.json")) : new();
    readonly object console = new();

    public void Log(string message)
    {
        lock (console) Console.Error.WriteLine($"[bench] {message}");
    }

    public void Verbose(string message)
    {
        if (Options.Verbose) lock (console) Console.Error.WriteLine($"[bench]   {message}");
    }

    public void Warn(string message)
    {
        lock (console) Console.Error.WriteLine($"[bench] warning: {message}");
    }

    public ImageInput Image(string name) => Inputs.Images.TryGetValue(name, out var image) ? image
        : throw new BenchException($"no image {name} in eng/bench/inputs.json");

    static readonly string[] Sets = ["start-up", "cpu", "simd", "os", "storage", "network", "databases", "runtimes", "memory", "browser", "scaling", "engine"];

    public static List<Workload> LoadWorkloads(Repo repo)
    {
        var list = new List<Workload>();
        foreach (var file in Directory.GetFiles(Path.Combine(repo.Bench, "workloads"), "*.json").Order())
        {
            var w = Json.Load<Workload>(file);
            w.SourcePath = file;
            list.Add(w);
        }
        var duplicate = list.GroupBy(w => w.Id).FirstOrDefault(g => g.Count() > 1);
        if (duplicate is not null) throw new BenchException($"two workloads are {duplicate.Key}");
        // In the order of the tiers, then of the sets, then of their files
        return [.. list.OrderBy(w => Workload.TierRank(w.Tier)).ThenBy(w => Array.IndexOf(Sets, w.Set) is var i && i < 0 ? Sets.Length : i)];
    }
}

using System.Text.Json;
using System.Text.Json.Serialization;

namespace Rulidot.Bench;

/// <summary>A workload: what runs, where, and what it measures (workloads/*.json; docs/benchmarks.md, Workloads).</summary>
public sealed record Workload
{
    public required string Id { get; init; }
    /// <summary>Changed whenever what the workload measures changes: results compare only within one revision.</summary>
    public int Revision { get; init; } = 1;
    /// <summary>The set it belongs to (start-up, cpu, simd, os, storage, network, runtimes, browser, memory, engine).</summary>
    public required string Set { get; init; }
    /// <summary>The dataset of the summary (benchmark.json's datasets) its values go to; default: its id.</summary>
    public string? Dataset { get; init; }
    public string? Title { get; init; }
    /// <summary>check, standard or full: the lowest tier it runs in.</summary>
    public string Tier { get; init; } = "standard";
    /// <summary>container (a container of an image), base (the base system or a distro image of the CLI) or host.</summary>
    public string Kind { get; init; } = "container";
    /// <summary>For host: what runs it (inproc, start-containers, count, count-parts, alloc, cpu-bench, http, network, redis-net).</summary>
    public string? Handler { get; init; }
    /// <summary>The image, by its name in inputs.json.</summary>
    public string? Image { get; init; }
    /// <summary>For base: none (the base shell), alpine or debian.</summary>
    public string Distro { get; init; } = "none";
    public bool Network { get; init; }
    public int? Memory { get; init; }
    public int? Cpus { get; init; }
    public Dictionary<string, string> Env { get; init; } = [];
    /// <summary>Guest path to source: repo:PATH (read-only), input:NAME (read-only), temp: (a new host directory,
    /// writable), volume: (an anonymous volume), tmpfs:.</summary>
    public Dictionary<string, string> Mounts { get; init; } = [];
    public string[] Command { get; init; } = [];
    /// <summary>Seconds a run may take before it is killed.</summary>
    public int Timeout { get; init; } = 600;
    /// <summary>Runs in each round (start-ups are taken several times).</summary>
    public int Repeat { get; init; } = 1;
    /// <summary>At most so many rounds (exact counts need fewer); null: the run's.</summary>
    public int? Rounds { get; init; }
    /// <summary>Run once for each of these numbers of guest CPUs, the values named NcpU.NAME (the scaling workloads).</summary>
    public int[]? CpusSweep { get; init; }
    /// <summary>The name of a value that is the host's wall time of the whole command.</summary>
    public string? HostTime { get; init; }
    /// <summary>Inputs to prepare first: tools, net-client, guest-apps, vp9, chromium, speedometer.</summary>
    public string[] Requires { get; init; } = [];
    /// <summary>The implementations that can run it; null: every one whose driver can.</summary>
    public string[]? Implementations { get; init; }
    /// <summary>The engines it is for (count: jit alone); null: any.</summary>
    public string[]? Engines { get; init; }
    /// <summary>The host systems it runs on (linux, macos, windows); null: all.</summary>
    public string[]? Hosts { get; init; }
    /// <summary>The share of a median that a change must pass to be marked (and twice the spread).</summary>
    public double Threshold { get; init; } = 0.05;
    /// <summary>Labels, units and directions of values; a value not listed is kept with what its line says.</summary>
    public Dictionary<string, MetricSpec> Metrics { get; init; } = [];
    /// <summary>Values that are kept in the results but not in the summary (first runs, say).</summary>
    public string[] Hidden { get; init; } = [];
    /// <summary>Anything a handler wants.</summary>
    public Dictionary<string, JsonElement> Options { get; init; } = [];

    [JsonIgnore] public string SourcePath { get; set; } = "";

    public string DatasetId => Dataset ?? Id;

    /// <summary>The spec of a value: by its name, or by a pattern with * at its start or end (*.alloc).</summary>
    public MetricSpec? Metric(string step)
    {
        if (Metrics.TryGetValue(step, out var spec)) return spec;
        foreach (var (key, value) in Metrics)
        {
            if (key.StartsWith('*') && step.EndsWith(key[1..], StringComparison.Ordinal)) return value;
            if (key.EndsWith('*') && step.StartsWith(key[..^1], StringComparison.Ordinal)) return value;
        }
        return null;
    }

    public static int TierRank(string tier) => tier switch { "check" => 0, "standard" => 1, "full" => 2, _ => throw new BenchException($"unknown tier {tier}") };

    public bool InTier(string tier) => TierRank(Tier) <= TierRank(tier);
}

public sealed record MetricSpec
{
    public string? Label { get; init; }
    public string? Unit { get; init; }
    /// <summary>lower or higher.</summary>
    public string? Better { get; init; }
    public double? Threshold { get; init; }
    /// <summary>Exact values (counts) are marked at any change.</summary>
    public bool Exact { get; init; }
}

/// <summary>What one column of the results is (subjects/*.json; docs/benchmarks.md, Subjects).</summary>
public sealed record SubjectSpec
{
    public required string Id { get; init; }
    public string? Label { get; init; }
    /// <summary>rulidot, go-linux or cs-linux.</summary>
    public string Implementation { get; init; } = "rulidot";
    /// <summary>Rulidot: worktree, git:REV, dir:CHECKOUT or exe:DIRECTORY (released executables). Others: the CLI's executable.</summary>
    public string Build { get; init; } = "worktree";
    /// <summary>Rulidot: default, interpreter, il, jit, hypervisor-latency, hypervisor-efficiency; cs-linux: none, region, block.</summary>
    public string Engine { get; init; } = "default";
    /// <summary>Rulidot: apphost, single-file or aot.</summary>
    public string Executable { get; init; } = "apphost";
    public bool Precompile { get; init; } = true;
    public int? Cpus { get; init; }
    public int? Memory { get; init; }
    public Dictionary<string, string> Env { get; init; } = [];
    /// <summary>Others: the version (a commit), recorded with the results.</summary>
    public string? Version { get; init; }
    /// <summary>Others: a checkout, for the in-process start-up program.</summary>
    public string? Checkout { get; init; }
    /// <summary>The mode shown beside the implementation in a chart (interpreter, JIT, ...).</summary>
    public string? Mode { get; init; }
    /// <summary>Left out with a warning, not an error, where it cannot be made (an executable that is not there).</summary>
    public bool Optional { get; init; }

    /// <summary>$VAR and ${VAR} in Build and Checkout (an unset variable makes the subject one that cannot be made).</summary>
    public SubjectSpec Expanded() => this with { Build = Expand(Build), Checkout = Checkout is null ? null : Expand(Checkout) };

    static string Expand(string s) => System.Text.RegularExpressions.Regex.Replace(s, @"\$\{(\w+)\}|\$(\w+)", m =>
    {
        string name = m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value;
        return Environment.GetEnvironmentVariable(name) is { Length: > 0 } v ? v : throw new BenchException($"{name} is not set");
    });
}

public sealed record SubjectsFile
{
    public SubjectSpec[] Subjects { get; init; } = [];
}

/// <summary>Images and files the workloads use (inputs.json; docs/benchmarks.md, Inputs).</summary>
public sealed record InputsFile
{
    public Dictionary<string, ImageInput> Images { get; init; } = [];
}

public sealed record ImageInput
{
    /// <summary>The reference with its tag (mirror.gcr.io/library/redis:7-alpine).</summary>
    public required string Ref { get; init; }
    /// <summary>The digest of the index (sha256:...), pinned; null: the tag as it is.</summary>
    public string? Digest { get; init; }

    public string Pinned => Digest is null ? Ref : $"{Ref}@{Digest}";
}

public sealed class BenchException(string message) : Exception(message);

public static class Json
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static readonly JsonSerializerOptions Line = new(Options) { WriteIndented = false };

    public static T Load<T>(string path)
    {
        try
        {
            return JsonSerializer.Deserialize<T>(File.ReadAllText(path), Options) ?? throw new BenchException($"{path}: empty");
        }
        catch (JsonException e)
        {
            throw new BenchException($"{path}: {e.Message}");
        }
    }
}

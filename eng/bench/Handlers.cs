using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Rulidot.Bench;

/// <summary>The workloads of kind host: what the runner itself starts and measures (docs/benchmarks.md, Workloads).</summary>
public sealed partial class Handlers(Context context, Runner runner, Subject s, Workload w, int round, int repeat)
{
    public Task RunAsync(CancellationToken cancel) => w.Handler switch
    {
        "inproc" => InProcessAsync(cancel),
        "start-containers" => StartContainersAsync(cancel),
        "count" => CountAsync(cancel),
        "count-parts" => CountPartsAsync(cancel),
        "alloc" => AllocAsync(cancel),
        "cpu-bench" => CpuBenchAsync(cancel),
        "http" => HttpAsync(cancel),
        "network" => NetworkAsync(cancel),
        "redis-net" => RedisNetAsync(cancel),
        _ => throw new BenchException($"{w.Id}: unknown handler {w.Handler}"),
    };

    static double D(string s) => double.Parse(s.Replace(",", ""), CultureInfo.InvariantCulture);
    static double Median(IEnumerable<double> values) { var v = values.Order().ToList(); return v.Count == 0 ? double.NaN : Stats.Quantile(v, 0.5); }
    int Option(string name, int fallback) => w.Options.TryGetValue(name, out var e) ? e.GetInt32() : fallback;
    string Option(string name, string fallback) => w.Options.TryGetValue(name, out var e) ? e.GetString()! : fallback;
    bool CheckTier => context.Options.Tier == "check";

    async Task NetworkAsync(CancellationToken cancel)
    {
        var r = await runner.Execute(s, w, NetworkBench.Command(context, s, w), cancel);
        if (!r.Ok && !r.TimedOut)
            throw new BenchException($"NetworkBench exited with {r.ExitCode}. {r.Stderr.Trim()}");
        runner.Record(s, w, round, repeat, r, r.Ok ? NetworkBench.Read(w, r.Stdout) : []);
    }

    IReadOnlyDictionary<string, string?> DotnetEnv()
    {
        var env = new Dictionary<string, string?>(s.Environment());
        foreach (var (k, v) in Builds.DotnetEnv) env.TryAdd(k, v);
        return env;
    }

    [GeneratedRegex(@"^machine (\d+): .*first exec result ([\d.]+) ms, exec median ([\d.]+) ms")]
    private static partial Regex MachineLine();
    [GeneratedRegex(@"^snapshot ([\d.]+) ms")]
    private static partial Regex SnapshotLine();
    [GeneratedRegex(@"^restore (\d+): .*first exec result ([\d.]+) ms")]
    private static partial Regex RestoreLine();

    /// <summary>docs/perf/startup: the first machine, the next three, a snapshot and three restores, in one process.</summary>
    async Task InProcessAsync(CancellationToken cancel)
    {
        await RulidotDriver.EnsureStartupAsync(s, context, cancel);
        var spec = s.Driver.InProcessStartup(s, context)!;
        var r = await runner.Execute(s, w, spec with { Env = DotnetEnv() }, cancel);
        var firsts = new SortedDictionary<int, double>();
        var execs = new List<double>();
        var restores = new List<double>();
        double? snapshot = null;
        foreach (var line in r.Stdout.Split('\n'))
        {
            if (MachineLine().Match(line) is { Success: true } m) { firsts[int.Parse(m.Groups[1].Value)] = D(m.Groups[2].Value); execs.Add(D(m.Groups[3].Value)); }
            else if (SnapshotLine().Match(line) is { Success: true } sn) snapshot = D(sn.Groups[1].Value);
            else if (RestoreLine().Match(line) is { Success: true } re) restores.Add(D(re.Groups[2].Value));
        }
        var lines = new List<GuestLine>();
        if (firsts.TryGetValue(1, out double first)) lines.Add(new GuestLine("first", 0, first, "ms", null));
        if (firsts.Count > 1) lines.Add(new GuestLine("warm", 0, Median(firsts.Where(f => f.Key > 1).Select(f => f.Value)), "ms", null));
        if (execs.Count > 0) lines.Add(new GuestLine("exec", 0, Median(execs), "ms", null));
        if (snapshot is { } sv) lines.Add(new GuestLine("snapshot", 0, sv, "ms", null));
        if (restores.Count > 0) lines.Add(new GuestLine("restore", 0, Median(restores), "ms", null));
        runner.Record(s, w, round, repeat, r, lines);
    }

    [GeneratedRegex(@"^the first container of the process: ([\d.]+) ms to start, ([\d.]+) ms from its making to its exit")]
    private static partial Regex FirstContainer();
    [GeneratedRegex(@"^a container's start in a process that has run some \(\d+\): median ([\d.]+) ms, least ([\d.]+) ms")]
    private static partial Regex ContainerStarts();
    [GeneratedRegex(@"^the same from its making to its exit: median ([\d.]+) ms")]
    private static partial Regex ContainerRuns();

    /// <summary>eng/start-bench.cs containers: containers one after another in one process, from templates.</summary>
    async Task StartContainersAsync(CancellationToken cancel)
    {
        string program = Path.Combine(s.Checkout!, "eng", "start-bench.cs");
        var spec = new ProcessSpec("dotnet", ["run", "--file", program, "-c", "Release", "--", "containers", runner.ImageRef(s, w.Image ?? "alpine"),
            "--count", Option("count", CheckTier ? 5 : 11).ToString(CultureInfo.InvariantCulture)]) { WorkingDirectory = s.Checkout, Env = DotnetEnv() };
        var r = await runner.Execute(s, w, spec, cancel);
        var lines = new List<GuestLine>();
        foreach (var line in r.Stdout.Split('\n'))
        {
            if (FirstContainer().Match(line) is { Success: true } f) { lines.Add(new("first.start", 0, D(f.Groups[1].Value), "ms", null)); lines.Add(new("first.run", 0, D(f.Groups[2].Value), "ms", null)); }
            else if (ContainerStarts().Match(line) is { Success: true } st) lines.Add(new("start", 0, D(st.Groups[1].Value), "ms", null));
            else if (ContainerRuns().Match(line) is { Success: true } ru) lines.Add(new("run", 0, D(ru.Groups[1].Value), "ms", null));
        }
        runner.Record(s, w, round, repeat, r, lines);
    }

    [GeneratedRegex(@"cpu: ([\d,]+) host instructions in the blocks' own code, ([\d.]+) a guest instruction")]
    private static partial Regex CountLine();

    /// <summary>Host instructions for each guest instruction (RULIDOT_CPU_COUNT=1, printed by -v): the same in every run
    /// but for the kernel's part in the path (docs/guest-cpu-engine.md, Counting host instructions).</summary>
    async Task CountAsync(CancellationToken cancel)
    {
        var temps = new List<string>();
        var spec = s.Driver.Base(s, runner.BaseOf(s, w, temps, round, null, verbose: true))!;
        var r = await runner.Execute(s, w, spec, cancel, new Dictionary<string, string?> { ["RULIDOT_CPU_COUNT"] = "1" });
        var lines = new List<GuestLine>();
        var m = CountLine().Match(r.Stdout + "\n" + r.Stderr);
        if (m.Success)
        {
            lines.Add(new GuestLine("host-per-guest", 0, D(m.Groups[2].Value), "instr", null));
            lines.Add(new GuestLine("host-instructions", 0, D(m.Groups[1].Value) / 1e6, "M instr", null));
        }
        runner.Record(s, w, round, repeat, r, lines);
    }

    [GeneratedRegex(@"code: ([\d.]+) a guest instruction")]
    private static partial Regex PartCount();

    /// <summary>kb's counts by part, from eng/a64x of the subject's checkout (Linux; eng/a64x/bench/count.sh).</summary>
    async Task CountPartsAsync(CancellationToken cancel)
    {
        string a64x = await Builds.BuildA64xAsync(context, s.Checkout!, cancel) ?? throw new BenchException("eng/a64x runs on Linux only");
        string kb = Path.Combine(context.Repo.Inputs, "tools", "kb");
        var lines = new List<GuestLine>();
        ProcessResult? last = null;
        foreach (var part in new[] { "mem", "fib", "sha", "interp", "sieve", "sort", "hash" })
        {
            foreach (var mode in new[] { "", "--fixed-offset" })
            {
                var args = new List<string> { a64x };
                if (mode.Length > 0) args.Add(mode);
                args.AddRange([kb, part]);
                var env = new Dictionary<string, string?>(DotnetEnv()) { ["RULIDOT_CPU_COUNT"] = "1" };
                last = await runner.Execute(s, w, new ProcessSpec("dotnet", args) { WorkingDirectory = s.Checkout, Env = env }, cancel);
                if (PartCount().Match(last.Stdout + "\n" + last.Stderr) is { Success: true } m)
                    lines.Add(new GuestLine(mode.Length > 0 ? $"{part}.fixed" : part, 0, D(m.Groups[1].Value), "instr", null));
            }
        }
        runner.Record(s, w, round, repeat, last!, lines);
    }

    [GeneratedRegex(@"\[profile\] GC paused (\d+) ms in (\d+) collections .*?, (\d+) MiB allocated; the process used (\d+) s of CPU")]
    private static partial Regex ProfileLine();

    /// <summary>What the host's runtime allocated and collected while a guest workload ran (RULIDOT_PROFILE=1).</summary>
    async Task AllocAsync(CancellationToken cancel)
    {
        var temps = new List<string>();
        try
        {
            var spec = s.Driver.Base(s, runner.BaseOf(s, w, temps, round, null))!;
            var r = await runner.Execute(s, w, spec, cancel, new Dictionary<string, string?> { ["RULIDOT_PROFILE"] = "1" });
            var lines = new List<GuestLine>();
            if (ProfileLine().Match(r.Stdout + "\n" + r.Stderr) is { Success: true } m)
            {
                lines.Add(new GuestLine("allocated", 0, D(m.Groups[3].Value), "MiB", null));
                lines.Add(new GuestLine("gc.paused", 0, D(m.Groups[1].Value), "ms", null));
                lines.Add(new GuestLine("gc.collections", 0, D(m.Groups[2].Value), "count", null));
                lines.Add(new GuestLine("cpu", 0, D(m.Groups[4].Value), "s", null));
            }
            runner.Record(s, w, round, repeat, r, lines);
        }
        finally
        {
            foreach (var t in temps) try { Directory.Delete(t, true); } catch (IOException) { }
        }
    }

    /// <summary>eng/cpu-bench (BenchmarkDotNet) of the subject's checkout: medians and allocations from its JSON report.</summary>
    async Task CpuBenchAsync(CancellationToken cancel)
    {
        string artifacts = Path.Combine(context.Repo.Temp, "cpu-bench-" + Guid.NewGuid().ToString("n")[..8]);
        try
        {
            var spec = new ProcessSpec("dotnet", ["run", "-c", "Release", "--project", Path.Combine(s.Checkout!, "eng", "cpu-bench"), "--",
                "--filter", Option("filter", "*"), "--job", Option("job", "short"), "--exporters", "json", "--artifacts", artifacts])
            { WorkingDirectory = s.Checkout, Env = DotnetEnv() };
            var r = await runner.Execute(s, w, spec, cancel);
            var lines = new List<GuestLine>();
            if (Directory.Exists(artifacts))
                foreach (var file in Directory.GetFiles(artifacts, "*.json", SearchOption.AllDirectories))
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(file));
                    if (!doc.RootElement.TryGetProperty("Benchmarks", out var benches)) continue;
                    foreach (var b in benches.EnumerateArray())
                    {
                        string name = $"{b.GetProperty("Type").GetString()}.{b.GetProperty("Method").GetString()}";
                        if (b.TryGetProperty("Parameters", out var p) && p.GetString() is { Length: > 0 } ps) name += $"({ps})";
                        // (a benchmark that did not run has no statistics)
                        if (b.TryGetProperty("Statistics", out var st) && st.ValueKind == JsonValueKind.Object
                            && st.TryGetProperty("Median", out var median) && median.ValueKind == JsonValueKind.Number)
                            lines.Add(new GuestLine(name, 0, median.GetDouble(), "ns", null));
                        else lines.Add(new GuestLine(name, 1, null, "ns", null) { Detail = { "BenchmarkDotNet measured nothing (see its log with -v)" } });
                        if (b.TryGetProperty("Memory", out var mem) && mem.ValueKind == JsonValueKind.Object
                            && mem.TryGetProperty("BytesAllocatedPerOperation", out var bytes) && bytes.ValueKind == JsonValueKind.Number)
                            lines.Add(new GuestLine(name + ".alloc", 0, bytes.GetDouble(), "B", null));
                    }
                }
            runner.Record(s, w, round, repeat, r, lines);
        }
        finally
        {
            try { Directory.Delete(artifacts, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    static int FreePort()
    {
        using var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        return ((IPEndPoint)l.LocalEndpoint).Port;
    }

    /// <summary>An HTTP server in a container behind a published port, and requests from here: its start to its first
    /// answer, requests a second, latencies.</summary>
    async Task HttpAsync(CancellationToken cancel)
    {
        var temps = new List<string>();
        int port = FreePort();
        int guestPort = Option("port", 5000);
        var run = runner.ContainerOf(s, w, temps, round) with { Publish = [$"{port}:{guestPort}"] };
        var clock = Stopwatch.StartNew();
        var lines = new List<GuestLine>();
        try
        {
            await using (await s.Driver.StartAsync(s, run, cancel))
            {
                using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
                var url = new Uri($"http://127.0.0.1:{port}{Option("path", "/")}");
                var deadline = TimeSpan.FromSeconds(w.Timeout * context.Options.TimeoutScale / 2);
                while (true)
                {
                    try
                    {
                        using var response = await http.GetAsync(url, cancel);
                        if (response.IsSuccessStatusCode) break;
                    }
                    catch (HttpRequestException) { }
                    catch (TaskCanceledException) when (!cancel.IsCancellationRequested) { }
                    if (clock.Elapsed > deadline) throw new BenchException($"no answer from {url} in {deadline.TotalSeconds:F0} s");
                    await Task.Delay(100, cancel);
                }
                lines.Add(new GuestLine("ready", 0, Math.Round(clock.Elapsed.TotalMilliseconds, 1), "ms", null));
                var load = new Uri($"http://127.0.0.1:{port}{Option("load", "/")}");
                int clients = Option("clients", 8);
                await Load(http, load, clients, TimeSpan.FromSeconds(Option("warmup", 2)), cancel);
                var (count, errors, latencies, elapsed) = await Load(http, load, clients, TimeSpan.FromSeconds(Option("seconds", CheckTier ? 5 : 15)), cancel);
                latencies.Sort();
                lines.Add(new GuestLine("rps", 0, Math.Round(count / elapsed.TotalSeconds, 1), "req/s", null));
                if (latencies.Count > 0)
                {
                    lines.Add(new GuestLine("p50", 0, Math.Round(Stats.Quantile(latencies, 0.5), 3), "ms", null));
                    lines.Add(new GuestLine("p99", 0, Math.Round(Stats.Quantile(latencies, 0.99), 3), "ms", null));
                }
                lines.Add(new GuestLine("errors", errors == 0 ? 0 : 1, errors, "count", null));
            }
        }
        finally
        {
            foreach (var t in temps) try { Directory.Delete(t, true); } catch (IOException) { }
        }
        var r = new ProcessResult(0, false, "", "", clock.Elapsed);
        runner.Record(s, w, round, repeat, r, lines);
    }

    static async Task<(long Count, long Errors, List<double> Latencies, TimeSpan Elapsed)> Load(HttpClient http, Uri url, int clients, TimeSpan duration, CancellationToken cancel)
    {
        long count = 0, errors = 0;
        var latencies = new List<double>();
        var clock = Stopwatch.StartNew();
        await Task.WhenAll(Enumerable.Range(0, clients).Select(_ => Task.Run(async () =>
        {
            var mine = new List<double>();
            while (clock.Elapsed < duration && !cancel.IsCancellationRequested)
            {
                long t0 = Stopwatch.GetTimestamp();
                try
                {
                    using var response = await http.GetAsync(url, cancel);
                    await response.Content.ReadAsByteArrayAsync(cancel);
                    if (response.IsSuccessStatusCode) { Interlocked.Increment(ref count); mine.Add(Stopwatch.GetElapsedTime(t0).TotalMilliseconds); }
                    else Interlocked.Increment(ref errors);
                }
                catch (HttpRequestException) { Interlocked.Increment(ref errors); }
            }
            lock (latencies) latencies.AddRange(mine);
        }, cancel)));
        return (count, errors, latencies, clock.Elapsed);
    }

    /// <summary>Redis's server in one container and redis-benchmark in another: on a network between them, and through
    /// the server's published port by way of the host.</summary>
    async Task RedisNetAsync(CancellationToken cancel)
    {
        string network = "bench" + Guid.NewGuid().ToString("n")[..8];
        int port = FreePort();
        var temps = new List<string>();
        var clock = Stopwatch.StartNew();
        var create = s.Driver.CreateNetwork(s, network) ?? throw new BenchException("no networks");
        var made = await ProcessRunner.RunAsync(create, TimeSpan.FromMinutes(1), cancel);
        if (!made.Ok) throw new BenchException($"network create failed: {ProcessRunner.Tail(made.Stderr + made.Stdout, 5)}");
        try
        {
            var server = new ContainerRun
            {
                Image = runner.ImageRef(s, w.Image ?? "redis"),
                Command = ["redis-server", "--save", "", "--appendonly", "no", "--protected-mode", "no"],
                Network = network,
                NetworkAlias = "redis",
                Publish = [$"{port}:6379"],
                MemoryMiB = s.Spec.Memory ?? w.Memory,
            };
            await using (await s.Driver.StartAsync(s, server, cancel))
            {
                foreach (var (via, host, hostPort, net) in new[] { ("net", "redis", "6379", network), ("port", "host.docker.internal", port.ToString(CultureInfo.InvariantCulture), null) })
                {
                    var client = runner.ContainerOf(s, w, temps, round) with { Command = [.. w.Command, host, hostPort, via], Network = net };
                    var r = await runner.Execute(s, w, s.Driver.Container(s, client), cancel);
                    runner.Record(s, w, round, repeat, r, GuestOutput.Parse(r.Stdout));
                }
            }
        }
        finally
        {
            if (s.Driver.RemoveNetwork(s, network) is { } rm) await ProcessRunner.RunAsync(rm, TimeSpan.FromMinutes(1), CancellationToken.None);
            foreach (var t in temps) try { Directory.Delete(t, true); } catch (IOException) { }
        }
    }
}

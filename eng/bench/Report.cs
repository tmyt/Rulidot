using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Rulidot.Bench;

/// <summary>A value compared between the baseline and another subject.</summary>
public sealed record Change(string Workload, string Step, string Subject, double Ratio, bool Marked, bool Worse, bool Exact, string Why);

/// <summary>The report of a run (a table, in Markdown), and its summary in the shape of docs/perf/benchmark.json.</summary>
public sealed class Report(IReadOnlyList<Sample> samples, IReadOnlyList<Workload> workloads, IReadOnlyList<MetaSubject> subjects, string baseline)
{
    public List<Change> Changes { get; } = [];
    public List<string> DigestChanges { get; } = [];
    public List<string> Failures { get; } = [];

    static readonly string[] HostSteps = ["host.ms", "mem.peak", "mem.process", "mem.last", "mem.commit"];

    Workload? Find(string id) => workloads.FirstOrDefault(w => w.Id == id);

    /// <summary>Whether a value goes in the summary (and the report's table): the guest's values, and the host's where
    /// the manifest names them.</summary>
    public static bool Shown(Workload? w, string step)
    {
        if (step == "*") return false;
        if (w is null) return !HostSteps.Contains(step);
        if (w.Metric(step) is not null) return true;
        if (w.Hidden.Any(h => h.EndsWith('*') ? step.StartsWith(h[..^1], StringComparison.Ordinal)
            : h.StartsWith('*') ? step.EndsWith(h[1..], StringComparison.Ordinal) : step == h)) return false;
        return !HostSteps.Contains(step);
    }

    IEnumerable<(string Workload, string Step)> Values()
    {
        // In the workloads' order, then in the order the values first came
        var workloadOrder = workloads.Select((w, i) => (w.Id, i)).ToDictionary(x => x.Id, x => x.i);
        var first = new Dictionary<(string, string), int>();
        for (int i = 0; i < samples.Count; i++) first.TryAdd((samples[i].Workload, samples[i].Step), i);
        return first.Keys.OrderBy(v => workloadOrder.GetValueOrDefault(v.Item1, int.MaxValue)).ThenBy(v => first[v]);
    }

    Summary Of(string subject, string workload, string step)
        => Stats.Summarize(subject, workload, step, samples.Where(s => s.Subject == subject && s.Workload == workload && s.Step == step));

    public string Markdown()
    {
        var sb = new StringBuilder();
        var ids = subjects.Select(s => s.Id).ToList();
        foreach (var group in Values().GroupBy(v => v.Workload))
        {
            var w = Find(group.Key);
            var shown = group.Where(v => Shown(w, v.Step)).ToList();
            var errors = samples.Where(s => s.Workload == group.Key && s.Step == "*" && s.Error is not null).ToList();
            foreach (var e in errors.GroupBy(e => e.Subject)) Failures.Add($"{group.Key} · {e.Key}: {e.First().Error}" + (e.Count() > 1 ? $" (and {e.Count() - 1} more)" : ""));
            if (shown.Count == 0) continue;
            sb.AppendLine($"### {w?.Title ?? group.Key} (`{group.Key}`)").AppendLine();
            sb.Append("| Value |");
            foreach (var id in ids) sb.Append($" {id} |");
            foreach (var id in ids.Where(i => i != baseline)) sb.Append($" {id} / {baseline} |");
            sb.AppendLine();
            sb.Append("|---|").Append(string.Concat(Enumerable.Repeat("---:|", ids.Count + ids.Count(i => i != baseline)))).AppendLine();
            foreach (var (_, step) in shown)
            {
                var spec = w?.Metric(step);
                var all = ids.Select(id => Of(id, group.Key, step)).ToList();
                string unit = spec?.Unit ?? all.First(a => a.Unit is not null).Unit;
                string better = Stats.Better(unit, spec);
                sb.Append($"| {spec?.Label ?? step} ({unit}, {(better == "lower" ? "↓" : "↑")}) |");
                foreach (var a in all) sb.Append($" {Cell(a)} |");
                var b = all[ids.IndexOf(baseline)];
                foreach (var a in all.Where(a => a.Subject != baseline)) sb.Append($" {Compare(w, step, spec, better, b, a)} |");
                sb.AppendLine();
                // What a step printed must be the same for every subject
                if (b.Digests.Count > 0)
                    foreach (var a in all.Where(a => a.Subject != baseline && a.Digests.Count > 0 && !a.Digests.SequenceEqual(b.Digests)))
                        DigestChanges.Add($"{group.Key} · {step}: {a.Subject} printed {string.Join(",", a.Digests)}, {baseline} {string.Join(",", b.Digests)}");
            }
            sb.AppendLine();
        }
        var head = new StringBuilder();
        var marked = Changes.Where(c => c.Marked).ToList();
        if (marked.Count > 0)
        {
            head.AppendLine($"**Changed beyond the noise** (against `{baseline}`):").AppendLine();
            foreach (var c in marked.OrderByDescending(c => c.Worse).ThenByDescending(c => Math.Abs(Math.Log(c.Ratio))))
                head.AppendLine($"- {(c.Worse ? "slower" : "faster")}: `{c.Workload}` {c.Step} on {c.Subject}: ×{c.Ratio:F3} ({c.Why})");
            head.AppendLine();
        }
        else if (subjects.Count > 1) head.AppendLine($"Nothing changed beyond the noise against `{baseline}`.").AppendLine();
        if (DigestChanges.Count > 0)
        {
            head.AppendLine("**Printed something else** (a change of behavior, not of speed):").AppendLine();
            foreach (var d in DigestChanges) head.AppendLine($"- {d}");
            head.AppendLine();
        }
        if (Failures.Count > 0)
        {
            head.AppendLine("**Not measured**:").AppendLine();
            foreach (var f in Failures) head.AppendLine($"- {f.Split('\n')[0]}");
            head.AppendLine();
        }
        return head.ToString() + sb;
    }

    static string Format(double v) => v switch
    {
        >= 10000 => v.ToString("N0", CultureInfo.InvariantCulture),
        >= 100 => v.ToString("F1", CultureInfo.InvariantCulture),
        >= 1 => v.ToString("F2", CultureInfo.InvariantCulture),
        _ => v.ToString("G3", CultureInfo.InvariantCulture),
    };

    static string Cell(Summary a)
    {
        if (a.Median is not { } m) return a.Error is { } e ? (e.StartsWith("unsupported", StringComparison.Ordinal) ? "–" : "failed") : "–";
        string spread = a.N > 1 ? $" ±{a.Spread * 50:F0}%" : "";
        return Format(m) + spread + (a.Failed > 0 ? $" ({a.Failed} failed)" : "");
    }

    string Compare(Workload? w, string step, MetricSpec? spec, string better, Summary b, Summary a)
    {
        if (a.Median is not { } am || b.Median is not { } bm || bm == 0) return "";
        double ratio = am / bm;
        bool exact = spec?.Exact ?? false;
        double threshold = spec?.Threshold ?? (exact ? 0.002 : w?.Threshold ?? 0.05);
        double noise = exact ? 0 : 2 * Math.Max(a.Spread, b.Spread);
        double change = Math.Abs(ratio - 1);
        // A time is marked where (1) the ratio of the medians passes the threshold and twice the spread; (2) the runs of
        // the two sides are apart by the Mann-Whitney U test at p < 0.05, each side without its worst run where it has
        // five or more (the host's interruptions make a run slower, never faster: with five rounds, the other four of
        // one side all beyond the other's four); and (3) the best runs of the two are apart beyond the threshold too, the
        // same way. Some seventy values are compared at once and the host's times move by tenths: on two builds of the
        // same code this marked none of 41 values, and on the jit and il engines 11 of 26 (eng/bench/README.md)
        bool lowerBetter = better == "lower";
        IReadOnlyList<double> Trim(IReadOnlyList<double> v) => v.Count >= 5 ? (lowerBetter ? v.Take(v.Count - 1) : v.Skip(1)).ToList() : v;
        double p = exact ? 0 : Stats.MannWhitneyP(Trim(a.Values), Trim(b.Values));
        double bestRatio = exact || a.Values.Count == 0 || b.Values.Count == 0 ? ratio
            : lowerBetter ? b.Values[0] == 0 ? 1 : a.Values[0] / b.Values[0] : b.Values[^1] == 0 ? 1 : a.Values[^1] / b.Values[^1];
        bool marked = change > threshold && change > noise && p < 0.05
            && Math.Abs(bestRatio - 1) > threshold && (bestRatio - 1) * (ratio - 1) > 0;
        bool worse = lowerBetter ? ratio > 1 : ratio < 1;
        string why = exact ? $"threshold {threshold:P1}" : $"threshold {threshold:P0}, noise {noise:P0}, p {p:F3}, best runs ×{bestRatio:F3}";
        Changes.Add(new Change(w?.Id ?? "", step, a.Subject, ratio, marked, worse, exact, why));
        string mark = marked ? (worse ? " ▼" : " ▲") : "";
        return $"×{ratio:F3}{mark}";
    }

    /// <summary>summary.json: the medians in the shape of docs/perf/benchmark.json (meta, configs, datasets, charts).</summary>
    public JsonObject Summary(Meta meta)
    {
        var datasets = new JsonObject();
        foreach (var (workload, step) in Values())
        {
            var w = Find(workload);
            if (!Shown(w, step)) continue;
            string dataset = w?.DatasetId ?? workload;
            if (datasets[dataset] is not JsonObject ds)
            {
                ds = new JsonObject { ["title"] = w?.Title ?? workload, ["items"] = new JsonArray() };
                datasets[dataset] = ds;
            }
            var items = (JsonArray)ds["items"]!;
            string id = items.Any(i => (string?)i!["id"] == step) ? $"{workload}.{step}" : step;
            var spec = w?.Metric(step);
            var values = new JsonObject();
            string? unit = spec?.Unit;
            foreach (var s in subjects)
            {
                var sum = Of(s.Id, workload, step);
                unit ??= sum.N > 0 ? sum.Unit : null;
                values[s.Id] = sum.Median is { } m ? Math.Round(m, 4) : null;
            }
            unit ??= "ms";
            items.Add(new JsonObject
            {
                ["id"] = id,
                ["label"] = spec?.Label ?? $"{w?.Title ?? workload}: {step}",
                ["unit"] = unit,
                ["better"] = Stats.Better(unit, spec),
                ["values"] = values,
            });
        }
        return new JsonObject
        {
            ["meta"] = new JsonObject
            {
                ["measured"] = meta.Started.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                ["host"] = $"{meta.Host.Cpu}, {meta.Host.Cores} cores, {meta.Host.MemoryBytes >> 30} GiB, {meta.Host.OsDescription}, {meta.Host.Dotnet}{(meta.Host.Kvm ? ", KVM" : ", no KVM")}",
                ["versions"] = new JsonObject(subjects.GroupBy(s => s.Implementation).Select(g => KeyValuePair.Create<string, JsonNode?>(Name(g.Key), string.Join(", ", g.Select(s => s.Version).Distinct())))),
                ["images"] = string.Join(", ", meta.Inputs.Where(i => i.Key.StartsWith("image:", StringComparison.Ordinal)).Select(i => i.Value)),
                ["method"] = $"eng/bench ({meta.Command}, tier {meta.Tier}): {meta.Rounds} rounds, the subjects in turns in a rotating order; medians. Guest times by bt (CLOCK_MONOTONIC), host times by the runner. Memory: {meta.MemoryMeasure}.",
                ["notes"] = new JsonArray([.. meta.Notes.Select(n => (JsonNode?)n)]),
            },
            ["configs"] = new JsonArray([.. subjects.Select(s => (JsonNode?)new JsonObject
            {
                ["id"] = s.Id,
                ["implementation"] = Name(s.Implementation),
                ["mode"] = s.Mode ?? s.Engine,
                ["label"] = s.Label,
                ["build"] = s.Build,
            })]),
            ["datasets"] = datasets,
            ["charts"] = new JsonArray(),
        };
    }

    static string Name(string implementation) => implementation switch { "rulidot" => "Rulidot", _ => implementation };

    /// <summary>Writes a run's summary into docs/perf/benchmark.json (or another file), keeping its charts.</summary>
    public static void Publish(string resultsDir, string target, bool force, Action<string> warn)
    {
        var summary = JsonNode.Parse(File.ReadAllText(Path.Combine(resultsDir, "summary.json")))!.AsObject();
        if (File.Exists(target))
        {
            var old = JsonNode.Parse(File.ReadAllText(target))!.AsObject();
            if (old["charts"] is JsonArray charts)
            {
                // A chart whose value the results do not have would stop make-chart.cs: refused, or with --force left out
                var kept = new JsonArray();
                var missing = new List<string>();
                foreach (var c in charts)
                {
                    string ds = (string)c!["dataset"]!, item = (string)c["item"]!;
                    if (summary["datasets"]?[ds]?["items"] is JsonArray items && items.Any(i => (string?)i!["id"] == item)) kept.Add(c.DeepClone());
                    else missing.Add($"{ds}/{item}");
                }
                if (missing.Count > 0 && !force)
                    throw new BenchException($"these results have no value for the charts of {string.Join(", ", missing)}: measure those workloads too, or --force to leave the charts out");
                foreach (var m in missing) warn($"the chart of {m} is left out");
                summary["charts"] = kept;
            }
        }
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(target))!);
        File.WriteAllText(target, summary.ToJsonString(Json.Options) + "\n");
    }
}

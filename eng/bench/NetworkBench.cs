using System.Globalization;

namespace Rulidot.Bench;

/// <summary>eng/network, built against each subject's host and saved kernels.</summary>
static class NetworkBench
{
    const int Trials = 3;

    // Keep the same depth as eng/network for the project reference and LinkedKernel.targets.
    static string ProjectDirectory(Subject s) => Path.Combine(s.Checkout!, "artifacts", "bench-network");
    static string Output(Subject s) => Path.Combine(s.Checkout!, "artifacts", "bench", "network", s.Spec.Executable == "aot" ? "aot" : "clr");
    static string Executable(Subject s) => Path.Combine(Output(s), Drivers.Exe("NetworkBench"));

    public static async Task BuildAsync(Context context, Subject s, CancellationToken cancel)
    {
        if (context.Options.NoBuild)
        {
            if (!File.Exists(Executable(s))) throw new BenchException($"Missing {Executable(s)}. Run once without --no-build.");
            return;
        }
        // Always use the runner's copy, including for revisions that predate eng/network.
        string dir = ProjectDirectory(s);
        Directory.CreateDirectory(dir);
        foreach (string file in new[] { "Program.cs", "NetworkBench.csproj" })
            File.Copy(context.Repo.Path_("eng/network/" + file), Path.Combine(dir, file), overwrite: true);
        bool aot = s.Spec.Executable == "aot";
        var args = new List<string> { aot ? "publish" : "build", "NetworkBench.csproj", "-c", "Release",
            "-p:RulidotKernelFiles=false", "-o", Output(s) };
        if (aot) args.AddRange(["-r", context.Host.Rid, "-p:RulidotAot=true", "-p:RulidotKernelCpuBeside=false"]);
        await Builds.DotnetAsync(context, dir, cancel, [.. args]);
    }

    public static ProcessSpec Command(Context context, Subject s, Workload w)
    {
        var env = s.Environment();
        env["RULIDOT_KERNEL"] = null;
        env["DOTNET_TieredCompilation"] = w.Id == "net.boot" ? null : "0";
        string cpus = (s.Cpus ?? 1).ToString(CultureInfo.InvariantCulture);
        string trials = Trials.ToString(CultureInfo.InvariantCulture);
        string[] args = w.Id switch
        {
            "net.boot" => [cpus, "0"],
            "net.ethernet" => [cpus, trials, Prepare.NetworkClient(context)],
            "net.relay" => [cpus, trials, "--relay"],
            _ => throw new BenchException($"Unknown network workload {w.Id}")
        };
        return new ProcessSpec(Executable(s), args) { WorkingDirectory = s.Checkout, Env = env };
    }

    // CSV shared with eng/network/compare.py. One sample per boot keeps the trials of a single machine together.
    public static List<GuestLine> Read(Workload w, string output)
    {
        var rows = output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(line => line.Split(',')).ToArray();
        if (rows.Length == 0 || rows.Any(r => r.Length != 6) || rows[0][0] != "boot")
            throw new BenchException("Unexpected NetworkBench output");
        static double Number(string text) => double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double n) &&
            double.IsFinite(n) && n >= 0 ? n : throw new BenchException($"Invalid NetworkBench value '{text}'");
        if (w.Id == "net.boot") return [new("boot", 0, Number(rows[0][2]), "ms", null)];

        var lines = new List<GuestLine>();
        foreach (var op in w.Id == "net.relay" ? new[] { "echo" } : new[] { "rx", "tx" })
        {
            var trials = rows.Where(r => r[0] == op).ToList();
            if (trials.Count != Trials || trials.Where((r, i) => Number(r[1]) != i + 1).Any())
                throw new BenchException($"Incomplete NetworkBench results for {op}");
            double Median(int column) => Stats.Quantile(trials.Select(row => Number(row[column])).Order().ToList(), 0.5);
            lines.Add(new(op, 0, Median(3), "MiB/s", null));
            lines.Add(new(op + ".cpu", 0, Median(4), "ms", null));
            lines.Add(new(op + ".alloc", 0, Median(5) / 1048576, "MiB", null));
        }
        return lines;
    }
}

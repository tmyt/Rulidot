using System.Security.Cryptography;

namespace Rulidot.Bench;

/// <summary>The inputs that are not images (docs/benchmarks.md, Inputs): made once, kept under artifacts/bench/inputs
/// (and artifacts/vp9, artifacts/browser-bench, where the existing scripts put theirs).</summary>
public static class Prepare
{
    public static readonly string[] All = ["tools", "net-client", "guest-apps", "vp9", "chromium", "speedometer"];

    /// <summary>Makes what is missing of <paramref name="names"/>; <paramref name="rulidot"/> runs what needs Linux tools
    /// in a guest where the host has none.</summary>
    public static async Task EnsureAsync(Context context, IEnumerable<string> names, Subject? rulidot, bool force, CancellationToken cancel)
    {
        foreach (var name in names.Distinct())
        {
            switch (name)
            {
                case "tools" or "net-client": await ToolsAsync(context, name, rulidot, force, cancel); break;
                case "guest-apps": await GuestAppsAsync(context, force, cancel); break;
                case "vp9": await Vp9Async(context, rulidot, force, cancel); break;
                case "chromium": await ChromiumAsync(context, rulidot, force, cancel); break;
                case "speedometer": await SpeedometerAsync(context, force, cancel); break;
                default: throw new BenchException($"unknown input {name} ({string.Join(", ", All)})");
            }
        }
    }

    static bool OnPath(string tool)
    {
        var path = Environment.GetEnvironmentVariable("PATH") ?? "";
        return path.Split(Path.PathSeparator).Any(d => File.Exists(Path.Combine(d, tool)) || File.Exists(Path.Combine(d, tool + ".exe")));
    }

    static bool CanBuildTools => OperatingSystem.IsLinux() && OnPath("sh") &&
        (OnPath("aarch64-linux-gnu-gcc") || (OnPath("clang") && OnPath("ld.lld")));

    public static string NetworkClient(Context context) => Path.Combine(context.Repo.Inputs, "net-client", "net-client");

    static bool ToolsReady(Context context, string name)
    {
        if (name == "net-client")
            return File.GetLastWriteTimeUtc(NetworkClient(context)) >= File.GetLastWriteTimeUtc(context.Repo.Path_("eng/network/client.c"));
        return new[] { "bt", "kb", "kv", "true" }.All(t => File.Exists(Path.Combine(context.Repo.Inputs, name, t)));
    }

    public static bool NeedsGuestCompiler(Context context, IEnumerable<string> inputs, bool force = false)
        => !CanBuildTools && inputs.Any(n => n is "tools" or "net-client" && (force || !ToolsReady(context, n)));

    /// <summary>The guest tools or just the network client for aarch64 (eng/bench/guest/tools/build.sh): on a Linux host with a cross
    /// compiler, else in an Alpine container on Rulidot (apk add build-base python3: the guest needs the network).</summary>
    static async Task ToolsAsync(Context context, string name, Subject? rulidot, bool force, CancellationToken cancel)
    {
        string dir = Path.Combine(context.Repo.Inputs, name);
        bool client = name == "net-client";
        if (!force && ToolsReady(context, name)) return;
        Directory.CreateDirectory(dir);
        string script = Path.Combine(context.Repo.Bench, "guest", "tools", "build.sh");
        context.Log(client ? "preparing the guest Ethernet client" : "preparing the guest's tools (bt, kb, kv, cold, true, osb)");
        if (CanBuildTools)
        {
            await Check(new ProcessSpec("sh", client ? [script, dir, name] : [script, dir]) { WorkingDirectory = context.Repo.Root }, TimeSpan.FromMinutes(20), cancel);
        }
        else
        {
            if (rulidot is null) throw new BenchException("the guest's tools need a Rulidot subject to build them in (or gcc-aarch64-linux-gnu on a Linux host)");
            var run = new ContainerRun
            {
                Image = context.Image("alpine").Pinned,
                Command = ["sh", "-c", "apk add --no-cache build-base python3 > /dev/null && sh /eng/bench/guest/tools/build.sh /out" + (client ? " net-client" : "")],
                Mounts = [new GuestMount("bind", Path.Combine(context.Repo.Root, "eng"), "/eng", true), new GuestMount("bind", dir, "/out", false)],
                Env = new Dictionary<string, string> { ["A64X"] = "/eng/a64x/bench" },
                MemoryMiB = 1024,
            };
            await Check(rulidot.Driver.Container(rulidot, run), TimeSpan.FromMinutes(30), cancel);
        }
        File.WriteAllLines(Path.Combine(dir, "SHA256SUMS"), Directory.GetFiles(dir).Where(f => Path.GetFileName(f) != "SHA256SUMS").Order()
            .Select(f => $"{Sha256(f)}  {Path.GetFileName(f)}"));
    }

    /// <summary>The .NET programs for the guest (linux-arm64, self-contained): tests/guest/Rulidot.GuestWeb and
    /// eng/bench/guest/simd.</summary>
    static async Task GuestAppsAsync(Context context, bool force, CancellationToken cancel)
    {
        foreach (var (project, name) in new[] { ("tests/guest/Rulidot.GuestWeb/Rulidot.GuestWeb.csproj", "Rulidot.GuestWeb"), ("eng/bench/guest/simd/Rulidot.BenchSimd.csproj", "Rulidot.BenchSimd") })
        {
            string output = Path.Combine(context.Repo.Inputs, "guest-apps", name);
            if (!force && File.Exists(Path.Combine(output, name))) continue;
            context.Log($"preparing {name} for the guest (linux-arm64)");
            await Builds.DotnetAsync(context, context.Repo.Root, cancel, "publish", context.Repo.Path_(project), "-c", "Release", "-o", output);
        }
    }

    /// <summary>docs/perf/prepare-vp9.sh (the encoder, its libraries and the clip, checked by SHA-256) into artifacts/vp9:
    /// on the host where it has bash, curl and dpkg-deb, else in a Debian container on Rulidot.</summary>
    static async Task Vp9Async(Context context, Subject? rulidot, bool force, CancellationToken cancel)
    {
        string dir = Path.Combine(context.Repo.Root, "artifacts", "vp9");
        if (!force && File.Exists(Path.Combine(dir, "vpxenc")) && File.Exists(Path.Combine(dir, "foreman.y4m"))) return;
        context.Log("preparing the VP9 encoder and clip (docs/perf/prepare-vp9.sh)");
        if (!OperatingSystem.IsWindows() && OnPath("bash") && OnPath("curl") && OnPath("dpkg-deb"))
        {
            await Check(new ProcessSpec("bash", [Path.Combine(context.Repo.Root, "docs", "perf", "prepare-vp9.sh")]) { WorkingDirectory = context.Repo.Root }, TimeSpan.FromMinutes(30), cancel);
            return;
        }
        if (rulidot is null) throw new BenchException("the VP9 inputs need bash, curl and dpkg-deb on the host, or a Rulidot subject");
        var run = new ContainerRun
        {
            Image = context.Image("debian").Pinned,
            Command = ["sh", "-c", "apt-get update -qq && apt-get install -y -qq --no-install-recommends curl ca-certificates > /dev/null && bash /repo/docs/perf/prepare-vp9.sh"],
            Mounts = [new GuestMount("bind", context.Repo.Root, "/repo", false)],
            MemoryMiB = 1024,
        };
        await Check(rulidot.Driver.Container(rulidot, run), TimeSpan.FromMinutes(30), cancel);
    }

    /// <summary>Debian's headless Chromium for the guest (eng/a64x/bench/browser/fetch.sh) into inputs/chromium/root,
    /// beside the packages the guest's Debian image has.</summary>
    static async Task ChromiumAsync(Context context, Subject? rulidot, bool force, CancellationToken cancel)
    {
        string dir = Path.Combine(context.Repo.Inputs, "chromium");
        if (!force && File.Exists(Path.Combine(dir, "root", "usr", "lib", "chromium", "chromium-headless-shell"))) return;
        if (rulidot?.Cli is null) throw new BenchException("Chromium's inputs need a Rulidot subject (for the packages of its Debian image)");
        if (OperatingSystem.IsWindows() || !new[] { "curl", "xz", "dpkg-deb", "python3" }.All(OnPath))
            throw new BenchException("Chromium's inputs need curl, xz, dpkg-deb and python3 on the host (eng/a64x/bench/browser/fetch.sh)");
        Directory.CreateDirectory(dir);
        context.Log("preparing headless Chromium for the guest (eng/a64x/bench/browser/fetch.sh)");
        var list = rulidot.Driver.Base(rulidot, new BaseRun { Command = "dpkg-query -W -f='PKG ${Package} ${Version} ${Status}\\n'", Distro = "debian", MemoryMiB = 1024 })!;
        var r = await ProcessRunner.RunAsync(list, TimeSpan.FromMinutes(10), cancel);
        if (!r.Ok) throw new BenchException($"dpkg-query in the guest failed:\n{ProcessRunner.Tail(r.Stderr + r.Stdout, 10)}");
        string installed = Path.Combine(dir, "installed.txt");
        File.WriteAllLines(installed, r.Stdout.Split('\n').Where(l => l.StartsWith("PKG ", StringComparison.Ordinal)));
        await Check(new ProcessSpec("sh", [Path.Combine(context.Repo.Root, "eng", "a64x", "bench", "browser", "fetch.sh"), installed, dir]) { WorkingDirectory = context.Repo.Root },
            TimeSpan.FromMinutes(60), cancel);
    }

    /// <summary>The data disk of eng/browser-bench (install.sh: Chromium, a font and Python installed in Debian over the
    /// guest's network). The Speedometer tree itself is given by SPEEDOMETER (eng/browser-bench/run.sh says how).</summary>
    static async Task SpeedometerAsync(Context context, bool force, CancellationToken cancel)
    {
        string data = Path.Combine(context.Repo.Root, "artifacts", "browser-bench", "data.img");
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("SPEEDOMETER")))
            context.Warn("SPEEDOMETER is not set: the speedometer workload needs a Speedometer tree (eng/browser-bench/run.sh)");
        if (File.Exists(data) && !force) return;
        if (OperatingSystem.IsWindows() || !OnPath("bash")) throw new BenchException("the browser's data disk needs bash (eng/browser-bench/install.sh)");
        if (force && File.Exists(data)) File.Delete(data);
        context.Log("preparing the browser's data disk (eng/browser-bench/install.sh; a few minutes)");
        await Check(new ProcessSpec("bash", [Path.Combine(context.Repo.Root, "eng", "browser-bench", "install.sh"), data]) { WorkingDirectory = context.Repo.Root, Env = Builds.DotnetEnv },
            TimeSpan.FromMinutes(100), cancel);
    }

    static async Task Check(ProcessSpec spec, TimeSpan timeout, CancellationToken cancel)
    {
        var r = await ProcessRunner.RunAsync(spec, timeout, cancel, sampleEvery: TimeSpan.FromSeconds(5));
        if (!r.Ok) throw new BenchException($"{spec.Display} failed ({(r.TimedOut ? "timed out" : $"exit {r.ExitCode}")}):\n{ProcessRunner.Tail(r.Stderr + "\n" + r.Stdout, 20)}");
    }

    public static string Sha256(string file)
    {
        using var stream = File.OpenRead(file);
        return Convert.ToHexStringLower(SHA256.HashData(stream));
    }

    /// <summary>What identifies the inputs a run used, for meta.json: the images' references and the files' hashes.</summary>
    public static Dictionary<string, string> Identify(Context context, IEnumerable<Workload> workloads)
    {
        var ids = new Dictionary<string, string>();
        foreach (var w in workloads)
        {
            if (w.Image is { } i) ids[$"image:{i}"] = context.Image(i).Pinned;
            foreach (var need in w.Requires)
            {
                string? file = need switch
                {
                    "tools" => Path.Combine(context.Repo.Inputs, need, "SHA256SUMS"),
                    "net-client" => NetworkClient(context),
                    "guest-apps" => Path.Combine(context.Repo.Inputs, "guest-apps", "Rulidot.BenchSimd", "Rulidot.BenchSimd.dll"),
                    "vp9" => Path.Combine(context.Repo.Root, "artifacts", "vp9", "vpxenc"),
                    "chromium" => Path.Combine(context.Repo.Inputs, "chromium", "index", "need.txt"),
                    _ => null,
                };
                if (file is not null && File.Exists(file)) ids[need] = Sha256(file);
            }
        }
        if (workloads.Any(Runner.NeedsContainer)) ids["image:alpine"] = context.Image("alpine").Pinned;
        return ids;
    }
}

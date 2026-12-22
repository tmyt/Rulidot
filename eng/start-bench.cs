#:project ../src/Rulidot.Containers/Rulidot.Containers.csproj
#:property TieredPGO=false
#:property ServerGarbageCollection=false
#:property PublishAot=false
// What a start takes in one process (docs/architecture.md, Start-up; docs/containers.md, Templates): machines one
// after another, each from LinuxMachine.Create to the result of its first program, then restores of a snapshot of
// the last; or containers one after another, each from its start to its exit.
//
//   dotnet run --file eng/start-bench.cs -c Release -- machines [--precompile] [--count N] [--memory MiB] [--cpus N]
//   dotnet run --file eng/start-bench.cs -c Release -- containers IMAGE [--count N] [COMMAND...]
//
// machines: the base shell (no distro image, no network), the first machine of the process and then N more
// (default 11), the median and the least of those N; a snapshot of the last (stopped at it), restored N times.
// containers: IMAGE must be in the store (rulic pull IMAGE; RULIDOT_CONTAINERS_DIR names the store); COMMAND defaults
// to true. Containers run in this process, as an application's own do, with the precompiled kernel;
// RULIDOT_CONTAINERS_TEMPLATES=0 boots each machine instead of resuming it from a template.
//
// RULIDOT_TRACE_START=1 says where each start's time goes. Run it on a machine that does nothing else, and more
// than once: a run's medians differ by a tenth or two from the next run's.
using System.Diagnostics;
using System.Text;
using Rulidot;
using Rulidot.Containers;
using Rulidot.Host;

if (args.Length == 0 || args[0] is not ("machines" or "containers") || (args[0] == "containers" && args.Length < 2))
{
    Console.Error.WriteLine("usage: start-bench.cs machines [--precompile] [--count N] [--memory MiB] [--cpus N] | containers IMAGE [--count N] [COMMAND...]");
    return 2;
}

int count = 11, memory = 256, cpus = 1;
bool precompile = false;
var rest = new List<string>();
for (int i = 1; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--precompile": precompile = true; break;
        case "--count" when i + 1 < args.Length: count = int.Parse(args[++i]); break;
        case "--memory" when i + 1 < args.Length: memory = int.Parse(args[++i]); break;
        case "--cpus" when args[0] == "machines":
            if (++i == args.Length || !int.TryParse(args[i], out cpus) || cpus < 1)
            {
                Console.Error.WriteLine("--cpus requires a positive integer");
                return 2;
            }
            break;
        default: rest.Add(args[i]); break;
    }
}

static string Summary(List<double> times)
{
    if (times.Count == 0) return "-";
    var sorted = times.Order().ToList();
    return $"median {sorted[sorted.Count / 2]:F0} ms, least {sorted[0]:F0} ms, most {sorted[^1]:F0} ms";
}

if (args[0] == "machines")
{
    LinuxMachineOptions Options(KernelSnapshot? restore = null) => new()
    {
        MemoryMiB = memory,
        Cpus = cpus,
        Precompile = precompile,
        Restore = restore,
        ConsoleCaptureLimit = 64 * 1024,
        Log = message => Console.Error.WriteLine(message),
    };

    // A machine from Create to the result of /bin/true, and what the host took before the kernel was entered
    async Task<(double Total, double Started, LinuxMachine Machine)> StartAsync(KernelSnapshot? restore)
    {
        var watch = Stopwatch.StartNew();
        var machine = LinuxMachine.Create(Options(restore));
        await machine.StartAsync();
        double started = watch.Elapsed.TotalMilliseconds;
        var result = await machine.ExecuteAsync("/bin/true");
        double total = watch.Elapsed.TotalMilliseconds;
        if (result.ExitCode != 0) throw new InvalidOperationException($"/bin/true: exit {result.ExitCode}");
        if (machine.CpusStarted != cpus) throw new InvalidOperationException($"Expected {cpus} CPUs, started {machine.CpusStarted}");
        return (total, started, machine);
    }

    var boots = new List<double>();
    KernelSnapshot? snapshot = null;
    for (int i = 0; i <= count; i++)
    {
        var (total, started, machine) = await StartAsync(null);
        if (i == 0) Console.WriteLine($"the first machine of the process: {total:F0} ms to its first program's result ({started:F0} ms to the kernel's start)");
        else boots.Add(total);
        if (i == count)
        {
            var times = new List<double>();
            for (int k = 0; k < 50; k++)
            {
                var watch = Stopwatch.StartNew();
                await machine.ExecuteAsync("/bin/true");
                times.Add(watch.Elapsed.TotalMilliseconds);
            }
            Console.WriteLine($"a program in a machine that runs (/bin/true, 50 times): median {times.Order().ElementAt(25):F2} ms");
            var saving = Stopwatch.StartNew();
            snapshot = await machine.SnapshotAsync(new SnapshotOptions { Stop = true });
            Console.WriteLine($"a snapshot: {saving.Elapsed.TotalMilliseconds:F0} ms, {snapshot.Memory.StoredBytes / 1048576.0:F1} MiB of {memory} MiB kept");
        }
        await machine.DisposeAsync();
    }
    Console.WriteLine($"a machine of a process that has run some, to its first program's result ({count}): {Summary(boots)}");

    var restores = new List<double>();
    for (int i = 0; i <= count; i++)
    {
        var (total, _, machine) = await StartAsync(snapshot);
        if (i > 0) restores.Add(total);
        await machine.DisposeAsync();
    }
    Console.WriteLine($"a restore, to its first program's result ({count}): {Summary(restores)}");
    using var process = Process.GetCurrentProcess();
    Console.WriteLine($"the process: {process.PeakWorkingSet64 >> 20} MiB at its most, {System.Runtime.JitInfo.GetCompiledMethodCount()} methods compiled by the runtime's JIT in {System.Runtime.JitInfo.GetCompilationTime().TotalMilliseconds:F0} ms");
    return 0;
}

string image = rest[0];
string[] command = rest.Count > 1 ? [.. rest.Skip(1)] : ["true"];
await using var engine = await ContainerEngine.OpenAsync(new ContainerEngineOptions { Log = message => Console.Error.WriteLine(message) });
if (engine.Images.Find(image) is null)
{
    Console.Error.WriteLine($"{image} is not in the store {engine.StoreDirectory}: rulic pull {image}");
    return 1;
}
var starts = new List<double>();
var runs = new List<double>();
for (int i = 0; i <= count; i++)
{
    var watch = Stopwatch.StartNew();
    var output = new StringBuilder();
    var container = await engine.Containers.CreateAsync(new ContainerSpec { Image = image, Command = command });
    double created = watch.Elapsed.TotalMilliseconds;
    await container.StartAsync((_, data) => { lock (output) output.Append(Encoding.UTF8.GetString(data)); });
    double started = watch.Elapsed.TotalMilliseconds;
    var exit = await container.WaitAsync();
    double exited = watch.Elapsed.TotalMilliseconds;
    await container.RemoveAsync(force: true);
    if (i == 0) Console.WriteLine($"the first container of the process: {started - created:F0} ms to start, {exited:F0} ms from its making to its exit (exit code {exit.ExitCode})");
    else
    {
        starts.Add(started - created);
        runs.Add(exited);
    }
}
Console.WriteLine($"a container's start in a process that has run some ({count}): {Summary(starts)}");
Console.WriteLine($"the same from its making to its exit: {Summary(runs)}");
return 0;

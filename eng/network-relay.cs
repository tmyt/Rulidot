#:project ../src/Rulidot.Runtime/Rulidot.Runtime.csproj
#:property TieredCompilation=false
#:property PublishAot=false
// Linux CoreCLR. Pass a trusted saved assembly from cc0553d, UP or SMP.
// Compare the actual compiled exports with calling their target delegates
// directly. Only the call path is timed. No device work, packets or guest boot.
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using Rulidot.Runtime.Compilation;
using Rulidot.Runtime.Execution;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
if (args.Length != 1) throw new ArgumentException("Expected the path to a saved kernel with the Wasm relay");
var assembly = Assembly.LoadFrom(args[0]);
var module = WasmCompiler.OpenKeptModule(assembly) ?? throw new InvalidDataException("No kept module");
var compiled = WasmCompiler.Load(module, assembly);
using var memory = LinearMemory.TryAllocateGuarded(192 * 16) ?? throw new PlatformNotSupportedException();
var imports = new WasmImports { Memory = memory };
foreach (var f in module.FunctionImports) imports.AddTrap(f.Module, f.Name);
var target = new Target();
Func<long, long, long> batch = target.Batch, send = target.Send;
Func<long, long, long, long> vector = target.Vector;
imports.AddFunction("unkernel", "wasm_driver_net_batch", batch)
    .AddFunction("unkernel", "wasm_driver_net_send", send)
    .AddFunction("unkernel", "wasm_driver_net_sendv", vector);
var instance = WasmInstance.Instantiate(compiled, imports);

Console.WriteLine("op,pair,relay_ns,direct_ns");
Compare("batch", batch, instance.GetFunction<Func<long, long, long>>("rulidot_net_batch"), Call);
Compare("send", send, instance.GetFunction<Func<long, long, long>>("rulidot_net_send"), Call);
Compare("sendv", vector, instance.GetFunction<Func<long, long, long, long>>("rulidot_net_sendv"), CallVector);

static void Compare<T>(string op, T direct, T relay, Func<T, int, long> run) where T : Delegate
{
    const int count = 10_000_000;
    double Time(T f)
    {
        long start = Target.Clock();
        long total = run(f, count);
        long ns = Target.Clock() - start;
        if (total != 32L * count) throw new InvalidOperationException("Unexpected return value");
        return (double)ns / count;
    }
    for (int pair = -1; pair < 12; pair++)
    {
        bool first = pair % 2 == 0;
        double a = Time(first ? relay : direct), b = Time(first ? direct : relay);
        if (pair >= 0) Console.WriteLine($"{op},{pair},{(first ? a : b):F3},{(first ? b : a):F3}");
    }
}

static long Call(Func<long, long, long> f, int n)
{
    long sum = 0;
    for (int i = 0; i < n; i++) sum += f(4096, 32);
    return sum;
}

static long CallVector(Func<long, long, long, long> f, int n)
{
    long sum = 0;
    for (int i = 0; i < n; i++) sum += f(4096, 3, 32);
    return sum;
}

sealed class Target
{
    public long Batch(long address, long count) => count;
    public long Send(long address, long length) => length;
    public long Vector(long parts, long count, long length) => length;

    [StructLayout(LayoutKind.Sequential)]
    private struct Timespec { public long Seconds, Nanoseconds; }
    [DllImport("libc")]
    private static extern int clock_gettime(int id, out Timespec ts);
    public static long Clock() => clock_gettime(3, out var t) == 0
        ? t.Seconds * 1_000_000_000 + t.Nanoseconds
        : throw new InvalidOperationException("CLOCK_THREAD_CPUTIME_ID unavailable");
}

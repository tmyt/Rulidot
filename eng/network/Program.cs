using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using Rulidot;
using Rulidot.Networking;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
if (args.Length is < 2 or > 3 || !int.TryParse(args[0], out int cpus) || cpus < 1 ||
    !int.TryParse(args[1], out int repeats) || repeats < 0 || (repeats > 0 && args.Length != 3))
    throw new ArgumentException("NetworkBench CPUS TRIALS [CLIENT | --relay] (zero trials for Ethernet startup only)");
bool relay = args.Length == 3 && args[2] == "--relay";
const int rx = 32 * 1048576, tx = 96 * 1048576;
byte[] client = relay || repeats == 0 ? [] : File.ReadAllBytes(args[2]);
using var backend = relay ? null : new Peer(tx);
using var network = backend is null ? null : new NetStack(new NetStackOptions { Backend = backend });
var start = Stopwatch.GetTimestamp();
await using var machine = LinuxMachine.Create(new LinuxMachineOptions
{
    Network = network, Cpus = cpus, MemoryMiB = 192,
    UseKernelAssembly = true, KernelPath = "kernel/unkernel.wasm",
});
using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
await machine.StartAsync(timeout.Token);
var ready = await machine.ExecuteAsync("true", cancellationToken: timeout.Token);
double boot = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
if (ready.ExitCode != 0 || machine.CpusStarted != cpus || !machine.GuestCpuIsOfTheKernelsAssembly)
    throw new Exception("Unexpected CPU count or kernel loading mode");
Console.WriteLine($"boot,0,{boot:F4},0,0,0");
if (repeats == 0) return;
if (backend is null)
{
    await RelayAsync(machine, repeats, timeout.Token);
    return;
}
var setup = await machine.ExecuteAsync("sh", ["-c", "cat >/tmp/client && chmod 755 /tmp/client"],
    new GuestProcessOptions { StandardInput = client }, timeout.Token);
if (setup.ExitCode != 0) throw new Exception(setup.StandardError);

async Task Run(string op, int bytes, int trial)
{
    var peer = backend.Prepare(op, bytes, timeout.Token);
    var sample = new Transfer();
    var result = await machine.ExecuteAsync("/tmp/client", [op, bytes.ToString()], cancellationToken: timeout.Token);
    if (result.ExitCode == 0) await peer;
    if (result.ExitCode != 0 || !backend.Complete)
        throw new Exception($"{op}: exit {result.ExitCode}, {result.StandardError}, wrote {backend.Written} bytes");
    sample.Finish(op, bytes, trial);
}

// Check the byte pattern in both directions outside the timed trials.
await Run("check", 262157, -1);
await Run("tx", 262157, -1);
for (int i = 0; i <= repeats; i++)
{
    await Run("rx", rx, i);
    await Run("tx", tx, i);
}

// The guest has only loopback. The first successful command above makes ConnectGuestAsync eligible for the relay.
static async Task RelayAsync(LinuxMachine machine, int trials, CancellationToken token)
{
    var server = await machine.ExecuteAsync("sh", ["-c", "nc -ll -p 7777 -e /bin/cat </dev/null >/dev/null 2>&1 &"],
        cancellationToken: token);
    if (server.ExitCode != 0) throw new Exception(server.StandardError);
    var vsock = machine.Vsock!;
    using var ready = CancellationTokenSource.CreateLinkedTokenSource(token);
    ready.CancelAfter(TimeSpan.FromSeconds(10));
    while (true)
    {
        long before = vsock.Statistics.BytesOut;
        try
        {
            await using var probe = await machine.ConnectGuestAsync(7777, cancellationToken: ready.Token);
            // RLT1 and a 32-bit port. A kwtty CONNECT would measure a different path.
            if (vsock.Statistics.BytesOut - before != 8)
            {
                Console.Error.WriteLine("net.relay requires the kernel TCP relay (kw_tcp_relay_v1)");
                Environment.ExitCode = 2;
                return;
            }
            break;
        }
        catch (GuestProcessException ex) when (ex.Code == "ECONNREFUSED")
        {
            await Task.Delay(20, ready.Token);
        }
    }

    byte[] data = new byte[8 << 20], echo = new byte[data.Length];
    new Random(1).NextBytes(data);
    for (int i = 0; i <= trials; i++)
    {
        var sample = new Transfer();
        await using var socket = await machine.ConnectGuestAsync(7777, cancellationToken: token);
        // Drain concurrently so that neither direction runs out of vsock credit.
        var read = socket.ReadExactlyAsync(echo, token);
        await socket.WriteAsync(data, token);
        socket.ShutdownSend();
        await read;
        if (await socket.ReadAsync(new byte[1], token) != 0 || !echo.AsSpan().SequenceEqual(data))
            throw new InvalidDataException("Invalid TCP relay echo");
        sample.Finish("echo", data.Length, i);
    }
}

readonly struct Transfer()
{
    readonly long allocated = GC.GetTotalAllocatedBytes();
    readonly TimeSpan cpu = Environment.CpuUsage.TotalTime;
    readonly long start = Stopwatch.GetTimestamp();

    public void Finish(string op, int bytes, int trial)
    {
        var elapsed = Stopwatch.GetElapsedTime(start);
        var used = Environment.CpuUsage.TotalTime - cpu;
        long allocatedBytes = GC.GetTotalAllocatedBytes() - allocated;
        if (trial > 0)
            Console.WriteLine($"{op},{trial},{elapsed.TotalMilliseconds:F4},{bytes / 1048576.0 / elapsed.TotalSeconds:F3},{used.TotalMilliseconds:F4},{allocatedBytes}");
    }
}

// Send the guest's test connection through the regular socket backend to a local peer.
sealed class Peer : INetworkBackend
{
    private readonly byte[] _data;
    private int _in, _out;
    public int Written { get; private set; }
    public bool Complete => Written == _out;

    private readonly SocketNetworkBackend _sockets;
    private readonly TcpListener _listener;
    private readonly byte[] _buffer = new byte[65536];

    public Peer(int capacity)
    {
        _sockets = new SocketNetworkBackend();
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        _data = new byte[capacity];
        for (int i = 0; i < capacity; i++) _data[i] = (byte)(i ^ (i >> 8));
    }

    public Task Prepare(string op, int bytes, CancellationToken token)
    {
        _in = op == "tx" ? 0 : bytes;
        _out = bytes - _in;
        Written = 0;
        return ServeAsync(_listener, token);
    }

    private async Task ServeAsync(TcpListener listener, CancellationToken token)
    {
        using var client = await listener.AcceptTcpClientAsync(token);
        var stream = client.GetStream();
        if (_in > 0)
            await stream.WriteAsync(_data.AsMemory(0, _in), token);
        else
        {
            int n;
            while ((n = await stream.ReadAsync(_buffer, token)) != 0)
                Verify(_buffer.AsSpan(0, n));
        }
        client.Client.Shutdown(SocketShutdown.Send);
    }

    private void Verify(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length > _out - Written || !bytes.SequenceEqual(_data.AsSpan(Written, bytes.Length)))
            throw new Exception("TX corruption");
        Written += bytes.Length;
    }

    public INetworkConnection Connect(string host, int port, INetworkConnectionEvents events)
    {
        if (host != "198.51.100.1" || port != 8080) throw new Exception("Unexpected connection");
        return _sockets.Connect("127.0.0.1", ((IPEndPoint)_listener.LocalEndpoint).Port, events);
    }

    public void Dispose()
    {
        _sockets.Dispose();
        _listener.Stop();
    }

    public INetworkDatagramSocket? OpenUdp(string host, int port, INetworkDatagramEvents events) => null;
    public Task<IPAddress[]> LookupAsync(string name, CancellationToken token = default) => throw new NotSupportedException();
}

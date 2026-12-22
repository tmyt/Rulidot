using Rulidot.Host;
using Rulidot.Runtime.Execution;

namespace Rulidot.Networking;

/// <summary>
/// The host side of the rulidot-net driver. Frames from the guest go
/// to the attached <see cref="INetworkDevice"/>, frames for the guest are queued and announced with the net IRQ.
/// </summary>
internal sealed partial class NetDevice
{
    public const int Irq = 2;

    private readonly INetworkDevice? _device;
    private readonly Func<LinearMemory> _memory;
    private readonly Action<int> _raiseIrq;
    private readonly Lock _lock = new();
    private readonly Queue<byte[]> _rx = new();
    private bool _closed;
    // The MAC the guest's driver got when it started: what a snapshot keeps
    private byte[]? _mac;

    public NetDevice(INetworkDevice? device, Func<LinearMemory> memory, Action<int> raiseIrq)
    {
        _device = device;
        _memory = memory;
        _raiseIrq = raiseIrq;
    }

    private const string Module = "rulidot_net";

    // Only CPU 0 consumes the RX queue. Secondary CPUs queue TX work for it in Linux.
    internal void RegisterServices(KernelHostServices services) =>
        services.Register(Module, cpu: 0, Resolve);

    private Delegate Resolve(string name) => name switch
    {
        nameof(Init) => new Func<long, long>(Init),
        nameof(RxLength) => new Func<long>(RxLength),
        nameof(BeginBatch) => new Func<long, long, long>(BeginBatch),
        nameof(FillBatch) => new Func<long, long, long>(FillBatch),
        nameof(Send) => new Func<long, long, long>(Send),
        nameof(SendVector) => new Func<long, long, long, long>(SendVector),
        _ => throw new MissingMethodException($"Unknown {Module} host service: {name}"),
    };

    public long FramesFromGuest, FramesToGuest;

    /// <summary>Queues a frame for the guest. Callable from any thread.</summary>
    private void Deliver(byte[] frame)
    {
        if (frame.Length == 0) return;
        bool notify;
        lock (_lock)
        {
            if (_closed) return;
            notify = _rx.Count == 0;
            _rx.Enqueue(frame);
        }
        // One wake per empty-to-nonempty transition. NAPI drains to its budget
        // and rechecks the queue after completion, including on interface up.
        if (notify) _raiseIrq(Irq);
    }

    public void Close()
    {
        lock (_lock)
        {
            _closed = true;
            _rx.Clear();
        }
    }

    /// <summary>Writes the MAC and attaches the device. Returns -1 without a network.</summary>
    public long Init(long mac)
    {
        if (_device is null) return -1;
        _memory().Write((ulong)mac, _device.MacAddress[..6]);
        _mac = _device.MacAddress[..6].ToArray();
        _device.Attach(Deliver);
        return 0;
    }

    /// <summary>What a snapshot keeps: the MAC the driver got (null if it had not started); null without a network.</summary>
    public NetworkSnapshot? SaveState() => _device is null ? null : new NetworkSnapshot(_mac);

    /// <summary>A restored kernel's driver started in the snapshot: attach the device again, as its start did.</summary>
    public void RestoreState(NetworkSnapshot state)
    {
        if (_device is null || state.Mac is null) return;
        _mac = state.Mac;
        _device.Attach(Deliver);
    }

    public long Send(long buffer, long length)
    {
        Interlocked.Increment(ref FramesFromGuest);
        _device?.Send(_memory().GetSpan((ulong)buffer, (int)length));
        return length;
    }

    public long RxLength()
    {
        lock (_lock) return _rx.TryPeek(out var f) ? f.Length : 0;
    }
}

// SPDX-License-Identifier: GPL-2.0-only
// Ethernet driver based on unkernel drivers/net/kwnet.c, Copyright 2026 Pooya Parsa.
[assembly: System.Reflection.AssemblyMetadata("Rulidot.ImportProvider", "rulidot_net=Rulidot.Kernel.Modules.Net.NetProvider")]

namespace Rulidot.Kernel.Modules.Net;

public static class NetProvider
{
    public const string SourceHash = ModuleSources.SourceHash;
    public const string ImportModule = "rulidot_net";
    public static bool IsSupported => true;
    public static string Unsupported => "";
    public static RulidotNetDriver Open() => new();

    // The linker checks the same delegate signatures the driver uses at runtime.
    public static void CheckExports(Action<string, Type> check) => _ = new Linux(new Exports(null, check));
}

/// <summary>
/// One driver instance per kernel CPU. Device state and queues live in Linux memory.
/// No per-boot pointers are cached, so a restored driver can run without Init.
/// </summary>
public sealed class RulidotNetDriver
{
    private const int EthernetHeader = 14, MaxFrame = EthernetHeader + 65535;
    private const uint MaxMtu = 65535 - EthernetHeader - 4;
    private const int BatchSize = 64;
    private nint _memory;
    private ulong _size;
    private Func<string, Delegate>? _exports;
    private NetHost? _host;
    private NetHost Host => _host ?? throw new InvalidOperationException("Network services require a live CPU 0 binding");
    private Linux? _linux;
    private Linux Api => _linux ??= new Linux(new Exports(_exports!, null));

    public IReadOnlyDictionary<string, Delegate> Imports => new Dictionary<string, Delegate>
    {
        [nameof(Init)] = new Func<long, int, int>(Init),
        [nameof(Up)] = new Func<long, int, int>(Up),
        [nameof(Down)] = new Func<long, int>(Down),
        [nameof(Interrupt)] = new Action<long>(Interrupt),
        [nameof(Poll)] = new Func<long, long, int, int>(Poll),
        [nameof(Transmit)] = new Action<long, long, int, long>(Transmit),
        [nameof(Drain)] = new Action<long, long>(Drain),
        [nameof(Option)] = new Func<long, long, int>(Option),
        [nameof(Text)] = new Func<int, int, long, long, int>(Text),
        [nameof(Close)] = new Action(Close),
    };

    public void Attach(nint memory, ulong size) => (_memory, _size) = (memory, size);
    public void BindExports(Func<string, Delegate> exports) => _exports = exports;
    public void BindHostServices(Func<string, Delegate> resolve) => _host = new NetHost(resolve);
    public int Option(long address, long size) => 0;
    public int Text(int kind, int index, long address, long size) => -1;
    public void Close()
    {
        _host = null;
        _linux = null;
        _exports = null;
        Attach(0, 0);
    }

    private unsafe Span<byte> Buffer(long address, int length)
    {
        if (_memory == 0 || (ulong)address > _size || _size - (ulong)address < (uint)length)
            throw new InvalidOperationException("Network buffer outside kernel memory");
        return new Span<byte>((byte*)_memory + address, length);
    }

    public int Init(long mac, int mtu)
    {
        if (Host.Init(mac) < 0) return -19; // ENODEV
        var api = Api;
        long dev = api.Alloc();
        if (dev == 0) return -12; // ENOMEM
        bool napi = false, irq = false, registered = false;
        try
        {
            int error = api.Buffer(dev, MaxFrame);
            if (error != 0) return error;
            api.Configure(dev, mac, (int)Math.Clamp((uint)mtu, 68u, MaxMtu), (int)MaxMtu);
            api.AddNapi(dev);
            napi = true;
            api.CarrierOff(dev);
            error = api.Request(dev);
            if (error != 0) return error;
            irq = true;
            error = api.RegisterDev(dev);
            registered = error == 0;
            return error;
        }
        finally
        {
            if (!registered)
            {
                if (irq) api.Unrequest(dev);
                if (napi) api.DelNapi(dev);
                api.Release(dev);
            }
        }
    }

    public int Up(long dev, int smp)
    {
        var api = Api;
        api.Enable(dev);
        api.CarrierOn(dev);
        api.Start(dev);
        // The host answers only CPU 0. SMP open can run on a different CPU.
        if (smp != 0) api.Kick();
        else if (Host.RxLength() > 0) api.Schedule(dev);
        return 0;
    }

    public int Down(long dev)
    {
        var api = Api;
        api.Stop(dev);
        api.CarrierOff(dev);
        api.Disable(dev);
        api.Cancel(dev);
        api.Purge(dev);
        return 0;
    }

    public void Interrupt(long dev) => Api.Schedule(dev);

    public int Poll(long dev, long address, int budget)
    {
        if (budget <= 0) return 0;
        var api = Api;
        var host = Host;
        int done = 0, bytes = 0, dropped = 0;
        var slots = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, long>(Buffer(address, BatchSize * 8));
        while (done < budget)
        {
            int limit = Math.Min(BatchSize, budget - done);
            int n = (int)host.BeginBatch(address, limit);
            if (n <= 0) break;
            // Replace frame lengths in place with data pointers. A null destination
            // tells the host to discard exactly this frame, consuming one budget slot.
            for (int i = 0; i < n; i++)
            {
                long length = slots[i];
                slots[i] = Allocate(api, dev, i, length);
                if (slots[i] == 0) dropped++;
                else bytes += (int)length;
            }
            host.FillBatch(address, n);
            for (int i = 0; i < n; i++)
                if (slots[i] != 0) api.Gro(dev, i);
            done += n;
            if (n < limit) break;
        }
        if (done > 0) api.RxStats(dev, done - dropped, bytes, dropped);
        // A frame may arrive after the last empty poll and before NAPI completion.
        if (done < budget && api.Complete(dev, done) != 0 && host.RxLength() > 0)
            api.Schedule(dev);
        return done;
    }

    private static long Allocate(Linux api, long dev, int index, long length) =>
        length is >= EthernetHeader and <= MaxFrame ? api.AllocateSkb(dev, index, (int)length) : 0;

    public void Transmit(long dev, long skb, int cpu, long parts)
    {
        var api = Api;
        // UP is -1. On SMP keep CPU 0 behind previously queued skbs.
        if (cpu > 0 || (cpu == 0 && api.Queued(dev) != 0))
        {
            api.Enqueue(dev, skb);
            api.QueueWork(dev);
            return;
        }
        Send(api, Host, dev, skb, parts);
    }

    public void Drain(long dev, long parts)
    {
        var api = Api;
        var host = Host;
        api.BhDisable();
        try
        {
            long skb;
            while ((skb = api.Dequeue(dev)) != 0)
                Send(api, host, dev, skb, parts);
        }
        finally { api.BhEnable(); }
    }

    private static void Send(Linux api, NetHost host, long dev, long skb, long parts)
    {
        int length = api.Length(skb);
        if ((uint)length <= MaxFrame && TrySend(api, host, dev, skb, parts, length))
            api.Sent(dev, length);
        else
            api.Dropped(dev);
        api.Consume(skb);
    }

    private static bool TrySend(Linux api, NetHost host, long dev, long skb, long parts, int length)
    {
        long data = api.Linear(skb);
        if (data != 0) return host.Send(data, length) == length;
        int count = api.Head(dev, skb);
        int i = 0;
        while (i < count && api.Fragment(dev, skb, i) != 0) i++;
        if (i == count && host.SendVector(parts, count + 1, length) == length) return true;
        // Nested fragment lists or inaccessible pages use the linear buffer.
        data = api.Copy(dev, skb);
        return data != 0 && host.Send(data, length) == length;
    }
}

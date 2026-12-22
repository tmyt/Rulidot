using Rulidot.Networking;
using Rulidot.Runtime.Execution;

namespace Rulidot.Host.Test;

public class NetDeviceBatchTests
{
    private sealed class Wire : INetworkDevice
    {
        public ReadOnlySpan<byte> MacAddress => [0x52, 0x54, 0, 1, 2, 3];
        public Action<byte[]> Deliver { get; private set; } = null!;
        public List<byte[]> Sent { get; } = [];
        public void Attach(Action<byte[]> deliver) => Deliver = deliver;
        public void Send(ReadOnlySpan<byte> frame) => Sent.Add(frame.ToArray());
        public void Dispose() { }
    }

    [Fact]
    public void TheDriverGetsOnlyItsMachinesNetworkOperations()
    {
        using var first = LinearMemory.Allocate(1);
        using var second = LinearMemory.Allocate(1);
        using var a = new Wire();
        using var b = new Wire();
        var left = new KernelHostServices();
        var right = new KernelHostServices();
        new NetDevice(a, () => first, _ => { }).RegisterServices(left);
        new NetDevice(b, () => second, _ => { }).RegisterServices(right);
        Assert.Null(left.For("rulidot_net", 1));
        Assert.Null(left.For("rulidot_input", 0));
        var resolveLeft = left.For("rulidot_net", 0);
        var resolveRight = right.For("rulidot_net", 0);
        Assert.NotNull(resolveLeft);
        Assert.NotNull(resolveRight);
        Assert.Throws<MissingMethodException>(() => resolveLeft(nameof(NetDevice.Close)));
        var sendLeft = Assert.IsType<Func<long, long, long>>(resolveLeft("Send"));
        var sendRight = Assert.IsType<Func<long, long, long>>(resolveRight("Send"));
        first.Write(64, [1, 2, 3]);
        second.Write(64, [4, 5, 6]);
        sendRight(64, 3);
        sendLeft(64, 3);
        Assert.Equal(new byte[] { 1, 2, 3 }, Assert.Single(a.Sent));
        Assert.Equal(new byte[] { 4, 5, 6 }, Assert.Single(b.Sent));
    }

    [Fact]
    public void BatchHonorsBudgetAndDropsWithoutReorderingNewArrivals()
    {
        using var memory = LinearMemory.Allocate(1);
        using var wire = new Wire();
        int irqs = 0;
        var net = new NetDevice(wire, () => memory, irq => { Assert.Equal(2, irq); irqs++; });
        Assert.Equal(0, net.Init(16));
        for (int i = 0; i < 65; i++) wire.Deliver(Enumerable.Repeat((byte)i, i + 14).ToArray());
        Assert.Equal(0, net.BeginBatch(64, 0));
        Assert.Equal(0, net.BeginBatch(64, 65));
        Assert.Equal(64, net.BeginBatch(64, 64));
        wire.Deliver(new byte[100]);
        Assert.Equal(0, net.BeginBatch(64, 1));
        Assert.Equal(-1, net.FillBatch(64, 63));
        for (ulong i = 0; i < 64; i++)
        {
            Assert.Equal(14 + i, memory.ReadU64(64 + 8 * i));
            memory.WriteU64(64 + 8 * i, i == 4 ? 0 : 1024 + 128 * i);
        }
        Assert.Equal(63, net.FillBatch(64, 64));
        for (ulong i = 0; i < 64; i++)
            Assert.True(memory.GetSpan(1024 + 128 * i, (int)i + 14).IndexOfAnyExcept((byte)(i == 4 ? 0 : i)) < 0);
        Assert.Equal(2, net.BeginBatch(64, 8));
        Assert.Equal(78UL, memory.ReadU64(64));
        Assert.Equal(100UL, memory.ReadU64(72));
        memory.WriteU64(64, 1024);
        memory.WriteU64(72, 1200);
        Assert.Equal(2, net.FillBatch(64, 2));
        Assert.Equal(64, memory.ReadU8(1024));
        Assert.Equal(0, net.BeginBatch(64, 1));
        Assert.Equal(65, net.FramesToGuest);
        // The first burst and the two arrivals while it was draining
        // shared one wakeup. An arrival after the drain must wake CPU 0.
        Assert.Equal(1, irqs);
        wire.Deliver([]);
        wire.Deliver(new byte[64]);
        Assert.Equal(2, irqs);
        Assert.Equal(64, net.RxLength());
    }

    [Fact]
    public void VectorRejectsInvalidLengthsAndReadsOnlyTheAdvertisedSlices()
    {
        using var memory = LinearMemory.Allocate(1);
        using var wire = new Wire();
        var net = new NetDevice(wire, () => memory, _ => { });
        net.Init(16);
        byte[] frame = Enumerable.Range(0, 257).Select(i => (byte)i).ToArray();
        memory.Write(601, frame.AsSpan(0, 54));
        memory.Write(3000, frame.AsSpan(54, 100));
        memory.Write(1500, frame.AsSpan(154));
        ulong[] parts = [601, 54, 3000, 100, 1500, 103];
        for (int i = 0; i < parts.Length; i++) memory.WriteU64((ulong)(64 + 8 * i), parts[i]);
        Assert.Equal(-1, net.SendVector(64, 19, 257));
        Assert.Equal(-1, net.SendVector(64, 3, 65550));
        Assert.Equal(-1, net.SendVector(64, 3, 256));
        Assert.Equal(-1, net.SendVector(64, 3, 258));
        Assert.Throws<WasmTrapException>(() => net.SendVector(65535, 3, 257));
        Assert.Empty(wire.Sent);
        Assert.Equal(257, net.SendVector(64, 3, 257));
        Assert.Equal(frame, Assert.Single(wire.Sent));
        Assert.Equal(1, net.FramesFromGuest);
    }
}

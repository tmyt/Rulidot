using System.Linq.Expressions;
using Rulidot.Kernel.Modules.Net;

namespace Rulidot.Kernel.Modules.Test;

public class RulidotNetDriverTests
{
    // Unexpected kernel operations fail the test, even when a callback has no result.
    private static RulidotNetDriver Bind(Dictionary<string, Delegate> callbacks, bool primary = true)
    {
        const string prefix = NetProvider.ImportModule + "_";
        NetProvider.CheckExports((symbol, type) =>
        {
            string key = symbol[prefix.Length..];
            if (callbacks.ContainsKey(key)) return;
            var invoke = type.GetMethod("Invoke")!;
            var failure = Expression.Throw(Expression.Constant(new InvalidOperationException(symbol)), invoke.ReturnType);
            callbacks.Add(key, Expression.Lambda(type, failure,
                invoke.GetParameters().Select(p => Expression.Parameter(p.ParameterType))).Compile());
        });
        var driver = NetProvider.Open();
        driver.BindExports(name => callbacks[name[prefix.Length..]]);
        if (primary) driver.BindHostServices(name => callbacks.TryGetValue(name, out var service) ? service : Unexpected(name));
        return driver;
    }

    private static Delegate Unexpected(string name) => name switch
    {
        "Init" => new Func<long, long>(_ => throw new InvalidOperationException(name)),
        "RxLength" => new Func<long>(() => throw new InvalidOperationException(name)),
        "BeginBatch" or "FillBatch" or "Send" => new Func<long, long, long>((_, _) => throw new InvalidOperationException(name)),
        "SendVector" => new Func<long, long, long, long>((_, _, _) => throw new InvalidOperationException(name)),
        _ => throw new MissingMethodException(name),
    };

    [Fact]
    public void WrongHostSignatureFailsWhenBinding()
    {
        var driver = NetProvider.Open();
        var error = Assert.Throws<InvalidOperationException>(() =>
            driver.BindHostServices(name => name == "Send" ? new Action(() => { }) : Unexpected(name)));
        Assert.Contains("rulidot_net.Send", error.Message);
    }

    [Fact]
    public void ServicesAreBoundOncePerInstanceAndReleasedAtClose()
    {
        var first = NetProvider.Open();
        var second = NetProvider.Open();
        int lookups = 0;
        first.BindHostServices(name =>
        {
            lookups++;
            return name == "Init" ? new Func<long, long>(_ => -1) : Unexpected(name);
        });
        Assert.Equal(6, lookups);
        Assert.Throws<InvalidOperationException>(() => second.Init(0, 1500));
        Assert.Equal(-19, first.Init(0, 1500));
        Assert.Equal(-19, first.Init(0, 1500));
        Assert.Equal(6, lookups);
        first.Close();
        Assert.Throws<InvalidOperationException>(() => first.Init(0, 1500));
    }

    [Fact]
    public void NoHostNetworkDoesNotAllocateAnEthernetDevice()
    {
        var driver = Bind(new() { ["Init"] = new Func<long, long>(_ => -1) });
        Assert.Equal(-19, driver.Init(128, 1500));
    }

    [Theory]
    [InlineData(-16, 0, "del,free")]
    [InlineData(0, -12, "irq,del,free")]
    [InlineData(0, 0, "")]
    public void FailedRegistrationUnwindsResourcesInReverseOrder(int irq, int register, string expected)
    {
        var released = new List<string>();
        var driver = Bind(new()
        {
            ["Init"] = new Func<long, long>(_ => 0),
            ["alloc"] = new Func<long>(() => 1),
            ["buffer"] = new Func<long, int, int>((_, size) => size == 65549 ? 0 : -1),
            ["configure"] = new Action<long, long, int, int>((_, mac, mtu, max) =>
            {
                Assert.Equal(32, mac);
                Assert.Equal(65517, max);
                Assert.Equal(max, mtu);
            }),
            ["add_napi"] = new Action<long>(_ => { }),
            ["carrier_off"] = new Action<long>(_ => { }),
            ["request"] = new Func<long, int>(_ => irq),
            ["register_dev"] = new Func<long, int>(_ => register),
            ["unrequest"] = new Action<long>(_ => released.Add("irq")),
            ["del_napi"] = new Action<long>(_ => released.Add("del")),
            ["release"] = new Action<long>(_ => released.Add("free")),
        });
        Assert.Equal(irq != 0 ? irq : register, driver.Init(32, 99999));
        Assert.Equal(expected, string.Join(',', released));
    }

    [Fact]
    public unsafe void PollChargesDropsToBudgetAndRechecksAfterCompletion()
    {
        var slots = new long[64];
        var received = new List<int>();
        int calls = 0, schedules = 0;
        var driver = Bind(new()
        {
            ["BeginBatch"] = new Func<long, long, long>((address, limit) =>
            {
                if (calls++ != 0) return 0;
                Assert.Equal(4, limit);
                slots[0] = 10; slots[1] = 80; slots[2] = 90; slots[3] = 65550;
                return 4;
            }),
            ["allocate_skb"] = new Func<long, int, int, long>((_, i, _) => i == 1 ? 1234 : 0),
            ["FillBatch"] = new Func<long, long, long>((_, n) =>
            {
                Assert.Equal(4, n);
                Assert.Equal([0L, 1234, 0, 0], slots[..4]);
                return 1;
            }),
            ["gro"] = new Action<long, int>((_, i) => received.Add(i)),
            ["rx_stats"] = new Action<long, int, int, int>((_, packets, bytes, dropped) =>
                Assert.Equal((1, 80, 3), (packets, bytes, dropped))),
            ["complete"] = new Func<long, int, int>((_, done) => done == 0 ? 1 : 0),
            ["RxLength"] = new Func<long>(() => 80),
            ["schedule"] = new Action<long>(_ => schedules++),
        });
        fixed (long* ptr = slots)
        {
            driver.Attach((nint)ptr, 512);
            Assert.Equal(0, driver.Poll(1, 0, 0));
            Assert.Equal(4, driver.Poll(1, 0, 4));
            Assert.Equal(0, schedules);
            Assert.Equal(0, driver.Poll(1, 0, 4));
            driver.Close();
        }
        Assert.Equal(1, schedules);
        Assert.Equal([1], received);
    }

    [Fact]
    public unsafe void PollSplitsLargeBudgetsAndReusesSlotsAfterDelivery()
    {
        var slots = new long[64];
        int batches = 0, delivered = 0;
        var driver = Bind(new()
        {
            ["BeginBatch"] = new Func<long, long, long>((_, limit) =>
            {
                Assert.Equal(batches * 64, delivered);
                Assert.Equal(batches++ == 0 ? 64 : 1, limit);
                Array.Fill(slots, 100L);
                return limit;
            }),
            ["allocate_skb"] = new Func<long, int, int, long>((_, i, len) => 1024 + i * len),
            ["FillBatch"] = new Func<long, long, long>((_, n) =>
            {
                for (int i = 0; i < n; i++) Assert.Equal(1024 + 100 * i, slots[i]);
                return n;
            }),
            ["gro"] = new Action<long, int>((_, i) => Assert.Equal(delivered++ % 64, i)),
            ["rx_stats"] = new Action<long, int, int, int>((_, packets, bytes, dropped) =>
                Assert.Equal((65, 6500, 0), (packets, bytes, dropped))),
        });
        fixed (long* ptr = slots)
        {
            driver.Attach((nint)ptr, 512);
            Assert.Equal(65, driver.Poll(1, 0, 65));
            driver.Close();
        }
        Assert.Equal(2, batches);
        Assert.Equal(65, delivered);
    }

    [Fact]
    public void SmpWorkDrainsInOrderAndFallsBackForAnUnmappedFragment()
    {
        var queue = new Queue<long>();
        var sent = new List<long>();
        int worker = 0;
        var driver = Bind(new()
        {
            ["queued"] = new Func<long, int>(_ => queue.Count),
            ["enqueue"] = new Action<long, long>((_, skb) => queue.Enqueue(skb)),
            ["queue_work"] = new Action<long>(_ => worker++),
            ["bh_disable"] = new Action(() => { }),
            ["dequeue"] = new Func<long, long>(_ => queue.TryDequeue(out long skb) ? skb : 0),
            ["bh_enable"] = new Action(() => { }),
            ["length"] = new Func<long, int>(_ => 1500),
            ["linear"] = new Func<long, long>(_ => 0),
            ["head"] = new Func<long, long, int>((_, _) => 2),
            ["fragment"] = new Func<long, long, int, int>((_, skb, i) => skb == 100 && i == 1 ? 0 : 1),
            ["SendVector"] = new Func<long, long, long, long>((parts, n, len) => { Assert.Equal(512, parts); Assert.Equal(3, n); return len; }),
            ["copy"] = new Func<long, long, long>((_, skb) => { Assert.Equal(100, skb); return 42; }),
            ["Send"] = new Func<long, long, long>((data, len) => { Assert.Equal(42, data); return len; }),
            ["sent"] = new Action<long, int>((_, length) => Assert.Equal(1500, length)),
            ["consume"] = new Action<long>(sent.Add),
        });
        var secondary = Bind(new()
        {
            ["enqueue"] = new Action<long, long>((_, skb) => queue.Enqueue(skb)),
            ["queue_work"] = new Action<long>(_ => worker++),
        }, primary: false);
        secondary.Transmit(1, 100, 1, 512);
        driver.Transmit(1, 200, 0, 512);
        Assert.Empty(sent);
        Assert.Equal(2, worker);
        driver.Drain(1, 512);
        Assert.Equal([100L, 200], sent);
    }
}

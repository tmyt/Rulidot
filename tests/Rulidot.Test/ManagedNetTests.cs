using Rulidot.Host;
using Rulidot.Networking;

namespace Rulidot.Test;

public class ManagedNetTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static async Task Run(LinuxMachine machine, string command)
    {
        var result = await machine.ExecuteAsync("sh", ["-ec", command], cancellationToken: Token);
        Assert.True(result.ExitCode == 0, result.StandardOutput + result.StandardError);
    }

    [Fact]
    public async Task WithoutAHostDeviceTheDriverDoesNotCreateEth0()
    {
        await using var machine = LinuxMachine.Create(new LinuxMachineOptions { MemoryMiB = 128 });
        await machine.StartAsync(Token);
        await Run(machine, "test ! -e /sys/class/net/eth0 && dmesg | grep -F 'rulidot-net: no host network'");
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task LinkCanRestartAndExchangePacketsAfterRestore(int cpus)
    {
        var options = new LinuxMachineOptions { Cpus = cpus, MemoryMiB = 128 };
        KernelSnapshot snapshot;
        using (var network = new NetStack())
        await using (var machine = LinuxMachine.Create(options with { Network = network }))
        {
            await machine.StartAsync(Token);
            Assert.True(machine.GuestCpuIsOfTheKernelsAssembly);
            await Run(machine, """
                grep -F 'rulidot-net' /proc/interrupts
                ip link set eth0 down
                ip link set eth0 up
                ping -c 1 -W 3 10.0.2.2
                """);
            Assert.Equal(cpus, machine.CpusStarted);
            snapshot = await machine.SnapshotAsync(new SnapshotOptions { Stop = true }, Token);
        }

        using var next = new NetStack();
        await using var restored = LinuxMachine.Create(options with { Network = next, Restore = snapshot });
        await restored.StartAsync(Token);
        // A second restore has the same guest addresses. Its binding and shutdown
        // must leave the first machine connected to its own host network.
        using (var otherNetwork = new NetStack())
        await using (var other = LinuxMachine.Create(options with { Network = otherNetwork, Restore = snapshot }))
        {
            await other.StartAsync(Token);
            await Ping(restored, next);
            await Ping(other, otherNetwork);
        }
        await Ping(restored, next);
    }

    private static async Task Ping(LinuxMachine machine, NetStack network)
    {
        var before = network.Statistics;
        await Run(machine, "ping -c 1 -W 3 10.0.2.2");
        Assert.True(network.Statistics.FramesFromGuest > before.FramesFromGuest);
        Assert.True(network.Statistics.FramesToGuest > before.FramesToGuest);
    }
}

using System.Buffers.Binary;
using Rulidot.Devices;
using Rulidot.Host;

namespace Rulidot.Test;

public class InputTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(1, true)]
    [InlineData(2, true)]
    [InlineData(1, false)]
    [InlineData(2, false)]
    public async Task GuestReadsTheKeyboardMouseAndTablet(int cpus, bool saved)
    {
        await using var machine = BootedMachine.CreateOrSkip(o => o with
        {
            EnableInput = true, Cpus = cpus, UseKernelAssembly = saved,
        });
        await machine.StartAsync(Token);
        var input = Assert.IsType<VirtualInput>(machine.Input);
        var devices = await machine.ExecuteAsync("cat", ["/proc/bus/input/devices"], cancellationToken: Token);
        Assert.Equal(0, devices.ExitCode);
        string[] names = ["Rulidot keyboard", "Rulidot mouse", "Rulidot tablet"];
        for (int slot = 0; slot < names.Length; slot++)
            Assert.Contains($"N: Name=\"{names[slot]}\"\nP: Phys=rulidot-input/input{slot}\n", devices.StandardOutput);
        Assert.False(input.Key(30, true));

        await ReadAsync(machine, 0, () => input.KeyboardOpen, () =>
        {
            Assert.True(input.Key(30, true));
            Assert.True(input.Key(30, false));
        }, [(1, 30, 1), (0, 0, 0), (1, 30, 0), (0, 0, 0)]);

        await ReadAsync(machine, 1, () => input.MouseOpen, () =>
        {
            Assert.True(input.Move(-17, 23));
            Assert.True(input.Wheel(-2));
            Assert.True(input.Button(0x110, true));
            Assert.True(input.Button(0x110, false));
        }, [(2, 0, -17), (2, 1, 23), (0, 0, 0), (2, 8, -2), (0, 0, 0),
            (1, 0x110, 1), (0, 0, 0), (1, 0x110, 0), (0, 0, 0)]);

        await ReadAsync(machine, 2, () => input.TabletOpen, () =>
        {
            Assert.True(input.MoveTo(0.25, 0.75));
            Assert.True(input.TabletButton(0x111, true));
            Assert.True(input.TabletButton(0x111, false));
            Assert.True(input.TabletWheel(1));
        }, [(3, 0, 8192), (3, 1, 24576), (0, 0, 0), (1, 0x111, 1), (0, 0, 0),
            (1, 0x111, 0), (0, 0, 0), (2, 8, 1), (0, 0, 0)]);
        Assert.Equal(cpus, machine.CpusStarted);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task RestoreRebindsInputWithoutRunningTheInitcall(int cpus)
    {
        using var data = new MemoryStream();
        await using (var machine = BootedMachine.CreateOrSkip(o => o with { EnableInput = true, Cpus = cpus }))
        {
            await machine.StartAsync(Token);
            var result = await machine.ExecuteAsync("sh", ["-c", "test -c /dev/input/event0"], cancellationToken: Token);
            Assert.Equal(0, result.ExitCode);
            var snapshot = await machine.SnapshotAsync(new SnapshotOptions { Stop = true }, Token);
            snapshot.WriteTo(data);
        }
        data.Position = 0;
        var saved = KernelSnapshot.ReadFrom(data);
        Assert.NotNull(saved.Devices.Input);
        await using (var mismatch = BootedMachine.CreateOrSkip(o => o with { Cpus = cpus, Restore = saved }))
        {
            var error = await Assert.ThrowsAsync<SnapshotException>(() => mismatch.StartAsync(Token));
            Assert.Contains("virtual input", error.Message);
        }
        await using var restored = BootedMachine.CreateOrSkip(o => o with { Cpus = cpus, EnableInput = true, Restore = saved });
        await restored.StartAsync(Token);
        var input = Assert.IsType<VirtualInput>(restored.Input);
        await ReadAsync(restored, 0, () => input.KeyboardOpen, () => Assert.True(input.Key(31, true)),
            [(1, 31, 1), (0, 0, 0)]);
        Assert.False(input.Key(31, false)); // last close released the key
    }

    // Read the guest's real 24-byte AArch64 input_event records, including SYN_REPORT.
    private static async Task ReadAsync(LinuxMachine machine, int slot, Func<bool> open, Action send,
        (ushort Type, ushort Code, int Value)[] expected)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Token);
        timeout.CancelAfter(BootedMachine.CommandTimeout);
        var read = machine.ExecuteAsync("dd", [$"if=/dev/input/event{slot}", "bs=24", $"count={expected.Length}"],
            cancellationToken: timeout.Token);
        while (!open() && !read.IsCompleted) await Task.Delay(5, timeout.Token);
        if (open()) send();
        var result = await read;
        Assert.True(result.ExitCode == 0, result.StandardError);
        Assert.Equal(24 * expected.Length, result.StandardOutputBytes.Length);
        for (int i = 0; i < expected.Length; i++)
        {
            var bytes = result.StandardOutputBytes.AsSpan(i * 24 + 16);
            Assert.Equal(expected[i], (BinaryPrimitives.ReadUInt16LittleEndian(bytes),
                BinaryPrimitives.ReadUInt16LittleEndian(bytes[2..]), BinaryPrimitives.ReadInt32LittleEndian(bytes[4..])));
        }
        while (open()) await Task.Delay(5, timeout.Token);
    }
}

using System.Buffers.Binary;
using Rulidot.Devices;
using Rulidot.Host;
using Rulidot.Runtime.Execution;

namespace Rulidot.Host.Test;

public class VirtualInputTests
{
    [Fact]
    public void EvdevReportsHaveTheLinuxDeviceNumbersSignedValuesAndSyncBoundaries()
    {
        using var memory = LinearMemory.Allocate(1);
        var interrupts = new List<int>();
        var input = new VirtualInput(() => memory, interrupts.Add);
        Assert.False(input.Key(30, true));
        input.State(7);
        Assert.True(input.Key(30, true));
        Assert.True(input.Key(30, true)); // no autorepeat
        Assert.True(input.Move(-7, 8));
        Assert.True(input.MoveTo(.5, 1.1));
        Assert.True(input.Button(0x110, true));
        Assert.True(input.TabletWheel(-1));
        Assert.Equal([5, 5, 5, 5, 5], interrupts);
        Assert.Equal(2, input.Read(0, 2));
        Assert.Equal((0, 1, 30, 1), Event(0));
        Assert.Equal((0, 0, 0, 0), Event(1));
        Assert.Equal(10, input.Read(0, 64));
        Assert.Equal((1, 2, 0, -7), Event(0));
        Assert.Equal((1, 2, 1, 8), Event(1));
        Assert.Equal((1, 0, 0, 0), Event(2));
        Assert.Equal((2, 3, 0, 16384), Event(3));
        Assert.Equal((2, 3, 1, 32767), Event(4));
        Assert.Equal((1, 1, 0x110, 1), Event(6));
        Assert.Equal((2, 2, 8, -1), Event(8));
        input.State(6);
        Assert.False(input.KeyboardOpen);
        Assert.True(input.MouseOpen);
        Assert.Equal(2, input.Read(0, 64));
        Assert.Equal((0, 1, 30, 0), Event(0));
        input.ReleaseAll();
        Assert.Equal(2, input.Read(0, 64));
        Assert.Equal((1, 1, 0x110, 0), Event(0));
        input.Close();
        Assert.False(input.Wheel(1));
        Assert.False(input.TabletButton(0x111, true));

        (int, int, int, int) Event(int index)
        {
            var bytes = memory.GetSpan((ulong)index * 12, 12);
            Assert.Equal(0, BinaryPrimitives.ReadUInt16LittleEndian(bytes[6..]));
            return (BinaryPrimitives.ReadUInt16LittleEndian(bytes), BinaryPrimitives.ReadUInt16LittleEndian(bytes[2..]),
                BinaryPrimitives.ReadUInt16LittleEndian(bytes[4..]), BinaryPrimitives.ReadInt32LittleEndian(bytes[8..]));
        }
    }

    [Fact]
    public void QueuePressureCannotKeepAKeyHeldAfterRestore()
    {
        using var memory = LinearMemory.Allocate(1);
        var before = new VirtualInput(() => memory, _ => { });
        before.State(3);
        Assert.True(before.Key(42, true));
        for (int i = 0; i < 5000; i++) before.Move(1, 2);
        Assert.False(before.Move(1, 2));
        var state = before.SaveState();
        Assert.Equal([42], state.Keys);

        var restored = new VirtualInput(() => memory, _ => { });
        restored.RestoreState(state);
        Assert.True(restored.KeyboardOpen);
        Assert.False(restored.Key(42, false));
        var after = restored.SaveState();
        Assert.Empty(after.Keys);
        Assert.True(after.Queue.Length <= 4096 * 4);
        Assert.Equal([0, 1, 42, 0, 0, 0, 0, 0], after.Queue[^8..]);
        Assert.Throws<SnapshotException>(() => restored.RestoreState(state with { Mask = 8 }));
        Assert.Throws<SnapshotException>(() => restored.RestoreState(state with { Keys = [-1] }));
        Assert.Throws<SnapshotException>(() => restored.RestoreState(state with { Queue = [3, 0, 0, 0] }));
    }
}

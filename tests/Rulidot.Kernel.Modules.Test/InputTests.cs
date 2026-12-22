using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.InteropServices;
using Rulidot.Kernel.Modules.Input;

namespace Rulidot.Kernel.Modules.Test;

public class InputTests
{
    public class Driver : IInputDriver
    {
        public void Configure(InputSetup devices) { }
        public int Change(int mask, int slot, bool open) => mask;
        public void Interrupt(InputEvents events) { }
    }

    [Fact]
    public void LinkerSelectsOneInputDriverEvenWithoutInitOrProcfsHooks()
    {
        // Isolate the libraries from this test assembly's intentionally invalid procfs hooks.
        static Assembly Library(string name, Type parent)
        {
            var assembly = AssemblyBuilder.DefineDynamicAssembly(new AssemblyName(name), AssemblyBuilderAccess.Run);
            var type = assembly.DefineDynamicModule(name).DefineType(name, TypeAttributes.Public, parent);
            type.SetCustomAttribute(new CustomAttributeBuilder(typeof(KernelInputAttribute).GetConstructor([])!, []));
            type.CreateType();
            return assembly;
        }

        var first = Library("FirstDriver", typeof(Driver));
        var catalog = new ModuleCatalog([first]);
        Assert.Equal(first.GetType("FirstDriver"), catalog.InputDriver);
        Assert.Empty(catalog.Entries);
        var duplicate = Assert.Throws<InvalidDataException>(() => new ModuleCatalog([first, Library("SecondDriver", typeof(Driver))]));
        Assert.Contains("Multiple input drivers", duplicate.Message);
        var invalid = Assert.Throws<InvalidDataException>(() => new ModuleCatalog([Library("InvalidDriver", typeof(object))]));
        Assert.Contains("IInputDriver", invalid.Message);
    }

    private sealed class Linux
    {
        public readonly List<string> Calls = [];
        public readonly List<(int Slot, int Type, int Code)> Capabilities = [];
        public readonly List<(int Slot, int Axis, int Low, int High)> Axes = [];
        public readonly List<(int Slot, int Type, int Code, int Value)> Events = [];
        public readonly Queue<int> Counts = new();
        public int FailSlot = -1;

        public Delegate Export(string name) => name switch
        {
            "rulidot_input_create" => new Func<int, int, int, long>((slot, vendor, product) =>
            {
                Calls.Add($"create {slot} {vendor:x} {product}");
                return 128 * (slot + 1);
            }),
            "rulidot_input_irq" => new Func<int, int>(on => { Calls.Add($"irq {on}"); return 0; }),
            "rulidot_input_capability" => new Action<int, int, int>((s, t, c) => Capabilities.Add((s, t, c))),
            "rulidot_input_absolute" => new Action<int, int, int, int>((s, a, l, h) => Axes.Add((s, a, l, h))),
            "rulidot_input_register" => new Func<int, int>(slot => { Calls.Add($"register {slot}"); return FailSlot == slot ? -16 : 0; }),
            "rulidot_input_drop" => new Action<int, int>((s, registered) => Calls.Add($"drop {s} {registered}")),
            "rulidot_input_read" => new Func<long>(() => Counts.Dequeue()),
            "rulidot_input_report" => new Action<int, int, int, int>((s, t, c, v) => Events.Add((s, t, c, v))),
            _ => throw new ArgumentException(name),
        };
    }

    [Fact]
    public void NoInputSkipsAllLinuxCalls()
    {
        var input = InputProvider.Open();
        Assert.Equal(-19, input.Init(-19));
        input.Close();
    }

    [Fact]
    public unsafe void StandardDriverSetsUpThreeSeparateEvdevDevices()
    {
        byte* memory = stackalloc byte[512];
        var linux = new Linux();
        var input = InputProvider.Open();
        input.BindExports(linux.Export);
        input.Attach((nint)memory, 512);
        Assert.Equal(0, input.Init(0));
        Assert.Equal(["create 0 6b77 1", "create 1 6b77 2", "create 2 6b77 3", "irq 1",
            "register 0", "register 1", "register 2"], linux.Calls);
        Assert.Equal("Rulidot keyboard", Marshal.PtrToStringUTF8((nint)(memory + 128)));
        Assert.Equal("Rulidot mouse", Marshal.PtrToStringUTF8((nint)(memory + 256)));
        Assert.Equal("Rulidot tablet", Marshal.PtrToStringUTF8((nint)(memory + 384)));
        for (int slot = 0; slot < 3; slot++)
            Assert.Equal($"rulidot-input/input{slot}", Marshal.PtrToStringUTF8((nint)(memory + 192 + slot * 128)));
        Assert.Equal(255, linux.Capabilities.Count(x => x.Slot == 0));
        Assert.Contains((0, 1, 1), linux.Capabilities);
        Assert.Contains((0, 1, 255), linux.Capabilities);
        Assert.Contains((1, 2, 0), linux.Capabilities);
        Assert.Contains((2, 1, 0x110), linux.Capabilities);
        Assert.Contains((2, 2, 8), linux.Capabilities);
        Assert.Equal([(2, 0, 0, 32767), (2, 1, 0, 32767)], linux.Axes);
        Assert.Equal(5, input.Change(1, 2, 1));
        Assert.Equal(4, input.Change(5, 0, 0));
        Assert.Equal(4, input.Change(4, 3, 1));
        input.Close();
    }

    [Fact]
    public unsafe void AFailedRegistrationUnwindsTheIrqAndAllDeviceReferences()
    {
        byte* memory = stackalloc byte[512];
        var linux = new Linux { FailSlot = 1 };
        var input = InputProvider.Open();
        input.BindExports(linux.Export);
        input.Attach((nint)memory, 512);
        Assert.Equal(-16, input.Init(0));
        Assert.Equal(["irq 0", "drop 2 0", "drop 1 0", "drop 0 1"], linux.Calls.TakeLast(4));
    }

    [Fact]
    public unsafe void InterruptAfterRestoreDrainsFullBatchesAndIgnoresBadSlots()
    {
        var linux = new Linux();
        var input = InputProvider.Open();
        var events = stackalloc InputEvent[64];
        Assert.Equal(12, sizeof(InputEvent));
        for (int i = 0; i < 64; i++) events[i] = new(1, 2, 0, -i);
        events[1] = new(3, 1, 30, 1);
        input.BindExports(linux.Export);
        input.Attach((nint)events, 64 * 12);
        linux.Counts.Enqueue(64);
        linux.Counts.Enqueue(1);
        input.Interrupt(0); // no Init on restore
        Assert.Empty(linux.Counts);
        Assert.Equal(64, linux.Events.Count);
        Assert.Equal((1, 2, 0, -63), linux.Events[^2]);
        Assert.Equal((1, 2, 0, 0), linux.Events[^1]);
        linux.Counts.Enqueue(65);
        input.Interrupt(0);
        Assert.Equal(64, linux.Events.Count);
    }
}

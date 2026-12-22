// SPDX-License-Identifier: GPL-2.0-only
using System.Text;

[assembly: System.Reflection.AssemblyMetadata("Rulidot.ImportProvider", "rulidot_input=Rulidot.Kernel.Modules.Input.InputProvider")]

namespace Rulidot.Kernel.Modules.Input;

/// <summary>The provider for both the standard saved kernel and startup compilation.</summary>
public static class InputProvider
{
    public const string SourceHash = ModuleSources.SourceHash;
    public const string ImportModule = "rulidot_input";
    public static bool IsSupported => true;
    public static string Unsupported => "";
    public static InputImports Open() => new(new RulidotInputDriver());
}

/// <summary>
/// Linux owns all long-lived device state. Bind the exports lazily on the CPU that services
/// input, including on the first interrupt after restore when there has been no Init call.
/// </summary>
public sealed class InputImports(IInputDriver driver)
{
    private nint _memory;
    private ulong _size;
    private Func<string, Delegate>? _exports;
    private InputBindings? _linux;

    public IReadOnlyDictionary<string, Delegate> Imports => new Dictionary<string, Delegate>
    {
        [nameof(Init)] = new Func<long, int>(Init),
        [nameof(Change)] = new Func<int, int, int, int>(Change),
        [nameof(Interrupt)] = new Action<long>(Interrupt),
        [nameof(Option)] = new Func<long, long, int>(Option),
        [nameof(Text)] = new Func<int, int, long, long, int>(Text),
        [nameof(Close)] = new Action(Close),
    };

    public void Attach(nint memory, ulong size)
    {
        _memory = memory;
        _size = size;
    }

    public void BindExports(Func<string, Delegate> exports) => _exports = exports;
    public int Option(long address, long size) => 0;
    public int Text(int kind, int index, long address, long size) => -1;

    public void Close()
    {
        _linux = null;
        _exports = null;
        Attach(0, 0);
    }

    private InputBindings Linux => _linux ??= new InputBindings(_exports!, _memory, _size);

    public int Init(long available)
    {
        if (available < 0) return -19; // ENODEV, the host offers no input
        return Linux.Register(driver);
    }

    public int Change(int mask, int slot, int open)
    {
        if ((uint)slot >= InputBindings.Slots) return mask;
        try
        {
            return driver.Change(mask, slot, open != 0) & ((1 << InputBindings.Slots) - 1);
        }
        catch (Exception)
        {
            return mask;
        }
    }

    public void Interrupt(long address)
    {
        var events = new InputEvents(Linux, address);
        try
        {
            driver.Interrupt(events);
        }
        catch (Exception)
        {
            // Never unwind a managed driver exception through Linux's interrupt handler.
        }
    }
}

/// <summary>The typed exports in drivers/input/rulidot_input.c, bound to this Wasm instance.</summary>
internal sealed class InputBindings(Func<string, Delegate> export, nint memory, ulong size)
{
    internal const int Slots = 3;
    private readonly Func<int, int> _irq = (Func<int, int>)export("rulidot_input_irq");
    private readonly Func<int, int, int, long> _create = (Func<int, int, int, long>)export("rulidot_input_create");
    internal readonly Action<int, int, int> Capability = (Action<int, int, int>)export("rulidot_input_capability");
    internal readonly Action<int, int, int, int> Absolute = (Action<int, int, int, int>)export("rulidot_input_absolute");
    private readonly Func<int, int> _register = (Func<int, int>)export("rulidot_input_register");
    private readonly Action<int, int> _drop = (Action<int, int>)export("rulidot_input_drop");
    internal readonly Func<long> Read = (Func<long>)export("rulidot_input_read");
    internal readonly Action<int, int, int, int> Report = (Action<int, int, int, int>)export("rulidot_input_report");

    internal unsafe Span<byte> Buffer(long address, int length)
    {
        if (memory == 0 || (ulong)address > size || size - (ulong)address < (uint)length)
            throw new InvalidOperationException("Input buffer outside kernel memory");
        return new Span<byte>((byte*)memory + address, length);
    }

    private int _allocated;

    internal void Allocate(int slot, string name, string path, ushort vendor, ushort product)
    {
        if ((uint)slot >= Slots || (_allocated & (1 << slot)) != 0)
            throw new ArgumentException("Invalid or duplicate input slot", nameof(slot));
        long address = _create(slot, vendor, product);
        if (address == 0) throw new OutOfMemoryException();
        _allocated |= 1 << slot;
        Write(Buffer(address, 64), name);
        Write(Buffer(address + 64, 64), path);

        static void Write(Span<byte> buffer, string value)
        {
            if (string.IsNullOrEmpty(value) || value.Contains('\0')) throw new ArgumentException("Invalid input device name");
            int bytes = Encoding.UTF8.GetBytes(value, buffer[..^1]);
            buffer[bytes] = 0;
        }
    }

    internal int Register(IInputDriver driver)
    {
        bool irq = false, complete = false;
        int registered = 0;
        try
        {
            driver.Configure(new InputSetup(this));
            if (_allocated == 0) return -22;
            int result = _irq(1);
            if (result != 0) return result;
            irq = true;
            for (int i = 0; i < Slots; i++)
            {
                if ((_allocated & (1 << i)) == 0) continue;
                result = _register(i);
                if (result != 0) return result;
                registered |= 1 << i;
            }
            complete = true;
            return 0;
        }
        catch (OutOfMemoryException) { return -12; }
        catch (ArgumentException) { return -22; }
        catch (Exception) { return -5; }
        finally
        {
            if (!complete)
            {
                if (irq) _irq(0);
                for (int i = Slots - 1; i >= 0; i--)
                    if ((_allocated & (1 << i)) != 0) _drop(i, (registered >> i) & 1);
                _allocated = 0;
            }
        }
    }
}

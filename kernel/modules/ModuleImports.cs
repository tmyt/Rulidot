// SPDX-License-Identifier: GPL-2.0-only
using System.Text;

namespace Rulidot.Kernel.Modules;

/// <summary>One instance per CPU. The module linker supplies the calls and the lifecycle exports.</summary>
public sealed unsafe class ModuleImports(string?[] names, KernelCallback[] callbacks)
{
    public const int Capacity = 512;

    private byte* _memory;
    private ulong _size;

    public void Attach(nint memory, ulong size)
    {
        _memory = (byte*)memory;
        _size = size;
    }

    private Span<byte> Buffer(long address)
    {
        if (_memory == null || (ulong)address > _size || _size - (ulong)address < Capacity)
            throw new InvalidOperationException("Module buffer outside kernel memory");
        return new Span<byte>(_memory + address, Capacity);
    }

    public int Option(long address, long size) => 0;

    public int Text(int kind, int index, long address, long size)
    {
        if (kind != 0 || index != 0) return -1;
        ReadOnlySpan<byte> description = "C# kernel modules\0"u8;
        description.CopyTo(Buffer(address));
        return description.Length - 1;
    }

    public void Close() => Attach(0, 0);

    public void Name(int index, long address)
    {
        var buffer = Buffer(address);
        int length = Encoding.UTF8.GetBytes(names[index]!, buffer);
        buffer[length] = 0;
    }

    public int Invoke(int index, long address, long time)
    {
        var buffer = Buffer(address);
        // A short write with an erroneous count must never disclose the kernel stack.
        buffer.Clear();
        try
        {
            bool init = names[index] is null;
            // printk needs a trailing zero. A seq_file takes an explicit count.
            var output = init ? buffer[..^1] : buffer;
            int count = callbacks[index](output, time);
            if (count < -4095 || count > output.Length) return -5; // EIO
            if (init && count > 0)
            {
                if (buffer[..count].Contains((byte)0)) return -5;
                buffer[count] = 0;
            }
            return count;
        }
        catch (Exception)
        {
            // No managed exception may unwind through a Linux callback.
            return -5;
        }
    }
}

// SPDX-License-Identifier: GPL-2.0-only
using System.Runtime.InteropServices;
using Rulidot.Kernel.Modules.Input;

namespace Rulidot.Kernel.Modules;

/// <summary>Select a public, parameterless implementation of IInputDriver when linking a library.</summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class KernelInputAttribute : Attribute;

/// <summary>
/// A synchronous driver for the host's virtual input slots. Linux serializes all three callbacks
/// on CPU 0. Keep the driver stateless. A snapshot restores Linux memory, including the open
/// mask, and creates a new driver without running Configure again.
/// </summary>
public interface IInputDriver
{
    /// <summary>Describe the devices before Linux publishes any of them.</summary>
    void Configure(InputSetup devices);

    /// <summary>Return the new host mask on the first open or last close of a device.</summary>
    int Change(int mask, int slot, bool open);

    /// <summary>Drain the host queue and report events to evdev. This runs in interrupt context.</summary>
    void Interrupt(InputEvents events);
}

/// <summary>Device registration is available only during Configure.</summary>
public readonly ref struct InputSetup
{
    private readonly InputBindings _linux;
    internal InputSetup(InputBindings linux) => _linux = linux;

    /// <summary>Reserve a host slot (0 keyboard, 1 relative mouse, 2 tablet).</summary>
    public InputDevice Create(int slot, string name, string physicalPath, ushort vendor, ushort product)
    {
        _linux.Allocate(slot, name, physicalPath, vendor, product);
        return new InputDevice(_linux, slot);
    }
}

/// <summary>Linux input capabilities. Codes use the UAPI input-event-codes.h values.</summary>
public readonly ref struct InputDevice
{
    private readonly InputBindings _linux;
    private readonly int _slot;

    internal InputDevice(InputBindings linux, int slot)
    {
        _linux = linux;
        _slot = slot;
    }

    public void Key(int code)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan((uint)code, 0x2ffu);
        _linux.Capability(_slot, 1, code);
    }

    public void Relative(int axis)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan((uint)axis, 0x0fu);
        _linux.Capability(_slot, 2, axis);
    }

    public void Absolute(int axis, int minimum, int maximum)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan((uint)axis, 0x3fu);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(minimum, maximum);
        _linux.Absolute(_slot, axis, minimum, maximum);
    }
}

/// <summary>The host's 12-byte event format. A report ends in EV_SYN / SYN_REPORT.</summary>
[StructLayout(LayoutKind.Sequential)]
public readonly struct InputEvent(ushort slot, ushort type, ushort code, int value)
{
    public readonly ushort Slot = slot;
    public readonly ushort Type = type;
    public readonly ushort Code = code;
    private readonly ushort _reserved = 0;
    public readonly int Value = value;
}

/// <summary>Access to the current input interrupt. The kernel owns the event buffer.</summary>
public readonly ref struct InputEvents
{
    private readonly InputBindings _linux;
    private readonly long _address;
    public const int BatchSize = 64;

    internal InputEvents(InputBindings linux, long address)
    {
        _linux = linux;
        _address = address;
    }

    /// <summary>Up to 64 events, valid until the next Read or the end of this interrupt.</summary>
    public ReadOnlySpan<InputEvent> Read()
    {
        long count = _linux.Read();
        if ((ulong)count > BatchSize) return [];
        return MemoryMarshal.Cast<byte, InputEvent>(_linux.Buffer(_address, (int)count * 12));
    }

    /// <summary>Report a single Linux input event. Include the synchronization event.</summary>
    public void Report(InputEvent e)
    {
        if (e.Slot < InputBindings.Slots) _linux.Report(e.Slot, e.Type, e.Code, e.Value);
    }
}

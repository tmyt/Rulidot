// Based on unkernel's kwinput host implementation in js/core/input.ts (MIT, Copyright 2026 Pooya Parsa).
using System.Buffers.Binary;
using Rulidot.Host;
using Rulidot.Runtime.Execution;

namespace Rulidot.Devices;

/// <summary>
/// A virtual keyboard, relative mouse and absolute pointer. Events go to Linux evdev readers
/// in this machine only. Calls are thread safe. A false return means the event was not queued.
/// </summary>
public sealed class VirtualInput
{
    private const int Keyboard = 0, Mouse = 1, Tablet = 2;
    private const int KeyEvent = 1, Relative = 2, Absolute = 3, RelWheel = 8;
    private const int Capacity = 4096, Irq = 5;
    private readonly record struct Event(int Device, int Type, int Code, int Value);
    private readonly Queue<Event> _queue = new();
    private readonly HashSet<int>[] _held = [[], [], []];
    private readonly Func<LinearMemory> _memory;
    private readonly Action<int> _raise;
    private int _mask;
    private int _x = -1, _y = -1;
    private bool _closed;

    internal VirtualInput(Func<LinearMemory> memory, Action<int> raise)
    {
        _memory = memory;
        _raise = raise;
    }

    /// <summary>Whether a guest program has the keyboard open.</summary>
    public bool KeyboardOpen => (Volatile.Read(ref _mask) & 1) != 0;
    /// <summary>Whether a guest program has the relative mouse open.</summary>
    public bool MouseOpen => (Volatile.Read(ref _mask) & 2) != 0;
    /// <summary>Whether a guest program has the absolute pointer open.</summary>
    public bool TabletOpen => (Volatile.Read(ref _mask) & 4) != 0;

    /// <summary>Press or release a Linux key code from 1 to 255, e.g. KEY_A is 30.</summary>
    public bool Key(int code, bool down) => Press(Keyboard, code, down);
    /// <summary>Press or release a mouse button (0x110 left, 0x111 right, 0x112 middle).</summary>
    public bool Button(int code, bool down) => Press(Mouse, code, down);
    /// <summary>Press or release a tablet button, with the same codes as Button.</summary>
    public bool TabletButton(int code, bool down) => Press(Tablet, code, down);

    // Keep room for a release and SYN_REPORT for every key down, even under a flood of motion.
    private bool HasRoom(int count) => _queue.Count + count + 2 * (_held[0].Count + _held[1].Count + _held[2].Count) <= Capacity;

    private static bool ValidCode(int device, int code)
        => device == Keyboard ? code is >= 1 and <= 255 : code is >= 0x110 and <= 0x112;

    private bool Press(int device, int code, bool down)
    {
        if (!ValidCode(device, code)) throw new ArgumentOutOfRangeException(nameof(code));
        lock (_queue)
        {
            if (_closed) return false;
            if (down)
            {
                if ((_mask & (1 << device)) == 0) return false;
                if (_held[device].Contains(code)) return true;
                if (!HasRoom(4)) return false;
                _held[device].Add(code);
            }
            else if (!_held[device].Remove(code)) return false;
            _queue.Enqueue(new(device, KeyEvent, code, down ? 1 : 0));
            Sync(device);
            return true;
        }
    }

    /// <summary>Move the relative mouse by signed pixel deltas.</summary>
    public bool Move(int dx, int dy)
    {
        lock (_queue)
        {
            if (!MouseOpen || !HasRoom(3)) return false;
            if (dx != 0) _queue.Enqueue(new(Mouse, Relative, 0, dx));
            if (dy != 0) _queue.Enqueue(new(Mouse, Relative, 1, dy));
            if (dx != 0 || dy != 0) Sync(Mouse);
            return true;
        }
    }

    /// <summary>Move the tablet to normalized coordinates, clamped to 0..1 from the top left.</summary>
    public bool MoveTo(double x, double y)
    {
        static int Position(double coordinate) => (int)Math.Clamp(coordinate * 32768, 0, 32767);
        if (!double.IsFinite(x) || !double.IsFinite(y)) throw new ArgumentException("Expected finite coordinates");
        lock (_queue)
        {
            if (!TabletOpen || !HasRoom(3)) return false;
            int ax = Position(x), ay = Position(y);
            if (_x != ax) _queue.Enqueue(new(Tablet, Absolute, 0, ax));
            if (_y != ay) _queue.Enqueue(new(Tablet, Absolute, 1, ay));
            if (_x != ax || _y != ay) Sync(Tablet);
            (_x, _y) = (ax, ay);
            return true;
        }
    }

    /// <summary>Scroll the relative mouse wheel. Positive clicks scroll up.</summary>
    public bool Wheel(int clicks) => Scroll(Mouse, clicks);
    /// <summary>Scroll the tablet wheel. Positive clicks scroll up.</summary>
    public bool TabletWheel(int clicks) => Scroll(Tablet, clicks);

    private bool Scroll(int device, int clicks)
    {
        lock (_queue)
        {
            if ((_mask & (1 << device)) == 0 || !HasRoom(2)) return false;
            if (clicks == 0) return true;
            _queue.Enqueue(new(device, Relative, RelWheel, clicks));
            Sync(device);
            return true;
        }
    }

    private void Sync(int device)
    {
        _queue.Enqueue(new(device, 0, 0, 0));
        _raise(Irq);
    }

    /// <summary>Release all held keys and buttons, for example when a window loses focus.</summary>
    public void ReleaseAll()
    {
        lock (_queue)
            for (int i = 0; i < _held.Length; i++) Release(i);
    }

    private void Release(int device)
    {
        foreach (int code in _held[device])
        {
            _queue.Enqueue(new(device, KeyEvent, code, 0));
            Sync(device);
        }
        _held[device].Clear();
    }

    internal void State(int mask)
    {
        lock (_queue)
        {
            if (_closed) return;
            int closed = _mask & ~mask;
            Volatile.Write(ref _mask, mask);
            for (int i = 0; i < _held.Length; i++)
                if ((closed & (1 << i)) != 0) Release(i);
            if ((closed & (1 << Tablet)) != 0) _x = _y = -1;
        }
    }

    // The IRQ handler copies at most one batch per call. No host thread writes guest memory.
    internal long Read(long address, long max)
    {
        lock (_queue)
        {
            if (max <= 0 || _queue.Count == 0) return 0;
            int count = (int)Math.Min(max, _queue.Count);
            var bytes = _memory().GetSpan((ulong)address, count * 12);
            for (int i = 0; i < count; i++)
            {
                var e = _queue.Dequeue();
                BinaryPrimitives.WriteUInt16LittleEndian(bytes, (ushort)e.Device);
                BinaryPrimitives.WriteUInt16LittleEndian(bytes[2..], (ushort)e.Type);
                BinaryPrimitives.WriteUInt16LittleEndian(bytes[4..], (ushort)e.Code);
                BinaryPrimitives.WriteUInt16LittleEndian(bytes[6..], 0);
                BinaryPrimitives.WriteInt32LittleEndian(bytes[8..], e.Value);
                bytes = bytes[12..];
            }
            return count;
        }
    }

    internal InputSnapshot SaveState()
    {
        lock (_queue)
        {
            int[] pending = new int[_queue.Count * 4];
            int at = 0;
            foreach (var e in _queue)
            {
                pending[at++] = e.Device;
                pending[at++] = e.Type;
                pending[at++] = e.Code;
                pending[at++] = e.Value;
            }
            return new InputSnapshot(_mask, [.. _held[0]], [.. _held[1]], [.. _held[2]], pending);
        }
    }

    internal void RestoreState(InputSnapshot state)
    {
        lock (_queue)
        {
            var q = state.Queue;
            if ((uint)state.Mask > 7 || q.Length % 4 != 0 || q.Length > 4 * Capacity ||
                state.Keys.Length > 255 || state.Buttons.Length > 3 || state.TabletButtons.Length > 3 ||
                state.Keys.Any(k => !ValidCode(Keyboard, k)) || state.Buttons.Any(k => !ValidCode(Mouse, k)) ||
                state.TabletButtons.Any(k => !ValidCode(Tablet, k)))
                throw new SnapshotException("snapshot: invalid virtual input state");
            for (int i = 0; i < q.Length; i += 4)
                if ((uint)q[i] > Tablet || (uint)q[i + 1] > Absolute || (uint)q[i + 2] > ushort.MaxValue)
                    throw new SnapshotException("snapshot: invalid virtual input event");
            _held[0].UnionWith(state.Keys);
            _held[1].UnionWith(state.Buttons);
            _held[2].UnionWith(state.TabletButtons);
            if (!HasRoom(q.Length / 4)) throw new SnapshotException("snapshot: virtual input queue overflow");
            for (int i = 0; i < q.Length; i += 4)
                _queue.Enqueue(new(q[i], q[i + 1], q[i + 2], q[i + 3]));
            Volatile.Write(ref _mask, state.Mask);
            // The old host's keys are no longer held. Preserve pending presses before releasing them.
            ReleaseAll();
            if (_queue.Count != 0) _raise(Irq);
        }
    }

    internal void Close()
    {
        lock (_queue)
        {
            _closed = true;
            Volatile.Write(ref _mask, 0);
            foreach (var held in _held) held.Clear();
            _queue.Clear();
        }
    }
}

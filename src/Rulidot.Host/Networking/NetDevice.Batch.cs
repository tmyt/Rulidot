using System.Runtime.InteropServices;

namespace Rulidot.Networking;

internal sealed partial class NetDevice
{
    private const int MaxBatch = 64, MaxParts = 18, MaxFrame = 14 + 65535;

    // Only CPU 0 consumes the queue. The producer threads never touch the detached batch.
    private byte[][]? _batch;
    private int _pending;

    // The slots are Wasm64 words. The kernel replaces lengths with skb payload addresses.
    public long BeginBatch(long slots, long limit)
    {
        if (limit is <= 0 or > MaxBatch || _pending != 0) return 0;
        var lengths = MemoryMarshal.Cast<byte, ulong>(_memory().GetSpan((ulong)slots, (int)limit * 8));
        var frames = _batch ??= new byte[MaxBatch][];
        int n;
        lock (_lock)
        {
            n = Math.Min(_rx.Count, lengths.Length);
            for (int i = 0; i < n; i++) frames[i] = _rx.Dequeue();
        }
        for (int i = 0; i < n; i++) lengths[i] = (ulong)frames[i].Length;
        _pending = n;
        return n;
    }

    public long FillBatch(long slots, long count)
    {
        if (count != _pending || count == 0) return -1;
        var memory = _memory();
        var targets = MemoryMarshal.Cast<byte, ulong>(memory.GetSpan((ulong)slots, _pending * 8));
        int received = 0;
        for (int i = 0; i < targets.Length; i++)
        {
            var frame = _batch![i];
            _batch[i] = null!;
            ulong destination = targets[i];
            if (destination == 0) continue; // rejected length or napi_alloc_skb failed
            memory.Write(destination, frame);
            received++;
        }
        _pending = 0;
        Interlocked.Add(ref FramesToGuest, received);
        return received;
    }

    // Read pairs of (address, length) synchronously, while Linux still owns all the pages.
    // Linear frames use Send as before. Never pass a guest pointer to the asynchronous backend.
    public long SendVector(long parts, long count, long length)
    {
        if (count is <= 0 or > MaxParts || length is < 14 or > MaxFrame) return -1;
        var memory = _memory();
        var words = MemoryMarshal.Cast<byte, ulong>(memory.GetSpan((ulong)parts, (int)count * 16));
        var frame = GC.AllocateUninitializedArray<byte>((int)length);
        int offset = 0;
        for (int i = 0; i < words.Length; i += 2)
        {
            ulong size = words[i + 1];
            if (size > (ulong)(frame.Length - offset)) return -1;
            memory.Read(words[i], frame.AsSpan(offset, (int)size));
            offset += (int)size;
        }
        if (offset != length) return -1;
        Interlocked.Increment(ref FramesFromGuest);
        if (_device is NetStack stack) stack.SendOwned(frame);
        else _device?.Send(frame);
        return length;
    }
}

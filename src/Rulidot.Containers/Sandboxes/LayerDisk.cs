using Microsoft.Win32.SafeHandles;
using Rulidot.Devices;

namespace Rulidot.Containers.Sandboxes;

/// <summary>
/// The image's layers as one read-only disk: their erofs images one after the other, each at a 4096-byte boundary
/// (the guest's loop devices take each from its offset, and mount it). Each layer is read in place: a file of its
/// own (the store's layers, shared with other containers' machines, which stay readable when deleted on Linux while
/// the machine runs), or a stretch of a larger file (a bundle's layers, in its executable).
/// </summary>
internal sealed class LayerDisk : IBlockDevice
{
    /// <summary>The boundary each layer starts at on the disk.</summary>
    public const int Alignment = 4096;

    private readonly (long Offset, long Length, SafeFileHandle File, long Position)[] _layers;
    private readonly SafeFileHandle[] _owned;

    /// <param name="layers">The layers' erofs images, lowest first.</param>
    /// <param name="minimumCapacity">The disk is at least this large, whatever the layers take: the rest reads as zeros.</param>
    public LayerDisk(IReadOnlyList<string> layers, long minimumCapacity = 0)
    {
        var files = new SafeFileHandle[layers.Count];
        try
        {
            for (int i = 0; i < layers.Count; i++)
                files[i] = File.OpenHandle(layers[i], FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, FileOptions.RandomAccess);
        }
        catch
        {
            foreach (var file in files) file?.Dispose();
            throw;
        }
        _owned = files;
        _layers = Lay([.. files.Select(f => (f, 0L, RandomAccess.GetLength(f)))]);
        Capacity = CapacityOf(_layers, minimumCapacity);
    }

    /// <param name="layers">The layers, lowest first: each a stretch of a file (its position and length).</param>
    /// <param name="owned">The files the disk closes when it is disposed.</param>
    /// <param name="minimumCapacity">The disk is at least this large, whatever the layers take: the rest reads as zeros.</param>
    public LayerDisk(IReadOnlyList<(SafeFileHandle File, long Position, long Length)> layers, IReadOnlyList<SafeFileHandle> owned, long minimumCapacity = 0)
    {
        _owned = [.. owned];
        _layers = Lay(layers);
        Capacity = CapacityOf(_layers, minimumCapacity);
    }

    /// <summary>Where layers of these lengths start on the disk, lowest first: end to end, each at a multiple of <see cref="Alignment"/>.</summary>
    public static long[] Layout(IEnumerable<long> lengths)
    {
        var offsets = new List<long>();
        long offset = 0;
        foreach (long length in lengths)
        {
            offsets.Add(offset);
            offset += (length + Alignment - 1) / Alignment * Alignment;
        }
        return [.. offsets];
    }

    private static (long, long, SafeFileHandle, long)[] Lay(IReadOnlyList<(SafeFileHandle File, long Position, long Length)> layers)
    {
        long[] offsets = Layout(layers.Select(l => l.Length));
        return [.. layers.Select((l, i) => (offsets[i], l.Length, l.File, l.Position))];
    }

    private static long CapacityOf((long Offset, long Length, SafeFileHandle, long)[] layers, long minimumCapacity)
    {
        long end = layers.Length == 0 ? 0 : layers[^1].Offset + (layers[^1].Length + Alignment - 1) / Alignment * Alignment;
        return Math.Max(Math.Max(end, Alignment), minimumCapacity / Alignment * Alignment);
    }

    /// <summary>Each layer's offset on the disk, lowest first.</summary>
    public IEnumerable<long> Offsets => _layers.Select(l => l.Offset);

    public long Capacity { get; }

    public bool IsReadOnly => true;

    public BlockDeviceFeatures Features => BlockDeviceFeatures.None;

    public ValueTask ReadAsync(long offset, Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        var span = buffer.Span;
        span.Clear();
        long end = offset + span.Length;
        // The first layer that ends after the offset, then those it spans
        int lo = 0, hi = _layers.Length;
        while (lo < hi)
        {
            int mid = (lo + hi) / 2;
            if (_layers[mid].Offset + _layers[mid].Length <= offset) lo = mid + 1;
            else hi = mid;
        }
        for (int i = lo; i < _layers.Length && _layers[i].Offset < end; i++)
        {
            var (start, length, file, position) = _layers[i];
            long from = Math.Max(offset, start), to = Math.Min(end, start + length);
            var part = span[(int)(from - offset)..(int)(to - offset)];
            int done = 0;
            while (done < part.Length)
            {
                int n = RandomAccess.Read(file, part[done..], position + from - start + done);
                if (n == 0) break;
                done += n;
            }
        }
        return ValueTask.CompletedTask;
    }

    public ValueTask WriteAsync(long offset, ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        => throw new InvalidOperationException("the layers' disk is read-only");

    public void Dispose()
    {
        foreach (var file in _owned) file?.Dispose();
    }
}

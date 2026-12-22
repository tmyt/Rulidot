using System.Buffers;
using System.IO.Compression;
using System.Security.Cryptography;
using Rulidot.Containers.Internal;

namespace Rulidot.Containers.Images;

/// <summary>
/// Layers as tar streams: a layer blob is a tar, plain or compressed with gzip or zstd, told apart by its first bytes
/// (as Docker does, whatever the media type says). zstd needs .NET 11's <c>ZstandardStream</c>.
/// </summary>
internal static class LayerCompression
{
    private static readonly Type? ZstandardStream = Type.GetType("System.IO.Compression.ZstandardStream, System.IO.Compression");

    /// <summary>Whether zstd layers can be read (the runtime is .NET 11 or later).</summary>
    public static bool SupportsZstd => ZstandardStream is not null;

    /// <summary>Opens a layer's tar stream over its blob (which must be seekable: its first bytes are read twice).</summary>
    public static Stream OpenTar(Stream blob)
    {
        Span<byte> magic = stackalloc byte[4];
        int read = blob.ReadAtLeast(magic, magic.Length, throwOnEndOfStream: false);
        blob.Position = 0;
        if (read >= 2 && magic[0] == 0x1f && magic[1] == 0x8b) return new GZipStream(blob, CompressionMode.Decompress);
        if (read >= 4 && magic[0] == 0x28 && magic[1] == 0xb5 && magic[2] == 0x2f && magic[3] == 0xfd)
        {
            if (ZstandardStream is null) throw new NotSupportedException("the layer is compressed with zstd, which needs .NET 11 or later");
            return (Stream)Activator.CreateInstance(ZstandardStream, blob, CompressionMode.Decompress, false)!;
        }
        return blob;
    }

    /// <summary>
    /// A tar stream over a stream that need not seek (standard input, a request's body): plain, gzip or zstd by its
    /// first bytes, which are read ahead and given back. xz and bzip2 are refused (the runtime has neither).
    /// </summary>
    public static Stream OpenTarStream(Stream source)
    {
        byte[] magic = new byte[6];
        int read = source.ReadAtLeast(magic, magic.Length, throwOnEndOfStream: false);
        var whole = new PrefixedStream(magic.AsMemory(0, read), source);
        if (read >= 2 && magic[0] == 0x1f && magic[1] == 0x8b) return new GZipStream(whole, CompressionMode.Decompress);
        if (read >= 4 && magic[0] == 0x28 && magic[1] == 0xb5 && magic[2] == 0x2f && magic[3] == 0xfd)
        {
            if (ZstandardStream is null) throw new NotSupportedException("the archive is compressed with zstd, which needs .NET 11 or later: decompress it first");
            return (Stream)Activator.CreateInstance(ZstandardStream, whole, CompressionMode.Decompress, false)!;
        }
        if (read >= 6 && magic.AsSpan(0, 6).SequenceEqual((ReadOnlySpan<byte>)[0xFD, (byte)'7', (byte)'z', (byte)'X', (byte)'Z', 0]))
            throw new NotSupportedException("the archive is compressed with xz: decompress it first (xz -d)");
        if (read >= 3 && magic[0] == 'B' && magic[1] == 'Z' && magic[2] == 'h')
            throw new NotSupportedException("the archive is compressed with bzip2: decompress it first (bzip2 -d)");
        return whole;
    }

    /// <summary>Whether a file is a plain tar (not compressed): its diff ID is then its own digest.</summary>
    public static bool IsPlain(string path)
    {
        using var file = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        Span<byte> magic = stackalloc byte[4];
        int read = RandomAccess.Read(file, magic, 0);
        return !(read >= 2 && magic[0] == 0x1f && magic[1] == 0x8b) && !(read >= 4 && magic[0] == 0x28 && magic[1] == 0xb5 && magic[2] == 0x2f && magic[3] == 0xfd);
    }

    /// <summary>The media type of a layer by its first bytes, for an archive that names none (docker save's layer.tar).</summary>
    public static string MediaTypeOf(string path)
    {
        using var file = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        Span<byte> magic = stackalloc byte[4];
        int read = RandomAccess.Read(file, magic, 0);
        if (read >= 2 && magic[0] == 0x1f && magic[1] == 0x8b) return MediaTypes.DockerLayerGzip;
        if (read >= 4 && magic[0] == 0x28 && magic[1] == 0xb5 && magic[2] == 0x2f && magic[3] == 0xfd) return MediaTypes.DockerLayerZstd;
        return MediaTypes.DockerLayer;
    }

    /// <summary>Bytes read ahead, then the rest of the stream.</summary>
    private sealed class PrefixedStream(ReadOnlyMemory<byte> prefix, Stream rest) : Stream
    {
        private ReadOnlyMemory<byte> _prefix = prefix;

        public override int Read(Span<byte> buffer)
        {
            if (_prefix.Length == 0) return rest.Read(buffer);
            int n = Math.Min(buffer.Length, _prefix.Length);
            _prefix.Span[..n].CopyTo(buffer);
            _prefix = _prefix[n..];
            return n;
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_prefix.Length == 0) return await rest.ReadAsync(buffer, cancellationToken);
            int n = Math.Min(buffer.Length, _prefix.Length);
            _prefix[..n].CopyTo(buffer);
            _prefix = _prefix[n..];
            return n;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>The digest of a layer's tar (its diff ID) and the tar's size.</summary>
    public static async Task<(string DiffId, long Size)> ComputeDiffIdAsync(string blobPath, CancellationToken cancellationToken)
    {
        await using var blob = new FileStream(blobPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.SequentialScan | FileOptions.Asynchronous);
        await using var tar = OpenTar(blob);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(1 << 20);
        try
        {
            long total = 0;
            int read;
            while ((read = await tar.ReadAsync(buffer, cancellationToken)) > 0)
            {
                hash.AppendData(buffer, 0, read);
                total += read;
            }
            return (Digests.FromHash(hash.GetHashAndReset()), total);
        }
        catch (InvalidDataException e)
        {
            throw new InvalidDataException($"the layer {Digests.Short(Path.GetFileName(blobPath))} is not a valid compressed stream: {e.Message}", e);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}

using System.Buffers.Binary;
using Microsoft.Win32.SafeHandles;

namespace Rulidot.Containers.Bundles;

/// <summary>Where a bundle's payload is in its executable's file (all offsets are the file's own).</summary>
/// <param name="Format">The format's number.</param>
/// <param name="PayloadOffset">Where the payload starts: the stub (the executable proper) is the bytes before it.</param>
/// <param name="ManifestOffset">Where the manifest (JSON) is.</param>
/// <param name="ManifestLength">The manifest's length.</param>
internal readonly record struct BundleFooter(int Format, long PayloadOffset, long ManifestOffset, long ManifestLength);

/// <summary>What an executable file is, by its first bytes.</summary>
internal enum ExecutableKind { Unknown, Elf, Pe, MachO }

/// <summary>
/// A bundle's file (docs/bundles.md, The file): an executable (the stub) as it was built, then the payload (the
/// image's layers, the manifest), then a footer of <see cref="FooterLength"/> bytes that says where those are, and
/// maybe a signature that the platform's tools appended after it. The payload is past everything the executable's
/// loader maps, so the stub runs as it ran without it.
/// </summary>
internal static class BundleFile
{
    public const int Format = 1;
    public const int FooterLength = 64;

    /// <summary>Where sections of the payload start: the system's page, or the allocation granularity of a mapped view (64 KiB on Windows).</summary>
    public const int SectionAlignment = 64 * 1024;

    private static ReadOnlySpan<byte> Magic => "RLDBNDL\n"u8;
    private static ReadOnlySpan<byte> EndMagic => "\nRULIDOT"u8;

    /// <summary>The footer of the bundle in <paramref name="file"/>, or null when the file is not a bundle.</summary>
    public static BundleFooter? Find(SafeFileHandle file)
    {
        long end = PayloadEnd(file);
        if (end < FooterLength) return null;
        Span<byte> footer = stackalloc byte[FooterLength];
        if (RandomAccess.Read(file, footer, end - FooterLength) != FooterLength) return null;
        if (!footer.StartsWith(Magic) || !footer[^EndMagic.Length..].SequenceEqual(EndMagic)) return null;
        var found = new BundleFooter(
            Format: BinaryPrimitives.ReadInt32LittleEndian(footer[8..]),
            PayloadOffset: BinaryPrimitives.ReadInt64LittleEndian(footer[16..]),
            ManifestOffset: BinaryPrimitives.ReadInt64LittleEndian(footer[24..]),
            ManifestLength: BinaryPrimitives.ReadInt64LittleEndian(footer[32..]));
        long footerAt = end - FooterLength;
        if (found.PayloadOffset <= 0 || found.ManifestOffset < found.PayloadOffset || found.ManifestLength <= 0
            || found.ManifestOffset + found.ManifestLength > footerAt)
            throw new InvalidDataException("the bundle's footer names places that are not in its file");
        return found;
    }

    /// <summary>The footer's bytes.</summary>
    public static byte[] WriteFooter(BundleFooter footer)
    {
        byte[] bytes = new byte[FooterLength];
        Magic.CopyTo(bytes);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(8), footer.Format);
        BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(16), footer.PayloadOffset);
        BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(24), footer.ManifestOffset);
        BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(32), footer.ManifestLength);
        EndMagic.CopyTo(bytes.AsSpan(FooterLength - EndMagic.Length));
        return bytes;
    }

    /// <summary>What an executable is, by its first bytes.</summary>
    public static ExecutableKind KindOf(SafeFileHandle file)
    {
        Span<byte> head = stackalloc byte[4];
        if (RandomAccess.Read(file, head, 0) < 4) return ExecutableKind.Unknown;
        if (head.SequenceEqual("\u007FELF"u8)) return ExecutableKind.Elf;
        if (head[0] == 'M' && head[1] == 'Z') return ExecutableKind.Pe;
        uint magic = BinaryPrimitives.ReadUInt32LittleEndian(head);
        // MH_MAGIC_64, MH_CIGAM_64, MH_MAGIC, MH_CIGAM, and FAT_MAGIC (a universal binary, big-endian)
        return magic is 0xFEEDFACF or 0xCFFAEDFE or 0xFEEDFACE or 0xCEFAEDFE or 0xBEBAFECA ? ExecutableKind.MachO : ExecutableKind.Unknown;
    }

    /// <summary>
    /// Where the payload's footer ends: the file's end, or where a signature starts that was appended after it
    /// (a PE file's attribute certificate table: Authenticode's).
    /// </summary>
    public static long PayloadEnd(SafeFileHandle file)
    {
        long length = RandomAccess.GetLength(file);
        if (KindOf(file) == ExecutableKind.Pe && PeCertificateTable(file) is { Size: > 0 } table && table.Offset + table.Size <= length && table.Offset >= FooterLength)
            return table.Offset;
        return length;
    }

    /// <summary>
    /// How much of an executable file is the executable proper, for a bundle to be made of it: the stub of a bundle
    /// (what is before its payload); a PE file without its attribute certificate table (a signature is of the file
    /// that was signed, and the table is at its end by definition), with where the table's entry is, to be zeroed in
    /// the copy; otherwise all of it.
    /// </summary>
    public static (long Length, long CertificateEntry) StubOf(SafeFileHandle file)
    {
        if (Find(file) is { } footer) return (footer.PayloadOffset, PeCertificateTable(file) is { Size: > 0 } t && t.Offset < footer.PayloadOffset ? t.Entry : -1);
        long length = RandomAccess.GetLength(file);
        if (KindOf(file) == ExecutableKind.Pe && PeCertificateTable(file) is { Size: > 0 } table && table.Offset + table.Size <= length)
            return (table.Offset, table.Entry);
        return (length, -1);
    }

    /// <summary>
    /// A PE file's attribute certificate table (the Certificate Table entry of the optional header's data
    /// directories: a file offset, not an address) and where that entry is in the file; null when the file is no PE
    /// image or has no such entry.
    /// </summary>
    internal static (long Offset, long Size, long Entry)? PeCertificateTable(SafeFileHandle file)
    {
        Span<byte> head = stackalloc byte[64];
        if (RandomAccess.Read(file, head, 0) < head.Length || head[0] != 'M' || head[1] != 'Z') return null;
        long pe = BinaryPrimitives.ReadUInt32LittleEndian(head[0x3C..]);
        Span<byte> headers = stackalloc byte[24 + 2];
        if (pe <= 0 || RandomAccess.Read(file, headers, pe) < headers.Length || !headers[..4].SequenceEqual("PE\0\0"u8)) return null;
        long optional = pe + 24;
        int sizeOfOptional = BinaryPrimitives.ReadUInt16LittleEndian(headers[20..]);
        ushort magic = BinaryPrimitives.ReadUInt16LittleEndian(headers[24..]);
        long directories = magic switch { 0x10B => optional + 96, 0x20B => optional + 112, _ => -1 };
        if (directories < 0) return null;
        // NumberOfRvaAndSizes, just before the directories; the Certificate Table is the fifth (index 4)
        Span<byte> count = stackalloc byte[4];
        if (RandomAccess.Read(file, count, directories - 4) < 4 || BinaryPrimitives.ReadUInt32LittleEndian(count) <= 4) return null;
        long entry = directories + 4 * 8;
        if (entry + 8 > optional + sizeOfOptional) return null;
        Span<byte> table = stackalloc byte[8];
        if (RandomAccess.Read(file, table, entry) < 8) return null;
        return (BinaryPrimitives.ReadUInt32LittleEndian(table), BinaryPrimitives.ReadUInt32LittleEndian(table[4..]), entry);
    }

    /// <summary><paramref name="value"/> rounded up to a multiple of <paramref name="alignment"/>.</summary>
    public static long Align(long value, long alignment) => (value + alignment - 1) / alignment * alignment;
}

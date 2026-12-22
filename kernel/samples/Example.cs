// SPDX-License-Identifier: GPL-2.0-only
using System.Globalization;
using Rulidot.Kernel.Modules;

namespace Rulidot.Kernel.Samples;

public static class Example
{
    [KernelInit]
    public static int Start(Span<byte> output, long monotonicNanoseconds)
    {
        ReadOnlySpan<byte> message = "Rulidot C# example initialized"u8;
        message.CopyTo(output);
        return message.Length;
    }

    [ProcFile("rulidot_hello")]
    public static int Hello(Span<byte> output, long monotonicNanoseconds)
    {
        ReadOnlySpan<byte> message = "Hello from a C# kernel module!\n"u8;
        message.CopyTo(output);
        return message.Length;
    }

    [ProcFile("rulidot_clock")]
    public static int Clock(Span<byte> output, long monotonicNanoseconds)
        => System.Text.Unicode.Utf8.TryWrite(output, CultureInfo.InvariantCulture, $"monotonic_ns {monotonicNanoseconds}\n", out int written)
            ? written : -28; // ENOSPC
}

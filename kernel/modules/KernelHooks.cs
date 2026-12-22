// SPDX-License-Identifier: GPL-2.0-only
namespace Rulidot.Kernel.Modules;

/// <summary>Register a read-only file at the root of procfs. Linux handles partial reads and seeks.</summary>
[AttributeUsage(AttributeTargets.Method, Inherited = false)]
public sealed class ProcFileAttribute(string name) : Attribute
{
    public string Name { get; } = name;
}

/// <summary>Run once when Linux initializes procfs. A positive byte count writes a line to the kernel log.</summary>
[AttributeUsage(AttributeTargets.Method, Inherited = false)]
public sealed class KernelInitAttribute : Attribute;

/// <summary>
/// The signature of a public static hook. Write UTF-8 to the borrowed buffer and return
/// the byte count, zero or a negative Linux errno. The time is the guest's ktime_get().
/// </summary>
public delegate int KernelCallback(Span<byte> output, long monotonicNanoseconds);

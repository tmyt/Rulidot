using System.Runtime.InteropServices;
using System.Text;

namespace Rulidot.GuestCpu.Test;

/// <summary>
/// The control exports of the CPU module exchange text in a page of the kernel's memory.
/// </summary>
public unsafe class KernelWordsTests
{
    private const int Words = 0x2000, Size = 4096;

    private sealed class Kernel : IDisposable
    {
        public readonly byte* Memory = (byte*)NativeMemory.AllocZeroed(0x10000);
        private readonly IReadOnlyDictionary<string, Delegate> _imports;

        public Kernel()
        {
            var part = KernelCpu.Open();
            part.Attach((nint)Memory, 0x10000);
            _imports = part.Imports;
        }

        public int Option(string words)
        {
            Encoding.UTF8.GetBytes(words + "\0").CopyTo(new Span<byte>(Memory + Words, Size));
            return ((Func<long, long, int>)_imports[nameof(KernelCpu.Seat.Option)])(Words, Size);
        }

        public string Said => Marshal.PtrToStringUTF8((nint)(Memory + Words))!;

        public string[] Lines(int kind)
        {
            List<string> lines = [];
            for (int index = 0; ((Func<int, int, long, long, int>)_imports[nameof(KernelCpu.Seat.Text)])(kind, index, Words, Size) is var length and >= 0; index++)
            {
                Assert.Equal(length, Encoding.UTF8.GetByteCount(Said));
                lines.Add(Said);
            }
            return [.. lines];
        }

        public void Close() => ((Action)_imports[nameof(KernelCpu.Seat.Close)])();

        public void Dispose()
        {
            Close();
            NativeMemory.Free(Memory);
        }
    }

    [Fact]
    public void TheCpuIsWhatItWasAskedToBeAndSaysWhatItIs()
    {
        using var kernel = new Kernel();
        Assert.Equal(0, kernel.Option("engine=interpreter"));
        Assert.Equal(0, kernel.Option("instances=1"));
        Assert.Equal(0, kernel.Option("somebody=else's"));
        Assert.Equal(["the guest CPU engine, its interpreter alone"], kernel.Lines(0));
        Assert.Contains(kernel.Lines(1), note => note.Contains("interprets"));
        Assert.NotEmpty(kernel.Lines(2));
        string[] counters = kernel.Lines(3);
        Assert.Contains("instructions=0", counters);
        Assert.All(counters, line => Assert.True(long.TryParse(line[(line.IndexOf('=') + 1)..], out _), line));
        Assert.Empty(kernel.Lines(4));
    }

    [Fact]
    public void AValueThatIsNoneOfAnOptionsIsRefusedWithWhy()
    {
        using var kernel = new Kernel();
        Assert.Equal(-1, kernel.Option("engine=fast"));
        Assert.Contains("fast", kernel.Said);
        Assert.Contains("interpreter", kernel.Said);
        Assert.Equal(-1, kernel.Option("instances=many"));
        // (made at the first thing asked of it: what it is does not change afterwards)
        Assert.NotEmpty(kernel.Lines(0));
        Assert.Equal(-1, kernel.Option("engine=interpreter"));
    }

    [Fact]
    public void TheHostsHypervisorIsAskedForByNameAndRefusedWithWhy()
    {
        using var kernel = new Kernel();
        Assert.Equal(-1, kernel.Option("hypervisor=maybe"));
        Assert.Contains("auto", kernel.Said);
        Assert.Equal(-1, kernel.Option("hypervisor_mode=fast"));
        Assert.Contains("latency", kernel.Said);
        Assert.Equal(0, kernel.Option("hypervisor=auto"));
        Assert.Equal(0, kernel.Option("hypervisor_mode=efficiency"));
        Assert.Equal(0, kernel.Option("engine=interpreter"));
        // (no machine code, so no virtual machine: as ever, and the log says why)
        Assert.Equal(["the guest CPU engine, its interpreter alone"], kernel.Lines(0));
        Assert.Contains(kernel.Lines(1), note => note.Contains("no virtual machine") && note.Contains("interpreter"));
        Assert.Equal(-1, kernel.Option("hypervisor=off"));
    }

    [Fact]
    public void AHypervisorThatIsRequiredAndCannotBeHadStopsTheCpuBeingMade()
    {
        using var kernel = new Kernel();
        Assert.Equal(0, kernel.Option("hypervisor=required"));
        Assert.Equal(0, kernel.Option("engine=interpreter"));
        var refused = Assert.Throws<InvalidOperationException>(() => kernel.Lines(0));
        Assert.Contains("required", refused.Message);
    }

    [Fact]
    public void TheCpusOfOneMemoryAreMadeAndClosedEachForItself()
    {
        using var first = new Kernel();
        Assert.Equal(0, first.Option("instances=2"));
        Assert.Equal(0, first.Option("engine=interpreter"));
        Assert.NotEmpty(first.Lines(0));
        first.Close();
        // (closed, it is made again by what is asked of it next, with what it was asked to be)
        Assert.Equal(["the guest CPU engine, its interpreter alone"], first.Lines(0));
    }
}

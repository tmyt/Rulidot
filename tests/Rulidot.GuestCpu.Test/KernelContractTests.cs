using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace Rulidot.GuestCpu.Test;

/// <summary>
/// The kernel's contract with its CPU (include/kw_emu.h), as a kernel calls it: page tables and a register file in the
/// kernel's memory, kw_run, and what it comes back with. The same for the engine as it is and, on Windows on Arm, for the
/// guest's code unchanged in a virtual machine (Arm64Machine.cs), whose code walks these tables itself; that is skipped
/// where the process cannot have one. (UnchangedTests is for what is the same on every host that has it.)
/// </summary>
[Collection(nameof(OneVirtualMachine))]
public unsafe class KernelContractTests
{
    private const int Budget = 0, Syscall = 1, Fault = 2, Illegal = 3, Breakpoint = 4, Misaligned = 5, Interrupt = 6;
    private const int Read = 0, Write = 1, Exec = 2;
    private const ulong V = 1, R = 2, W = 4, X = 8, U = 16, A = 64, D = 128;
    private const ulong Code = V | R | X | U | A, Data = V | R | W | U | A | D, ReadOnly = V | R | U | A;
    private const ulong CodeAt = 0x40_0000, DataAt = 0x7F_FFF0_0000;

    // Instructions
    private const uint Svc = 0xD4000001, Brk7 = 0xD42000E0, Udf = 0, Self = 0x14000000, Nop = 0xD503201F;
    private const uint LdrX1AtX2 = 0xF9400041, StrX1AtX2 = 0xF9000041, AddX0X0One = 0x91000400, LdxrX1AtX2 = 0xC85F7C41;
    private static uint MovzX(int d, int value) => 0xD2800000 | (uint)value << 5 | (uint)d;

    /// <summary>Saved kernels call these methods directly. The runtime compiler binds the same ABI by name.</summary>
    [Fact]
    public void EveryFunctionOfTheContractIsAnsweredInEachWay()
    {
        var part = KernelCpu.Open();
        Assert.NotSame(part, KernelCpu.Open());
        Assert.Equal(15, part.Imports.Count);
        foreach (var (name, function) in part.Imports)
        {
            var method = typeof(KernelCpu.Seat).GetMethod(name, BindingFlags.Public | BindingFlags.Instance);
            Assert.Equal(method, function.Method);
            Assert.Same(part, function.Target);
        }
    }

    /// <summary>A kernel's memory with its CPU: a root table, a struct kw_cpu, a struct kw_regs.</summary>
    private sealed class Machine : IDisposable
    {
        private const int Size = 64 << 20, Words = 0x2000, Cpu = 0x4000, Regs = 0x5000, Irq = 0x6000;
        private readonly byte* _memory;
        private readonly IReadOnlyDictionary<string, Delegate> _imports;
        private ulong _next = 0x10_0000;
        public ulong Root;

        public Machine(string how, params string[] options)
        {
            Assert.SkipUnless(how == "engine" || Arm64Machine.IsHost, "a virtual machine that walks the kernel's page tables is for Windows on Arm");
            // (a reservation of its own, as a kernel's memory is: a virtual machine is given it whole)
            _memory = OperatingSystem.IsWindows() ? (byte*)VirtualAlloc(0, Size, 0x3000, 0x04) : (byte*)NativeMemory.AlignedAlloc(Size, 65536);
            if (!OperatingSystem.IsWindows()) NativeMemory.Clear(_memory, Size);
            var part = KernelCpu.Open();
            part.Attach((nint)_memory, Size);
            _imports = part.Imports;
            if (how != "engine")
            {
                Option("hypervisor=required");
                Option("hypervisor_mode=" + how);
            }
            foreach (string option in options) Option(option);
            try
            {
                ((Action<long, long, int>)_imports[nameof(KernelCpu.Seat.CpuInit)])(Cpu, 4096, KernelCpu.AbiVersion);
            }
            catch (InvalidOperationException e) when (how != "engine")
            {
                Dispose();
                Assert.Skip(e.Message);
            }
            *(ulong*)(_memory + Cpu + 16) = Irq;
            Root = Page();
            SetSpace(Root);
        }

        public void Option(string words)
        {
            Encoding.UTF8.GetBytes(words + "\0").CopyTo(new Span<byte>(_memory + Words, 4096));
            Assert.Equal(0, ((Func<long, long, int>)_imports[nameof(KernelCpu.Seat.Option)])(Words, 4096));
        }

        /// <summary>An option that the CPU does not take: why, as it says in the page.</summary>
        public string OptionRefused(string words)
        {
            Encoding.UTF8.GetBytes(words + "\0").CopyTo(new Span<byte>(_memory + Words, 4096));
            Assert.Equal(-1, ((Func<long, long, int>)_imports[nameof(KernelCpu.Seat.Option)])(Words, 4096));
            var page = new Span<byte>(_memory + Words, 4096);
            return Encoding.UTF8.GetString(page[..page.IndexOf((byte)0)]);
        }

        /// <summary>kw_counter_is_clock.</summary>
        public int CounterIsClock => ((Func<long, int>)_imports[nameof(KernelCpu.Seat.CounterIsClock)])(Cpu);

        /// <summary>kw_crc32c: of bytes of the kernel's memory.</summary>
        public uint Crc32c(uint crc, ulong at, ulong length) => (uint)((Func<int, long, long, int>)_imports[nameof(KernelCpu.Seat.Crc32c)])((int)crc, (long)at, (long)length);

        public Span<byte> Bytes(ulong at, int length) => new(_memory + at, length);

        public const ulong MemorySize = Size;

        public ulong Page()
        {
            ulong page = _next;
            _next += 4096;
            Assert.True(_next <= Size);
            return page;
        }

        public ulong* At(ulong physical) => (ulong*)(_memory + physical);
        public ulong* X => (ulong*)(_memory + Regs);
        public ref ulong Pc => ref X[32];
        public ref uint Nzcv => ref *(uint*)(_memory + Regs + 264);
        public ref uint Fpcr => ref *(uint*)(_memory + Regs + 268);
        public ref ulong Tpidr => ref *(ulong*)(_memory + Regs + 280);
        public ulong* Vectors => (ulong*)(_memory + Regs + 288);
        public ref int IrqWord => ref *(int*)(_memory + Irq);
        public ref long Left => ref *(long*)(_memory + Cpu + 24);
        public int EventAccess => *(int*)(_memory + Cpu + 44);
        public ulong EventAddress => *(ulong*)(_memory + Cpu + 48);
        public ulong EventWord => *(ulong*)(_memory + Cpu + 56);

        /// <summary>The table entry of a level (0: the pages') for an address, its tables made.</summary>
        public ulong* Entry(ulong va, int level = 0, ulong? root = null)
        {
            ulong table = root ?? Root;
            for (int l = 3; l > level; l--)
            {
                ulong* e = At(table) + ((va >> (12 + 9 * l)) & 511);
                if ((*e & V) == 0) *e = Page() >> 12 << 10 | V;
                table = *e >> 10 << 12;
            }
            return At(table) + ((va >> (12 + 9 * level)) & 511);
        }

        public ulong Map(ulong va, ulong flags, ulong? physical = null, ulong? root = null)
        {
            ulong page = physical ?? Page();
            *Entry(va, 0, root) = page >> 12 << 10 | flags;
            return page;
        }

        public void Program(params uint[] code)
        {
            ulong page = Map(CodeAt, Code);
            code.CopyTo(new Span<uint>(_memory + page, 1024));
            Pc = CodeAt;
        }

        public int Run(long budget = 200_000)
        {
            Left = budget;
            return ((Func<long, long, int>)_imports[nameof(KernelCpu.Seat.Run)])(Cpu, Regs);
        }

        public void SetSpace(ulong root) => ((Action<long, long>)_imports[nameof(KernelCpu.Seat.SetPgd)])(Cpu, (long)root);

        /// <summary>kw_cpu_init again: the CPU as new, in the address space it had (the block is cleared, so its words are written again).</summary>
        public void Init()
        {
            ((Action<long, long, int>)_imports[nameof(KernelCpu.Seat.CpuInit)])(Cpu, 4096, KernelCpu.AbiVersion);
            *(ulong*)(_memory + Cpu + 16) = Irq;
            SetSpace(Root);
        }

        /// <summary>kw_host_reset: the CPU forgets what it knew, its block as it is.</summary>
        public void HostReset() => ((Action<long>)_imports[nameof(KernelCpu.Seat.Reset)])(Cpu);

        /// <summary>How many times the CPU's engine has forgotten all of its code, as its report says (kw_text).</summary>
        public int CodeForgotten()
        {
            var text = (Func<int, int, long, long, int>)_imports[nameof(KernelCpu.Seat.Text)];
            for (int index = 0; text(2, index, Words, 4096) is var length and >= 0; index++)
            {
                string line = Encoding.UTF8.GetString(_memory + Words, length);
                if (Regex.Match(line, @"(\d+) of the code;") is { Success: true } m) return int.Parse(m.Groups[1].Value);
            }
            throw new InvalidOperationException("the CPU's report says nothing of its code being forgotten");
        }
        /// <summary>kw_flush_icache: the kernel has given the page of its memory other contents.</summary>
        public void Wrote(ulong physical) => ((Action<long, long, long>)_imports[nameof(KernelCpu.Seat.FlushIcache)])(Cpu, (long)physical, 4096);

        public void Flush(ulong start, ulong end) => ((Action<long, long, long>)_imports[nameof(KernelCpu.Seat.FlushRange)])(Cpu, (long)start, (long)end);
        public void FlushAll() => ((Action<long>)_imports[nameof(KernelCpu.Seat.FlushAll)])(Cpu);

        /// <summary>
        /// Runs to the next event that is not the end of a slice, which may come at any time: in a virtual machine a slice
        /// is time, and what the first use of a page takes there is a part of it.
        /// </summary>
        public int RunOn()
        {
            int kind;
            while ((kind = Run()) == Budget) { }
            return kind;
        }

        public void Dispose()
        {
            ((Action)_imports[nameof(KernelCpu.Seat.Close)])();
            if (OperatingSystem.IsWindows()) VirtualFree((nint)_memory, 0, 0x8000); else NativeMemory.AlignedFree(_memory);
        }

        [DllImport("kernel32.dll")] private static extern nint VirtualAlloc(nint address, nint size, uint type, uint protect);
        [DllImport("kernel32.dll")] private static extern int VirtualFree(nint address, nint size, uint type);
    }

    public static TheoryData<string> Ways => ["engine", "latency", "efficiency"];

    /// <summary>
    /// Whether the CPU marks an entry as accessed or written itself, as the engine does, where the virtual machine has
    /// the kernel do it at a fault (the contract's version 5 allows both). In the efficiency mode with stretches
    /// (RULIDOT_CPU_WHP_STRETCH, not 0), what follows a fault or a system call runs on the engine's code: every run of
    /// these tests but the first.
    /// </summary>
    private static bool Marks(string how) => how == "engine"
        || (how == "efficiency" && CpuEngine.IsSupported && (!long.TryParse(Environment.GetEnvironmentVariable("RULIDOT_CPU_WHP_STRETCH"), out long most) || most > 0));

    [Theory, MemberData(nameof(Ways))]
    public void ASystemCallComesBackBehindItWithTheRegisters(string how)
    {
        using var m = new Machine(how);
        // movz x0, #5; adds x0, x0, #37; fadd v2.2d, v0.2d, v1.2d; mrs x3, tpidr_el0; mov x4, sp; svc #0
        m.Program(MovzX(0, 5), 0xB1009400, 0x4E61D402, 0xD53BD043, 0x910003E4, Svc);
        m.X[31] = 0x1234_5670;
        m.Tpidr = 0xFEED_F00D;
        m.Vectors[0] = BitConverter.DoubleToUInt64Bits(1.5); m.Vectors[1] = BitConverter.DoubleToUInt64Bits(-2);
        m.Vectors[2] = BitConverter.DoubleToUInt64Bits(0.25); m.Vectors[3] = BitConverter.DoubleToUInt64Bits(3);
        m.Vectors[63] = 0x0123_4567_89AB_CDEF;
        for (int i = 5; i < 31; i++) m.X[i] = (ulong)i * 0x0101_0101_0101;
        Assert.Equal(Syscall, m.RunOn());
        Assert.Equal(42UL, m.X[0]);
        Assert.Equal(CodeAt + 24, m.Pc);
        Assert.Equal(0U, m.Nzcv);
        Assert.Equal(1.75, BitConverter.UInt64BitsToDouble(m.Vectors[4]));
        Assert.Equal(1.0, BitConverter.UInt64BitsToDouble(m.Vectors[5]));
        Assert.Equal(0x0123_4567_89AB_CDEFUL, m.Vectors[63]);
        Assert.Equal(0xFEED_F00DUL, m.X[3]);
        Assert.Equal(0x1234_5670UL, m.X[4]);
        for (int i = 5; i < 31; i++) Assert.Equal((ulong)i * 0x0101_0101_0101, m.X[i]);
        Assert.True(m.Left is > 0 and < 200_000);
    }

    [Theory, MemberData(nameof(Ways))]
    public void FlagsAndTheRoundingModeAreTheGuests(string how)
    {
        using var m = new Machine(how);
        // cset x0, cs; subs xzr, xzr, #1; fdiv d2, d0, d1; svc #0
        m.Program(0x9A9F37E0, 0xF10007FF & ~(31U << 5) | 5U << 5, 0x1E611802, Svc);
        m.X[5] = 0;
        m.Nzcv = 0x2000_0000;                                           // C
        m.Fpcr = 0x0080_0000;                                           // round towards minus infinity
        m.Vectors[0] = BitConverter.DoubleToUInt64Bits(-1); m.Vectors[2] = BitConverter.DoubleToUInt64Bits(3);
        Assert.Equal(Syscall, m.RunOn());
        Assert.Equal(1UL, m.X[0]);
        Assert.Equal(0x8000_0000U, m.Nzcv);                             // 0 - 1: N
        Assert.Equal(BitConverter.DoubleToUInt64Bits(-1.0 / 3) + 1, m.Vectors[4]);
        Assert.Equal(0x0080_0000U, m.Fpcr);
    }

    [Theory, MemberData(nameof(Ways))]
    public void AnAccessThatThePageTablesDoNotAllowIsAFaultAndGoesOnOnceTheyDo(string how)
    {
        using var m = new Machine(how);
        m.Program(LdrX1AtX2, StrX1AtX2, Svc);
        m.X[2] = DataAt + 0x128;
        void Expect(int access)
        {
            Assert.Equal(Fault, m.RunOn());
            Assert.Equal(access, m.EventAccess);
            Assert.Equal(DataAt >> 12, m.EventAddress >> 12);
        }

        Expect(Read);                                                   // no tables for it at all
        ulong page = m.Map(DataAt, 0);
        *m.At(page + 0x128) = 77;
        Expect(Read);                                                   // an entry that is none
        *m.Entry(DataAt) = page >> 12 << 10 | V | R | U;
        // An entry that allows the access and is not marked as accessed, or for a store as written: a CPU may mark
        // it itself, as the engine does, or have the kernel do it at a fault, as the virtual machine does
        // (the contract's version 5)
        bool marks = Marks(how);
        if (!marks)
        {
            Expect(Read);                                               // not marked as accessed
            Assert.Equal(CodeAt, m.Pc);
            *m.Entry(DataAt) |= A;
        }
        Expect(Write);                                                  // the load goes, and the store may not write
        Assert.Equal(77UL, m.X[1]);
        Assert.Equal(CodeAt + 4, m.Pc);
        Assert.NotEqual(0UL, *m.Entry(DataAt) & A);
        Assert.Equal(0UL, *m.Entry(DataAt) & D);                        // (a load marks nothing as written)
        *m.Entry(DataAt) |= W;
        if (!marks)
        {
            Expect(Write);                                              // not marked as written
            *m.Entry(DataAt) |= D;
        }
        m.X[1] = 78;
        // (an entry that gains a permission needs no flush by the contract: the kernel answers such a fault again)
        Assert.Equal(Syscall, m.RunOn());
        Assert.Equal(78UL, *m.At(page + 0x128));
        Assert.NotEqual(0UL, *m.Entry(DataAt) & D);
    }

    [Theory, MemberData(nameof(Ways))]
    public void CodeThatMayNotRunIsAFaultOfItsOwnKind(string how)
    {
        using var m = new Machine(how);
        m.Program(Svc);
        *m.Entry(CodeAt) &= ~X;
        Assert.Equal(Fault, m.RunOn());
        Assert.Equal(Exec, m.EventAccess);
        Assert.Equal(CodeAt >> 12, m.EventAddress >> 12);
        Assert.Equal(CodeAt, m.Pc);
        *m.Entry(CodeAt) |= X;
        m.Flush(CodeAt, CodeAt + 4096);
        Assert.Equal(Syscall, m.RunOn());
        // An address that the tables have no bits for
        m.Pc = 1UL << 48;
        Assert.Equal(Fault, m.RunOn());
        Assert.Equal(Exec, m.EventAccess);
        Assert.Equal(1UL << 48, m.EventAddress);
    }

    [Theory, MemberData(nameof(Ways))]
    public void AFlushedPageIsLookedUpAgain(string how)
    {
        using var m = new Machine(how);
        m.Program(LdrX1AtX2, Svc);
        ulong one = m.Map(DataAt, Data), two = m.Page();
        *m.At(one) = 1;
        *m.At(two) = 2;
        m.X[2] = DataAt;
        Assert.Equal(Syscall, m.RunOn());
        Assert.Equal(1UL, m.X[1]);

        m.Map(DataAt, Data, two);
        m.Flush(DataAt, DataAt + 4096);
        m.Pc = CodeAt;
        Assert.Equal(Syscall, m.RunOn());
        Assert.Equal(2UL, m.X[1]);

        m.Map(DataAt, Data, one);
        m.FlushAll();
        m.Pc = CodeAt;
        Assert.Equal(Syscall, m.RunOn());
        Assert.Equal(1UL, m.X[1]);

        // Gone, in a flush of more than there is
        *m.Entry(DataAt) = 0;
        m.Flush(0, 1UL << 47);
        m.Pc = CodeAt;
        Assert.Equal(Fault, m.RunOn());
        Assert.Equal(Read, m.EventAccess);
    }

    /// <summary>
    /// A TLB entry filled once is forgotten by the flush of all the mappings, and goes with its address space when
    /// another is the CPU's: an entry that was empty is listed for both, whether it was all ones or still the zero of
    /// new memory (CpuEngine.EmptyAtZero), so that no page stays where its mapping is gone.
    /// </summary>
    [Theory, MemberData(nameof(Ways))]
    public void AnEntryFilledOnceIsForgottenByAFlushOfAllAndByAnotherAddressSpace(string how)
    {
        using var m = new Machine(how);
        m.Program(LdrX1AtX2, Svc);
        ulong one = m.Map(DataAt, Data), two = m.Page();
        *m.At(one) = 1;
        *m.At(two) = 2;
        m.X[2] = DataAt;
        Assert.Equal(Syscall, m.RunOn());
        Assert.Equal(1UL, m.X[1]);

        m.Map(DataAt, Data, two);
        m.FlushAll();
        m.Pc = CodeAt;
        Assert.Equal(Syscall, m.RunOn());
        Assert.Equal(2UL, m.X[1]);

        // Another address space: the same code, the data at the first page
        ulong other = m.Page();
        m.Map(CodeAt, Code, *m.Entry(CodeAt) >> 10 << 12, other);
        m.Map(DataAt, Data, one, other);
        m.SetSpace(other);
        m.Pc = CodeAt;
        Assert.Equal(Syscall, m.RunOn());
        Assert.Equal(1UL, m.X[1]);
        m.SetSpace(m.Root);
        m.Pc = CodeAt;
        Assert.Equal(Syscall, m.RunOn());
        Assert.Equal(2UL, m.X[1]);
    }

    /// <summary>
    /// The pages at the two ends of the address space are no page's until they are mapped: an access at the address 0,
    /// and one of the last page that ends in the first, are faults (an entry of the TLBs that is zero would be the
    /// first page's), and the first page, once mapped, is read and is gone again after a flush.
    /// </summary>
    [Theory, MemberData(nameof(Ways))]
    public void ThePagesAtTheEndsOfTheAddressSpaceAreNoPagesUntilTheyAreMapped(string how)
    {
        using var m = new Machine(how);
        m.Program(LdrX1AtX2, Svc);
        for (int i = 0; i < 3; i++)
        {
            m.Pc = CodeAt;
            m.X[2] = 0;
            Assert.Equal(Fault, m.RunOn());
            Assert.Equal(Read, m.EventAccess);
            Assert.Equal(0UL, m.EventAddress >> 12);
            // The last page, and an access of it that ends in the first page
            foreach (ulong at in (ReadOnlySpan<ulong>)[ulong.MaxValue & ~0xFFFUL, ulong.MaxValue - 3])
            {
                m.Pc = CodeAt;
                m.X[2] = at;
                Assert.Equal(Fault, m.RunOn());
                Assert.Equal(Read, m.EventAccess);
            }
        }

        ulong first = m.Map(0, Data);
        *m.At(first + 8) = 5;
        for (int i = 0; i < 3; i++)
        {
            m.Pc = CodeAt;
            m.X[2] = 8;
            Assert.Equal(Syscall, m.RunOn());
            Assert.Equal(5UL, m.X[1]);
        }
        *m.Entry(0) = 0;
        m.Flush(0, 4096);
        m.Pc = CodeAt;
        Assert.Equal(Fault, m.RunOn());
        Assert.Equal(Read, m.EventAccess);
    }

    /// <summary>
    /// A jump to the address 0, by code that has jumped through the jump cache many times, is a fault: no entry of
    /// the cache has the pc 0 (its first entry is all ones while the rest may be zero: CpuEngine.EmptyAtZero). The
    /// code and its target are where no pc the cache is asked for has its place in the first entry: the cache has a
    /// pc by its bits 2 to 19, and those of CodeAt, as of any multiple of 1 MiB, are all zero.
    /// </summary>
    [Theory, MemberData(nameof(Ways))]
    public void AJumpToTheAddressZeroIsAFault(string how)
    {
        using var m = new Machine(how);
        // blr x2; svc #0, and a page that returns
        ulong start = CodeAt + 0x3000, target = CodeAt + 0x2000;
        uint* code = (uint*)m.At(m.Map(start, Code));
        code[0] = 0xD63F0040;
        code[1] = Svc;
        *(uint*)m.At(m.Map(target, Code)) = 0xD65F03C0;
        for (int i = 0; i < 100; i++)
        {
            m.Pc = start;
            m.X[2] = target;
            Assert.Equal(Syscall, m.RunOn());
        }
        m.Pc = start;
        m.X[2] = 0;
        Assert.Equal(Fault, m.RunOn());
        Assert.Equal(Exec, m.EventAccess);
        Assert.Equal(0UL, m.EventAddress);
    }

    [Theory, MemberData(nameof(Ways))]
    public void ManyPagesFlushedAtOnceAreAllGone(string how)
    {
        using var m = new Machine(how);
        const int pages = 900;
        // ldr x1, [x2]; add x2, x2, #4096; add x0, x0, x1; subs x3, x3, #1; b.ne back; svc #0
        m.Program(LdrX1AtX2, 0x91400442, 0x8B010000, 0xF1000463, 0x54FFFF81, Svc);
        ulong one = m.Page(), two = m.Page();
        *m.At(one) = 1;
        *m.At(two) = 3;
        foreach (ulong page in new[] { one, two, one })
        {
            for (int i = 0; i < pages; i++) m.Map(DataAt + (ulong)i * 4096, ReadOnly, page);
            m.Flush(DataAt, DataAt + pages * 4096);
            (m.Pc, m.X[0], m.X[2], m.X[3]) = (CodeAt, 0, DataAt, pages);
            Assert.Equal(Syscall, m.RunOn());
            Assert.Equal(pages * *m.At(page), m.X[0]);
        }
    }

    [Theory, MemberData(nameof(Ways))]
    public void APageBesideOneInUseKeepsItsOwnPermissions(string how)
    {
        using var m = new Machine(how);
        m.Program(LdrX1AtX2, Svc, StrX1AtX2, Svc);
        m.Map(DataAt, Data);
        m.Map(DataAt + 0x1000, ReadOnly);
        m.Map(DataAt + 0x2000, Data & ~D);
        m.Map(DataAt + 0x3000, Data & ~A);
        m.Map(DataAt + 0x4000, V | X | U | A);                          // code that may not be read
        m.Map(DataAt + 0x5000, Data & ~U);                              // the kernel's
        m.Map(DataAt + 0x6000, Data);
        m.X[2] = DataAt;
        Assert.Equal(Syscall, m.RunOn());
        for (int i = 1; i < 7; i++)
        {
            ulong at = DataAt + (ulong)i * 4096;
            (m.Pc, m.X[2]) = (CodeAt, at);
            // (an entry that lacks only its mark of an access or of a store: the engine sets it, the virtual
            // machine has the kernel set it at a fault)
            bool marks = Marks(how);
            bool reads = i is 1 or 2 or 6 || (marks && i == 3);
            Assert.Equal(reads ? Syscall : Fault, m.RunOn());
            (m.Pc, m.X[2]) = (CodeAt + 8, at);
            bool writes = i == 6 || (marks && i is 2 or 3);
            Assert.Equal(writes ? Syscall : Fault, m.RunOn());
            if (!writes) Assert.Equal((Write, at >> 12), (m.EventAccess, m.EventAddress >> 12));
        }
    }

    [Theory, MemberData(nameof(Ways))]
    public void AnAddressSpaceIsItsOwn(string how)
    {
        using var m = new Machine(how);
        m.Program(LdrX1AtX2, Svc);
        ulong code = *m.Entry(CodeAt) >> 10 << 12, other = m.Page();
        m.Map(CodeAt, Code, code, other);
        *m.At(m.Map(DataAt, Data)) = 10;
        *m.At(m.Map(DataAt, Data, null, other)) = 20;
        m.X[2] = DataAt;
        for (int i = 0; i < 5000; i++)
        {
            // (more turns than there are names for address spaces in the processor's TLB)
            bool first = i % 2 == 0;
            m.SetSpace(first ? m.Root : other);
            m.Pc = CodeAt;
            Assert.Equal(Syscall, m.RunOn());
            Assert.Equal(first ? 10UL : 20UL, m.X[1]);
        }
    }

    [Theory, MemberData(nameof(Ways))]
    public void MoreTablesThanThereIsRoomForAreMadeAgain(string how)
    {
        using var m = new Machine(how);
        // One page of every 2 MiB, 5,000 times: each is a table of the processor's. Here one table stands for them all.
        m.Program(LdrX1AtX2, 0x91480042, 0x8B010000, 0xF1000463, 0x54FFFF81, Svc); // (add x2, x2, #0x200000)
        const ulong from = 0x10_0000_0000;
        const int times = 5000;
        ulong page = m.Map(from, ReadOnly), table = *m.Entry(from, 1);
        *m.At(page) = 1;
        for (int i = 0; i < times; i++) *m.Entry(from + (ulong)i * 0x20_0000, 1) = table;
        (m.X[0], m.X[2], m.X[3]) = (0, from, times);
        Assert.Equal(Syscall, m.RunOn());
        Assert.Equal((ulong)times, m.X[0]);
    }

    [Theory, MemberData(nameof(Ways))]
    public void WhatIsNoInstructionOfTheGuestsIsAnEvent(string how)
    {
        using var m = new Machine(how);
        m.Program(Nop, Brk7, Udf, LdxrX1AtX2, Svc);
        m.Pc = CodeAt;
        Assert.Equal(Breakpoint, m.RunOn());
        Assert.Equal((CodeAt + 4, Brk7), (m.Pc, (uint)m.EventWord));
        m.Pc += 4;
        Assert.Equal(Illegal, m.RunOn());
        Assert.Equal((CodeAt + 8, Udf), (m.Pc, (uint)m.EventWord));
        m.Pc += 4;
        m.Map(DataAt, Data);
        // A load-exclusive that is not aligned (across 16 bytes: within them newer hardware allows it)
        m.X[2] = DataAt + 12;
        Assert.Equal(Misaligned, m.RunOn());
        Assert.Equal((CodeAt + 12, DataAt + 12), (m.Pc, m.EventAddress));
        m.X[2] = DataAt;
        Assert.Equal(Syscall, m.RunOn());
        m.Pc = CodeAt + 2;
        Assert.Equal(Misaligned, m.RunOn());
        Assert.Equal(CodeAt + 2, m.EventAddress);
    }

    [Theory, MemberData(nameof(Ways))]
    public void TheIdentificationRegistersAreTheGuestCpus(string how)
    {
        using var m = new Machine(how);
        // mrs x0, ID_AA64ISAR0_EL1; mrs x1, MIDR_EL1; mrs x2, TPIDRRO_EL0; wfe; mrs x3, CNTFRQ_EL0; mrs x4, CNTVCT_EL0; mrs x5, CNTVCT_EL0; svc #0
        m.Program(0xD5380600, 0xD5380001, 0xD53BD062, 0xD503205F, 0xD53BE003, 0xD53BE044, 0xD53BE045, Svc);
        m.X[2] = 1;
        Assert.Equal(Syscall, m.RunOn());
        Assert.Equal(1_000_000_000UL, m.X[3]);                          // its counter counts its instructions, at a gigahertz
        Assert.True(m.X[5] > m.X[4]);
        Assert.Equal(2UL, m.X[0] >> 4 & 15);                            // AES with PMULL
        Assert.Equal(0UL, m.X[1] >> 24);                                // no implementer: not the host's CPU
        Assert.Equal(0UL, m.X[2]);
    }

    [Theory, MemberData(nameof(Ways))]
    public void TheCounterIsTheKernelsClockWhereTheHostToldIt(string how)
    {
        // The host's clock, as two numbers of the stopwatch: told before the CPU is made, and the kernel is told so
        var clock = new GuestClock(Stopwatch.GetTimestamp() - 5 * Stopwatch.Frequency, 1_000_000_000_000);
        using var m = new Machine(how, $"clock={clock.Start},{clock.Offset}");
        Assert.Equal(1, m.CounterIsClock);
        // mrs x3, CNTFRQ_EL0; mrs x4, CNTVCT_EL0; add x0, x0, #1; mrs x5, CNTVCT_EL0; svc #0
        m.Program(0xD53BE003, 0xD53BE044, AddX0X0One, 0xD53BE045, Svc);
        long before = clock.Now;
        Assert.Equal(Syscall, m.RunOn());
        long after = clock.Now;
        Assert.Equal(1_000_000_000UL, m.X[3]);
        Assert.InRange((long)m.X[4], before, after);
        Assert.InRange((long)m.X[5], (long)m.X[4], after);
        Assert.InRange(before, 1_005_000_000_000, 1_006_000_000_000);
        // Another clock (one that goes on from a snapshot's), told again before the kernel runs: the CPU's from then on
        var later = clock with { Offset = 9_000_000_000_000 };
        m.Option($"clock={later.Start},{later.Offset}");
        Assert.Equal(1, m.CounterIsClock);
        m.Pc = CodeAt;
        Assert.Equal(Syscall, m.RunOn());
        Assert.InRange((long)m.X[5], 9_005_000_000_000, 9_006_000_000_000);
    }

    /// <summary>CRC-32C a bit at a time: the polynomial 0x1EDC6F41 reflected, no inversion, as the CPU's CRC32C instructions continue a value.</summary>
    private static uint Crc32cBitwise(uint crc, ReadOnlySpan<byte> bytes)
    {
        foreach (byte b in bytes)
        {
            crc ^= b;
            for (int i = 0; i < 8; i++) crc = (crc >> 1) ^ (0x82F63B78 & (uint)-(int)(crc & 1));
        }
        return crc;
    }

    [Fact]
    public void TheCpuComputesCrc32cForTheKernel()
    {
        using var m = new Machine("engine");
        // The check value of CRC-32C (iSCSI's): of "123456789", from all ones and inverted
        const ulong at = 0x20_0000;
        "123456789"u8.CopyTo(m.Bytes(at, 9));
        Assert.Equal(0xE3069283u, ~m.Crc32c(0xFFFFFFFF, at, 9));
        Assert.Equal(0x12345678u, m.Crc32c(0x12345678, at, 0));

        // Every length that has another tail, at every place in a word, against the checksum a bit at a time;
        // and a block's worth and more, as a file system's metadata is
        var random = new Random(32);
        Span<byte> data = m.Bytes(at, 3 * 4096 + 64);
        random.NextBytes(data);
        foreach (int offset in (int[])[0, 1, 2, 3, 4, 5, 6, 7, 13])
        {
            for (int length = 0; length <= 300; length++)
            {
                uint from = (uint)random.Next();
                Assert.Equal(Crc32cBitwise(from, data.Slice(offset, length)), m.Crc32c(from, at + (ulong)offset, (ulong)length));
            }
            foreach (int length in (int[])[1023, 1024, 4092, 4096, 4097, 8192, 3 * 4096 + 51])
                Assert.Equal(Crc32cBitwise(~0u, data.Slice(offset, length)), m.Crc32c(~0u, at + (ulong)offset, (ulong)length));
        }
        // Continued from a value: two parts are the whole
        uint whole = m.Crc32c(7, at, 5000), first = m.Crc32c(7, at, 1234);
        Assert.Equal(whole, m.Crc32c(first, at + 1234, 5000 - 1234));
        // The last bytes of the kernel's memory, and nothing outside it
        Assert.Equal(Crc32cBitwise(1, m.Bytes(Machine.MemorySize - 100, 100)), m.Crc32c(1, Machine.MemorySize - 100, 100));
        Assert.Throws<InvalidOperationException>(() => m.Crc32c(1, Machine.MemorySize - 100, 101));
        Assert.Throws<InvalidOperationException>(() => m.Crc32c(1, Machine.MemorySize + 1, 0));
        Assert.Throws<InvalidOperationException>(() => m.Crc32c(1, 0, ulong.MaxValue));
    }

    [Fact]
    public void ACpuThatWasToldNoClockSaysThatItsCounterIsNone()
    {
        using var m = new Machine("engine");
        Assert.Equal(0, m.CounterIsClock);
        Assert.Contains("not a clock", m.OptionRefused("clock=soon"));
        Assert.Equal(0, m.CounterIsClock);
    }

    [Theory, MemberData(nameof(Ways))]
    public void ABudgetOfOneIsOneInstruction(string how)
    {
        using var m = new Machine(how);
        m.Program(AddX0X0One, AddX0X0One, LdrX1AtX2, Svc);
        ulong page = m.Map(DataAt, Data);
        *m.At(page) = 99;
        m.X[2] = DataAt;
        for (int i = 1; i <= 3; i++)
        {
            Assert.Equal(Budget, m.Run(1));
            Assert.Equal(0, m.Left);
            Assert.Equal(CodeAt + (ulong)i * 4, m.Pc);
        }
        Assert.Equal((2UL, 99UL), (m.X[0], m.X[1]));
        Assert.Equal(Syscall, m.Run(1));
    }

    [Theory, MemberData(nameof(Ways))]
    public void ASliceEndsAndAnInterruptEndsItSooner(string how)
    {
        using var m = new Machine(how);
        m.Program(Self);
        Assert.Equal(Budget, m.Run());
        Assert.Equal((0L, CodeAt), (m.Left, m.Pc));
        Assert.Equal(Budget, m.Run(0));
        m.IrqWord = 1;
        Assert.Equal(Interrupt, m.Run());
        m.IrqWord = 0;
        Assert.Equal(Budget, m.Run());

        // While the guest's code runs, from another thread (the word is looked at with several CPUs, or at a tick)
        if (how == "engine") return;
        var raised = new Thread(() => { Thread.Sleep(20); Volatile.Write(ref m.IrqWord, 1); });
        raised.Start();
        long start = Stopwatch.GetTimestamp();
        int kind = m.Run(20_000_000_000);                               // (20 s, were it not for the interrupt)
        raised.Join();
        Assert.Equal(Interrupt, kind);
        Assert.True(Stopwatch.GetElapsedTime(start) < TimeSpan.FromSeconds(5));
        Assert.True(m.Left > 0);
    }

    /// <summary>
    /// kw_cpu_init of a CPU whose engine it makes leaves that engine as it is, which has no code to forget (forgetting
    /// it emptied and filled tables of 20 MiB that a new engine has not used); kw_cpu_init and kw_host_reset of a CPU
    /// that has run forget its code, and the code of a page that changed is made anew.
    /// </summary>
    [Fact]
    public void ANewCpuHasNoCodeToForgetAndOneSetUpAgainForgetsItsOwn()
    {
        using var m = new Machine("engine");
        Assert.Equal(0, m.CodeForgotten());
        m.Program(MovzX(0, 1), Svc);
        uint* code = (uint*)m.At(*m.Entry(CodeAt) >> 10 << 12);
        for (int i = 0; i < 20; i++)
        {
            m.Pc = CodeAt;
            Assert.Equal(Syscall, m.RunOn());
            Assert.Equal(1UL, m.X[0]);
        }

        // (the page changes, and the kernel says nothing of it but that the CPU is as new)
        code[0] = MovzX(0, 2);
        m.Init();
        Assert.Equal(1, m.CodeForgotten());
        m.Pc = CodeAt;
        Assert.Equal(Syscall, m.RunOn());
        Assert.Equal(2UL, m.X[0]);

        code[0] = MovzX(0, 3);
        m.HostReset();
        Assert.Equal(2, m.CodeForgotten());
        m.Pc = CodeAt;
        Assert.Equal(Syscall, m.RunOn());
        Assert.Equal(3UL, m.X[0]);
    }

    [Theory, MemberData(nameof(Ways))]
    public void CodeThatTheGuestWritesRunsOnceItHasSaidSo(string how)
    {
        using var m = new Machine(how);
        // str w1, [x2]; dc cvau, x2; dsb ish; ic ivau, x2; dsb ish; isb; blr x2; svc #0
        m.Program(0xB9000041, 0xD50B7B22, 0xD5033B9F, 0xD50B7522, 0xD5033B9F, 0xD5033FDF, 0xD63F0040, Svc);
        ulong page = m.Map(DataAt, Data | X);
        ((uint*)m.At(page))[1] = 0xD65F03C0;                            // ret
        m.X[2] = DataAt;
        for (int i = 1; i < 50; i++)
        {
            m.Pc = CodeAt;
            m.X[1] = MovzX(0, i);
            Assert.Equal(Syscall, m.RunOn());
            Assert.Equal((ulong)i, m.X[0]);
        }
    }

    [Theory, MemberData(nameof(Ways))]
    public void CodeThatTheKernelWritesRunsOnceItSaysSoOfThePage(string how)
    {
        using var m = new Machine(how);
        m.Program(MovzX(0, 1), Svc);
        ulong page = *m.Entry(CodeAt) >> 10 << 12;
        uint* code = (uint*)m.At(page);
        for (int i = 1; i < 50; i++)
        {
            m.Pc = CodeAt;
            code[0] = MovzX(0, i);
            // (kw_flush_icache, by the page of memory: a flush of the mapping says nothing of it since version 5)
            m.Wrote(page);
            Assert.Equal(Syscall, m.RunOn());
            Assert.Equal((ulong)i, m.X[0]);
        }
    }
}

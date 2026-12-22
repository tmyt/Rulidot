// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Mayuki Sawatari
using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace Rulidot.GuestCpu;

/// <summary>Counters of the kernel's CPU for guest code (<see cref="KernelCpu"/>).</summary>
/// <param name="Engine">The engine's own: blocks, code, exits, its interpreter.</param>
/// <param name="Runs">Calls of kw_run.</param>
/// <param name="NativeInstructions">Guest instructions that ran as blocks' code.</param>
/// <param name="InEngine">With RULIDOT_CPU_TIMES=1: the time in the engine.</param>
/// <param name="InRun">With RULIDOT_CPU_TIMES=1: the time in kw_run as a whole.</param>
public sealed record GuestCpuStatistics(CpuEngineStatistics Engine, long Runs, long NativeInstructions, TimeSpan InEngine = default, TimeSpan InRun = default);

/// <summary>
/// The kernel's CPU for guest code (docs/guest-cpu-engine.md): the kernel's contract with its CPU (upstream
/// include/kw_emu.h, which upstream's emulator kwemu answers in upstream's kernel) answered by the engine
/// (<see cref="CpuEngine"/>). The guest's code runs on the engine, which has every instruction of the guest's CPU
/// (its blocks, and its own interpreter behind them), and every event the kernel sees is made here as the contract
/// has them.
/// </summary>
/// <remarks>
/// <para>
/// This is a part of the kernel, not of its host: it reads the kernel's structures (<c>struct kw_cpu</c>,
/// <c>struct kw_regs</c>, the page tables), and it is under the kernel's license. A host has no reference to this
/// assembly, and says nothing to it but through the kernel: what a machine was asked for goes to it and what it
/// reports comes from it as words in a page of the kernel's memory, by exports of the kernel
/// (<see cref="Seat.Option"/>, <see cref="Seat.Text"/>, <see cref="Seat.Close"/>). Every instance opens its
/// own <see cref="Seat"/> and attaches its memory. The saved kernel calls the methods of this object
/// directly. A kernel compiled at startup uses the same methods through <see cref="Seat.Imports"/>.
/// </para>
/// <para>
/// The engine reads the guest's page tables itself (the Sv48 layout of include/kw_emu.h: it never writes an entry,
/// and where an entry lacks a bit the access is a fault, which the kernel answers), and drops what it knows at the
/// kernel's flushes. Code is translated the first time it is reached.
/// </para>
/// <para>
/// What is other than kwemu has it: a store into code takes effect when the code's page is next entered from
/// another page, at the next IC IVAU of the code or at a flush of its mapping, not at the next instruction: as on
/// hardware, which asks for the IC IVAU. NZCV in an event's registers is what the guest's code can still read:
/// flags that the code is about to set again without reading them may be older ones.
/// </para>
/// <para>
/// Several CPUs (an SMP kernel): every CPU is an instance of the kernel in threads of its own, with its own
/// <c>struct kw_cpu</c>, and has an engine of its own here, with its own code and TLBs (<see cref="Seat"/>). The
/// engines know of each other (<see cref="CpuEnginePeers"/>): atomic instructions are the host's locked ones, an
/// IC IVAU on one CPU reaches every engine before it runs another block, and generated code reads the CPU's word of
/// pending interrupts at every block, so that another CPU's request (a TLB flush, say) does not wait for the end
/// of a slice. The kernel has every CPU flush its own TLB.
/// </para>
/// </remarks>
public sealed unsafe partial class KernelCpu : IDisposable
{
    private const int EventBudget = 0, EventSyscall = 1, EventFault = 2, EventIllegal = 3, EventBreakpoint = 4, EventMisaligned = 5, EventInterrupt = 6;
    private const int AccessRead = 0, AccessWrite = 1, AccessExec = 2;
    // struct kw_cpu's public fields
    private const int CpuPhysBase = 0, CpuPgd = 8, CpuIrqPending = 16, CpuBudget = 24, CpuIcount = 32, CpuEvKind = 40, CpuEvAccess = 44, CpuEvAddr = 48, CpuEvInsn = 56;
    private const int RegsNzcv = 264;
    // (blocks made as CIL: from 128 to 512 Node.js's session takes the same, a stretch being a tenth of a
    // microsecond of the engine's interpreter, and the JIT's threads a sixth less at 256 than at 128, a third at 512)
    private const int DefaultIlHot = 256;
    // x64 machine code is made of code that has been reached eight times (docs/guest-cpu-engine.md, Machine code of
    // hot code only): a third less memory for the host while the .NET SDK builds in the guest, in the same time
    private const int DefaultNativeHot = 8;
    private const ulong PteV = 1, PteR = 2, PteW = 4, PteX = 8, PteU = 16, PteA = 64, PteD = 128, PpnMask = (1UL << 44) - 1;
    // (diagnostics: RULIDOT_CPU_SYSCALLS=1 counts the guest's system calls by their number, x8; the last count is of
    // every number from this one on)
    private const int SystemCallNumbers = 512;
    private static readonly bool s_countSystemCalls = Environment.GetEnvironmentVariable("RULIDOT_CPU_SYSCALLS") == "1";
    // (diagnostics: RULIDOT_CPU_CLOCK=0 leaves the guest's counter no clock, whatever the kernel's host tells: it counts
    // instructions as kwemu's, and the kernel's vDSO makes system calls for the time, to compare)
    private static readonly bool s_noClock = Environment.GetEnvironmentVariable("RULIDOT_CPU_CLOCK") == "0";

    private readonly CpuEngineOptions _options;
    private readonly Lock _gate = new();
    private volatile Core[] _cores = [];

    /// <param name="severalCpus">The kernel may start more CPUs than one: their engines are peers.</param>
    /// <param name="engine">
    /// What the engine makes of the guest's code, by name (<see cref="Engines"/>): "interpreter", nothing, its
    /// interpreter runs all of it; "il", blocks of hot code as CIL for the runtime's JIT, with the interpreter for
    /// the rest; "jit", blocks as machine code of the engine's own (x64 or arm64), with the interpreter for what has
    /// no translation. Null: the best this process can have, or what RULIDOT_CPU_BACKEND says (il, none). One
    /// that this process cannot have gives way to the next (jit, il, interpreter), and <see cref="Notes"/> says so.
    /// </param>
    /// <param name="shared">
    /// For one more CPU of a machine: what the machine's first has to share (<see cref="Shared"/>). Each CPU of a
    /// machine is an instance of the kernel, with the kernel's assembly loaded for itself and this type in it.
    /// </param>
    /// <param name="cpus">How many CPUs the machine may come to have (with a hypervisor: the virtual processors of its partition).</param>
    /// <param name="hypervisor">
    /// Whether the engine's code runs in a virtual machine of the host's hypervisor (<see cref="Hypervisors"/>):
    /// "off"; "auto", where this process can have one, and as ever where not (<see cref="Notes"/> says why);
    /// "required", and the CPU is not made where it cannot (it is the engine's machine code that runs there on x64, on
    /// Windows with the Windows Hypervisor Platform and on Linux with KVM; and the guest's own code on arm64, on Windows
    /// with the Windows Hypervisor Platform, and on macOS on Apple silicon by Hypervisor.framework, where the process
    /// has the entitlement for it). Null: what RULIDOT_HYPERVISOR says, or "off".
    /// </param>
    /// <param name="hypervisorMode">
    /// With a hypervisor, how the engine and the machine hand work to each other (<see cref="HypervisorModes"/>):
    /// "latency", the virtual processor stays in the machine on a thread of its own, and the two hand calls and
    /// faults to each other through memory without exits, which takes a core of the host's beside the kernel's
    /// while the guest runs; "efficiency", every way out of the engine's code and every page fault is an exit, of
    /// microseconds each, and no core waits (on macOS: a thread that runs the guest's code runs a virtual processor of
    /// its own, as far as the process has them, and each side sleeps while the other works where it has none; and, on
    /// macOS and on Windows on Arm, the stretches between the kernel's calls run on the engine's own code, with no
    /// exit at all, RULIDOT_CPU_HVF_STRETCH and RULIDOT_CPU_WHP_STRETCH).
    /// Null: what RULIDOT_HYPERVISOR_MODE says, or "latency".
    /// </param>
    public KernelCpu(bool severalCpus = false, string? engine = null, object? shared = null, int cpus = 1, string? hypervisor = null, string? hypervisorMode = null)
    {
        // (RULIDOT_CPU_CACHE_MB: the size of a CPU's code cache; RULIDOT_CPU_MAP, _TLB, _GROUPS: the guest
        // registers held in host registers, as 31,8,9,...; the TLB's entries; 0 for no access groups: to try others)
        static string? Env(string name) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } v ? v : null;
        var defaults = new CpuEngineOptions();
        CpuBackend asked = engine switch
        {
            null => defaults.Backend,
            "interpreter" => CpuBackend.None,
            "il" => CpuBackend.Il,
            "jit" => CpuBackend.Native,
            _ => throw new ArgumentException($"no such engine for guest code: {engine} ({string.Join(", ", Engines)})", nameof(engine)),
        };
        CpuBackend backend = asked == CpuBackend.Native && !CpuEngine.IsSupported ? CpuBackend.Il : asked;
        if (backend == CpuBackend.Il && !CpuEngine.IlSupported) backend = CpuBackend.None;
        // (asked for by name and not to be had: said in the log. Without a name the best is taken, silently)
        if (engine is not null && backend != asked)
            _gaveWay = $"the guest CPU engine cannot be \"{engine}\" in this process ({(asked == CpuBackend.Native ? CpuEngine.WhyNot(CpuEngine.DefaultHost) : "the runtime compiles no dynamic methods here")}): it is \"{NameOf(backend)}\"";
        // (but where macOS forbids it, that is for how the process was started, which is the user's to change)
        else if (backend != asked && CpuEngine.MacOSForbids(CpuEngine.DefaultHost))
            _gaveWay = $"the guest CPU engine makes no machine code of its own here: {CpuEngine.WhyNot(CpuEngine.DefaultHost)}";

        // The host's hypervisor: as asked for, else as the environment says, else not
        string use = hypervisor ?? Env("RULIDOT_HYPERVISOR") ?? "off";
        string mode = hypervisorMode ?? Env("RULIDOT_HYPERVISOR_MODE") ?? "latency";
        if (!Hypervisors.Contains(use))
            throw new ArgumentException($"{(hypervisor is null ? "RULIDOT_HYPERVISOR" : "hypervisor")}: no such choice: {use} ({string.Join(", ", Hypervisors)})");
        if (!HypervisorModes.Contains(mode))
            throw new ArgumentException($"{(hypervisorMode is null ? "RULIDOT_HYPERVISOR_MODE" : "hypervisor mode")}: no such mode: {mode} ({string.Join(", ", HypervisorModes)})");
        // (why not, as the platform says: /dev/kvm that this user cannot open, the Windows feature turned off)
        string? cannot = use == "off" ? null
            // (the guest's code as it is, which needs no code of the engine's, whether the process can have any or not; an
            // engine asked for by name is another wish)
            : CpuEngine.UnchangedHost && asked == CpuBackend.Native ? CpuEngine.WhyNoHypervisor()
            : backend != CpuBackend.Native ? $"the guest CPU engine makes no machine code here (it is \"{NameOf(backend)}\")"
            : CpuEngine.WhyNoHypervisor();
        if (use == "required" && cannot is not null)
            throw new InvalidOperationException($"the guest CPU engine's code cannot run in a virtual machine of the host's hypervisor, which was required: {cannot}");
        if (use == "auto" && cannot is not null)
            _hypervisorNote = $"the guest CPU engine's code runs as ever, in no virtual machine of the host's hypervisor: {cannot}";

        _options = new CpuEngineOptions
        {
            SvcExits = true,
            CodeCacheBytes = Env("RULIDOT_CPU_CACHE_MB") is { } mb ? int.Parse(mb) << 20 : defaults.CodeCacheBytes,
            Mapped = Env("RULIDOT_CPU_MAP") is { } map ? [.. map.Split(',').Select(int.Parse)] : defaults.Mapped,
            TlbEntries = Env("RULIDOT_CPU_TLB") is { } tlb ? int.Parse(tlb) : defaults.TlbEntries,
            AccessGroups = Env("RULIDOT_CPU_GROUPS") != "0",
            Spaces = Env("RULIDOT_CPU_SPACES") is { } spaces ? int.Parse(spaces) : defaults.Spaces,
            // (each address space with the registers its own code refers to most, unless a map is given or
            // RULIDOT_CPU_ADAPT=0 says no)
            AdaptRegisters = Env("RULIDOT_CPU_MAP") is null && Env("RULIDOT_CPU_ADAPT") != "0",
            Peers = severalCpus || shared is not null ? new CpuEnginePeers(shared) : null,
            PollInterrupts = severalCpus,
            // (the contract's version 5: the kernel says which pages it has given other contents, kw_flush_icache,
            // and its flushes speak of mappings alone)
            FlushesTellContents = false,
            // Where the engine makes no machine code of its own, its blocks are CIL for the runtime's JIT; where the
            // runtime compiles no dynamic methods either, it makes no blocks and interprets (RULIDOT_CPU_BACKEND=none too)
            Backend = backend,
            // (blocks made as CIL: code is interpreted by the engine until
            // it has been reached so often, RULIDOT_CPU_IL_HOT; then its block is compiled in the background.
            // 0: at once, before it runs)
            IlHot = Env("RULIDOT_CPU_IL_HOT") is { } hot ? int.Parse(hot) : DefaultIlHot,
            // (x64 machine code: the same for it, RULIDOT_CPU_HOT; 0: a block is made the first time)
            NativeHot = Env("RULIDOT_CPU_HOT") is { } nativeHot ? int.Parse(nativeHot) : DefaultNativeHot,
            // The engine runs every instruction itself, behind its blocks by its interpreter
            Complete = true,
            // (generated code in a virtual machine of the host's hypervisor, the Windows Hypervisor Platform or KVM,
            // with the guest's memory by the machine's page tables; machine code)
            Hypervisor = use != "off" && cannot is null,
            HypervisorRequired = use == "required",
            HypervisorEfficiency = mode == "efficiency",
            // (one virtual processor for each CPU the machine may have, in the one partition they share)
            HypervisorProcessors = cpus,
        };
    }

    /// <summary>The choices a host can ask for the host's hypervisor by (the constructor's hypervisor).</summary>
    public static string[] Hypervisors => ["off", "auto", "required"];

    /// <summary>The modes a host can ask for the host's hypervisor in (the constructor's hypervisorMode).</summary>
    public static string[] HypervisorModes => ["latency", "efficiency"];

    private readonly string? _hypervisorNote;

    /// <summary>
    /// Whether this process can have the engine: it makes x64 code (Linux and Windows) and arm64 code (Linux, Windows
    /// and macOS), and elsewhere its blocks as CIL, wherever the runtime compiles dynamic methods.
    /// </summary>
    public static bool IsSupported => CpuEngine.IsSupported || CpuEngine.IlSupported || CpuEngine.AloneSupported;

    /// <summary>
    /// The module that implements the kernel's guest CPU contract.
    /// </summary>
    public const string ImportModule = "rulidot_cpu";

    /// <summary>One engine per CPU in both the saved kernel and the runtime compiler.</summary>
    public static Seat Open() => new();

    /// <summary>The version of the contract that this CPU answers (KW_ABI_VERSION of include/kw_emu.h).</summary>
    public const int AbiVersion = 7;

    /// <summary>
    /// The clock of the kernel's host, where the host has told it (<see cref="Seat.Option"/>, "clock"): the guest's
    /// counter (CNTVCT_EL0) is then that clock on every CPU, and the kernel is told so (kw_counter_is_clock, the
    /// contract's version 6), which lets the guest compute the time from the counter, by the kernel's vDSO. Null:
    /// the counter counts the guest's instructions, as kwemu's.
    /// </summary>
    public GuestClock? Clock
    {
        get => _clock;
        set
        {
            _clock = value;
            foreach (Core c in _cores) c.Engine.Clock = value;
        }
    }

    private GuestClock? _clock;

    /// <summary>Whether the engine's blocks are CIL for the runtime's JIT here (<see cref="CpuBackend.Il"/>), and not machine code of its own.</summary>
    public bool MakesCil => _options.Backend == CpuBackend.Il && !RunsUnchanged;

    /// <summary>Whether the engine makes no blocks here and interprets everything (<see cref="CpuBackend.None"/>).</summary>
    public bool Interprets => _options.Backend == CpuBackend.None && !RunsUnchanged;

    /// <summary>Whether the guest's code runs as it is, in a virtual machine of the host's hypervisor (macOS on Apple silicon, and Windows on Arm: CpuEngine.Unchanged.cs), and the engine makes nothing of it.</summary>
    public bool RunsUnchanged => _options.Hypervisor && CpuEngine.UnchangedHost;

    /// <summary>What a host's log should say of this CPU when it starts, a line each.</summary>
    public string[] Notes
    {
        get
        {
            List<string> notes = [];
            if (_gaveWay is not null && !RunsUnchanged) notes.Add(_gaveWay);
            if (_hypervisorNote is not null) notes.Add(_hypervisorNote);
            if (MakesCil) notes.Add("the guest CPU engine makes its blocks as CIL for the runtime's JIT");
            if (Interprets) notes.Add("the guest CPU engine makes no blocks: it interprets the guest's code");
            if (ReturnsAreChecked && !_options.Hypervisor) notes.Add("this process has a shadow stack: the guest CPU engine makes the guest's calls and returns jumps");
            if (RunsUnchanged) notes.Add($"the guest's code runs unchanged in a virtual machine of {CpuEngine.UnchangedPlatform} ({HypervisorMode})");
            else if (_options.Hypervisor) notes.Add($"the guest CPU engine runs its code in a virtual machine of {GuestCpu.Hypervisor.PlatformName} ({HypervisorMode})");
            return [.. notes];
        }
    }

    /// <summary>Why a process cannot have this CPU (<see cref="IsSupported"/> false), for a host's log.</summary>
    public static string Unsupported
        => $"the guest CPU engine needs a 64-bit process, and this one is {RuntimeInformation.ProcessArchitecture} on {RuntimeInformation.OSDescription}";

    /// <summary>The names a host can ask for an engine by (the constructor's engine).</summary>
    public static string[] Engines => ["interpreter", "il", "jit"];

    private readonly string? _gaveWay;

    private static string NameOf(CpuBackend backend) => backend switch { CpuBackend.None => "interpreter", CpuBackend.Il => "il", _ => "jit" };

    /// <summary>Which engine this is, by the name a host asks for one (<see cref="Engines"/>).</summary>
    public string Engine => NameOf(_options.Backend);

    /// <summary>
    /// The engine in a few words, for a log: what it makes of the guest's code (the instruction set of its machine
    /// code, CIL, or nothing), and whether an emulated CPU runs its code (RULIDOT_CPU_HOST, for testing).
    /// </summary>
    public string Description => RunsUnchanged ? $"the guest's code unchanged in a virtual machine of {CpuEngine.UnchangedPlatform} ({HypervisorMode})" : _options.Backend switch
    {
        CpuBackend.None => "the guest CPU engine, its interpreter alone",
        CpuBackend.Il => "the guest CPU engine, blocks as CIL for the runtime's JIT",
        _ => $"the guest CPU engine, {(CpuEngine.DefaultHost == System.Runtime.InteropServices.Architecture.Arm64 ? "arm64" : "x64")} code"
            + (CpuEngine.DefaultHostIsEmulated ? " on an emulated CPU (RULIDOT_CPU_HOST)" : "")
            + (_options.Hypervisor ? $" in a virtual machine of {GuestCpu.Hypervisor.PlatformName} ({HypervisorMode})" : ""),
    };

    // (the efficiency mode on macOS and on Windows on Arm: the stretches between the kernel's calls on the engine's own code, CpuEngine.Unchanged.cs)
    private string Stretches => CpuEngine.StretchMost > 0 && CpuEngine.CanStretch(_options) ? $", and stretches of up to {CpuEngine.StretchMost:N0} instructions on the engine's code" : "";

    /// <summary>How the engine and the virtual machine hand work to each other (the constructor's hypervisorMode).</summary>
    private string HypervisorMode => RunsUnchanged && AppleHypervisor.IsHost ? (_options.HypervisorEfficiency ? (AppleProcessor.LanesOn ? "efficiency: with exits, a virtual processor for each thread" : "efficiency: each side sleeps while the other works") + Stretches : "latency: without exits")
        : RunsUnchanged && Arm64Machine.IsHost ? (_options.HypervisorEfficiency ? "efficiency: with exits" + Stretches : "latency: without exits")
        : _options.HypervisorEfficiency ? $"efficiency: with exits{(GuestCpu.Hypervisor.ProcessorPerThread ? ", a virtual processor for each thread" : "")}"
        : "latency: without exits";

    /// <summary>
    /// Whether the host checks returns against a shadow stack (Windows, on CPUs that have one): the engine then
    /// does without the host's calls and returns for the guest's (<see cref="CpuEngine.ReturnsAreChecked"/>).
    /// </summary>
    public static bool ReturnsAreChecked => CpuEngine.ReturnsAreChecked;

    public GuestCpuStatistics Statistics
    {
        get
        {
            Core[] cores = _cores;
            CpuEngineStatistics engine = default;
            foreach (Core c in cores) engine += c.Engine.Statistics;
            // (what the engine interpreted itself, CpuEngine.Interpreter.cs, it counted with what its code ran)
            return new(engine, cores.Sum(c => c.Runs), cores.Sum(c => c.Native) - engine.OwnInstructions,
                Stopwatch.GetElapsedTime(0, cores.Sum(c => c.EngineTicks)), Stopwatch.GetElapsedTime(0, cores.Sum(c => c.RunTicks)));
        }
    }

    /// <summary>
    /// The counters by name, as numbers a host can show or a test can read without this assembly's types
    /// (<see cref="Statistics"/> has them all): times in milliseconds, sizes in bytes. Of "instructions", those of
    /// "instructionsInBlocks" ran as blocks' code and those of "instructionsInterpreted" in the engine's interpreter;
    /// of the latter, "instructionsNotInBlocks" are what blocks do not hold (the rest is the first tier of the CIL
    /// back end: code whose block is not made yet). Where the guest's code runs unchanged (<see cref="RunsUnchanged"/>)
    /// nothing counts its instructions, and "instructionsInBlocks" are nanoseconds of it.
    /// </summary>
    public IReadOnlyDictionary<string, long> Counters
    {
        get
        {
            GuestCpuStatistics c = Statistics;
            CpuEngineStatistics e = c.Engine;
            var counters = new Dictionary<string, long>
            {
                ["instructions"] = c.NativeInstructions + e.OwnInstructions,
                ["instructionsInBlocks"] = c.NativeInstructions,
                ["instructionsInterpreted"] = e.OwnInstructions,
                ["instructionsNotInBlocks"] = e.OwnStepped,
                ["decodedPages"] = e.DecodedPages,
                ["runs"] = c.Runs,
                ["blocks"] = e.Blocks,
                ["blockInstructions"] = e.Instructions,
                ["translateMilliseconds"] = (long)e.TranslateTime.TotalMilliseconds,
                ["codeBytes"] = e.CodeBytes + e.StubBytes,
                ["exits"] = e.NativeExits,
                ["linkExits"] = e.LinkExits,
                ["indirectMisses"] = e.IndirectMisses,
                ["tlbFills"] = e.TlbFills,
                ["faults"] = e.Faults,
                ["handBacks"] = e.HandBacks,
                ["addressSpaceChanges"] = e.Switches,
                ["entriesBroughtBack"] = e.BroughtBack,
                // (the CPUs that have a virtual machine for the guest's code: with RULIDOT_HYPERVISOR=auto one may have
                // none, where another machine of the process has the host's one)
                ["unchangedCpus"] = RunsUnchanged ? _cores.Count(core => core.Engine.RunsUnchanged) : 0,
            };
            // (RULIDOT_CPU_SYSCALLS=1: "systemCalls", and "systemCall113" for each number that was called)
            if (SystemCalls is { } calls)
            {
                counters["systemCalls"] = calls.Sum();
                for (int number = 0; number < calls.Length; number++)
                    if (calls[number] != 0) counters[string.Create(CultureInfo.InvariantCulture, $"systemCall{number}")] = calls[number];
            }
            return counters;
        }
    }

    /// <summary>With RULIDOT_CPU_SYSCALLS=1: how often the guest made each system call, by its number (x8), on all CPUs; else null.</summary>
    private long[]? SystemCalls
    {
        get
        {
            if (!s_countSystemCalls) return null;
            long[] all = new long[SystemCallNumbers + 1];
            foreach (Core c in _cores)
                for (int number = 0; number < all.Length; number++) all[number] += c.SystemCalls![number];
            return all;
        }
    }

    /// <summary>What the CPU did, as lines for a host's log (the CLI's <c>-v</c>).</summary>
    public string[] Report()
    {
        GuestCpuStatistics c = Statistics;
        CpuEngineStatistics e = c.Engine;
        List<string> lines = [];
        if (RunsUnchanged && _cores.Any(core => core.Engine.RunsUnchanged))
        {
            lines.Add($"[host] cpu: {c.NativeInstructions / 1e6:N0} ms of the guest's code, {e.OwnInstructions:N0} instructions interpreted; {c.Runs:N0} runs, {e.Flushes:N0} flushes of the mappings, {e.Switches:N0} changes of the address space ({e.SwitchTime.TotalMilliseconds:F0} ms)");
            if (c.InRun > TimeSpan.Zero) lines.Add($"[host] cpu: {c.InRun.TotalMilliseconds:F0} ms in kw_run, of which {c.InEngine.TotalMilliseconds:F0} ms in the engine");
            if (SystemCallLine() is { } made) lines.Add(made);
            foreach (Core core in _cores)
                if (core.Engine.HypervisorReport is { } machine) lines.Add(machine);
            return [.. lines];
        }
        lines.Add($"[host] cpu: {c.NativeInstructions:N0} instructions in blocks, {e.OwnInstructions:N0} interpreted ({100.0 * e.OwnInstructions / Math.Max(1, c.NativeInstructions + e.OwnInstructions):F2}%) in {e.OwnStretches:N0} stretches; {c.Runs:N0} runs, {e.NativeExits:N0} exits from blocks ({e.LinkExits:N0} to link, {e.IndirectMisses:N0} indirect, {e.TlbFills:N0} TLB fills, {e.Faults:N0} faults, {e.HandBacks:N0} handed back, {e.TwoPageAccesses:N0} accesses in two pages)");
        if (e.DecodedPages != 0)
            lines.Add($"[host] cpu: the interpreter has the decoded form of {e.DecodedPages:N0} pages of code ({e.DecodedPages * 20:N0} KiB){(_cores.Any(core => core.Engine.InterpreterIsThreaded) ? ", and runs its forms as methods that jump to one another" : "")}");
        if (c.InRun > TimeSpan.Zero)
            lines.Add($"[host] cpu: {c.InRun.TotalMilliseconds:F0} ms in kw_run, of which {c.InEngine.TotalMilliseconds:F0} ms in the engine ({e.InBlocks.TotalMilliseconds:F0} in blocks made as CIL)");
        if (e.IlBytes > 0)
            lines.Add($"[host] cpu: blocks as CIL: {e.IlBytes / 1024:N0} KiB of CIL, the JIT's part {e.JitTime.TotalMilliseconds:F0} ms; {e.IlCompiledLater:N0} compiled in the background (waiting for the JIT {e.JitWait.TotalMilliseconds / Math.Max(1, e.IlCompiledLater + e.IlPromoted):F1} ms each), {e.IlPromoted:N0} promoted to regions, {e.IlStretches:N0} stretches interpreted before their code was made and {e.IlPendingHits:N0} before it was compiled");
        lines.Add($"[host] cpu: {e.Blocks:N0} blocks of {e.Instructions:N0} instructions translated in {e.TranslateTime.TotalMilliseconds:F0} ms, {e.CodeBytes / 1024:N0} KiB of code and {e.StubBytes / 1024:N0} KiB of stubs; {e.Invalidated:N0} blocks invalidated, {e.StoresIntoCode:N0} pages of code stored into, {e.PageRefills:N0} page slots filled ({e.PagesChecked:N0} pages checked block by block), {e.Flushes:N0} flushes of the mappings, {e.CacheFlushes} of the code; {e.Switches:N0} changes of the address space ({e.BroughtBack:N0} entries brought back in {e.SwitchTime.TotalMilliseconds:F0} ms){(e.Announced > 0 ? $"; {e.Announced:N0} pages checked for other CPUs' new code" : "")}");
        if (e.MapChanges != 0)
            lines.Add($"[host] cpu: {e.RegisterMaps} register maps, changed {e.MapChanges:N0} times for an address space");
        if (e.Veneers != 0)
            lines.Add($"[host] cpu: {e.Veneers:N0} veneers, for jumps to blocks that a branch does not reach");
        if (e.HostInstructions != 0)
            lines.Add($"[host] cpu: {e.HostInstructions:N0} host instructions in the blocks' own code, {(double)e.HostInstructions / Math.Max(1, c.NativeInstructions):F4} a guest instruction (RULIDOT_CPU_COUNT)");
        if (e.HostInstructionsOf is { } of)
            lines.Add("[host] cpu: of them, a guest instruction: " + string.Join(", ", of.Select((n, k) => $"{CpuEngineStatistics.KindNames[k]} {(double)n / Math.Max(1, c.NativeInstructions):F3}")));
        if (e.UnalignedLooks != 0)
            lines.Add($"[host] cpu: {e.UnalignedLooks:N0} accesses that were not at a multiple of their size, each six instructions that are not counted above");
        if (e.CodeFlushes != 0)
            lines.Add($"[host] cpu: the instruction cache told of new code {e.CodeFlushes:N0} times, in {e.CodeFlushTime.TotalMilliseconds:F0} ms");
        if (SystemCallLine() is { } calls) lines.Add(calls);
        foreach (Core core in _cores)
            if (core.Engine.HypervisorReport is { } vm) lines.Add(vm);
        return [.. lines];
    }

    /// <summary>With RULIDOT_CPU_SYSCALLS=1: the guest's system calls, the most frequent numbers first, as a line for the log.</summary>
    private string? SystemCallLine()
    {
        if (SystemCalls is not { } calls) return null;
        var most = calls.Select((count, number) => (count, number)).Where(c => c.count != 0).OrderByDescending(c => c.count).ToArray();
        return $"[host] cpu: {calls.Sum():N0} system calls (RULIDOT_CPU_SYSCALLS), by number: "
            + string.Join(", ", most.Take(24).Select(c => $"{c.number}{(c.number == SystemCallNumbers ? " and above" : "")}: {c.count:N0}"))
            + (most.Length > 24 ? $", and {most.Length - 24} more numbers: {most.Skip(24).Sum(c => c.count):N0}" : "");
    }

    /// <summary>
    /// What the CPUs of one machine share (new code announced to all, the lock of what no instruction of the host's
    /// makes atomic), for the CPUs after the first to be made with; null: a machine of one CPU. Of the runtime's own
    /// types, so that it goes from one load of the kernel's assembly to another.
    /// </summary>
    public object? Shared => _options.Peers?.Shared;

    /// <summary>
    /// One instance of the kernel, which is one CPU of an SMP kernel, and the CPU (<c>struct kw_cpu</c>) that its
    /// threads run, one of them at a time. Nothing is given to it when it is made: what it is to be it is told by
    /// the kernel's host through the kernel (<see cref="Option"/>), the kernel's memory it has from the kernel
    /// (<see cref="Memory"/>), and the engines of the other CPUs of its machine it finds by that memory
    /// (<see cref="Cpu"/>). Its CPU is made at the first thing that is asked of it.
    /// </summary>
    public sealed class Seat
    {
        private KernelCpu? _host;
        private readonly Dictionary<string, string> _asked = [];
        private readonly string[]?[] _lines = new string[4][];
        private string? _peersKey;
        private Core[] _cores = [];
        private Core? _last;
        internal byte* Mem;
        internal ulong MemSize;

        internal Seat()
        {
        }

        /// <summary>
        /// The CPU, made of what was asked for when something is first asked of it. With more instances of the
        /// kernel than one, what the CPUs' engines share is kept for the process under the address of the kernel's
        /// memory, which is the same for all of a machine's instances and no other machine's: of the runtime's own
        /// types, since each instance has this type from its own load of the kernel's assembly.
        /// </summary>
        private KernelCpu Cpu()
        {
            if (_host is { } host) return host;
            Memory();
            string? engine = _asked.GetValueOrDefault("engine");
            string? hypervisor = _asked.GetValueOrDefault("hypervisor"), hypervisorMode = _asked.GetValueOrDefault("hypervisor_mode");
            GuestClock? clock = _asked.TryGetValue("clock", out string? told) ? GuestClock.Parse(told) : null;
            if (!_asked.TryGetValue("instances", out string? count) || int.Parse(count, CultureInfo.InvariantCulture) <= 1)
                return _host = new KernelCpu(false, engine, hypervisor: hypervisor, hypervisorMode: hypervisorMode) { Clock = clock };
            AppDomain all = AppDomain.CurrentDomain;
            string key = $"Rulidot.Kernel.Cpu.Peers@{(nint)Mem:x}";
            lock (all)
            {
                // (what is shared, and how many CPUs have it)
                object[]? known = all.GetData(key) as object[];
                host = new KernelCpu(true, engine, known?[0], int.Parse(count, CultureInfo.InvariantCulture), hypervisor, hypervisorMode) { Clock = clock };
                if (known is null) all.SetData(key, known = [host.Shared!, new StrongBox<int>()]);
                ((StrongBox<int>)known[1]).Value++;
                _peersKey = key;
            }
            return _host = host;
        }

        /// <summary>
        /// kw_option: something the machine was asked for, "name=value" in the kernel's page for such words
        /// before the CPU is made. "engine": what the engine makes of the guest's code
        /// (<see cref="Engines"/>); "instances": how many instances of the kernel the machine may come to have
        /// (more than one: their CPUs' engines are peers); "hypervisor" and "hypervisor_mode": whether and how the
        /// engine's code runs in a virtual machine of the host's hypervisor (<see cref="Hypervisors"/>,
        /// <see cref="HypervisorModes"/>); "clock": the host's monotonic clock, which is the kernel's, as two numbers
        /// of the runtime's Stopwatch (<see cref="GuestClock"/>: "start,offset"), for the guest's counter to be
        /// that clock (<see cref="Clock"/>), which the host may say again until the kernel runs (it does where the
        /// clock goes on from a snapshot's). 0: taken, or a name of no use here; -1: no value of that name, and the
        /// page has why.
        /// </summary>
        public int Option(long words, long size)
        {
            Memory();
            if (size <= 0 || (ulong)words > MemSize || (ulong)size > MemSize - (ulong)words) throw new InvalidOperationException($"kw_option: words of {size} bytes at {words:x}");
            var page = new Span<byte>(Mem + words, (int)size);
            int end = page.IndexOf((byte)0);
            string text = Encoding.UTF8.GetString(page[..(end < 0 ? page.Length : end)]);
            int eq = text.IndexOf('=');
            string name = eq < 0 ? text : text[..eq], value = eq < 0 ? "" : text[(eq + 1)..];
            string? wrong = name switch
            {
                "engine" when !Engines.Contains(value) => $"no such engine for guest code: {value} ({string.Join(", ", Engines)})",
                "instances" when !int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out _) => $"not a number of instances: {value}",
                "hypervisor" when !Hypervisors.Contains(value) => $"no such choice for the host's hypervisor: {value} ({string.Join(", ", Hypervisors)})",
                "hypervisor_mode" when !HypervisorModes.Contains(value) => $"no such mode for the host's hypervisor: {value} ({string.Join(", ", HypervisorModes)})",
                "clock" when GuestClock.Parse(value) is null => $"not a clock, two numbers of the runtime's Stopwatch (where it starts, and what it reads there): {value}",
                "engine" or "instances" or "hypervisor" or "hypervisor_mode" when _host is not null => $"the kernel's CPU is made, and its {name} is not to be changed",
                _ => null,
            };
            if (wrong is not null)
            {
                Write(page, wrong);
                return -1;
            }
            if (name == "clock" && s_noClock) return 0;
            if (name is "engine" or "instances" or "hypervisor" or "hypervisor_mode" or "clock") _asked[name] = value;
            // (the clock is the one thing that a CPU which is made is still told)
            if (name == "clock" && _host is { } made) made.Clock = GuestClock.Parse(value);
            return 0;
        }

        /// <summary>
        /// kw_text: a line of a kind into the kernel's page for such words, and its length; -1: the kind has no
        /// such line. The lines of a kind are made when its line 0 is asked for. Kinds: 0, what the CPU is
        /// (<see cref="Description"/>); 1, what a log should say when it starts (<see cref="Notes"/>); 2, what it
        /// did (<see cref="Report"/>); 3, what it counts, "name=number" (<see cref="Counters"/>).
        /// </summary>
        public int Text(int kind, int index, long words, long size)
        {
            if ((uint)kind >= (uint)_lines.Length || index < 0) return -1;
            KernelCpu cpu = Cpu();
            if (size <= 0 || (ulong)words > MemSize || (ulong)size > MemSize - (ulong)words) throw new InvalidOperationException($"kw_text: words of {size} bytes at {words:x}");
            if (index == 0)
            {
                _lines[kind] = kind switch
                {
                    0 => [cpu.Description],
                    1 => cpu.Notes,
                    // (and what this instance of the kernel had its CPU compute for itself: kw_crc32c)
                    2 => Crc32cCalls == 0 ? cpu.Report()
                        : [.. cpu.Report(), $"[host] cpu: CRC-32C for the kernel: {Crc32cCalls:N0} times, {Crc32cBytes / 1048576.0:N1} MiB"],
                    _ => [.. cpu.Counters.Select(c => string.Create(CultureInfo.InvariantCulture, $"{c.Key}={c.Value}")),
                        string.Create(CultureInfo.InvariantCulture, $"kernelCrc32cCalls={Crc32cCalls}"), string.Create(CultureInfo.InvariantCulture, $"kernelCrc32cBytes={Crc32cBytes}")],
                };
            }
            if (_lines[kind] is not { } lines || index >= lines.Length) return -1;
            return Write(new Span<byte>(Mem + words, (int)size), lines[index]);
        }

        // (as much of a text as the page holds, whole characters, and the zero byte after it)
        private static int Write(Span<byte> page, string text)
        {
            Encoding.UTF8.GetEncoder().Convert(text, page[..^1], flush: true, out _, out int length, out _);
            page[length] = 0;
            return length;
        }

        /// <summary>kw_close: the instance runs no more, and the CPU lets go of what it holds outside the kernel's memory.</summary>
        public void Close()
        {
            if (_host is not { } host) return;
            host.Dispose();
            _host = null;
            _cores = [];
            _last = null;
            if (_peersKey is not { } key) return;
            AppDomain all = AppDomain.CurrentDomain;
            lock (all)
            {
                if (all.GetData(key) is object[] known && --((StrongBox<int>)known[1]).Value == 0) all.SetData(key, null);
            }
            _peersKey = null;
        }

        /// <summary>
        /// The functions of the contract, for the kernel's imports of <see cref="ImportModule"/>:
        /// by the imports' names, each a delegate of the import's own signature (the kernel's pointers and 64-bit
        /// values are long, its 32-bit values int).
        /// </summary>
        public IReadOnlyDictionary<string, Delegate> Imports => new Dictionary<string, Delegate>
        {
            [nameof(CpuInit)] = new Action<long, long, int>(CpuInit),
            [nameof(Run)] = new Func<long, long, int>(Run),
            [nameof(SetPgd)] = new Action<long, long>(SetPgd),
            [nameof(FlushAll)] = new Action<long>(FlushAll),
            [nameof(FlushRange)] = new Action<long, long, long>(FlushRange),
            [nameof(FlushIcache)] = new Action<long, long, long>(FlushIcache),
            [nameof(ClearReservation)] = new Action<long>(ClearReservation),
            [nameof(IsaSupported)] = new Func<long>(IsaSupported),
            [nameof(SetIsa)] = new Func<long, long, long>(SetIsa),
            [nameof(Reset)] = new Action<long>(Reset),
            [nameof(CounterIsClock)] = new Func<long, int>(CounterIsClock),
            [nameof(Crc32c)] = new Func<int, long, long, int>(Crc32c),
            [nameof(Option)] = new Func<long, long, int>(Option),
            [nameof(Text)] = new Func<int, int, long, long, int>(Text),
            [nameof(Close)] = new Action(Close),
        };

        // (Run, and the two it calls: parts of their callers. A way out of generated code leaves the host's
        // predictor of returns out of step with the stack, by the guest's calls that have not returned, and every
        // return from there up to the kernel's loop is then one it has wrong: the fewer the better)
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int Run(long cpu, long regs) => CoreOf(cpu, make: true)!.Run(regs);
        public void SetPgd(long cpu, long pgd) => CoreOf(cpu, make: true)!.SetPgd((ulong)pgd);
        public void FlushAll(long cpu) => CoreOf(cpu, make: false)?.FlushAll();
        public void FlushRange(long cpu, long start, long end)
        {
            if (CoreOf(cpu, make: false) is not { } core) return;
            core.FlushFrom = (ulong)start;
            core.FlushRange((ulong)end);
        }
        public void FlushIcache(long cpu, long phys, long size) => CoreOf(cpu, make: true)!.FlushIcache((ulong)phys, (ulong)size);
        public void ClearReservation(long cpu) => CoreOf(cpu, make: false)?.ClearReservation();
        public long IsaSupported() => (long)CpuEngine.IsaAll;
        public long SetIsa(long cpu, long isa) => (long)CoreOf(cpu, make: true)!.SetIsa((ulong)isa);
        public void Reset(long cpu) => ResetCore(cpu);

        /// <summary>
        /// kw_counter_is_clock: whether the counter that the guest reads (CNTVCT_EL0) is the kernel's monotonic clock,
        /// in nanoseconds, the same on every CPU (the contract's version 6): it is where the kernel's host has told
        /// the CPU its clock (<see cref="Option"/>, "clock"). The kernel asks when its CPU is made, and again in a
        /// new instance of a snapshot.
        /// </summary>
        public int CounterIsClock(long cpu) => Cpu().Clock is not null ? 1 : 0;

        /// <summary>
        /// kw_crc32c: the CRC-32C of bytes of the kernel's memory, continued from a value, for the kernel's own
        /// checksums (the contract's version 7; <see cref="GuestCpu.Crc32c"/>). It asks nothing of the CPU's state and
        /// may be called before the CPU is made, by any of the kernel's threads.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int Crc32c(int crc, long p, long length)
        {
            if (Mem is null) Memory();
            if ((ulong)p > MemSize || (ulong)length > MemSize - (ulong)p) throw new InvalidOperationException($"kw_crc32c: {length} bytes at {p:x}");
            Crc32cCalls++;
            Crc32cBytes += length;
            return (int)GuestCpu.Crc32c.Update((uint)crc, Mem + p, (ulong)length);
        }

        // (how often the kernel asked, and for how many bytes: for the log)
        internal long Crc32cCalls, Crc32cBytes;

        /// <summary>
        /// kw_cpu_init: the CPU's block is cleared and the CPU is as new, with every optional part of the
        /// instruction set. The kernel says how large it has made the block and which version of the contract it
        /// was built with (eng/kernel-modules/CpuContract.cs).
        /// </summary>
        public void CpuInit(long cpu, long size, int abi)
        {
            if (abi != AbiVersion)
                throw new InvalidOperationException($"the kernel was built with version {abi} of its contract with its CPU (include/kw_emu.h); this CPU answers version {AbiVersion}");
            Memory();
            if (size < Core.BlockUsed || (ulong)cpu > MemSize || (ulong)size > MemSize - (ulong)cpu)
                throw new InvalidOperationException($"kw_cpu_init: a CPU's block of {size} bytes at {cpu:x}");
            NativeMemory.Clear(Mem + cpu, (nuint)size);
            ResetCore(cpu);
        }

        /// <summary>
        /// kw_cpu_init and kw_host_reset: the CPU is as new. A CPU whose engine is made for it here is that already:
        /// a new engine's tables are as forgetting its code leaves them, and forgetting it again emptied and filled
        /// 20 MiB that the engine had not used (an 8 MiB table of the host's that a new engine has not touched among
        /// them): 5 ms of every CPU's boot, and of each one's in an SMP kernel.
        /// </summary>
        private void ResetCore(long cpu)
        {
            if (CoreOf(cpu, make: false) is { } core) core.Reset();
            else CoreOf(cpu, make: true)!.Reset(madeNow: true);
        }

        /// <summary>
        /// The instance's memory, attached by KernelPart before any CPU calls.
        /// </summary>
        public void Attach(nint memory, ulong size)
        {
            Mem = (byte*)memory;
            MemSize = size;
        }

        private void Memory()
        {
            if (Mem is null) throw new InvalidOperationException("The CPU module needs the kernel's memory");
        }

        /// <summary>The engine of a guest CPU: the one used last, or found, or (for a CPU that runs now) made.</summary>
        private Core? CoreOf(long cpuAddress, bool make)
        {
            Core? core = _last;
            if (core is not null && core.Address == cpuAddress) return core;
            foreach (Core c in _cores)
                if (c.Address == cpuAddress) return _last = c;
            if (!make) return null; // a CPU that has run no guest code yet has nothing to flush
            KernelCpu host = Cpu();
            core = new Core(host, this, cpuAddress);
            _cores = [.. _cores, core];
            lock (host._gate) host._cores = [.. host._cores, core];
            return _last = core;
        }
    }

    public void Dispose()
    {
        // (RULIDOT_CPU_DUMP=file: the first CPU's code, before the engines go)
        if (Environment.GetEnvironmentVariable("RULIDOT_CPU_DUMP") is { Length: > 0 } dump && _cores.Length > 0) _cores[0].Engine.DumpCode(dump);
        foreach (Core c in _cores) c.Engine.Dispose();
    }

    /// <summary>One guest CPU: its engine, and what the engine knows of that CPU's address space.</summary>
    private sealed class Core : IGuestPages
    {
        public readonly KernelCpu Host;
        public readonly Seat Seat;
        public readonly long Address;
        public readonly CpuEngine Engine;
        public long Runs, Native;
        public long EngineTicks, RunTicks; // (RULIDOT_CPU_TIMES=1)
        public readonly long[]? SystemCalls = s_countSystemCalls ? new long[SystemCallNumbers + 1] : null; // (RULIDOT_CPU_SYSCALLS=1)
        public ulong FlushFrom;
        private readonly byte* _mem;
        private readonly ulong _memSize;
        private ulong _physBase, _pgd = ulong.MaxValue;

        public Core(KernelCpu host, Seat seat, long address)
        {
            Host = host; Seat = seat; Address = address;
            _mem = seat.Mem; _memSize = seat.MemSize;
            Engine = new CpuEngine(host._options, this) { Clock = host._clock };
            // (a kernel that was restored from a snapshot has set its CPU's options in another process)
            if (*(ulong*)(_mem + address + BlockMagic) == Magic) Engine.SetIsa(*(ulong*)(_mem + address + BlockIsa));
        }

        // What this CPU keeps in the block behind struct kw_cpu's public fields, which is the CPU's own and is in a
        // snapshot of the kernel's memory: a word that says the rest is its own, and the optional parts of the
        // instruction set that the kernel left on (kw_set_isa).
        public const int BlockMagic = 128, BlockIsa = 136, BlockUsed = 144;
        private const ulong Magic = 0x3155_5043_4B44_4C52; // "RLDKCPU1"

        /// <summary>kw_set_pgd: another address space is the CPU's, or the same one with nothing known of it.</summary>
        public void SetPgd(ulong pgd)
        {
            *(ulong*)(_mem + Address + CpuPgd) = pgd;
            Engine.CloseMonitor();
            FlushAll();
        }

        /// <summary>kw_clear_reservation.</summary>
        public void ClearReservation() => Engine.CloseMonitor();

        /// <summary>kw_set_isa: the optional parts of the instruction set that are run from now on, which is the result.</summary>
        public ulong SetIsa(ulong isa)
        {
            isa = Engine.SetIsa(isa);
            *(ulong*)(_mem + Address + BlockMagic) = Magic;
            *(ulong*)(_mem + Address + BlockIsa) = isa;
            return isa;
        }

        /// <summary>
        /// kw_cpu_init and kw_host_reset: nothing that was known of any address space or made of any code stays.
        /// (The optional parts of the instruction set are what the block says: all of them in a block just cleared.)
        /// </summary>
        /// <param name="madeNow">The engine was made a moment ago and has run nothing: it has no code to forget.</param>
        public void Reset(bool madeNow = false)
        {
            _pgd = ulong.MaxValue;
            ForgetWalks();
            Engine.CloseMonitor();
            Engine.SetIsa(*(ulong*)(_mem + Address + BlockMagic) == Magic ? *(ulong*)(_mem + Address + BlockIsa) : CpuEngine.IsaAll);
            if (!madeNow) Engine.ForgetCode();
            Engine.FlushAll();
        }

        /// <summary>
        /// The kernel flushes everything of this CPU. Where that is for another address space (kw_set_pgd, which has
        /// stored the new one by then), the engine keeps what it knew of the one that leaves; otherwise everything
        /// goes.
        /// </summary>
        public void FlushAll()
        {
            ForgetWalks();
            if (!TakeSpace()) Engine.FlushAll();
        }

        public void FlushRange(ulong end)
        {
            ForgetWalks();
            Engine.FlushRange(FlushFrom, end);
        }

        /// <summary>
        /// kw_flush_icache: the kernel has given the pages of its memory at [phys, phys + size) other contents by
        /// writes of its own, or may have. The engine tells the other CPUs' engines (this CPU's is made for it,
        /// if it has run no guest code yet: theirs may have code of the pages).
        /// </summary>
        public void FlushIcache(ulong phys, ulong size)
        {
            ulong from = *(ulong*)(_mem + Address + CpuPhysBase) + (phys & ~0xFFFUL), end = *(ulong*)(_mem + Address + CpuPhysBase) + phys + size;
            for (ulong at = from; at < end && at + 4096 <= _memSize; at += 4096) Engine.ContentsChanged(_mem + at);
        }

        // The walk that is made next is for an access that the guest makes now (IGuestPages.Accessing)
        private bool _accessing;
        public bool Accessing { set => _accessing = value; }
        public long AccessBitsSet;

        /// <summary>Follows the CPU to another address space, if it is in one; false: it is where it was.</summary>
        private bool TakeSpace()
        {
            byte* cpu = _mem + Address;
            ulong pgd = *(ulong*)(cpu + CpuPgd);
            if (pgd == _pgd) return false;
            ForgetWalks();
            _pgd = pgd;
            _physBase = *(ulong*)(cpu + CpuPhysBase);
            Engine.SwitchSpace(pgd);
            return true;
        }

        // (diagnostics: RULIDOT_CPU_TIMES=1 times the engine and kw_run as a whole)
        private static readonly bool s_times = Environment.GetEnvironmentVariable("RULIDOT_CPU_TIMES") == "1";

        /// <summary>kw_run: runs guest code from regs until an event, which is the result.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int Run(long regsAddress)
        {
            if (!s_times) return RunCore(regsAddress);
            long t = Stopwatch.GetTimestamp();
            int ev = RunCore(regsAddress);
            RunTicks += Stopwatch.GetTimestamp() - t;
            return ev;
        }

        private int RunCore(long regsAddress)
        {
            Runs++;
            byte* cpu = _mem + Address;
            ulong* regs = (ulong*)(_mem + regsAddress);
            ForgetWalks(); // (the kernel has run)
            // Another address space than the last time, or the first call
            TakeSpace();
            long budget = *(long*)(cpu + CpuBudget);
            ulong irq = *(ulong*)(cpu + CpuIrqPending);
            // As the contract has it: an interrupt that waits first, then a slice with nothing left; nothing has run
            if (irq != 0 && *(uint*)(_mem + irq) != 0) return Event(cpu, EventInterrupt);
            if (budget <= 0) return Event(cpu, EventBudget);
            // (with several CPUs generated code reads the word at every block, and leaves as for the end of a slice)
            Engine.InterruptWord = irq != 0 ? (uint*)(_mem + irq) : null;

            uint* nzcv = (uint*)((byte*)regs + RegsNzcv);
            Engine.Flags = CpuEngine.FlagsFromNzcv(*nzcv);
            // The kernel clears the exclusive monitor on its way back to the guest (kw_clear_reservation); it is
            // closed here too, where every such way arrives
            Engine.CloseMonitor();
            ulong notMadeAt = ulong.MaxValue;
            while (true)
            {
                long before = budget;
                long t0 = s_times ? Stopwatch.GetTimestamp() : 0;
                Engine.CounterBase = *(long*)(cpu + CpuIcount); // (the guest's counter counts its instructions)
                CpuExit exit = Engine.Run((byte*)regs, ref budget);
                if (s_times) EngineTicks += Stopwatch.GetTimestamp() - t0;
                long ran = before - budget;
                *(long*)(cpu + CpuIcount) += ran;
                Native += ran;

                if (exit == CpuExit.NoBlock)
                {
                    // Code is translated the first time it is reached; what has no translation the engine
                    // interprets when it comes to it again
                    if (ran == 0 && notMadeAt == regs[32]) throw new InvalidOperationException($"the engine makes nothing of the code at {regs[32]:x}");
                    notMadeAt = regs[32];
                    Engine.Translate(regs[32]);
                    continue;
                }
                *nzcv = CpuEngine.NzcvFromFlags(Engine.Flags);
                *(long*)(cpu + CpuBudget) = budget;
                switch (exit)
                {
                    case CpuExit.Stop:
                        // The engine ran the slice to its last instruction, or found an interrupt waiting
                        if (irq != 0 && *(uint*)(_mem + irq) != 0) return Event(cpu, EventInterrupt);
                        if (budget <= 0) return Event(cpu, EventBudget);
                        continue;
                    case CpuExit.Syscall:
                        // SVC has retired and pc is past it
                        if (SystemCalls is { } calls) calls[Math.Min(regs[8], SystemCallNumbers)]++;
                        return Event(cpu, EventSyscall);
                    case CpuExit.Fault:
                        // An access to a page that is not there for it: pc at the instruction
                        return Event(cpu, EventFault, Engine.FaultExec ? AccessExec : Engine.FaultWrite ? AccessWrite : AccessRead, Engine.FaultAddress);
                    case CpuExit.Illegal or CpuExit.Breakpoint:
                        // No instruction of the guest's CPU, or one EL0 may not run; a BRK: pc at it, and its word
                        return Event(cpu, exit == CpuExit.Illegal ? EventIllegal : EventBreakpoint, 0, regs[32], Engine.ExitWord);
                    case CpuExit.Misaligned:
                        // A pc that is not a multiple of four, or an exclusive access that is not aligned: the address
                        return Event(cpu, EventMisaligned, 0, Engine.FaultAddress);
                    default:
                        // (the engine runs every instruction itself: nothing is left for another to run)
                        throw new InvalidOperationException($"the engine came back with {exit} at {regs[32]:x}");
                }
            }
        }

        /// <summary>An event in the CPU's structure, as the contract has one: its kind is what kw_run returns.</summary>
        private static int Event(byte* cpu, int kind, int access = 0, ulong address = 0, ulong word = 0)
        {
            *(uint*)(cpu + CpuEvKind) = (uint)kind;
            *(uint*)(cpu + CpuEvAccess) = (uint)access;
            *(ulong*)(cpu + CpuEvAddr) = address;
            *(ulong*)(cpu + CpuEvInsn) = word;
            return kind;
        }

        // ---- the guest's page tables ----

        // The last table of the walks made since the kernel ran last, by the 2 MiB it is for. The tables above it do
        // not change while the kernel does not run; what another CPU's kernel changes in them is flushed on this CPU
        // before a table is given up, and every flush (and every return from the kernel) empties this. The pages an
        // address space had in use are looked up again at every change of the address space, thousands at a time
        // and many of them neighbours: three of a walk's four steps are the same for them.
        //
        // An entry holds only for the stretch it was made in (_walkNow), and forgetting them all is a count, not a
        // clearing of the array: this is done at every kw_run, a system call's way back to the guest among them,
        // and Array.Clear of so many bytes is the runtime's vectors of 256 bits and more, which leave the upper
        // halves of the host's vector registers in use. The next code of the old SSE encoding then pays for it
        // (a hundred nanoseconds on the Xeons at hand), and the runtime's own set-up of an unmanaged call, which
        // the way into generated code begins with, is such code (docs/process-start-performance.md).
        private const int WalkRegions = 64;
        private readonly ulong[] _walkRegion = new ulong[WalkRegions], _walkTable = new ulong[WalkRegions], _walkWhen = new ulong[WalkRegions];
        private ulong _walkNow = 1;

        private void ForgetWalks() => _walkNow++;

        public (nint Address, ulong Bytes) Memory => ((nint)_mem, _memSize);

        public (ulong Root, ulong PhysicalBase)? Tables => _pgd == ulong.MaxValue ? null : (_pgd, _physBase);

        /// <summary>All that a page's entry allows, by one walk: the access and the dirty bit are the kernel's to set, at a fault.</summary>
        public byte* Resolve(ulong vpage, out PageRights rights)
        {
            byte* page = Walk(vpage, PteU | PteA, out ulong pte);
            rights = page == null ? 0 : ((pte & PteR) != 0 ? PageRights.Read : 0)
                | ((pte & (PteW | PteD)) == (PteW | PteD) ? PageRights.Write : 0) | ((pte & PteX) != 0 ? PageRights.Execute : 0);
            return page;
        }

        public byte* ResolveExec(ulong vpage) => Walk(vpage, PteX | PteU | PteA);

        public byte* ResolveData(ulong vpage, bool write) => Walk(vpage, write ? PteW | PteU | PteA | PteD : PteR | PteU | PteA);

        /// <summary>
        /// The walk of the contract's page tables (include/kw_emu.h): four levels of 512 entries, leaves at the last
        /// level only, and an entry that lacks one of the bits the access needs is no page for the access.
        /// </summary>
        private byte* Walk(ulong vpage, ulong need) => Walk(vpage, need, out _);

        private byte* Walk(ulong vpage, ulong need, out ulong pte)
        {
            pte = 0;
            ulong va = vpage << 12, table = _pgd, region = vpage >> 9;
            int known = (int)(region & (WalkRegions - 1));
            ulong* where;
            if (_walkRegion[known] == region + 1 && _walkWhen[known] == _walkNow)
            {
                where = (ulong*)(_mem + _physBase + _walkTable[known] + (vpage & 511) * 8);
                pte = *where;
                if ((pte & PteV) == 0 || (pte & (PteR | PteW | PteX)) == 0) return null;
            }
            else
            {
                for (int level = 3; ; level--)
                {
                    ulong at = _physBase + table + ((va >> (12 + 9 * level)) & 511) * 8;
                    if (at + 8 > _memSize) return null;
                    where = (ulong*)(_mem + at);
                    pte = *where;
                    if ((pte & PteV) == 0) return null;
                    if ((pte & (PteR | PteW | PteX)) != 0)
                    {
                        if (level != 0) return null;
                        break;
                    }
                    if (level == 0) return null;
                    table = ((pte >> 10) & PpnMask) << 12;
                    if (level == 1 && _physBase + table + 4096 <= _memSize)
                    {
                        _walkRegion[known] = region + 1;
                        _walkTable[known] = table;
                        _walkWhen[known] = _walkNow;
                    }
                }
            }
            if ((pte & (PteW | PteR)) == PteW) return null;
            if ((pte & need) != need)
            {
                // The entry allows the access and lacks only the accessed bit, or a store's dirty bit, and the
                // guest makes the access now: the CPU sets the bit, as hardware that keeps them does (the
                // contract's version 5), where the kernel would set it at a fault and send the guest back.
                // Atomically: with several CPUs another's kernel may change the entry meanwhile, and then the
                // fault's way decides.
                ulong missing = need & ~pte;
                if (!_accessing || (missing & ~(PteA | PteD)) != 0) return null;
                if (Interlocked.CompareExchange(ref *where, pte | missing, pte) != pte) return null;
                pte |= missing;
                AccessBitsSet++;
            }
            ulong page = _physBase + (((pte >> 10) & PpnMask) << 12);
            return page + 4096 <= _memSize ? _mem + page : null;
        }
    }
}

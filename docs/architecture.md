# Rulidot architecture and design decisions

This document describes the implementation of milestones M0–M7 (and the precompiled kernel of M8) of the design document
"unkernel.NET — a pure .NET unkernel: design and implementation plan", focusing on where and why it departs from the plan.

## Overview

```text
unkernel.wasm (kernel/unkernel.wasm: upstream's kernel, built without kwemu and with kernel/patches)
  │  WasmModule.Parse              … sections, names, custom sections
  ▼
WasmCompiler.Compile               … every function to CIL with Reflection.Emit (about 2 s), or
KernelPrecompiler                  … once per kernel: WasmCompiler.Save to an assembly, crossgen2 to native code (ReadyToRun),
  │                                   cached; each start loads the image into a load context of its own (WasmCompiler.Load)
  ▼
WasmInstance.Instantiate           … host-allocated memory, imports, table, data
  │
  ▼
KernelHost                         … runs _start on a dedicated thread; WASI and unkernel imports in C#
  │                                   every wasm_switch_to wakes a task thread and parks the caller
  │                                   devices: kwblk (BlockHost), kwvsock (VsockDevice/VsockHost, P9Server), rulidot-net (NetDevice),
  │                                   kwshm (ShmDevice), kwvirtio (VirtioHost) with a graphics card (VirtioGpu, VirglRenderer)
  │                                   the kernel's CPU for guest code (KernelPart → kernel/cpu): the imports of rulidot_cpu
  ▼
LinuxMachine / Rulidot.Cli       … lifecycle, console, guest programs (kwtty), port forwarding, mounts, distro images
```

## Upstream artifacts

`upstream/manifest.json` pins two things, with their SHA-256: the upstream commit the kernel is built from
(`kernel.commit`, `8a09fc1`), and the upstream release whose base initramfs, command line and data disk template the
kernel file carries and whose distro images go with them (`release`: the npm package
`unkernel@0.3.0-261207-8a09fc1`, upstream commit `8a09fc1`, the same).
The repository carries the kernel as `kernel/unkernel.wasm`, with its CIL (see
[The saved kernel assembly](#the-saved-kernel-assembly)). `eng/build-kernel.sh` builds it with upstream's own
`kernel/build.sh` from that commit, without kwemu, the emulator of the guest's CPU that upstream links into its
kernel. [The module linker](kernel-modules.md) generates imports of `rulidot_cpu` for the CPU
of `kernel/cpu` ([guest-cpu-engine.md](guest-cpu-engine.md)). `kernel/patches/` has the one change of upstream that this needs: a CPU's block in the kernel's memory, which
kwemu fills with its tables (9 MiB), is one page. What this document says of kwemu (its interpreter, the kernel's
functions that were too large because of it, its JIT) was written and measured when the kernel had kwemu in it and
the host served its JIT: Performance and Next steps above all, which are left as they were measured. `kernel/SOURCE.md` says where the GPL source is and how
the file is built. It has the layout of upstream's `dist/unkernel.wasm`, but where upstream's has the UP
`vmlinux32.wasm` (the kernel lowered to a 32-bit memory and table, i64 pointers in the code) it has the UP `vmlinux`
as upstream builds it, a wasm64 module of a memory64 and a table64, which can be given more than 4 GiB (up to 1 TiB,
`kernel/patches/0016`; see Guarded memory for what its addresses cost), with these custom sections:

| Custom section | Contents |
|---|---|
| `unkernel.initrd` | The base initramfs (BusyBox), the release's |
| `unkernel.cmdline` | The kernel command line, the release's |
| `unkernel.datadisk` | The data disk template (a gzipped kwsparse image), the release's |
| `unkernel.kernel.smp.kwpatch` | The patch to the SMP kernel of the same build (applied for more than one CPU: see Several CPUs) |

The release's bundle has the same four. Its patch fits only the kernel it was made from, so the repository's kernel
carries one of its own: `eng/build-kernel.sh` builds the SMP kernel from the same patched tree, and upstream's
bundler (`kernel/tools/bundle.mjs`) makes the patch from the two. Upstream's own bundle, whose kernel has kwemu in
it, does not run on this host (`eng/fetch-unkernel` downloads it for the parts of it that the build takes).

`Rulidot.Tools.Inspect` reports 15,398 defined functions, 83 imported functions plus the memory, 369 types, a table of 8,615 elements and 7.0 MB of code.
The code uses the MVP instructions, sign extension, non-trapping float-to-int conversions and bulk memory (`memory.copy` / `memory.fill`).
It uses no SIMD, no atomics, no multi-value functions and no block types given by type index (`target_features` declares multivalue and
reference-types, but the code does not use them). The largest functions belong to kwemu: `.La64.decode.exec` (47 KB),
`.La64.jit.emit.emitOp` (46 KB) and `.La64.jit.vec.emit` (35 KB). In upstream's own build, where the Wasm optimizer
inlines kwemu's single-caller functions, they are `emitOp` (123 KB), `decode.exec` (61 KB) and the interpreter's
`kw_run` (36 KB); see `kernel/SOURCE.md` for the difference.

## Wasm-to-CIL compiler (a departure from the plan)

The design document named WACS as the first candidate (explicitly undecided). The prototype instead uses a dedicated compiler built on Reflection.Emit.

Why:

- Switching tasks with a thread per task requires that **several threads call into the same instance in turn while suspended call frames stay intact**.
  When every Wasm function is a static method and every Wasm call is a CLR call, Wasm frames simply are CLR stack frames, so this holds by construction.
  There is no engine-internal execution stack or context to verify or patch.
- The kernel uses a small set of instructions (above), so the compiler stays small.
- No external dependency, and the performance-critical parts of the generated code (memory bounds checks, indirect calls) are under direct control.

WACS and the other existing compilers were not evaluated. They remain candidates for comparison if performance or maintenance becomes a problem.

### Generated code

- `Wasm.State`: static fields for the linear memory pointer (`byte*`), its size, the bounds (`MemLimit1/2/4/8` = size − access width),
  the globals (`G{n}`), the function table (the address of its first entry, and the `FunctionTable` that owns the memory), passive data and import delegates (`I{n}`).
  Because the state is static, one generated assembly backs exactly one instance (each machine compiles the kernel again).
- With `WasmCompilerOptions.StateMode = WasmStateMode.Argument` the state is an object instead: the fields are
  instance fields of `Wasm.State`, every function (the import wrappers and the region methods of a split function
  too) takes the object as its last parameter, after the Wasm parameters, and passes it on at every call, and one
  generated assembly backs any number of instances, each with an object of its own (`WasmInstance.Instantiate`
  makes it). An export is reached by an instance method of `Wasm.State` that passes the object it is called on. A
  global or the table is then a load off a register and not off a fixed address, and a `global.set` keeps its
  value in a temporary while the object goes below it. Imports bound when the module is compiled (`StaticImports`)
  are then methods of an object per instance, which the type's `Open()` gives. Both saved kernels use this mode. Compiling
  the UP kernel at startup still uses static fields.
- `Wasm.F{n}`: the Wasm functions as static methods, 2,048 per class. Method names come from the name section, so stack traces show kernel function names.
- `Wasm.Binding`: the generated code's `WasmBinding`, which does what instantiation and a host ask of the code with
  the state's fields and the functions' methods themselves: it makes the state object, sets the memory, an import
  (a switch on its index, with the delegate checked to be of its type), a global (boxed), the table and the
  passive data, fills the table's entry points, calls the start function, makes an export's delegate (`ldftn` and
  the delegate's constructor) and clears the state for another instance. `WasmCompiler.Load` makes one, and
  nothing of the generated types is looked up by name: by reflection, finding a field among a hundred by its name
  and setting it, or invoking a method, was tens of microseconds each, compiled ahead of time above all, and most of
  a kernel's instantiation (4 to 5 ms). `Wasm.Stub` is the class of the stubs for imports that a host does not
  serve (`WasmImports.AddTrap`, `AddConstant`): an object holds the trap's message or the constant, and the class has
  a method of each kind per delegate type, which the binding makes the import's delegate of.
- The Wasm operand stack maps onto the CIL evaluation stack. Values are spilled to temporary locals only when a branch must drop extra operands.
- Memory accesses, checked (`WasmCompilerOptions.GuardedMemory` off, the compiler's default): they compute
  `ea = (ulong)(uint)addr + offset`, compare it with `MemLimitN` and trap when out of bounds; nothing wraps around.
- A memory64 (the kernel as it is built, before upstream lowers it to a 32-bit memory) has i64 addresses, which are not widened,
  and a checked access also traps when the address plus the offset wraps around 2^64. memory.size and memory.grow
  take and give i64 pages, the bulk memory instructions i64 addresses and counts (`WasmOps.MemoryCopy64` and the
  others), data segments i64 offsets; a table64's `call_indirect` takes an i64 index.
- Memory accesses on a guarded memory (below): `base + (nuint)(uint)addr + offset`, with no check; a memory64's
  `base + (addr & mask) + offset` (below). A method that
  accesses memory loads the base from `Wasm.State` into a local once, at its entry.
- A constant that is an access's address, or is added to one, is left to the access
  (`FunctionCompiler.Addresses.cs`; Guarded memory, below, has why). A constant address of a guarded memory64 is
  the base and a displacement, with no mask. A constant below `WasmCompilerOptions.UnusedLowMemory` (for a kernel
  the 64 KiB below its load address, `KernelHost.UnusedLowMemoryOf`) that is added to an address becomes the
  access's offset: `(p & mask) + 8` for `(p + 8) & mask`. Nothing is emitted for such a constant or its add; the
  access that takes the value is found by reading ahead through straight code.
- The function table (`FunctionTable`) is an array of 16-byte entries on the pinned object heap, aligned to their
  size: a function's entry point and, beside it, its canonical type ID (structurally equal function types share an ID; an empty entry has
  −1). `call_indirect` checks the index against the table's length, which is a constant in the code (the table does
  not grow: the compiler has no `table.grow`), compares the type ID at `table + 16 × index + 8` and calls the pointer
  at `table + 16 × index` with `calli`: three loads and one cache line of the table. The index outside the table,
  an empty entry and a function of another type are told apart only after the fact, by the helper that makes the
  trap.
- Integer division and remainder use CIL `div`/`rem`; the CLR exceptions for division by zero and overflow are treated as traps
  (`rem_s` of INT_MIN by −1 is special-cased to return 0). Float min/max/nearest/trunc, u64-to-f32 conversion (without double rounding) and others
  are implemented in `WasmOps` to match Wasm semantics.
- Unreachable code (after `br` and similar) is not emitted; the polymorphic stack there is skipped rather than validated.
- `memory.grow` succeeds only for 0 pages. The upstream host also gives the kernel a fixed-size memory.
- SIMD (v128, the fixed-width SIMD proposal and relaxed SIMD; the kernel uses none, the guest JIT's modules do):
  a v128 is a `Vector128<byte>` on the evaluation stack and in locals. Most instructions are calls of
  `Vector128`'s own APIs (`i32x4.add` is `Vector128.Add<int>` between two `Vector128.As` reinterpretations,
  `i32x4.extract_lane` `GetElement`, a shuffle `Vector128.Shuffle` of constant indices, the loads and stores
  `ldobj`/`stobj`), which the JIT expands as intrinsics wherever they are; the others (the relaxed ones, extended
  multiplications, pairwise additions, float minimum and maximum and a few more) call the `SimdOps` method named
  after them (`i16x8.q15mulr_sat_s` is `I16x8Q15mulrSatS`, found by name through `SimdInstructions`). The JIT
  inlines nothing into a method that has come close to the locals it tracks (`JitMaxLocalsToTrack`, 1,024; it
  stops at 90%, its own temporaries counted), and kwemu's large modules have that many: there every helper stayed a
  call, and so did the `Vector128` APIs that only call an operator of `Vector128<T>` (`Add`, `Xor`, `ShiftLeft`
  and others), which the JIT expands by inlining them, so the compiler calls the operators (`op_Addition`) instead.
  As calls, helpers and APIs made the crypto workloads up to 7 times slower (see Performance;
  `SimdInstructions.IsDirect` says which instructions are which; `SimdConformanceTests` runs the cases in methods
  with 1,100 more locals too). The process-wide `DOTNET_JitMaxLocalsToTrack` is read only from the environment, not
  from runtimeconfig.json. Immediates are constants in the IL (a lane
  index, the two halves of a `v128.const` or of a shuffle's indices), which the JIT folds. The scalar rotations
  call `BitOperations` for the same reason. Loads and stores form their address as the scalar ones do; a
  checked 16-byte access compares `ea + 8` with `MemLimit8`. The relaxed instructions take one of the results
  their specification allows, always the same: the strict instruction's, and fused multiply-adds. Every
  instruction is checked against V8's results (`SimdConformanceTests`: 410 functions, one per instruction, lane,
  shuffle, constant and memory offset, on 32 inputs of special values).

### Guarded memory

A bounds check costs more than its compare and branch: the generated code loads the bound and the memory's base from
static fields, and loads them again after every store (a store through the memory pointer could alias them, as far as
the JIT knows), and each check is two more basic blocks of IL (see the size limits below). A browser engine has no
such checks either: it reserves the address space a 32-bit access can reach and lets the hardware fault.

`LinearMemory.TryAllocateGuarded` does the same: it reserves 8 GiB plus a page of address space with no access
(`mmap` with `PROT_NONE`, `VirtualAlloc` with `MEM_RESERVE`) and makes only the memory's size readable and writable.
A 32-bit index plus a 32-bit offset plus the bytes accessed stays inside the reservation, so an unchecked access can
never touch anything else: out of bounds, it faults. A module compiled with `WasmCompilerOptions.GuardedMemory` forms
its addresses that way and can only be instantiated on such a memory (a saved assembly records the mode in a literal
field of `Wasm.State`; `WasmInstance.Instantiate` refuses a memory without guards).

A memory64's index can reach anywhere, so no reservation holds what it can form. Its code masks the index first,
`base + (addr & mask) + offset`: the mask is the memory's address span less one (`LinearMemory.AddressSpan`, the
power of two that holds the memory, and at least 4 GiB), kept in a field of the state (`MemMask`) that a method
loads into a local with the base, and the reservation is the span, a 32-bit offset past it and a page
(`LinearMemory.GuardedReservationOf`). Up to 4 GiB that is the 32-bit memory's 8 GiB and a page, so any guarded
memory runs either kind of code. An address past the memory's size and inside the span faults as before; one past
the span wraps around inside it, as upstream's lowering to a 32-bit memory wraps every address of the kernel to 32
bits (an offset past 32 bits, which no compiler makes of a field or an array, is added before the mask). The mask
is one `and` per access where the lowered kernel had the truncation of its i64 address (`i32.wrap_i64`) and its
widening again (`conv.u`), which the JIT folds into a 32-bit load or a move that costs nothing.

That `and` is what the memory64 kernel costs. Measured against the lowered kernel of the same build (one x64 host,
saved assemblies of both, the third to sixth of six rounds in a boot), process starts and a pipe's throughput, which
are the kernel's code more than anything, took about 5% longer (by the lower quartiles and the minimums; the spread
from boot to boot is larger than that). In containers, the workloads of [perf/README.md](perf/README.md) (the shell
script, Node.js, the .NET SDK's new, restore and builds, PostgreSQL's pgbench and redis-benchmark through a port
forward), each repeated in its container and the best warm run taken, in four rounds of either order, differed by
no more than they did from round to round (from 20 to 40% on that host), but for the loop that reads `/proc/uptime`,
which is system calls and nothing else: 4% longer, in every round. With the kernel modules of `kernel/modules` linked
in, [eng/bench](../eng/bench/README.md) ran both kernels of one build as two subjects of the same build of Rulidot
(`RULIDOT_KERNEL`), five rounds: its check tier, and its `osb`, `proc`, `9p`, `ext4`, `http`, `redis.net`,
`postgres`, `sdk` and `memory.reclaim`. It marked nothing beyond its noise. Some values of `osb` and `proc` were
apart in every round of one run and the other way round in the next: by 36% for page faults, one run slower, the
next faster. The exact counts of host instructions for each guest instruction were the same, as they should be: the
guest's own code does not run in the kernel. The same memory64 kernel compiled with its addresses wrapped to 32 bits as
the lowered kernel's are was as fast as the lowered one, and a mask read from the state at each access in place of
a local was no faster. A machine of up to 4 GiB could run code of that kind, which a 32-bit index never leaves the
reservation of, but it would be a second saved assembly of each kernel and a choice by the memory's size, and the
repository keeps one: every machine runs the masked code.

Measured again by rounds beside a reference loop, which the host's changes of speed do not blur
([process-start-performance.md](process-start-performance.md), The memory64 kernel's system calls), the memory64
kernel cost more than that where a system call is the kernel's own code: `stat` and `mmap` with `munmap` took 15%
longer than on the lowered kernel of the commit before, a signal 11%, `open` 9%, `fork` 5% (and `getppid`, which
is the way into the kernel and out, nothing). Two things were in it beside the mask of a pointer, and both are gone:

- **`memory.fill` and `memory.copy` were calls.** A kernel clears and assigns structures by them: 1,549 of the
  2,714 in the kernel of one CPU have a constant count, half of them of 128 bytes or less. The JIT inlined the
  32-bit memory's helpers by its own estimate, and a constant count then made the runtime's fill a few vector
  stores in place (three for the 188 bytes that `vfs_getattr_nosec` clears); the memory64's helpers, whose checks
  are a little more IL, it left as calls of the general loop. They are marked for inlining now
  (`WasmOps.MemoryFill64`, `MemoryCopy64` and the 32-bit ones), and throw their trap in place, as generated code
  throws its own: a throw ends its block for the compiler, where a call of a method that only throws is a call
  that returns as far as the compiler can tell (unless it may look into the method), with what the function
  holds in registers kept across it. A first form that called such a method made a signal 23% slower in the
  Native AOT executable ([process-start-performance.md](process-start-performance.md), The Native AOT
  executable).
- **Constants were masked.** The kernel is compiled with wrapping pointer arithmetic (`-fno-strict-overflow`), so
  its compiler cannot make a field's offset the offset of the load: a field is `i64.load (i64.add p (i64.const 8))`,
  and a variable `i64.load (i64.const address)`. Lowered, the first was one instruction for the address
  (`lea edi, [rbx+8]`, the add and the truncation) and the second none (`[r15+0xE8A68]`). Masked, each field of a
  structure had a mask of its own (`lea rdi, [rbx+8]`, `and rdi, r14`), since `p + 8` and `p + 16` are different
  values, and a variable's address was masked at run time (`mov rsi, r14`, `and rsi, 0xE8AC8`). Of the 351,397
  loads and stores of the kernel of one CPU, 26,133 have a constant address and 135,931 a small constant added to
  theirs. The compiler now leaves both to the access (Generated code, above): a constant address below 4 GiB is
  inside every memory's span and needs no mask, and `(p + 8) & mask` is formed as `(p & mask) + 8`, where the JIT
  computes `p & mask` once for all fields of `p` and the 8 is the instruction's displacement. `lookup_fast`, which
  `stat` runs for each part of a path, is 277 instructions masked and 249 so, with 24 `and` for 36 (232 and one
  lowered); the saved assemblies are 6% smaller (15.4 MB and 17.6 MB).

The second is exact only for a program that leaves the start of its memory unused, which is what
`UnusedLowMemory` says. `(p + c) & mask` and `(p & mask) + c` differ where `p + c` crosses the span's end (or
2^64): the access then was to one of the first `c` bytes of the memory, and now is past the span, in the
reservation, where it faults (a checked memory traps; a 32-bit memory the same at 2^32). A valid access is at an
address the program uses, so with nothing used below 64 KiB no access with a constant below 64 KiB changes. The
kernel is such a program: it is linked at `CONFIG_KERNEL_START`, 64 KiB by default ("to leave a small area at the
beginning of the memory to avoid dangling NULL pointers wreaking too much havoc"), and its memory begins there for
it too (`memory_start`). The host reads the address off the module, where its data begins
(`WasmModule.GetLowestDataAddress`: the active segments, or what an SMP kernel's start function places), takes at
most 64 KiB, and nothing for a kernel whose data begins in the first 4 KiB. A null pointer's field is read as
before (`0 + c` crosses nothing). What changes is a kernel bug of one shape, an error pointer's field at an offset
past the error's number (`ERR_PTR(-2)->field` at 16): it read address 14 and now ends the process, as the fields
at lower offsets do on a memory smaller than its span.

With both, the system calls above take 4% (`open`, `fork`) to 7% (`stat`, `mmap`, a signal) longer than on the
lowered kernel, and `sched_yield`, a pipe's round and the thin ones what they took; the Native AOT executables,
whose compiler inlined the fills and copies already, the same (2 to 7%, from 3 to 14%). What is left is the mask of a
pointer itself: an instruction in the path of every pointer that is followed. The memory64 kernel with its
addresses wrapped to 32 bits and both changes was as fast as the lowered kernel (within 1% for `stat`, `open`,
`sched_yield` and `mmap`), so that is all of it. Two ways to have that for the machines of up to 4 GiB were
looked at and not taken. A mask that the JIT knows as a constant (a `static readonly` field: of
`x & 0xFFFFFFFF` it makes the lowered kernel's code, to the instruction) came within 1 to 4% of the lowered
kernel, but an assembly's load would be of one mask for good, and neither crossgen2 nor Native AOT has such a
constant; a second saved assembly of each kernel is the cost named above.

The price is how a bug shows: a fault in generated code is an access violation, which the runtime does not let
managed code catch, so the process ends there ("Fatal error. System.AccessViolationException", with the stack) instead
of the machine ending with a trap. `KernelOptions.GuardedMemory` (on by default; `LinuxMachineOptions.GuardedMemory`,
CLI `--checked-memory` to turn it off) chooses; where the address space cannot be reserved (a 32-bit process, a limit
on the address space) the host falls back to checked accesses by itself. Host functions always go through
`LinearMemory`'s checked accessors, and bulk memory instructions through `WasmOps`, which checks (`memory.fill` and
`memory.copy` are inlined into the function with their check, so that the constant count of a structure that is
cleared or assigned is the runtime's fill's or copy's constant: a few vector stores in place).

With the precompiled kernel the interpreter-only workloads of the table below run 10–30% faster on a guarded memory
(the kernel is the interpreter), and the guest JIT's modules gain more, since their IL shrinks by a third.

On Linux a guarded memory also asks for large pages (`VirtualMemory.PreferLargePages`: `madvise` with
`MADV_HUGEPAGE` over the committed part). The memory holds the guest's RAM and kwemu's own tables (its block table,
the decoded ops, the software TLBs): tens of megabytes that the interpreter reads at scattered addresses, each read a
miss of the host's TLB on 4 KiB pages. Most distributions give 2 MiB pages only to memory that asks (`madvise` in
`/sys/kernel/mm/transparent_hugepage/enabled`; with `always` nothing needs to be asked, with `never` nothing is
given), and the request is advice: a kernel that refuses it leaves the memory as it was. The boot measured in
[dotnet-guest-performance.md](dotnet-guest-performance.md) (Large pages, and the interpreter's loop) is 7% shorter
with it. A touched page then costs 2 MiB instead of 4 KiB: a boot that only runs `sleep` took 172 MiB of the host's
memory instead of 163 MiB (`--mem 2048`), and the SDK benchmark, which fills 1.5 GiB, showed no difference. Where
free memory is fragmented, the kernel may also compact it during a page fault of memory that asked (`madvise` in
`transparent_hugepage/defrag`, the usual setting), which this host did not show. `RULIDOT_HUGEPAGES=0` leaves the
request out. Windows has nothing like it for this memory: its large pages must be
reserved and committed in one step, are never paged out and need the privilege to lock memory, and a guarded memory
is committed inside a larger reservation.

### Huge functions: split for the JIT, whole for crossgen2

(Written when the kernel had kwemu in it: five of the nine functions named here, and the measurements of
interpreted guest code, are kwemu's. The kernel has four such functions now: `ZSTD_decompressBlock_internal`,
`_start`, `dev_ioctl` and `kernel_clone`, `copy_process` in the SMP kernel. The mechanism is as described.)

CoreCLR's JIT compiles methods with too much IL (over 60,000 bytes or 20,000 instructions), too many basic blocks or
too many references to locals with MinOpts instead of optimizing them, and the release runtime offers no setting to
change that. Nine functions of upstream's kernel are past these limits (`ILCost`; compiled for a guarded memory):
kwemu's instruction loop `kw_run` (54 KB of IL, 25,600 instructions) and its decoder `.La64.decode.exec` (85 KB,
43,900), which are where guest code spends its time until the guest JIT has compiled it (and around the compiled
blocks afterwards), the guest JIT's own `emitOp` (174 KB, five times the limit), `emitModule` and `fpFast`, and
`ZSTD_decompressBlock_internal`, `_start`, `dev_ioctl` and `kernel_clone`. Whole, they run as unoptimized code.
The repository's kernel has nine too, but not the same: its instruction loop is a function of its own within the
limits (`.La64.tier.run`, 26 KB; `kernel/patches/0003`, which leaves kwemu's functions as its source has them), and
past them are the decoder (65 KB), `emitOp` (69 KB), the vector emitter `.La64.jit.vec.emit` (53 KB), `emitModule`,
`fpFast` and the same four of Linux.

Where the JIT compiles the kernel (compiled at start-up, or loaded from the saved assembly below), these functions
are compiled in several methods (see Splitting huge functions; `KernelOptions.SplitKernelFunctions`, on by default,
CLI `--no-kernel-split` to compare). 44 regions move out, 16 in the repository's kernel, and every method is within
the limits. With the repository's kernel, whose loop the JIT optimized before, kwemu's interpreter takes 0.88 of
the time (`--no-jit`: awk, a shell loop and a `dd` of 64-byte blocks, 14.4 s against 16.3 s; three rounds in
turns). The measurements that follow were made with upstream's kernel, where the loop is among the nine:

- kwemu's interpreter takes 0.56 ± 0.01 of the time (`--no-jit`: a shell loop 0.60, awk 0.49, a loop of `fork` and
  `exec` 0.56, a `dd` of 64-byte blocks 0.23; four rounds of the three kernels in turns). The precompiled kernel
  takes 0.53.
- With the guest JIT, the base shell's workloads take 0.72 ± 0.01 of the time (four repeats each of a shell loop
  0.81, awk 0.79, sort 0.81 and gzip 0.57; four rounds), where the precompiled kernel takes 0.71: 1.03 of its time.
  Run once each right after the start (the table under Performance), they take 0.83 ± 0.02, the precompiled kernel
  0.75.
- The parts of a split function are compiled optimized at their first call. Left to the tiers, they ran
  instrumented until the runtime got round to optimizing methods of this size in the background: the same
  workloads once each took as long as with whole functions (0.99 ± 0.03), and with four repeats 0.83 ± 0.02, the
  first of them the same or slower (a shell loop 1.05 ± 0.04 first and 0.77 ± 0.03 last). Whole, the JIT compiles
  such a function once, unoptimized, and never again.
- Starting takes as long as before from the saved assembly (2.3 s to the shell's prompt and off again) and 0.25 s
  longer when the kernel is compiled at start-up (3.8 s against 3.55): the estimates of the larger functions, and
  the plan and the liveness of nine, in code that runs for the first time.

Precompiled ahead of time (ReadyToRun), the limits do not apply and the functions stay whole. A split only adds
calls there: a split kernel precompiled ran 10% slower interpreting and 15% slower with the guest JIT than a whole
one (four rounds in turns). Precompiling is still what makes the fastest kernel (M8 of the design document, brought
forward):

- `WasmCompiler.Save` emits the same code into a `PersistedAssemblyBuilder` (.NET 9+) and writes an assembly file. A
  literal field records `WasmCompiler.GetCompilationId` (a SHA-256 of the module and of the compiler's source, see
  below); `WasmCompiler.Load` binds a loaded assembly to its module and refuses one compiled from anything else.
- `KernelPrecompiler` (in `Rulidot`) runs crossgen2, the SDK's ReadyToRun compiler, on that assembly against the
  running runtime's own assemblies and `Rulidot.Runtime`, and keeps the image in the cache directory
  (`kernels/kernel-<hash>.dll`, about 28 MB, or 55 MB with bounds checks), named after the compilation ID, the build
  of `Rulidot.Runtime` (its MVID: the image inlines its helpers), the runtime version, the platform and the
  compiler options. The assembly it compiles has every function whole (`KernelAssembly.SaveAsync` with
  `splitFunctions: false`): the saved kernel assembly below is split for the JIT, and is the input only if it was
  saved whole. It takes about 11 s on 4 cores (2 s to save, 9 s for crossgen2).
- crossgen2 must be of the running runtime's version. It is the `Microsoft.NETCore.App.Crossgen2.<rid>` package: taken
  from the NuGet packages folder when restored there, else downloaded once from nuget.org (15 MB) into the cache
  (`KernelPrecompilerOptions`, `RULIDOT_CROSSGEN2` and `RULIDOT_NUGET_SOURCE` change where it comes from).
- crossgen2 gets `--codegenopt JitMaxLocalsToTrack=16384`. The JIT tracks (enregisters, analyses) only 1,024 locals of a
  method by default, and once it has added its own temporaries the biggest kernel functions have more: with the default
  the precompiled `kw_run` keeps almost every value on the stack, and the interpreter runs at half the speed.
- crossgen2 also gets `--opt-cross-module:Rulidot.Runtime`. An image's code may normally inline only code of its own
  assembly (its version bubble), so every use of a `WasmOps` helper (`select`, bit counts, rotations,
  reinterpretations) was a call through an import cell of the image and then through the runtime's stub for the
  helper, in code that is rarely recompiled: the interpreter stays in the image's code for good. With the option
  the compiler inlines the helpers and records their IL, which the runtime checks against the loaded
  `Rulidot.Runtime` when it prepares a method. Of 23 helpers the image called, 4 are left (the two that make traps,
  `memory.copy` and `memory.fill`); the interpreter's workloads below run 7% faster together, and the image is 1%
  smaller.
- `KernelHost.StartAsync(precompiledKernelPath)` loads the image into a new, non-collectible `AssemblyLoadContext`:
  the generated code keeps its state in static fields, so every instance needs its own copy, and the runtime ignores
  ReadyToRun code in collectible contexts (the whole kernel would be JIT-compiled again, slower than a dynamic
  assembly). Instances started this way stay loaded until the process exits (a kernel compiled at start-up is not
  collectible either); the code pages are mapped from the image and shared. A machine that is taken apart hands its
  assembly back for the next machine, which then loads nothing (see Exit, Tear-down). An image that cannot be loaded
  or bound is reported, and the kernel is compiled at start-up instead.
- `LinuxMachine` does all this when asked (`LinuxMachineOptions.Precompile`, CLI `--precompile`): the first start of
  a kernel builds the image, later ones load it in about 40 ms instead of compiling for 2 s. If the image cannot be
  built (no network for crossgen2, a single-file app, an unsupported platform), the kernel is compiled at start-up.
  It is off by default: the one-time build and download would make the first start slow and depend on nuget.org.

### The saved kernel assembly

The CIL `WasmCompiler.Save` writes depends only on the kernel and on the source of `Rulidot.Runtime`, not on the
machine, so the repository carries it: `kernel/unkernel.cil.dll`, saved by `eng/update-kernel` (CLI
`--save-assembly`) for a guarded memory. `LinuxMachine` loads it like a precompiled image (`KernelAssembly`) and the
runtime JIT-compiles its methods as it would a dynamic assembly's, without the 2 s of compilation at start-up.
It holds the kernel as the JIT needs it, with the huge functions split, and says so in a literal field
(`SavedAssemblyInfo.SplitFunctions`, `KernelAssembly.IsSplit`): the precompiler does not take such an assembly for
its input, and a machine asked for whole functions (`SplitKernelFunctions = false`) compiles the kernel instead.

The assembly keeps the kernel's module too, without its code (`WasmCompilerOptions.KeepModule`,
`WasmModule.WithoutCode`: a manifest resource, `Wasm.Module`): the types, imports, exports, elements, data and
custom sections, which are what running the compiled code takes of the kernel file, with the length of the file it
was saved from, the digests of its mebibytes and the compiler's source hash in literal fields.
`WasmCompiler.OpenKeptModule` opens it where the assembly has it (the mapped file, or the application the assembly
is linked into: nothing is read or copied) and knows it for the module it was saved from, so that `WasmCompiler.Load`
takes it as that module; its ID is the assembly's own where this build of the compiler saved it, and nothing is
hashed for it. The SMP kernel's patch is left out (`KernelPatch.SmpPatchSection`: 2 MB that only the making of the
SMP kernel reads, from the file). The UP assembly is 15.6 MB with it where it was 12.1.

A machine takes the kept module in place of the kernel file's in two cases (`LinuxMachine`'s `ParsedKernel`):

- **The kernel file is noted as the one the assembly was saved from** (Start-up, The kernel file is not read): a
  process that has the kernel linked into it, and one that runs the precompiled kernel (`Precompile`), which keep
  such notes. The assembly a start would load without building anything is found by the kernel's compilation ID
  alone (`KernelToLoad`: the cached image, or the saved assembly an image is yet to be made of), loaded then
  (`KernelLoadContext.KeptModuleOf`, which keeps it for the start as a load ahead of it does), and its module
  taken when its digests are the note's. The SMP kernel is found the same way, by its own assembly, and the
  kernel file is neither read nor patched for it.
- **There is no kernel file.** `LinuxMachine.FindKernel` gives the kernel file's name where only its saved
  assembly is there (a file is preferred, wherever one is found), `LinuxMachine.IsKernelThere` says whether a
  machine can be made of a path, and a machine of a path without a file runs with the assembly beside it alone
  (`FromAssemblyAlone`; `unkernel.smp.cil.dll` for more CPUs than one), or with the kernel that is linked into
  the application, which then needs no file anywhere. What cannot be without the file is whatever compiles the
  kernel's code: an assembly of another build of the compiler, a kernel with its functions whole where the
  assembly has them split, a machine without `UseKernelAssembly`. Such a machine's start says that the kernel file
  is needed (`AMachineRunsWithItsSavedAssemblyAloneWhereThereIsNoKernelFile`).

A process that neither precompiles nor has the kernel linked in keeps no notes, and opens the kernel file when
there is one. When it can use a saved assembly and has at least two host processors, it reads the
candidate assembly's metadata alongside the first parse of the Wasm file. The start checks the
file key again and validates the compilation ID and memory mode before using the assembly.

The SMP kernel that the kernel file carries as a patch (see Several CPUs) is another module, so it has an assembly
of its own beside the UP kernel's: `kernel/unkernel.smp.cil.dll` (`KernelAssembly.GetSmpPath`; `eng/update-kernel`
saves both, the CLI with `--cpus 2 --save-assembly`). The SMP kernel's code takes its state as an object
(`WasmStateMode.Argument`, see Several CPUs), so the file is loaded once and every CPU runs that load. (While
every CPU ran a copy of the kernel, each a load of the file in a load context of its own, booting to the shell's
prompt and off again took 2.6 s on two CPUs where it took 5.0 s without the file, and 4.1 s on four where it took
7.2 s; one CPU on the UP kernel: 2.3 s and 3.8 s; three runs each, 4 cores.)

- The compilation ID hashes `WasmCompiler.CompilerSourceHash`, a SHA-256 of `Rulidot.Runtime`'s C# sources and
  project file computed by its build (an inline MSBuild task, line endings normalized), rather than the assembly's
  MVID, which changes with the Roslyn version, the paths and the line endings of a checkout. Any change to the
  runtime's source therefore makes the saved assembly stale, and the kernel is compiled at start-up as without it;
  nothing can load generated code that calls helpers which have changed.
- `KernelAssembly.Check` reads the ID and the memory kind from the file's metadata (`WasmCompiler.ReadSavedAssemblyInfo`)
  without loading it. With checked memory (`--checked-memory`, or where address space cannot be reserved) the
  guarded assembly does not fit, and the kernel is compiled.
- Only the CIL is carried: native images depend on the runtime version and the platform and stay in the local cache.
- It is saved again for releases and kernel updates, not for every change to the runtime: each version is about the
  size of the kernel, and stays in the history. The integration test `TheRepositorysKernelAssemblyIsCurrent` reports a
  stale one as skipped.
- It is the kernel translated, GPL-2.0 like `unkernel.wasm` (THIRD-PARTY.md).

Tiered compilation stays on. Hot precompiled methods are recompiled at tier 1 like any others (better code for small
methods: statics and calls without indirections); for `kw_run` and the decoder that recompilation switches to MinOpts,
and the runtime then discards it and keeps the precompiled code (`TieredCompilationManager::CompileCodeVersion`). The
measurements agree: `DOTNET_TieredCompilation=0` changes nothing for them, while an image without precompiled code for
these two functions runs the interpreter three times slower.

The repository's kernel keeps kwemu's cold paths out of the interpreter's loop (`kernel/patches/0003`; in upstream's
build the Wasm optimizer inlines them, and the loop with them into `kw_run`). Its loop is `.La64.tier.run`, 26 KB of
IL on a guarded memory against `kw_run`'s 56 KB, and within the JIT's limits: the tier-1 recompilation is kept, and
once the function is hot the interpreter runs from that code, not from the image's. The image's code still runs it
until then, and runs the decoder (65 KB of IL) for good. Until then is the first 9 to 15 s of a boot of the .NET SDK
benchmark, since the runtime pauses tiering while methods are still being called for the first time; for this loop
the image's code is as fast as the tier-1 code.

The repository's apps run without dynamic PGO (`<TieredPGO>false</TieredPGO>` in `Rulidot.Cli` and the Windows
app; `DOTNET_TieredPGO=1` in the environment turns it on, and a host of its own decides for its process). With it
the runtime compiles a hot precompiled method twice, the first time with instrumentation, and what the JIT then
makes of the loop is no better for it: its listing says "optimized using Synthesized PGO", the code was 24.4 KB
where it was 22.0 KB without (the kernel of the first four patches), and 7% slower, after an instrumented phase
that took 3% of the kernel thread's time in a boot. Without dynamic PGO the boot of the .NET SDK benchmark is 6% shorter, and short workloads in the
base shell lose nothing (dotnet-guest-performance.md, The exec TLB, dynamic PGO and the next block).

## Task switching

Upstream suspends and resumes a Wasm stack per Linux task with JSPI. Rulidot follows section 7.2 of the design document and gives every task its own CLR thread (`TaskSwitcher`).

- `wasm_switch_to(prev, next, isNew, prevDead)` registers `prev` as parked, wakes `next` and waits. With `isNew` it has a thread run
  `ret_from_fork(prev, next)`. When the caller is resumed, it returns the task that switched back to it.
- Exactly one thread holds the right to run (the UP kernel model). Handing it over waits and wakes threads, which also orders memory accesses.
- Dead tasks (`prevDead`) and the parked tasks of a stopped machine unwind only their CLR stacks with `StackDroppedException`
  (upstream's STACK_DROPPED). Generated code has no try/finally, so no kernel code runs during the unwind.
- When a task ID restarts on a fresh stack (`isNew` while parked), the old stack is dropped.
- Task threads reserve 16 MiB of stack (64 MiB for `_start`).
- The thread of a dead task (or of a dropped stack) does not end: it waits for the next new task, up to 16 of them
  (`TaskSwitcher.MaxIdleThreads`). A loop of `fork` and `exec` otherwise starts a thread per process: a stack to map
  and unmap, and the runtime's set-up for a thread.
- Nor does a machine's thread end with the machine (`TaskThreadPool`): one that its machine lets go of (it has 16
  idle already, or it has stopped) waits for the next machine of the process, by its stack size, the last to come
  first out, at most 64 of a size and for 30 s at most. A thread is given its next work with nothing of its last
  machine's: the switcher clears what it keeps of a thread, and the thread allows itself the processors it may run
  on again (a placed wake-up allows it one) before it leaves. A restore starts every task of the snapshot afresh at
  once, so the host starts the threads it will want ahead, on a thread of its own, while it makes the machine
  (`KernelHost.PrepareRestore`: one for each CPU, and one for each task the snapshot had parked, its header's
  `tasks`, and four for a first program; a container's helper when its template is read). The threads of a machine
  whose CPU may run the guest's code in a virtual machine (`--hypervisor`, `RULIDOT_HYPERVISOR`) are its own as
  before: a hypervisor ties things to a thread (a virtual processor of its own on macOS, a placement on Windows on
  arm64). `RULIDOT_TASK_POOL=0` keeps every machine's threads to it and starts none ahead. A new task's thread is
  started, or taken from those that wait, outside the switcher's lock (Start-up, A restore's threads kept and started
  ahead).
- What a thread waits on (`TaskBaton`) is a futex on Linux and a `SemaphoreSlim` elsewhere. A parked task is not
  resumed soon, so the wait does not spin first, as a semaphore does (some hundred `sched_yield` calls each time).
- On Linux the task that hands over first allows the sleeping thread only the processor it is on itself
  (`sched_setaffinity`), then wakes it (`KernelOptions.PlaceTasks`, on by default). Left to the scheduler, the
  woken thread goes to an idle processor: it starts running some 12 µs later instead of 1 µs, and without the
  kernel's data in its caches. The woken thread allows itself its own processors again, so that the scheduler can
  still move whichever task is running, and the next one follows it: on a machine's only CPU where the kernel
  first reads its clock half a millisecond after the thread woke up (`TaskBaton.Settle`; the kernel reads it at
  every scheduler decision and at the end of every slice of guest code), or when the kernel idles (what wakes it
  then is the host's, on another processor); on a CPU among several, as soon as it runs.
  Tasks of the one CPU that take turns faster than that (the two ends of a pipe, a shell and the program it waits
  for) stay on one processor, and a hand-over between them is the futex's two system calls and no more. Allowing
  a processor before every wake-up and all of them after it was two more, half of a hand-over: a byte passed
  between two processes and back took 6.9 µs and takes 5.0
  ([process-start-performance.md](process-start-performance.md)). The runtime gives new threads the process's
  processors, not their creator's, so the JIT's and the runtime's own threads are not affected.

Booting the base shell and powering off takes about 60 tasks on 30 threads and 450 switches. A shell loop that starts
`/bin/true` 1,500 times took 2.7 s with a new thread per task, a semaphore and no placement, and takes 1.2 s now
(upstream: 1.05 s); a pipeline that passes 245 MB through two pipes takes 6.3–6.7 s instead of 8.6 s (upstream:
6.75 s). What is left of a hand-over was measured in that loop: 10 µs from the wake-up until the woken task runs,
and 18 µs to unwind the stack of a dead task, together a tenth of the loop's time.

## Host (Rulidot.Host)

### WASI

`WasiHost` is a minimal port of upstream `wasi.ts`.

- Arguments `["vmlinux", cmdline]`; the file `initrd` in a read-only preopened directory.
- `fd_write` to 1 is console output. Writes to 2 keep the last 4 KiB, used as the exit reason of a panic.
- `clock_time_get` (realtime from `DateTime.UtcNow`, monotonic from `Stopwatch`), `random_get` (`HostRandom`: /dev/urandom on Linux, `RandomNumberGenerator` elsewhere),
  `poll_oneoff` (clock waits; returns early when an IRQ is pending), `sched_yield`, `proc_exit`.
- The monotonic clock is also told to the kernel's parts, as two numbers of the stopwatch (`WasiHost.MonotonicClock`,
  the part option `clock`): the kernel's CPU makes the counter that the guest's code reads that clock, and the
  kernel's vDSO has the guest's C libraries read the time from it without a system call
  ([guest-cpu-engine.md](guest-cpu-engine.md), The guest's clocks without a system call).
- `proc_exit(253)` is a kernel panic.

### unkernel imports

| Import | Implementation |
|---|---|
| `wasm_switch_to` | `TaskSwitcher.SwitchTo` |
| `wasm_driver_console_size` | The terminal size (rows << 16 \| columns) |
| `wasm_dump_stacktrace` | The CLR stack trace (generated method names = kernel function names) |
| `wasm_snapshot_point` | A snapshot's consistent point: the host copies the memory there (see Snapshots) |
| `wasm_driver_block_*` | kwblk: `BlockHost` (below) |
| `wasm_driver_vsock_*` | kwvsock: `VsockDevice` (below) |
| `wasm_driver_shm_*` | kwshm: `ShmDevice` (below; offered with `EnableShm`) |
| `wasm_driver_virtio_*` | kwvirtio: `VirtioHost` (below; its one device is the graphics card of `Gpu`) |
| `wasm_driver_sound_*` | kwsnd, with `Sound`: `SoundDevice` ([sound.md](sound.md)); without it the probe answers `-ENODEV` |
| `wasm_driver_input_*` | [VirtualInput](kernel-modules.md#use-virtual-input) with `EnableInput`. The managed `rulidot_input` driver registers Linux evdev devices. |
| Other `wasm_driver_*_init` | No device (`-ENODEV`): display, camera, serial, USB, Bluetooth |
| Everything else | Stubs that trap when called (none is called during boot) |

### IRQs and console input

The kernel takes pending IRQs from a 32-bit word at `wasm_host_irqs` (bit 1 console, 2 net, 3 block, 4 sync, 5 input, 6 vsock, 7 shm, 8 snapshot, 10 virtio, 11 drop caches).
The UP kernel reads and writes the word non-atomically, so writing it from a host thread could lose updates.
The host keeps its own pending bits instead and copies them into the word when a kernel thread enters the host (`clock_time_get`, `sched_yield`, `poll_oneoff`).
New input wakes a waiting `poll_oneoff` through an `AutoResetEvent`.

Console input is a byte queue; the guest tty echoes and edits lines. The interactive CLI translates keys to terminal sequences
(Enter is `\r`, Backspace is `0x7f`, arrow keys are `ESC [ A` and so on).

Virtual evdev input has its own queue. Each 12-byte host record carries the device number,
event type, code, a reserved word and a signed value. IRQ 5 runs the managed input driver on
CPU 0. It drains batches of 64 records and calls Linux `input_event` for each, including
`SYN_REPORT`. See [the driver API](kernel-modules.md#replace-the-input-driver).

### Exit

| Kind | Exit code | Cause |
|---|---|---|
| Power off / halt / restart | 0 / 1 / 2 | The kernel's `proc_exit` |
| Panic | 253 | `proc_exit(253)` |
| Trap | 254 | A trap or exception in generated code |
| Host error | 255 | A switch to an unknown task, returning from `_start` or `ret_from_fork`, ... |
| Stop request | (0 in the CLI) | `LinuxMachine.StopAsync` / Ctrl-], or a snapshot that stops the machine ("stopped after a snapshot") |

Task threads do not necessarily stop at once after a stop: they unwind the next time they call the host.

### Tear-down

A process that runs machine after machine (a test run, the containers' daemon) kept everything of every machine it had
run: some 85 MiB each, 8 GiB of address space each for the guarded memory, and the kernel's code compiled again for
each (with a precompiled image, by the JIT from the 17th machine on). The generated code keeps its instance's state in static fields of an
assembly that is never unloaded (see The saved kernel assembly), and those fields reach the host through the imports'
delegates, and the host everything else. `KernelHost.TearDownAsync`, which `LinuxMachine.DisposeAsync` calls, takes a
machine apart once nothing can touch it any more:

- **Threads.** `KernelThreads` counts the threads that run the kernel's code: CPU 0's first thread, every CPU's task
  threads (`TaskSwitcher` counts its own from their start until they end, parked and idle ones included) and the
  other CPUs' first threads. The count closes when the kernel exits, after the task switchers have stopped, so no
  thread is started afterwards; the tear-down waits until it is 0. A task's thread unwinds at its next call into
  the host, which the clock makes every few milliseconds. An idle secondary CPU waits in the kernel itself, on a
  word of its own that the kernel does not export, and with its timer's timeout, which may be none. The tear-down
  finds the words that are waited on in this machine's memory, sets every bit of each and wakes its waiters; the
  kernel takes the bits for interrupts and reads the clock, and the thread unwinds there. (A wake alone does nothing:
  the kernel waits again while the word is 0.) On macOS and Windows the waits are in a table of the process's own
  (`AtomicWaiters.EndQueuedWaits`). On Linux such a wait is a futex on the guest's memory, and the tear-down reads
  the address that each of the process's threads waits on (`/proc/self/task/ID/syscall`).
- **The rest.** It also waits until no block request is in flight (an asynchronous read writes into guest memory
  from a pool thread), and the copies of the kernel for other CPUs are loaded.
- **Then** it clears every static field of the kernels' generated code (`KernelHost.ReleaseState`: the memory's
  address, the imports, the table, the globals), so the host, the machine and all they reach become garbage
  (an SMP kernel's code has no such fields: its instances' state objects go with the machine);
  hands a kernel loaded from an assembly (the saved one or a
  precompiled image) back to `KernelLoadContext`, whose next load of that file binds the same assembly again
  (`WasmCompiler.Load`, which checks that it is of this kernel; instantiation sets every static field again) instead
  of loading another copy; disposes the guest CPU engine's code; and frees the guest's memory. A kernel compiled at
  start-up is released but not reused (its assembly is not one `WasmCompiler.Load` takes).
- **What stays.** The memory, when the machine has a graphics card or kwshm (their host sides read it from the
  host's threads, through objects the application holds), or when a thread has not unwound within the timeout (10 s;
  reported in the trace). The machine then keeps it, as every machine did before.

None of it is in `Rulidot.Runtime`, whose source the saved kernel assembly's compilation ID hashes: the host
clears the fields through the compiled module's public types, and binds a fresh `CompiledModule` to the assembly for
each instance. Starting and disposing machines one after another (`kw.root=base`, 256 MiB, `true` run in each, the
saved assembly): the process held 117 MiB after the first and 134 MiB after the 24th, where it held 570 MiB after the
6th before, and each machine after the first started and ran in 0.18 s instead of 1.3–1.45 s, its kernel's code
compiled and tiered up already. Three machines at once take three assemblies, which the next three take again; two
2-CPU machines at once two (an SMP kernel's assembly is one for all of a machine's CPUs, and a machine at a time
has it: `KernelLoadContext` hands an assembly to one machine).

## Devices (M5)

The devices follow upstream's host (js/core/block.ts, vsock.ts, tty.ts, net.ts). The kernel calls the device imports on a
kernel thread and they never block; host-side work (file I/O, sockets, the API) runs on other threads and reaches the
kernel only through queues and IRQ bits, as described above.

### Block devices (kwblk)

The kernel describes a request in guest memory (`struct kwblk_req`: device, operation, sector, length, segments) and calls
`wasm_driver_block_submit`. `BlockHost` wraps each segment of guest memory in a `Memory<byte>` (a `MemoryManager` over the
native pointer) and calls the disk's `IBlockDevice` method. A request that completes synchronously returns its status
(0 or −errno) at once; one that completes later returns 1, and on completion its status is written into the request,
the request is queued for `wasm_driver_block_reap` and the block IRQ is raised (the request's pages stay pinned until
the kernel reaps it, like DMA).

`IBlockDevice` (the design document's section 9.2, with `IDisposable`):

| Implementation | Use |
|---|---|
| `FileBlockDevice` | An image file read and written in place with `RandomAccess` (short reads past the end return zeros) |
| `MemoryBlockDevice` | An in-memory disk of 4 KiB blocks, or a copy-on-write overlay over another device (`--snapshot`) |
| `KwsparseImage` | Decodes upstream's sparse format: the data disk template, into memory or into a sparse image file |

Distro images (`DistroImages`) are upstream's erofs file systems labelled `kwroot`, published with each release next to a
`distros.json` (size and SHA-256). They are downloaded once into a cache directory and verified; a sidecar file records
the size, mtime and hash a cached image was checked with. The image is attached read-only as `/dev/wda`; the bundled base
initramfs finds it by label, mounts it as the lower layer of an overlay root and runs its init (the upper layer is the
data disk's `/data/distros/NAME/` when there is one, else memory). The data disk (label `kwdata`, mounted at `/data`)
is created on first use as a 4 GiB sparse file from the template (marked sparse on NTFS).

### vsock (kwvsock) and guest programs (kwtty)

`VsockDevice` is the kernel's end: a packet pipe (`wasm_driver_vsock_send` copies the guest's packet out, packets for the
guest are queued and announced with IRQ 6). `VsockHost` is the host's end of the virtio-vsock protocol (host CID 2, guest
CID 3): connections, listeners, half-close and reset, and credit flow control. The host never sends more than the guest's
`buf_alloc - (tx_cnt - fwd_cnt)` (Linux drops data beyond it), and it gives the guest credit only as the host's reader
consumes data, so a slow reader slows the guest's writer. `VsockConnection` exposes `ReadAsync`/`WriteAsync` and a `Stream`.

The guest's init starts `kwbox tty serve` on vsock port 1022. The kwtty client speaks its framed protocol: OPEN with the
program, its arguments, environment, working directory, user and PIPES; the guest answers OPENED (pid) and then streams
stdout and stderr and finally the exit status (or the killing signal). `LinuxMachine.SpawnAsync` gives a `GuestProcess`
with stdin, stdout and stderr streams; `ExecuteAsync` collects the output (with a timeout that sends SIGKILL). A connect
is retried while the server is not listening yet, so these calls also wait for the guest to finish booting. kwtty's
CONNECT option makes the guest connect to a port on its own loopback and turns the session into a raw byte stream:
`ConnectGuestAsync` and `PortForward` (`--forward`) build on it, without any network device.
Without PIPES the guest runs the program on a pseudo-terminal (forkpty) of the size OPEN carries, with TERM from its
TERM option (`xterm-256color` when absent): `GuestProcessOptions.Terminal` (`GuestTerminal`: columns, rows, `Term`)
asks for that, the program's stdout and stderr then arrive as one stream (the terminal's), Ctrl-C and the other
control characters on stdin become signals as on any terminal, and `GuestProcess.ResizeAsync` sends kwtty's RESIZE
(the program gets SIGWINCH). A terminal has no end of input, so disposing its stdin stream leaves it open, and the
session ends when the program (the session leader) ends.

#### In-kernel TCP relay

The bundled single-CPU and SMP kernels include the [TCP relay](../kernel/patches/0013-kernel-relay-host-vsock-streams-to-loopback-TCP.patch).
The host uses it by default. Set `LinuxMachineOptions.EnableKernelTcpRelay` to `false` or set `RULIDOT_KERNEL_RELAY=0` in the host process to turn it off.
The host checks the loaded kernel for the Wasm export `kw_tcp_relay_v1`. With an older kernel, or until kwtty
has answered once after boot or restore, it uses kwtty CONNECT. This keeps the boot wait for loopback.
The setting applies to `ConnectGuestAsync`, TCP forwards and published TCP ports. UDP keeps using the network stack.

Each client gets its own vsock stream on guest port 1017. Only host CID 2 may connect. The host sends the four
bytes `RLT1` followed by the destination TCP port as a little-endian u32. The guest connects to `127.0.0.1`
and replies with a little-endian u32, zero on success or a positive Linux errno. The host reads exactly four
bytes so it leaves any server greeting in the stream. It never retries a relay request through kwtty, even
if the reply is lost. After success, the sockets carry raw data and either side can half-close its send direction.

The host sends one request to a TCP port at a time and sends the next once the reply has arrived. The guest
kernel starts a connect as soon as the request arrives, with no process start in between. When requests arrive
together, their SYNs reach the loopback queue before the first SYN-ACK is processed. A listener with a small
backlog (busybox `nc`: 1) then drops all but one, and the retransmits, after the same 1, 3 and 7 s, collide
again until the relay's 10 s connect limit (kwtty's is the same). One request at a time lets each handshake
finish before the next SYN.

On the host, `PortForward` waits for input before renting a copy buffer. A zero-byte `NetworkStream` read
waits for TCP data or shutdown. The next read distinguishes data from EOF. On the guest side the forward
checks bytes left over from kwtty CONNECT first, then waits on the vsock receive queue without consuming
credit. Each direction returns its buffer (up to 16 KiB) after the write completes, including on error.
The vsock device parses the header directly in guest memory. Only the payload is copied into a rented array,
which the connection returns after the last byte is read or discarded. A reset from the peer leaves queued
bytes readable. A connection normally reuses the same read notification for successive replies.

A work item for each pair wakes when either socket is ready. Each direction reads up to 64 KiB at a time, as
kwtty CONNECT does, so a bulk transfer moves in loopback segments and vsock packets of tens of KiB. With one page
each was 4 KiB, and the relay ran at about 0.6 times kwtty's throughput. A slow receiver can leave up to 64 KiB of
data in the relay per direction, in addition to the socket buffers. On snapshot restore, kwvsock resets
established relay streams and the listener can accept new connections.

### Host directories and managed file systems (9P2000.L over vsock)

`P9Server` is a port of upstream's 9p server: it listens on vsock port 564 and serves each mounted file system under
a made-up attach name (fs1, fs2, ...). `LinuxMachine.MountAsync` runs `kwbox 9p NAME PATH [ro]` in the guest as root
(through kwtty); the guest connects to the server and mounts 9p with `trans=fd` on that socket, so the guest kernel's 9p
client talks to the server directly (`cache=readahead`, `metatimeout=1000`: host changes show within a second, guest
writes reach the host before they return). The first connection that attaches to an export owns it.

The server speaks to a `ManagedFileSystem`, the public, path-based and async back end of
[managed-file-systems.md](managed-file-systems.md) (upstream's `Fs`): a host directory is the internal
`HostDirectoryFileSystem`, and an application mounts its own (`MountAsync(ManagedFileSystem, ...)`), whose files
need not exist anywhere. As upstream's, requests run concurrently: up to 64 of a connection at once, then up to 256
waiting in arrival order, past which the reader stops reading and the guest's vsock credit stops its sends; each is
answered as it finishes, and one whose handler completes synchronously (a host directory's, always) is answered on
the reader before the next frame is read. A Tflush drops a waiting request, or cancels a running one's token and
answers Rflush at once, the late reply dropped (a reply and the Rflush of its request are queued under one lock, so
they never pass each other). Removes and renames run alone among the requests that resolve a path (upstream's
`PathGate`), and one fid's writes, truncations and fsyncs in order; a clunked fid's file is disposed after the calls
still using it. A file whose `Version` is null gets qid.version 0, which makes the guest's 9p client open it for
direct I/O (`P9L_DIRECT`): each `read(2)` reaches the host, whatever size the file gave. Host files have a version
from their modification time and size, and are cached as before. The client's `p9_client_read` asks at once for the
rest of a short read (it stops only at a full buffer or a read of 0), so the server answers that ask of a file read
without the page cache with 0 itself: a program's `read(2)` of a stream or an exchange returns what the file gave.
`ManagedFileTree` (a tree in memory, upstream's `MemoryFs`), `ManagedFile.FromBytes` and `ManagedFile.FromPipe` are
the helpers; `samples/Rulidot.Samples.FileSystems` uses them.

What a request allocates: its frame is copied into an array of the shared pool, which goes back once the request is
done (a write's data is read from it in place), the request is its own `CancellationTokenSource`, and replies are
written into pooled buffers; 80 bytes a request, besides what its handler makes. A handler's failure becomes its
Rlerror in the handler's own frame, not through each async method above it, and a walk to a name that is not there
(programs probe for files a lot) is an answer of null from a host directory or a tree (the internal
`ManagedFileSystem.FindInfoAsync`), not an exception: 160–460 bytes and a third of the time it took. A host directory
lists without a `FileSystemInfo` per entry, and its listings and a tree's are arrays of their own, which the server
keeps for the guest's readdir as they are (another file system's it copies): 5.5 KB for 64 names of a host
directory, 2 KB of a tree (33 KB and 11 KB before).

Departures from upstream: no per-request timeout (a guest caller waits until the handler answers, the caller is
killed, or the mount goes away); and .NET gives no inode numbers or hard links, so qid paths are hashes of the path
(unless a file system gives inode numbers) and Tlink answers EPERM.

`HostDirectoryFileSystem` (upstream nodeFs) never follows a symlink on the host: symlinks are listed and read as
links (the guest resolves them in its own tree), opening a final symlink fails with ELOOP, and every directory on a path
must be a real directory (no symlink or other reparse point), checked on each request. Together with the server marking
the fids below a removed or replaced path stale, the guest cannot reach outside the directory through a link it made.
Every file shows uid and gid 1000 (the distro images' user) and chown is ignored; on Windows files and directories get
the execute bits where they have read. A read-only export answers every change with EROFS.

### Host commands (kwcmd over vsock)

The guest's half is upstream's kwcmd, in kwbox: a program whose `argv[0]` is no kwbox tool of its own connects to vsock
port 1020 and sends ARG, ENV and START frames (kwtty's framing: argv, `K=V`, then version, which of stdin, stdout and
stderr are terminals, the size, pid, uid, gid and the working directory). `HostCommandTable` listens on that port from
before the kernel runs, with one session per connection (at most 256 at once): it looks the name up, runs the
handler with a `HostCommandContext` on the thread pool, relays stdout and stderr in DATA and STDERR frames of at most
16 KiB within the guest's credit, asks for stdin one read at a time (STDIN, answered with DATA or EOF), and ends with
EXIT (a code, or a signal kwcmd then dies by) or ERROR for a name it does not have. The connection's end is the
guest process's: it cancels `Aborted` and fails later writes.

The guest finds commands in `/run/kw/bin` (`kwbox cmd sync NAME...`, run as root through kwtty whenever the set of
names changes; kwtty and the login shells put it first on `PATH`) and at paths: links to kwbox in a newc archive
appended to the initramfs at boot (in the base shell's root, or in the kw layer above a distro's root where the layer
has the directory), symlinks into `/run/kw/bin` made at run time otherwise, or kwbox bind-mounted over a file
(`ReplaceExisting`). One shell script run through kwtty does the sync and the paths and reports what each path is,
which the table keeps, with the names, for removals and for snapshots (`VsockSnapshot.Commands`); a restore is given
its commands and makes the guest match them. `SpawnAsync`, `ExecuteAsync` and `ConnectGuestAsync` wait for the first
sync. The design, the protocol and what was verified: [host-commands.md](host-commands.md).

### Network (rulidot-net)

[The linked C# driver](../kernel/modules/Net/RulidotNetDriver.cs) exchanges Ethernet frames with an
`INetworkDevice` through [direct host delegates](kernel-modules.md#prototype-for-direct-host-services)
to the machine's `NetDevice`. Each boot or restore connects them on CPU 0.
An empty queue becoming nonempty raises IRQ 2 on CPU 0.
A NAPI poll detaches up to 64 frames under one lock within the remaining budget. The driver
allocates skbs and replaces the frame lengths with destination addresses. The host copies directly
to these addresses outside the lock. Drops consume budget. The driver checks for new arrivals
after completing NAPI.

TX from other CPUs is queued for CPU 0. A linear skb uses a single buffer. For scatter/gather,
the host copies the header and page fragments into one owned array while the skb is valid.
Nested lists and unmapped pages use the Linux copy fallback. The built-in socket backend
can retain a slice of the owned frame until the write completes. No guest pointer escapes.

`NetStack` is a port of upstream's user-mode stack ("slirp-lite", without its tunnel support).

| | |
|---|---|
| 10.0.2.15 | the guest, handed out by the stack's DHCP server |
| 10.0.2.2 | the gateway; answers ARP and ping; with `HostLoopback`, TCP and UDP to it go to the host's 127.0.0.1 |
| 10.0.2.3 | the DNS server: A queries go to the backend's resolver |

TCP connections are terminated in the stack (MSS and window scale options, retransmission with exponential back-off,
zero-window probes, flow control both ways: the guest's window shrinks while the backend has unsent data, and the
backend is paused while too much waits for the guest) and bridged to an `INetworkBackend` connection; UDP datagrams go
through per-flow backend sockets that expire after 60 s idle. `SocketNetworkBackend` uses this machine's sockets and
resolver: the guest reaches what this process can reach. ICMP echo to other hosts, IPv6, IP fragments and inbound
TCP connections are not supported (TCP port forwarding goes through vsock instead). UDP comes in on flows the host
opens (`NetStack.OpenInboundUdp`): datagrams reach a port of the guest from a source the host picks (the gateway, or
an address outside the subnet), and the guest's answers to that source come back to the host, not to the backend.
`UdpPortForward` (`LinuxMachine.ForwardUdpPort`, `--forward HOSTPORT:GUESTPORT/udp`) is a host UDP socket that gives
each client a flow of its own, from 10.0.2.2 and a port of its own (20000–59999); the flows expire as the guest's own
do, after 60 s idle, and share their limit (256, the oldest dropped).

### Shared memory (kwshm)

The kernel runs in the direct map, so the pages of a guest shmem file (a memfd, a file in `/dev/shm`) already lie in
the linear memory. kwshm (`drivers/misc/kwshm.c`) exports such a file, or a range of it, by id: a guest program asks
with an ioctl on `/dev/kwshm` (the Wayland relay does for its apps' buffers), the kernel pins the pages and calls
`wasm_driver_shm_attach` with their list, and `ShmDevice` keeps it as an `ShmExport` until `wasm_driver_shm_detach`.
The host then reads and writes the file in place (`Read`, `Write`: runs of consecutive pages are copied as one).
Ids are reused, so an export the kernel withdrew or refreshed is marked released and reads from it fail instead of
reaching another file. The host can also open or create files in `/dev/shm` itself (`OpenAsync`, `CreateAsync`,
`RefreshAsync`, `CloseAsync`): those requests are queued, announced with IRQ 7, taken by a kernel work item
(`wasm_driver_shm_request`) and answered (`wasm_driver_shm_reply`). No import blocks. The device is off by default
(`EnableShm`, CLI `--shm`).

### virtio devices (kwvirtio)

kwvirtio (`drivers/virtio/kwvirtio.c`) is a virtio transport whose registers are host imports. The kernel asks for
the host's devices by number (`wasm_driver_virtio_init`: a device's virtio ID, 0 past the last, so a kernel that is
offered none registers nothing), then for a device's features, config space, status and queues, and from then on
notifies a queue and asks for the interrupt status. `VirtioHost` (upstream js/core/virtio.ts) is the host's side:
split virtqueues that it reads and writes in kernel memory (the kernel runs in the direct map and the transport
offers no VIRTIO_F_ACCESS_PLATFORM, so an address in a ring or a command is an offset into the linear memory),
VIRTIO_F_VERSION_1 and the device's own features, no indirect descriptors, no event index, no packed rings. A device
model (`IVirtioDevice`) answers the config space and serves its queues: it takes the chains the driver made available
(`Virtqueue.Pop`) and gives each back with its answer (`Complete`).

The kernel makes every import on CPU 0, and the rings and the commands are touched only inside the imports. An answer
given during the notification is in the used ring when the import returns. A model that answers from another thread
has its answer kept by the transport, which raises IRQ 10 (one for all devices): the kernel's handler asks for the
interrupt status (`wasm_driver_virtio_interrupt`), and that call writes the kept answers and their used-ring entries
first. So the UP kernel, which has no barriers of its own, never sees a ring change under it. A malformed chain (a
loop, a descriptor outside the table, memory the kernel does not have) stops the device until the driver resets it.

### Graphics card (virtio-gpu)

`VirtioGpu` (upstream js/core/virtio-gpu.ts) is a virtio-gpu device model for the kernel's stock
`drivers/gpu/drm/virtio` driver: `/dev/dri/card0` and `renderD128` in the guest, KMS with one connector on one
scanout. The guest gets it with `Gpu` (`VirtioGpuOptions`: the display's size and DPI, from which the EDID's one mode
and its physical size come; CLI `--gpu`). `SetDisplaySize` tells a running driver of another size (a display event,
which the guest sees as a hotplug).

*2D.* Display info and EDID, resources of 4 bytes a pixel with their backing (guest pages the driver attached, read
in place), SET_SCANOUT, TRANSFER_TO_HOST_2D and RESOURCE_FLUSH; the cursor queue is taken and ignored. The device
offers no capsets, so Mesa in the guest renders in software on dumb buffers. The host keeps a copy (XRGB8888) only of
resources that were scanned out: a transfer copies its rectangle into the copy, `Flushed` announces a frame and
`CopyScanout` reads the copy, so a reader never sees half a transfer. Commands are answered inside the notify import.

*3D.* With `Virgl` (`VirglMode.Preferred` or `Required`; CLI `--gl`) and the native
[virglrenderer](https://gitlab.freedesktop.org/virgl/virglrenderer), the device offers VIRTIO_GPU_F_VIRGL and the
renderer's capsets, and Mesa's virgl driver in the guest renders through it on the host's OpenGL. The commands map to
virglrenderer's calls as in QEMU's `hw/display/virtio-gpu-virgl.c`: capsets, contexts, 3D resources, transfers to and
from the host, and SUBMIT_3D, a context's stream of GL commands. A 3D resource's backing is given to the renderer in
place (an iovec of the guest's pages), so a transfer copies between the guest's memory and the GPU. There is no
VIRTIO_GPU_F_CONTEXT_INIT (with it the driver attaches a PRIME import made before a file's first 3D use to no
context) and there are no blob resources: the guest's driver is virgl, not Venus, and it maps nothing of the host's.
Dumb buffers stay with the 2D model.

`VirglRenderer` loads the library and drives it from one thread, which owns the GL contexts and makes every call into
it: WGL core profile contexts of the version virglrenderer asks for, all in one share group, on a window that is
never shown. With a renderer the device only takes the commands inside the notify import; they run in order on the
renderer's thread, and their answers go back at the kernel's next interrupt. The answer of a fenced command is its
fence's signal, as in QEMU: it waits until the host's GPU is done with everything before it. Fences are polled
(`virgl_renderer_poll`; virglrenderer's own thread for them needs what Windows has not) after each batch of work,
and while one is pending the thread waits on a GL sync object, a millisecond at a time, so the GPU finishing wakes
it. A 3D resource on the scanout is read back from the GPU at each flush. `ReadResource` reads any flat 3D resource
back, after every command the guest sent before the call: the Wayland compositor's way to a GL app's buffer (see
Wayland desktop).

virglrenderer keeps one state a process, so a process has one renderer and one machine's card holds it at a time (a
second machine gets the 2D card with `Preferred` and none with `Required`; disposing the first machine gives the
renderer back, reset). Its thread and GL contexts live as long as the process.

The native library is not in the repository. `eng/fetch-virglrenderer.ps1` (or `.sh`) downloads the packages pinned in
`eng/virglrenderer.txt` (MSYS2's CLANG64 and CLANGARM64 builds of virglrenderer 1.3.0, libepoxy and winpthreads; they
link the UCRT and need nothing else), checks each SHA-256 and puts the DLLs with their licenses into
`artifacts/virglrenderer/win-x64` and `win-arm64`. `Rulidot.Host`'s project copies what is there into
`runtimes/<rid>/native` of every output. A process loads its own architecture's library: from the directory
`VirglDirectory` names, else from the one `RULIDOT_VIRGLRENDERER` names, from `runtimes/<rid>/native` of the
application directory, from the application directory, or from `artifacts/virglrenderer/<rid>` of the current or the
application directory or one of their parents (`VirtioGpu.FindRenderer` tells which). Where there is none, or the
host has no OpenGL the renderer can use, `Preferred` gives the 2D card and `Required` none; the log says why.

Windows only so far, since the GL contexts are WGL's. On x64 it runs (tried on a Radeon 780M, OpenGL 4.6). On arm64
nothing of it has run: the libraries are fetched and packaged as for x64 and the code has nothing specific to an
architecture, but which OpenGL such a machine offers the renderer (its driver's, or the OpenGL Compatibility Pack's
on Direct3D 12), and whether virglrenderer is content with it, is not known.

### Managed devices (rlcdev)

Character devices of the guest served by C# objects of the host ([managed-devices.md](managed-devices.md) has the
design, the wire protocol and the API): the host names a node, `/dev/NAME` appears, and the file operations a guest
program makes on it (`open`, `read`, `write`, `ioctl`, `poll`, `fsync`, `close`) are answered by a `ManagedDevice`
and the `ManagedDeviceFile`s it opens. The nodes are given at boot (`ManagedDevices` in `LinuxMachineOptions`; they
exist before init runs) or added and removed while the machine runs (`LinuxMachine.ManagedDevices`).

The guest's side is a driver of the kernel Rulidot carries (`kernel/patches/0007-*`): rlcdev
(`drivers/char/rlcdev.c`), bound to a virtio device of a private ID (`0x524c0001`) on kwvirtio. Each node is a device
of the class `rlcdev` whose node devtmpfs makes with the host's mode and owner; each operation is a request on the
device's request queue that the caller sleeps on, cancelled through a queue of its own when a signal comes; each open
file has a readiness mask that the host sends with its answers and in events, and which `poll`, `select`, `epoll`
and `SIGIO` use without asking it. `ManagedDeviceTransport` is the host's model: it copies each request out of the
ring inside the notification and runs its handler on the thread pool (or inline, for handlers that never block),
whose answer comes back at the kernel's next interrupt. Snapshots of a machine with managed devices are refused.

### Free page reporting (virtio balloon)

The guest's memory is one region of the host's (Guarded memory, above), and a page of it that the guest has touched
stays in the host process's working set: the guest freeing it (a file deleted from a tmpfs, a program that ended, a
browser's renderer that closed) told the host nothing, so the process grew to the size of the guest's memory and
stayed there (`--mem 1024`, 500 MiB written to `/tmp` and deleted: the guest had 995 MiB free and the process 541 MiB
of the guest's memory, for as long as it ran).

Linux has what a host needs for that, free page reporting (`mm/page_reporting.c`): the page allocator hands blocks
of free pages to a driver that tells its host about them, and keeps them off its free lists until the host is done.
The driver is the stock `virtio_balloon` with VIRTIO_BALLOON_F_REPORTING (`CONFIG_VIRTIO_BALLOON=y` in kw_defconfig,
which selects `CONFIG_PAGE_REPORTING`: `kernel/patches/0008-*`), over kwvirtio. `VirtioBalloon` is the host's model
(`KernelOptions.FreePageReporting`, `LinuxMachineOptions.FreePageReporting`, on by default; CLI
`--no-free-page-reporting`): it offers that feature alone and a balloon that never inflates (`num_pages` 0), and
for each report, a chain of device-writable buffers that each name a range of free pages, it gives the physical
memory behind the whole host pages of each range back to the operating system (`LinearMemory.Discard`: `madvise`
with `MADV_DONTNEED` on Linux, `DiscardVirtualMemory` on Windows) and returns the chain inside the notification.
The range stays committed and accessible: what it reads is undefined until the guest writes it (zero on Linux),
which Linux does not mind of a free page. A kernel that poisons or zeroes what it frees (`init_on_free`,
`page_poison`) needs the content of free pages kept: its driver turns reporting off by itself, since the device does
not offer VIRTIO_BALLOON_F_PAGE_POISON. A kernel without the driver leaves the device alone.

The kernel reports blocks of 2^`page_reporting_order` pages (its `pageblock_order` by default) once they have been
free for a while (two seconds after the last report), so the process gives back what the guest has freed a few
seconds after it did, in blocks large enough to cost nothing to find again. `LinuxMachine.FreePageReporting` counts
the reports and the bytes given back (`-v` prints them). The measurement above again: the guest's memory held
539 MiB of the process after the 500 MiB were written, 283 MiB two seconds after they were deleted and 35 MiB two
seconds later, and so after each round of 300 MiB more (343, then 43 MiB). A snapshot keeps the balloon's queues
(`DeviceSnapshots.Balloon`), and a restore needs the device offered as it was.

## The guest's CPU

The standard kernel imports the CPU module as `rulidot_cpu`. Both saved kernels call
`KernelCpu.Seat` directly. When the host compiles Wasm at startup it binds the same methods
through the provider beside the application. Each CPU attaches its memory before the kernel
runs. `KernelPart` exchanges configuration and reports in a page of kernel memory through
`rulidot_cpu_words`, `rulidot_cpu_option`, `rulidot_cpu_text` and `rulidot_cpu_close`.
[guest-cpu-engine.md](guest-cpu-engine.md) is the engine's document. `LinuxMachineOptions.CpuEngine` (`--cpu-engine interpreter`, `il` or `jit`) says how it runs the guest's code:
by its interpreter alone, with hot code as CIL, or with machine code of its own; by default the best the process
can have.

The CPU also computes one thing for the kernel itself: CRC-32C, which ext4 and its journal compute over every
block of metadata and which the kernel, being Wasm, has no instruction for (`kw_crc32c`; the host's processor's
instruction through `BitOperations.Crc32C`; [guest-cpu-engine.md](guest-cpu-engine.md), The kernel's CRC-32C).

Until the kernel was built without kwemu, the host served kwemu's JIT here (M6: `JitHost`, which compiled the Wasm
modules that kwemu made of hot guest code to CIL and installed them in the kernel's function table, with chaining
by tail calls, SIMD, the guest's registers kept in kwemu's register file, and a spike of a compiler straight to
x64, `Rulidot.Runtime.Native`). That code is gone with kwemu; the history of the repository and
[dotnet-guest-performance.md](dotnet-guest-performance.md) have it and what it measured. The compiler's parts that
were for kwemu's modules alone went with it: modules linked to another module's memory and table
(`WasmCompiler.CompileLinked`), locals that mirror memory (register homes) and address bases kept for a parameter.
What `Rulidot.Runtime` keeps of that work is WebAssembly's own or the kernel's too: tail calls, SIMD, dispatch
loops and the splitting of functions past the JIT's limits. Where the sections below (Performance, Next steps)
speak of the first three, they speak of what is gone.

## Several CPUs (the SMP kernel)

One CPU is the default, on the UP kernel. `LinuxMachineOptions.Cpus` (`KernelOptions.Cpus`, CLI `--cpus N`,
at most 16) runs the SMP kernel instead: upstream's `CONFIG_SMP` build of the same tree, an instance of the module
per CPU on one shared memory (upstream `.agents/kernel/smp.md`, `js/core/cpu.ts`).

- **The kernel.** The kernel file carries the SMP kernel as a patch to its UP kernel (the custom section
  `unkernel.kernel.smp.kwpatch`, format KWP1): tables that renumber the UP kernel's function, global and type
  indices and its data addresses to the SMP kernel's, so that the two code sections are the same bytes wherever
  they do the same, then a byte difference in the manner of bsdiff. `KernelPatch` applies it (a port of upstream's
  `js/core/kpatch.ts` and `kremap.ts`; 0.14 s) and checks the SHA-256 of the base and of the result against the
  patch's. The repository's file carries the SMP build of its own patched tree (`eng/build-kernel.sh`), with the
  same changes to kwemu; kwemu's state, 32 MiB with them, is allocated per CPU.
  The SMP kernel has 16,573 functions, imports its memory as a shared one, has four more imports
  (`wasm_cpu_count`, `wasm_cpu_start`, `wasm_init_flag`, `wasm_stack_drop`) and exports `kw_secondary_entry`. It is
  another module with another compilation ID, so it has a saved assembly of its own (`kernel/unkernel.smp.cil.dll`:
  see The saved kernel assembly) and a precompiled image of its own; without either it is compiled at start-up, once
  per CPU.
- **Atomics.** The SMP kernel has some 14,000 atomic instructions (the threads proposal, prefix 0xFE): 2,940 loads,
  2,935 16-bit additions (a ticket lock's unlock), the read-modify-writes of `atomic_t` and the bit operations,
  820 compare-exchanges, eight `memory.atomic.wait32` and two `notify`. The compiler emits each as the address of a
  plain access (checked, or unchecked on a guarded memory) and a call of a `WasmOps` helper, which checks the
  alignment (an unaligned atomic access traps) and uses `Interlocked` or `Volatile`. Every access is sequentially
  consistent: a store is an exchange, since a volatile write is no barrier for the reads that follow it, and what
  `Interlocked` lacks (8- and 16-bit additions and logic, exclusive or) is a loop of compare-exchanges.
- **Waits.** `memory.atomic.wait32` and `notify` are futexes on the memory itself on Linux (`AtomicWaiters`): the
  system compares and sleeps as one step, and timeouts have the resolution of its timers, which matters because the
  kernel waits for a lock's holder 100 µs at a time. Elsewhere, and for `wait64`, waiters queue in a table by address
  (a lock per bucket; a notifier looks there only while somebody is counted as waiting, and a waiter is counted
  before it reads the value); there a timeout is rounded up to milliseconds, as CPU 0's idle is on the UP kernel,
  and one below a millisecond is spent yielding. A wait on a memory that is not
  shared traps.
- **An instance per CPU.** The kernel's globals (`current`, the stack pointer, the interrupt flag) are per instance,
  which is how they are per CPU. The SMP kernel is therefore compiled to code that takes its instance's state as
  an object (`WasmStateMode.Argument`, `KernelHost.StateModeOf`; see Generated code): the CPUs' instances are
  state objects of one compiled module, which is compiled or loaded once and whose methods the JIT compiles and
  tiers up once, for all CPUs. Measured on the kernels of one build with the guest CPU engine beside them, 4
  cores, medians of five: booting the base shell to `nproc` and off takes 2.15 s, and 2.16 s of processor time,
  on four CPUs where it took 2.90 s, and 3.21 s of processor time, with a load of the saved assembly per CPU;
  the process peaks at 290 MiB instead of 319, and on two CPUs the time is the same within the runs' spread. The price is in the kernel's own code, a register for the object and
  a load for every global: with the UP kernel compiled both ways, 8 million one-byte `read`/`write` pairs take 5%
  longer, 300 `ls -lR` of `/proc/sys` and `/sys/devices` 7.5%, 6,000 `fork`/`exec` 2%, and tmpfs I/O and user-mode
  work the same (x64 Linux; the best of five runs in a boot, medians of five boots). The UP kernel still uses static fields
  both when saved and when compiled at startup. With `OpenImportProviders` a saved kernel keeps a fresh CPU object
  in its state even in this mode. This avoids passing a state argument through all the UP kernel's functions.
  (Before sharing the code every CPU had a copy of the
  compiled kernel, static fields and all: another load of the saved assembly in a load context of its own, which
  the JIT compiled again, or, of a precompiled image, a load of a copy of the file, `kernel-….2.dll`, since the
  runtime gives an image's precompiled code to one module only. An SMP kernel's assembly that keeps its state in
  static fields is still run that way.) A state held in a thread-static field, which leaves the signatures alone,
  was tried too and is slower: 13% on the `read`/`write` pairs, 19% on `fork`/`exec`.
  `wasm_cpu_start(cpu, idle)` starts the CPU's first thread
  (`SecondaryCpu`), which checks that the word behind `wasm_init_flag` reads 2 (the start function of an instance
  initialises the data segments unless it does), instantiates the copy on the same memory and enters
  `kw_secondary_entry(idle)`. Once init runs, the kernel asks for the other CPUs when CPU 0 expects to idle for
  at least 20 ms. Repeated short timers can delay that request by hundreds of milliseconds. On Native AOT with
  more than one CPU, the host supplies `kw.smp=5000000` (5 ms, in nanoseconds) to bring the CPUs up sooner.
  An explicit `kw.smp` takes precedence. For example, `kw.smp=20000000` selects the kernel's usual threshold
  and `kw.smp=boot` brings the CPUs up in `smp_init()`. The host skips the default if adding it would exceed
  the kernel's 511-byte command line limit. With deferred startup, `kwtty serve` waits for all CPUs to come
  online so that the first guest program sees them all.
- **Tasks.** Each CPU has a `TaskSwitcher`: a task's stack is a thread that runs that CPU's copy of the code, so a
  task stays on its CPU, as upstream's stays in the thread that holds its JSPI stack (`ARCH_TASKS_STAY_ON_CPU`). The
  kernel moves a task only where its stack holds nothing: it starts the task afresh on the other CPU, and the old
  CPU calls `wasm_stack_drop(task)`, at which the parked thread unwinds and takes the next new task.
- **Interrupts and idling.** Other CPUs set their interrupts for CPU 0 in `wasm_host_irqs` and notify it. So the
  host sets a device's bit there at once, atomically, and notifies too (for the UP kernel, which reads and writes
  the word plainly, bits wait for a kernel thread to pass by), and CPU 0 idles in a wait on that word, which an
  interrupt from another CPU ends as a host event does. A secondary idles in the kernel itself (`wait32` on its
  own word, with its timer's timeout).
- **Devices** stay with CPU 0: the kernel calls every device import there and queues what other CPUs want. A
  secondary's host serves the clocks (CPU 0's), randomness, console and panic output (the console under a lock,
  in the order of the kernel's calls), the yields, the exit, task switches and the CPU for guest code; any other
  import there is a kernel bug and ends the session.
- **The CPU for guest code** is per CPU: each instance has a seat of its own at the kernel's CPU engine
  (`KernelSideCpu.Seat`), with an engine, code and TLBs of its own.

Measured on a 4-core host with upstream's kernels, one run each: the base shell's rows with the kernel compiled at
start-up, and `dotnet`
10.0.404 on Debian with the SDK mounted and the kernels precompiled (`dotnet new console`,
`dotnet build --disable-build-servers` and `dotnet run --no-build`):

| | 1 CPU (UP kernel) | 2 CPUs | 2 CPUs, the work pinned to one | 4 CPUs |
|---|---|---|---|---|
| Two `seq \| awk` at once | 7.5 s | 3.5 s | | 3.7 s |
| `seq 1 300000 \| awk` (two processes) | 4.5 s | 3.6 s | | 3.6 s |
| awk alone | 3.2 s | 3.6 s | | 3.3 s |
| `dotnet new console` | 50 s | 75 s | 50 s | 83 s |
| `dotnet build` | 171 s | 130 s | 175 s | 153 s |
| `dotnet run --no-build` | 21 s | 32 s | 21 s | 37 s |
| Guest JIT modules compiled (time in the background) | 5,129 (59 s) | 8,342 (98 s) | 4,895 (54 s) | 10,576 (164 s) |

Work that is parallel runs in parallel: two jobs take half the time, and the build, which has two tasks that want a
CPU on average (23% of the samples of the UP kernel's run queue had one, 56% two, 20% more), takes 0.76 of the
time. The SMP kernel itself costs little: pinned to one of its CPUs the whole sequence takes what it takes on the
UP kernel (a single process 10–19% more in the short runs above). What a program that starts and stops pays for
is the JIT per CPU. A task that moves finds none of its code compiled on the other CPU (551 moves in the
sequence), and threads of one process on two CPUs each have theirs compiled: 8,342 modules where the UP kernel
compiled 5,129, of which only 290 were the same bytes on both CPUs (kwemu forms its regions from what each CPU ran),
so nothing the host could share. (Later measurements with the repository's kernel put the loss elsewhere. What
kwemu's CPUs could share among themselves is 3% of a boot of the SDK's commands. What those commands lose on a second
CPU is .NET's tiered compilation: on more than one processor the runtime resumes its background compilation of
optimized code after 100 ms without a new method, which in a slow guest is the middle of a command's startup, and on
one processor, or pinned to one, after 1 s. With `DOTNET_TC_CallCountingDelayMs=3E8` in the guest the commands take
on two CPUs what they take on one: dotnet-guest-performance.md, What two CPUs could share and What the guest adds on
a second CPU.) The compiler threads are not what is short: three per CPU change nothing
(76, 128 and 34 s), and neither does a single one on the UP kernel (52, 175 and 22 s). Four CPUs on four cores
leave the compiler threads no core of their own.

## Snapshots

A running machine is saved and resumed in another machine, in the same process or another (upstream
`js/core/snapshot.ts` and `kernel.ts`; the kernel side is upstream's and was in the kernel already). The kernel parks
every task at a point where all of its state is in memory, so a snapshot is the guest's memory plus a few host values.

- **Taking one.** `KernelHost.SnapshotAsync` (`LinuxMachine.SnapshotAsync`) checks what cannot be in one (a graphics
  card, a kernel without the `kw_resume` export, a disk that is not an `ISnapshotBlockDevice` or cannot be in one
  now) and raises IRQ 8, with IRQ 11 when the machine stops after it (`DropCaches`: the kernel drops its clean page
  cache, which then counts as free). kwparkd parks every task (`arch/wasm/kernel/park.c`: user tasks frozen, kernel
  threads at their park points, on SMP the other CPUs held) and calls `wasm_snapshot_point(result, blocker,
  free_map, free_bits)` on its own thread: result 0 at the consistent point, with a bitmap of the free pages (a bit
  per 4 KiB page), or an error and the name of the task that did not park. At the consistent point the host refuses
  when requests are in flight (block requests not completed or completions not taken, a kwshm request) and answers
  `-EBUSY`, which unparks the kernel, and the snapshot fails with a `SnapshotException` (so do a mount that is being
  mounted, a 9p request not answered yet, and, with a mount, vsock packets queued for the guest: below). Otherwise it
  seals the disks
  (below) and copies the memory in 64 KiB chunks, leaving out the free pages (zero in the copy) and the chunks that
  are zero, then records the monotonic clock, the console size, the console input the guest had not read and the
  devices' host side. Then:
  - without options, it returns 0 and the kernel unparks and runs on;
  - with `Stop`, the host ends the machine ("stopped after a snapshot") and throws `StackDroppedException` out of
    the import, so the thread unwinds without running another instruction of the kernel and no task writes a disk
    after the seal;
  - with `Commit`, the kernel's thread waits at the consistent point while the commit stores the snapshot (on SMP the
    other CPUs stay held), up to `CommitTimeout` (30 s). Done, the machine stops as with `Stop`; failed or timed
    out, the commit's token is cancelled, the snapshot fails with a `SnapshotCommitException` and the kernel runs
    on, so a failed save never loses the machine. The CLI's `{suspend=FILE}` is a commit that writes the file.
- **Resuming one.** `KernelOptions.Restore` (`LinuxMachineOptions.Restore`, CLI `--restore`): before anything runs,
  the host checks the CPUs (as many as the snapshot's: each task is held on its CPU), the disks, the devices and the
  kernel (the `kw_resume` export, and its `linux_banner` against the snapshot's fingerprint). The memory has the
  snapshot's size. After instantiation, which writes the data segments, the snapshot's chunks are copied in and the
  others below `_end` cleared; above `_end` the fresh memory is zero already, so the pages the snapshot does not
  have stay uncommitted. The host then enters `kw_resume` instead of `_start`; on SMP the kernel starts the other
  CPUs with `wasm_cpu_start` as at boot, and they enter `kw_secondary_resume`. The monotonic clock goes on from the
  snapshot's (an offset in `WasiHost`, which the kernel's CPU is told again for the guest's counter), the unread console input is queued again, the console size is the
  snapshot's when the new machine has none. The kernel does the rest: its CPU for guest code starts anew (`kw_host_reset`:
  the restored machine's engine may make other code than the saved one's did); kwvsock resets its connections; kwparkd steps the realtime clock and reseeds the random generator
  (`random: crng reseeded due to virtual machine fork`).
- **Devices.** `DeviceSnapshots` keeps what the kernel told a device's host side once and does not tell a restored
  host again: kwvsock's guest CID and largest packet, rulidot-net's MAC (the network is attached to the restored device),
  kwshm's exports with their pages (the kernel keeps the pages held), and the mounts (below). A device is in the snapshot when it was
  configured, null inside when its driver had not started (it starts after the restore, as at boot); a restore needs
  the same devices configured. The graphics card is refused.
- **Placeholders.** A machine's disks are attached when it boots and none can be added afterwards, and a snapshot
  is bound to its disks as they were. A machine that is saved once to be resumed many times, each time with a disk
  of the resuming machine's own (the containers' templates: containers.md), boots with a
  `PlaceholderBlockDevice` where that disk will be: zeros that cannot be written, of the disk's shape (capacity,
  block size, read-only or not, and what it can do, which is what the guest's driver asks once, at its start).
  The snapshot records the shape, and a restore takes any disk of that shape in the placeholder's place
  (`DiskSnapshots.Mismatch`). The kernel can know nothing of such a disk's content but zeros that are in its file
  cache, so a snapshot of a machine with a placeholder drops the caches whatever its options say; the guest must
  not have the placeholder in use (mounted, or under a loop device) when it is saved.
- **Disks** are not copied. `ISnapshotBlockDevice` gives each disk's identity, write generation and stamp
  (`DiskSnapshotState`), which a restore compares (`DiskSnapshots.Mismatch`): a disk written since would not match
  the restored kernel's caches. A writable `FileBlockDevice` keeps a sidecar, `IMAGE.kwsnap` (`{"uid", "gen"}`):
  the first snapshot gives the image a random uid; the first write after the disk is opened or sealed raises the
  generation, and the sidecar is written before the data. So a restore refuses the image after the guest ran on
  past the snapshot and wrote it, after a restore of the snapshot wrote it, after a boot wrote it, and a copy of it
  (no uid). Sealing flushes the image to the device. A read-only image is known by its size and the SHA-256 of its
  first 64 KiB, with its size and modification time as the stamp (another program wrote it). The distro image's
  identity starts with `distro`, so that the CLI finds the image a snapshot was taken with by its path. A
  `MemoryBlockDevice` can be in one only until it is written, its blocks not being saved (an overlay over a
  read-only image that nothing wrote yet). A restore with a missing data disk is refused rather than given a new one.
- **Format.** `KernelSnapshot.WriteTo` writes version 2: `KWSNAP1\n`, a u32 header length, a JSON header (version,
  fingerprint, the memory's size, the chunk count, the tasks it had parked, the disks, the devices), the input, the
  index of each chunk that is kept (a u32 each), zeros up to the next multiple of 64 KiB, then the chunks' bytes one
  after another. The chunks so start at a multiple of the system's page in the file. Version 1 is upstream's, with
  each chunk's index before its bytes, and is still read (`ReadFrom`); upstream's readers refuse version 2 by its
  number. (A snapshot is of one kernel build and one host either way: its fingerprint and `"host": "rulidot"` say
  which.)
- **A file's chunks stay in the file** (Linux; `KernelSnapshot.LoadAsync`, `SnapshotMemory.IsInFile`). Of a version 2
  file the header, the input and the indices are read, and the file is kept open. A restore into a guarded memory
  maps each run of chunks that are side by side from the file, private to the process (`mmap` with `MAP_PRIVATE` and
  `MAP_FIXED`: a page is read when the guest first touches it and copied when the guest first writes to it), so
  nothing of the memory is read or copied when the machine starts, and machines restored from one file share the
  pages none of them has written. A memory that is not guarded, or a mapping that is refused, has the chunks read
  from the file straight into their places; `RULIDOT_SNAPSHOT_MAP=0` asks for that. A snapshot that is taken
  (`SnapshotAsync`), or read from a stream, has its chunks in an anonymous file in memory (Linux, `memfd_create`:
  `SnapshotMemoryFile`, `SnapshotMemory.IsInMemoryFile`), written to it as they are copied (`pwrite`, a run of chunks
  side by side in one write) and mapped from it as a snapshot file's are. Elsewhere, where the system gives no such
  file, and with `RULIDOT_SNAPSHOT_MAP=0`, they are in arrays and copied as before. What follows from the mapping: the
  mapped part of the guest's memory has the system's small pages, not the large ones the rest asks for; the pages the
  guest gives back there (free page reporting) read as the file has them again, not as zero, which the guest does not
  rely on; and the file is to stay as it is while a machine restored from it runs (`SaveAsync` replaces a file and
  leaves the one that is open as it was).
- **Mounts** survive a restore, as upstream's (`mounts.ts`, `9p.ts`): of host directories and of managed file systems
  ([managed-file-systems.md](managed-file-systems.md), Snapshots). At the consistent point every 9p session must
  be quiet: no request runs or waits, its reader has answered every byte the guest sent (`P9Server` counts the bytes
  of the requests answered or dropped against the bytes the vsock connection received), nothing waits in the connection either way, and no vsock
  packet waits for the guest, since the kernel keeps these connections and a packet lost would break the session.
  The snapshot keeps each mount's guest path, directory (empty for a managed file system's) and read-only flag
  (`VsockSnapshot.Mounts`), its export name, message size and fids (each fid's path, type and user, how its file was
  opened and whether the guest reads it without its page cache, whether the guest removed its path, a directory
  listing being read) and its connection's ports and credit counters. A restore is given a file system for each
  guest path again (`RestoreMounts`: a directory, CLI `--mount`, or a `ManagedFileSystem`) and refuses without;
  before the kernel runs it takes the connection over (`VsockHost.Adopt`) and serves the session on it, its files
  opened again by path as their users (a file gone, no longer a file, or unlinked by the guest while open answers
  ESTALE; an asynchronous open goes on while the kernel runs, the file's calls waiting for it), and tells the kernel to keep exactly these
  sockets when kwvsock's restore notifier asks (`wasm_driver_vsock_keep`); it resets every other. A mount the guest
  unmounted by itself is left out. The guest's attribute cache (a second) runs on the restored clock, so a file the
  host changed meanwhile shows as it does without a snapshot: at the next open, or once its attributes are a second
  old.

Departures from upstream: guest programs, port forwards and the guest's TCP connections do not survive a restore.
Network frames, and without a mount vsock packets, queued for the guest do not make a snapshot fail as upstream's
do: the restored machine starts without them, which is a frame lost on the network and nothing on vsock, whose
other connections are reset. Upstream's detachable terminal sessions (`tty.ts`) and the devices
Rulidot has no host side for (display, camera, serial, USB, Bluetooth) are not there either. The sound card's
streams are, as upstream's ([sound.md](sound.md), Snapshots). Virtual input saves its open mask,
pending events and held keys and buttons. Restore delivers the queued events and releases the held codes.

Measured on the 4-core container that runs the tests (Release, the precompiled kernel): a snapshot of Alpine with
the network and vsock, 256 MiB, stores 26.6 MiB (209 MiB of free pages left out), parked and copied in 27 ms and
written in 25 ms; the base shell's 22.5 MiB, two CPUs' 34.9 MiB. `--restore` and an `--exec` that reads a file the
guest wrote before the snapshot take 0.73 s, a boot and the same `--exec` 1.6 s. (Those are a process's times,
from before the work on the start: in a process that has run machines, a restore of the base shell's snapshot has
its first program's result after 25 to 34 ms. See Start-up.)

## .NET in the guest (M7)

The runtime tests of section 12 of the design document all pass. Nothing in the host had to change for them: the
guest's Linux and kwemu (upstream) run CoreCLR as they are, and the host's devices (9p for the programs, the NAT,
vsock for running them and for port forwarding) carry the rest.

The test programs are in `tests/guest` and the solution builds them self-contained for linux-arm64 into
`artifacts/guest` (`Rulidot.GuestApp`, runtime checks; `Rulidot.GuestWeb`, an ASP.NET Core app). They run on the
**Debian** distro image, which has what .NET needs (glibc, libstdc++, libgcc_s, OpenSSL); neither image has ICU, so the
programs use invariant globalization. Alpine's base image lacks libstdc++, which the .NET host and CoreCLR link:
linux-musl-arm64 builds run there after `apk add libstdc++` (as root, `--user root`), which the tests do not depend on.

| Test (section 12) | What runs | Result (precompiled kernel, guest JIT on) |
|---|---|---|
| C / BusyBox programs | the base shell, Alpine, Debian | since M4/M5 |
| Native AOT app | `Rulidot.GuestApp` built with Native AOT (eng/build-guest-aot.sh), 7 MB | every check passes, all of them in about 1 s |
| CoreCLR Hello World | self-contained linux-arm64 app from the 9p mount | 2.2 s in the guest, 3.3 s from the host's command line |
| `Task`, `Thread`, GC, P/Invoke | threads, Monitor, thread-local storage, tasks, channels, collections, finalizers, the large object heap, libc calls with a managed callback, exceptions from faults (null dereference), Reflection.Emit and compiled expressions, Vector128 (AdvSIMD), OpenSSL, memory-mapped files, `Process.Start` | every check passes, all of them in about 9 s |
| `Socket` / async I/O | TCP and UDP over loopback (epoll); `HttpClient` to a server on the host through the NAT | passes |
| ASP.NET Core / Kestrel | a minimal API app; the host requests it through a forwarded port | listening 2.2 s after start, about 12 ms per request once warm; shuts down cleanly |
| .NET SDK | the linux-arm64 SDK from a 9p mount (eng/fetch-guest-sdk.sh): `dotnet new console`, `dotnet build`, `dotnet run` | `--info` 9 s, `new` with restore 1.5 min, `build` 4.5 min, `run` 34 s |

Notes:

- Native AOT needs a cross linker on the host: clang and lld with a sysroot of the target. eng/build-guest-aot.sh builds
  one from Debian's arm64 packages (glibc, libgcc and libcrypt only: .NET brings its own C++ support), resolving the
  current versions from the release's package index and checking each package's SHA-256.
- The SDK run (`dotnet build` compiles with Roslyn in several MSBuild processes) is the heaviest guest workload so far:
  the guest JIT compiled 6,824 modules and split 11,409 regions off huge functions, with no failures. The SDK test is
  explicit (`dotnet test -- --explicit on`) because it takes about seven minutes.
- The SDK test uses 2 GiB of guest memory; the other tests 1 GiB. Large virtual reservations (the GC reserves 256 GiB)
  fit in kwemu's 48-bit user address space.
- In this sandbox, HTTPS from the guest fails certificate checks (the sandbox's proxy re-signs connections); plain HTTP
  through the NAT works.

## Wayland desktop

Linux GUI apps of the guest show on the host as windows of their own, one host window per app window, as with WSLg.
The compositor (`Rulidot.Wayland`) is platform-independent and has no UI: it hands the windows, their pixels and
their requests to the host's app, which shows them and feeds it input. `Rulidot.Desktop.Windows` is that app for
Windows (WPF), and `Rulidot.Desktop.Avalonia` the same app for Windows, Linux and macOS (Avalonia).

```text
guest:  foot, GTK apps ──Wayland──▶ wlandr (the relay)  ──vsock port 1023──▶  host: WaylandCompositor ──▶ host app's windows
                                       │ keeps the fds                              ▲ reads the pixels in place
                                       ├── shm buffers exported through kwshm ──────┤
                                       └── GL apps' buffers named by their ─────────┘ (read back from the host's GPU)
                                           virtio-gpu resource
```

**The guest side** is upstream's: with `kw.wayland=1` on the kernel command line, the guest's init starts wland's relay
(`wlandr --link vsock:2:1023 --buffers kwshm --link-on-demand --external-buffers`, with xwayland-satellite for X11 apps)
listening on `wayland-0`. The relay accepts the apps' connections, keeps their file descriptors and streams everything
else to the host: the Wayland wire messages as they are, the requests that carry a file descriptor with what the host
needs of it (the size of an shm pool, the token of a pipe), and for each surface commit the buffer's pixels. With
`--buffers kwshm` it exports each shm pool through kwshm and sends the export's id instead of the pixels. Where the
guest has a render node (`/dev/dri/renderD128`: the graphics card with 3D, see Devices), the init adds
`--dmabuf virtgpu:/dev/dri/renderD128 --no-fence-wait`: the relay then takes GL apps' dmabufs too, and a commit of one
names the virtio-gpu resource behind it. It does not wait for the buffer's fence before it sends the commit: an app
submits its rendering before it commits, and the kernel hands the host the commands before the commit's bytes.

**The link** (`Rulidot.Wayland.Link`) is wland's STREAM framing v2: records of a u32 length and a message of
self-delimiting frames (WIRE, CONN_OPEN/CLOSE, FDMSG, HANDLE_OPEN/CLOSE, COMMIT, BUFFER, FEATURE, ...; LZ4 for the
compressed ones). `StreamLinkTransport` runs it over the vsock connection's stream. The relay connects on demand, when
the first app does.

**The compositor** (`WaylandCompositor`, no UI) is the Wayland server for those apps: objects and their ids per
connection, the registry and globals (wl_compositor 6, wl_subcompositor, wl_shm 2, wl_output 4, wl_seat 9,
wl_data_device_manager 3, xdg_wm_base 6, zxdg_decoration_manager_v1, wp_viewporter, wp_fractional_scale_v1,
wp_cursor_shape_v1, and zwp_linux_dmabuf_v1 4 on a link whose GL buffers it can show), surfaces with double-buffered state (buffers, damage, input regions, buffer scale and transform,
viewports, sub-surfaces with their synchronized commits), xdg-shell toplevels and popups (configure sequences,
positioners with flip, slide and resize, popup grabs), the seat (pointer, keyboard with an xkb keymap it generates for
the layout the host's app names, us or jp, cursor images and shapes) and the clipboard between apps (data offers,
transfers through the relay's pipes). A protocol error ends the app's connection after wl_display.error, as on Linux.

- *Single-threaded.* The host's app calls it on one thread (its UI thread); the link's reader only queues messages.
- *One link message per entry point.* Each call (a message from the relay, an input event, a host request) runs in a
  batch: the host answers the apps' requests (maximize, fullscreen, ...) first, then the configures queued meanwhile
  go out, then the events, all in one message; only then does the host hear of changes (window mapped, updated, title
  changed). So the configure that answers a request carries the host's answer, and the host sees a window once all of
  the message that drew it has been handled.
- *Buffers.* A COMMIT names the buffer's kwshm export (bound when the relay opened it as a handle), its offset, stride,
  format and size, and the damaged rectangles. The compositor copies the damage (all of it on a new size) into the
  surface's content (BGRA, kept per surface), then acknowledges the commit (ACK), and the relay releases the buffer to
  the app. Without kwshm the relay sends the pixels (BUFFER, RGBA). `IBufferSource` abstracts where the pixels come
  from; the Windows app's reads `ShmDevice` exports.
- *GL apps' buffers* (linux-dmabuf). The relay says first what it takes (FEATURE frames: how its dmabuf commits
  travel, then the DRM device and the table of formats and modifiers). The compositor offers zwp_linux_dmabuf_v1
  only when it can show such commits: for the virtgpu kind, when the host's app gave it an `IGpuSource`; otherwise
  the global is left out and GL apps fall back to software rendering into shm buffers. Version 4's feedback is the
  relay's table (shipped as a memfd the relay makes) and one tranche on its device; older versions get the formats
  as events. zwp_linux_buffer_params_v1 is checked as the protocol demands (planes, formats, sizes), while the
  planes' fds stay with the relay; for `create`, the compositor names the new wl_buffer itself and tells the relay
  the name (DMABUF_CREATED) before the app's `created` event. A COMMIT of the virtgpu kind names the resource, the
  buffer's size, fourcc, flags and modifier, and the damage: the compositor has the `IGpuSource` read the whole
  picture into the surface's content (top row first whatever `y_invert` says, BGRA premultiplied, opaque for a format
  without alpha) and then goes on as for shm, so only the damage reaches the window. A picture that cannot be read
  shows nothing, is logged once per link, and makes the surface's next commit a whole one.
- *Frames.* Frame callbacks fire when the host's app ticks the compositor (the Windows app ticks with WPF's rendering,
  the Avalonia app with Avalonia's, once per frame while an app waits for one).

**The Windows desktop app** (`Rulidot.Desktop.Windows`, WPF) boots Debian with the relay, kwshm and the network
(`--cpus N` on the SMP kernel: see Several CPUs) and, where the host can and `--no-gl` does not say otherwise, the
graphics card with 3D (`VirglMode.Required`: without 3D the guest gets no card, and its init starts the relay
without dmabufs, as before). The commands it runs in the guest get the host's time zone as `TZ` (Windows' zone
converted to its IANA name, `SessionOptions.TimeZone`; `--tz` for another, or none): the guest's own is UTC, and
only those commands and what they start see the host's, not the guest's services. It listens on vsock port 1023 and
shows what the compositor maps:

- A toplevel gets a window. An app that lets the host decorate it (xdg-decoration server side: foot, weston's clients)
  gets a normal Windows frame; the others (GTK) draw their own and get a borderless window (WindowChrome) showing their
  window geometry, which they move and resize through requests that start Windows' own move and size loops. Until the
  user resizes or maximizes it, a window takes the size the app draws at; then the app gets the window's size in its
  configures. Maximized, fullscreen, activated and resizing states follow the window's. Two WPF details: a window that
  sizes to its content stays that size when maximized, so maximizing turns that off first; and a borderless window is
  maximized to the work area (WM_GETMINMAXINFO) instead of overhanging the monitor by the frame it does not have.
- A popup (menus, combo boxes, tooltips) gets a borderless window that never takes the focus, placed over its parent
  in device pixels. Positioners are constrained to the monitor's work area; a click outside the grabbing app's windows
  dismisses its popups.
- Input: Windows' keyboard messages become evdev codes (from the scan codes) for the generated keymap; the mouse over a
  window goes to the surface under it, with an implicit grab while a button is down; the wheel gives axis events in
  120ths of a notch. Input methods are off for now.
- Scale: each window tells its surfaces its monitor's DPI scale (per-monitor DPI v2): the fractional scale for apps
  that use it (foot draws at 1.5 for 150%), the preferred buffer scale rounded up for the others, and wl_output's scale,
  rounded up, for GTK 3, which only knows that one: GTK 3 draws at 2 for 150% and the window scales that down, sharper
  than drawing at 1 and scaling up. Logical pixels are WPF's device-independent pixels.
- The pixels go into a `WriteableBitmap` per surface (only the damage is written), shown with an image brush.
- A GL app's picture comes from the graphics card (`VirtioGpuSource`, the app's `IGpuSource`): at each commit the UI
  thread has `VirtioGpu.ReadResource` read the buffer's texture back from the host's GPU, which waits for the
  renderer's thread to have run the commands the app submitted, and then the pixels go the same way as an shm
  buffer's. Simple, and in order with everything else of the commit; the price is a copy of the whole picture from
  the GPU into memory per commit, whatever its damage, and that one app's slow frame holds the UI thread, so every
  window, for as long as the renderer takes.

Verified on Windows 11 at 150% with the Debian image: weston-simple-shm (frame callbacks, shm buffers through kwshm),
foot (server-side frame, typing through the generated keymap, the close button asking the app), gtk3-demo (its own
header bar, the window geometry, menus and nested popups of combo boxes, picking an item, dismissing popups by
clicking elsewhere, maximize and restore, the close button). With the graphics card's 3D: weston-simple-egl (ARGB8888
dmabufs, some 290 frames a second at 375 × 375, half a millisecond of readback each) and Debian's Chromium 156 on
Wayland (ABGR8888 dmabufs with the linear modifier; `chrome://gpu` reports canvas, compositing, rasterization, video
decode, WebGL and WebGPU as hardware accelerated, on `ANGLE (Mesa, virgl (AMD Radeon 780M Graphics), OpenGL ES 3.2)`).
`--control` lets scripts drive the app for such checks (type, click, the wheel, screenshots of each window, the
compositor's and the machine's counters). Not done yet: the Windows clipboard (only between the guest's apps), input
methods (text-input), primary selection, xdg-activation, drag and drop, touch; and the copy of each commit's damage
into the window's bitmap, and before it a GL app's whole picture out of the GPU, which presenting a texture could
avoid.

**Chromium's scrolling, measured.** Chromium 156 scrolling a long page by the wheel, thirty notches a second for ten
seconds (`--control`: `wheel 500 300 120 300 33`, then `-120`), its buffer 1575 × 869 pixels (5.5 MB a commit). A
Windows 11 x64 host with a Radeon 780M, reached over Remote Desktop, the kernel precompiled, two runs each on one day:

| | Commits a second | What limits it |
|---|---|---|
| Software (`--no-gl`), 4 CPUs | 5.7, 5.8 | The guest: Chromium's compositor thread (`VizCompositorThread`) composites on the emulated CPU, busy 9.3 s of the 10 |
| GPU, 4 CPUs | 29.8, 30.4 | The display: per commit the UI thread reads the picture back in 5 ms and then spends 20 ms in `WritePixels`, waiting for WPF's render thread, which draws in software in a Remote Desktop session (render tier 0). The guest's CPUs are two thirds idle; the renderer's thread uses 3% of a core |
| GPU, 1 CPU | 10.9, 12.6 | The guest: its one CPU is busy throughout, shared by the browser's main thread, the compositor thread, the GPU process's main thread and the renderer's compositor |

So on several CPUs Chromium scrolls five times as fast as it did, and what holds it at thirty is no longer the guest
but this session's display path (at 11 commits a second the same `WritePixels` takes 0.4 ms: it is the wait for the
render thread, not the copy). On a console session, where WPF renders on the GPU, the ceiling should be higher; that
was not measured. On one CPU the GPU gains nothing (software rendering was at about 13 commits a second there on
another day): the emulated CPU is what all of Chromium's threads wait for.

**The Avalonia desktop app** (`Rulidot.Desktop.Avalonia`, Avalonia 12) is the same app for Windows, Linux (Avalonia's
X11 back end; XWayland on a Wayland desktop) and macOS: the guest session is the Windows app's (copied, so that the
WPF project stays as it is), and so are the launcher, the options and the `--control` commands (off Windows the pipe is
the Unix socket `CoreFxPipe_rulidot-desktop` in the temporary directory, as .NET names pipes there). The windows follow
the same rules, with Avalonia's means:

- Frames. An app that lets the host decorate it gets the system's frame (`WindowDecorations.Full`); the others a window
  without one (`None`) and a resize border 5 pixels wide just inside its edges (16 at the corners). The app's move
  request starts the system's move (`BeginMoveDrag`: Windows' move loop, the window manager's `_NET_WM_MOVERESIZE` on
  X11, the window server's drag on macOS). A resize, from the app's request or the border, is the window manager's
  on Linux (`BeginResizeDrag`); on Windows and macOS the window resizes itself, following the pointer, as Windows' size
  loop wants a frame (`WS_THICKFRAME`) that a window without one does not have, and Avalonia 12 has no
  `BeginResizeDrag` on macOS.
- Size. The window takes the size the app draws at by setting its size, not with `SizeToContent`, which on X11 any
  resize turns off. A resize the window did not ask for (`WindowResizeReason.User` on Windows; elsewhere, where the
  reason is unknown, one to a size it did not ask for) is the user's, and from then on the app gets the window's size
  in its configures, as when it is maximized or full screen.
- Popups. An Avalonia `Popup` in the parent window's tree: a window of its own that does not take the focus, without a
  shadow, placed at the app's popup position relative to the parent's surfaces (anchor and gravity at the top left),
  that Avalonia moves with its parent. A grabbing popup is dismissed when its window stops being active.
- Keyboard. Avalonia's physical keys (the key's place: Windows' scan code, X11's keycode, macOS's key code) become evdev
  codes for the generated keymap; a window's tunnelling handler takes every key before a control could (Tab, access
  keys), except Alt+F4 on Windows. The layout is jp for Windows' Japanese keyboard language, elsewhere
  `XKB_DEFAULT_LAYOUT`'s or the UI language's, or what `--keymap` names.
- Scale. Each window tells its surfaces its `RenderScaling`, as the WPF app does with its DPI; wl_output is the
  primary screen in device pixels (Avalonia gives macOS's screens in points, so times their scaling).
- Pixels. A `WriteableBitmap` per surface (only the damage written, the fourth byte made opaque for XRGB), drawn by
  the surface view in z-order on whole device pixels. The frame clock is `TopLevel.RequestAnimationFrame`, which
  Avalonia runs for all its windows at once.
- GL apps. The library gives the guest a graphics card with 3D on Windows only; elsewhere it has none, and GL apps
  render in software into shm buffers.
- The data disk is in the local application data folder (`%LOCALAPPDATA%\Rulidot\desktop` on Windows, the WPF app's,
  which only one of the two can have open; `~/.local/share/...` on Linux; `~/Library/Application Support/...` on macOS).

`tests/Rulidot.Desktop.Avalonia.Test` runs the host on Avalonia's headless platform (Skia drawing, popups as windows
of their own) against the Wayland tests' scripted relay: a mapped toplevel gets a window of its size showing its
pixels, which follows the app's later sizes; frames for both kinds of decoration; the close button asks the app, and
the window goes when the app unmaps or destroys it or disconnects; keys (Tab too) and the pointer's buttons and wheel
reach the app; the user's size and maximizing are configured; a window at twice the scale gets buffers at its pixels;
frame callbacks fire with the host's frames; a popup opens at its place over its parent with its pixels, and a menu
is dismissed when its window is no longer active.

Verified on Linux (Ubuntu 24.04, Xvfb with openbox, scale 1) with the Debian image: foot (the system's frame, typing
through `--control`, the window manager's resize reaching the app as a configure and its close button asking the app)
and gtk3-demo (its own header bar and window geometry, a context menu at the pointer, Escape closing it, maximize and
restore, moving by the header bar and resizing by the border through the window manager, the close button ending the
app), and closing the launcher stopping the guest. Not run yet on Windows or macOS.

## Public API

`LinuxMachine` follows the lifecycle of section 9.1 of the design document (`Created → Starting → Running → Stopping → Stopped`, `Faulted` on failure).

- `LinuxMachine.Create(options)` → `StartAsync()` (compiles the kernel, or loads the precompiled kernel, building it first when it is
  not cached; completes once the kernel runs) → `Completion` (the exit result).
- `Precompile` (default false) and `PrecompilerOptions`; `KernelPrecompiler` for building images ahead (`PrecompileAsync`, `FindCached`).
- `GuardedMemory` (default true; the `GuardedMemory` property tells what the started machine got): see Guarded memory.
- `CpuEngine` (`GuestCpuEngine.Default`, `Interpreter`, `IL` or `Jit`: how the kernel's CPU engine runs guest code); `GuestCodeRunner`, `GuestCpuCounters`, `GuestCpuReport`.
- `PlaceTasks` (default true): see Task switching. `Statistics`: task switches, tasks started and the threads they ran on, idles.
- Console: `SendConsoleInput`, `ConsoleText`, `WaitForConsoleOutputAsync(text, timeout)`, `SkipConsoleOutput`, `ResizeConsole`.
- Devices: `DistroImage`, `Disks`, `DataDiskPath`, `EnableVsock`, `Network` options; `EnableShm` and `Shm` (kwshm);
  `Gpu` (`VirtioGpuOptions`: the display, `Virgl` for 3D) and the `Gpu` property (`VirtioGpu`: `Is3D` and `Renderer`,
  `ScanoutChanged`, `Flushed` and `CopyScanout` for the display's picture, `ReadResource` for a 3D resource's,
  `SetDisplaySize`, `Statistics`; `VirtioGpu.FindRenderer` for the native library).
- `ExtraCommandLine`: parameters appended to the kernel command line (`kw.wayland=1` starts the guest's Wayland relay).
- Guest programs: `SpawnAsync`, `ExecuteAsync` (the design document's `ExecuteAsync`), `ConnectGuestAsync`, `ForwardPort`.
- Host directories: `MountAsync` (a `GuestMount` to unmount); managed file systems: `MountAsync(ManagedFileSystem, ...)`
  (`ManagedFileSystem`, `ManagedFile` with `FromBytes` and `FromPipe`, `ManagedFileInfo`, `FileSystemException`,
  `ManagedFileTree` and its `Changed`; `GuestMount.FileSystem`), see [managed-file-systems.md](managed-file-systems.md).
- Snapshots: `SnapshotAsync(SnapshotOptions)`, `LinuxMachineOptions.Restore` (`KernelSnapshot`: `SaveAsync`,
  `LoadAsync`, `WriteTo`, `ReadFrom`) and `RestoreMounts` (`HostMount` of a directory or of a `ManagedFileSystem`;
  the restored mounts are in `Mounts`); `PlaceholderBlockDevice` for a disk that the resumed machine brings; see
  Snapshots.
- `LinuxMachine.PreloadKernelAsync(options)`: the kernel parsed and its assembly loaded ahead of the first machine
  of the process, on other threads (see Start-up).
- `GuestProcessOptions.User` runs a guest program as another user (CLI `--user`); `GuestProcessOptions.Terminal` on
  a pseudo-terminal (`GuestProcess.IsTerminal`, `ResizeAsync`).
- A stopped machine cannot be restarted; create a new instance. `DisposeAsync` takes the machine apart (see Exit,
  Tear-down; `IsTornDown`), and `LinuxMachine.KernelReuse` counts the compiled kernels loaded, taken again and kept.
  Machines of one kernel file share its parse (once per process and file version).

Departure from the plan: `StartAsync` completes when the kernel starts, not when the guest is ready. The guest programs
API waits for the guest's kwtty server instead, which is up once the guest has booted.

## Verification

- `tests/Rulidot.Runtime.Test` builds Wasm modules in C# (`WasmModuleBuilder`) and checks integer and float semantics and traps, branches that drop extra operands,
  `br_table`, block parameters, unreachable code, memory bounds checks, bulk memory, data segments, `call_indirect` type checks, imports, globals,
  the start function and instance isolation. The function table: its layout at a fixed address across collections, replacing an
  entry point, and indirect calls (and tail calls) with an index outside the table, into an empty table, to an empty entry and to a
  function of another type, from the module and from a module linked to it. State machines (a loop over a `br_table`): constant and computed transitions against a
  model, a constant outside the table, code at the loop's head that every pass must run, and that the IL has no branch back to the
  table from a constant transition. Compact IL: integer compares fused with `if` and `br_if` in every branch position and shifts
  by constants, against the plain forms. Tail calls: five million in a row in constant stack space (direct, indirect, and in a function that is split), the table's type check, operands left below the arguments. Guarded memories: the reservation's layout (from `/proc/self/maps` on Linux), accesses up to the
  last byte and above 2 GiB, saved modules, and split regions; `RULIDOT_TEST_GUARDED=1` runs the whole suite on code compiled
  without bounds checks (and `RULIDOT_TEST_SPLIT=1` or `seq` with every function split).
- `tests/Rulidot.Host.Test` checks that a round robin of tasks never runs two tasks at once, that stopped and re-forked tasks unwind their
  stacks, and fatal errors; that the thread of a dead task or of a dropped stack (a re-forked task's, or one the kernel moved to another CPU) runs the next new task, that only so many idle threads
  are kept and that they end when the kernel stops (with the futex and with the semaphore); on Linux, that a resumed task starts on the
  processor of the task that woke it and may use all its processors afterwards; the block devices and kwsparse images; the 9p host directory backend (including that symlinks are never followed); the 9p server against a scripted 9P2000.L client (requests answered as they finish, Tflush of a running and of a waiting request, the window, removes against the path gate, one fid's writes in order, files disposed after the calls using them, qid.version 0, the rest of a short read, errors); the helpers of managed file systems (`ManagedFileTree` from both sides, computed files, files the application opens, `FromBytes`, `FromPipe` as an exchange and as a stream); the kwblk request protocol (synchronous and asynchronous completion,
  errors); the vsock host against a scripted guest (credit, shutdown, reset, listeners); and the network stack fed with hand-built frames
  (ARP, DHCP, ICMP, DNS, TCP, UDP); and kernel patches made by hand in upstream's format (differences, copies, seeks, runs across
  controls, renumbered indices and addresses, a bundle's SMP kernel, and damaged or foreign patches refused). The virtio
  transport against a driver written for the tests (`VirtioDriver`: rings in a linear memory): devices by number, the
  config space, queues that need rings inside the memory, an answer during the notification and one from another
  thread at the interrupt, a driver that wants no interrupt, a config change, a reset, and malformed chains. The
  graphics card through that driver: the display info and an EDID that agree, a scanned-out resource showing what was
  transferred (also in other channel orders), errors for what the device does not know, fences, a new display size,
  a reset. And its 3D on this machine's OpenGL, skipped where virglrenderer was not fetched or there is no OpenGL:
  the capsets, a texture's pixels to the GPU and back, another channel order, a context's commands that clear a
  render target with the fenced command answered when the GPU is done, that picture on the scanout read back at a
  flush, a reset, and that one device of a process has the renderer at a time. Snapshots without a kernel: the
  memory copy (free pages and zero chunks left out, a restore clearing what instantiation wrote), the file format
  through a round trip and damaged files refused, a writable image's generations in its sidecar (one per seal,
  stored before the data, another process seeing them), a read-only image known by its content and stamp, an
  in-memory overlay only until written, and the checks of disks and devices against a snapshot; a vsock connection
  kept by a snapshot only while quiet and taken over by another host with its counters, and the connections a
  restored kernel keeps.
- `tests/Rulidot.Wayland.Test` runs the compositor against a scripted relay (`FakeRelay`: link frames in, the
  events and frames that come back), without a guest: the wire and the link's frames, surfaces, xdg-shell and
  positioners, and for linux-dmabuf that the global is offered only where its buffers can be shown, the feedback
  (the relay's table on its device) and the events of older versions, the protocol errors of
  zwp_linux_buffer_params_v1, a buffer made by `create` named to the relay before its `created` event, and a GPU
  commit showing the picture read from a GPU source.
- `tests/Rulidot.Runtime.Test` also compiles modules linked to a host module: shared memory and table, `call_indirect`
  in both directions, separate globals, that a released module is unloaded, that the entry point of a prepared module is
  the one the runtime gives for compiled code, and that regions are compiled before the function that calls them. Every module the tests compile is also
  saved as an assembly, loaded and JIT-compiled method by method; some run from the saved assembly, and `Load` must
  refuse assemblies of other modules. The atomic instructions are checked at every width against plain accesses
  (what a read-modify-write returns and leaves, compare-exchanges that store and that do not, unaligned and
  out-of-bounds accesses, waits that find another value, time out, or are woken by a notify of as many as asked,
  a store before a notify that no waiter misses, threads adding to one counter). Splitting is checked by compiling modules whole and split and comparing results
  and traps (branches out of regions with values, `br_table` and `return` from inside, values below a region, float
  values, sequences, both arms of an `if`, calls, a function past the limits split by default), by the parameters
  of the region methods (a value for what is live at the start, a reference for what is assigned and read
  afterwards, also where only a branch out of the region leads to the read, nothing for the rest), and with random
  functions of nested blocks, loops and ifs with branches to the labels around them, in both orders and cut into
  sequences (each rule of the liveness pass left out fails one of these); the whole suite also
  passes with every block and loop, or every few instructions, split off (`RULIDOT_TEST_SPLIT=1` or `seq`).
- `tests/Rulidot.Test` snapshots a booted machine and resumes it: a file in `/tmp`, a background job, the memory
  size and the console's shell there after a stop and a restore through the file format, with the monotonic clock
  going on from the snapshot; a machine that runs on after one and its snapshot resumed next to it; a commit that
  stops the machine, and a failed and a timed-out one that leave it running; the data disk restored twice while
  unwritten and then refused (written since, missing, a copy); another kernel build or other devices refused; two
  CPUs busy at the snapshot resumed on two; and a mount with a file the console's shell holds open and works in,
  restored on its directory (and refused without it, read-only, or with one more), the file reading on, requests both
  ways, another mount next to it, the restored one unmounted, and one the guest unmounted itself left out; and a
  `ManagedFileTree`'s mount with two files the shell holds open (one opened asynchronously) restored on the tree
  (refused without it), both reading on, with the changes of both sides.
- `tests/Rulidot.Test` boots the kernel and runs `uname -a`, `cat /proc/meminfo`, `echo`, a pipe into awk, Ctrl-C (`$?` = 130) and `poweroff`
  on the console; runs guest programs (output, exit codes, stdin, signals, timeouts, streaming, guest ports); mounts host directories
  read-write and read-only, and managed file systems (a listing that changes, files computed at each open that say they
  are empty, an exchange through one descriptor, a held read beside other requests, a signal cancelling a read, two
  mounts of one file system, a tree in memory with an exchange over a pipe, a held read failing a snapshot); keeps a file on the data disk
  across boots; reaches a host server through the NAT; boots Alpine from its distro image; checks that a workload
  computes the same with and without the guest JIT (with modules split), with the kernel precompiled and compiled
  at start-up, and with the kernel's huge functions split and whole; that every method of the split kernel is within
  the JIT's limits; that the saved assembly is split, and the precompiled image whole even when it is given a split
  one; that the SMP kernel's saved assembly boots two CPUs without compiling, and that it is not the UP kernel's
  nor the UP kernel's its (the kernel is compiled then); that the precompiled image calls none of the helpers marked for inlining (read from the image's import cells);
  that the guest JIT computes the same with bounds checks (`GuardedMemory` off), without chaining and with the registers in locals;
  that the bundle's patch gives the SMP kernel (its hash is the patch's), which boots on two CPUs, with and without
  the guest JIT, where several programs at once compute what one computes and both CPUs run them; and that an unusable
  precompiled image, or one for a guarded memory on a checked one, falls back to compiling. A guest that is offered a
  graphics card finds it with the stock driver (`card0`, `renderD128`, the connector's mode from the host's EDID), on
  one CPU and on two, and one that is offered none has no virtio device at all. On Debian it runs the guest .NET programs:
  the CoreCLR runtime checks (with an HTTP request to the host), the Native AOT build when eng/build-guest-aot.sh has
  made it, Kestrel serving the host through a forwarded port, a KMS client (a dumb buffer on the card's connector,
  whose picture and flushed rectangle the host reads), and (explicit) the SDK creating, building and running an
  app. Guest OpenGL has no test that boots a guest (the image has no Mesa until it is installed on a data disk): the
  guest program's `gl` check and the apps above were run by hand.
  It is skipped when the kernel (`kernel/unkernel.wasm`) is missing (the Alpine test also when the image cannot be downloaded).

## Start-up

What a machine's start costs, where the time goes, and what was done about it. Everything here was measured on a
4-core Linux x64 container (.NET 10 runtime, Release build, the precompiled kernel, the base shell with no distro
image unless said), the build before the changes and the one after run in turns; this machine's times vary by
10–20% from run to run, so ranges are given and small differences mean little.

**How it is looked at.** `RULIDOT_TRACE_START=1` in the environment (`StartTrace` of `Rulidot.Host`) writes a
line to standard error at each step of a machine's and of a container's start: the wall clock, the time since
the process started, the process, and how many methods the runtime's JIT has compiled in the process so far and
how long they took. Any other value names a file the lines are appended to, which is how a container's helper
process is seen next to the command that started it. The guest's own account is `/proc/stat` (a guest that
waits for the host is idle there) and the CPU engine's report (`LinuxMachine.GuestCpuReport`: instructions run,
blocks translated and the time that took). `eng/start-bench.cs` takes the times below in one process:
`dotnet run --file eng/start-bench.cs -c Release -- machines --precompile` (the first machine, eleven more, and
eleven restores of a snapshot of the last). Add `--cpus 2` to measure SMP. For containers use
`-- containers IMAGE` (containers.md, Templates).

**Where the time went.** A machine of a process that has run others took 190 ms from `LinuxMachine.Create` to
the result of its first program, and a restore of a snapshot 80 ms. Of those:

- 40 ms were a hash. A saved or precompiled kernel is known by a SHA-256 of the kernel's 12 MB and of the
  compiler's source (`WasmCompiler.GetCompilationId`), and a start asked for it four times over (is the saved
  assembly current, which image is the precompiled one and of which saved assembly, is the loaded assembly of
  this module), 10 ms each. It is computed once for a parsed module now, and what a saved assembly's metadata
  says is read once for the file as it is (`KernelAssembly`).
- 40 ms on average, and up to 100, were waiting. The host's first program is started through the guest's kwtty
  server, which is not up before the guest's init has run; the host asked again every 100 ms, so a guest that was
  ready after 110 ms answered at 190. The guest's `/proc/stat` showed it: four of its thirteen ticks idle. A
  refused connection costs the guest an interrupt and a reset packet, so the host asks every 2 ms in the first
  second, every 20 ms up to ten, and every 100 ms after that (`Kwtty.RetryDelay`).
- 10 ms were the kernel's assembly bound to its module again. A machine that is taken apart hands its compiled
  kernel back for the next (Tear-down), and the next looked up the assembly's 14,000 methods by name anew. What is
  handed back now is the compiled module as it is bound (`CompiledModule.MarkReleased`, `KernelLoadContext`).
- 5 ms (and 27 ms in a new process, where it was the first use of the expression compiler) were the stubs for
  the fifty imports the host does not serve, compiled for every machine. They were made once for the process, and
  as IL written out, not as expression trees; compiled ahead of time, where IL cannot be compiled, they were
  expression trees after all, interpreted, and 2.5 ms of a container's start. The generated code's binding makes
  them now (`Wasm.Stub`, above), with nothing compiled or interpreted.
- 10 ms of a restore were its copy of the snapshot's memory where that is 24 MiB (a machine of 1 GiB: most of it
  the kernel's page structures). Several threads copy it now, a share of the chunks each (4 ms).
- 7 ms of a container's start compiled ahead of time (Native AOT) were the kernel's instantiation by reflection:
  from the template's load to `kw_resume`, 10.3 ms, of which the imports (and their stubs, interpreted) were 2.9,
  the instance (fields found by their names and set, the fill invoked) 3.8, and the parts' exports and the rest
  2.5. The generated code's binding does it now (`Wasm.Binding`, above): 3.1 ms, most of it the data segments'
  copy into the memory and the snapshot's mapping. And the kernel's CPU engine no longer asks for its loops' and
  forms' methods when there is nothing to compile, which had the runtime make a table of every method whose
  address the executable takes (5 ms of CPU while the guest resumed); taking the machine apart is 3 ms less (its
  state cleared by the binding). `rulic run --rm alpine:3.21 cat /etc/alpine-release`, in turns with the build
  before (31 runs, two rounds): 98.7 and 95.1 ms before, 87.1 and 84.8 after; `redis:7-alpine` to its first
  `PONG` (15 runs), 167.9 and 179.9 before, 159.0 and 171.4 after.
- 0.7 ms of every Native AOT process were the kernel's compiler, never run. Such an executable rebuilds the data
  of every type it keeps (method tables, generic dictionaries, frozen strings) from a compact form at each start,
  before `Main` (the runtime's `RehydrateData`: 4.3 MiB, 3.5 ms), and it kept the compiler and what writes an
  assembly (Reflection.Emit's `PersistedAssemblyBuilder`, System.Reflection.Metadata's `MetadataBuilder`), of
  which a process that can load no assembly has no use: `KernelHost`'s compile and
  `KernelPrecompiler.PrecompileAsync` could be reached as far as the AOT compiler could tell. Both test
  `RuntimeFeature.IsDynamicCodeSupported` where it sees the test now (the precompiler outside its async method:
  in one, the code after such a test is still reached from where the method resumes after an await), and the
  data is 3.7 MiB, the executable 1.8 MB smaller. `rulic --version`, 80 runs of each in batches in turns, medians
  by probes: the rehydration 3.51 ms before, 2.99 after; process start to exit 6.07 and 5.35. A container's start
  is two such processes, and `rulic run --rm` gained less than its runs vary by (60 runs of each: no difference;
  80 more: 1.4 ms).
- 5 ms of a container's start resumed from its template were the system giving the guest's memory its pages: some
  2,200 faults at a page's first write, nearly all on the guest's one CPU. The pages are the same every time, so
  the first container resumed from a template records them and the next ones have them written ahead of the
  guest by a thread of their own (`SnapshotMemory.WrittenPages`; containers.md, The sandbox, The pages a resumed
  machine writes): `rulic run --rm alpine:3.21 true`, 80 runs of each in turns, 61.3 ms before and 56.5 after.
  On macOS, where the restore copies the template rather than maps it, the list was some 270 pages of 16 KiB,
  written before the guest is entered, and the start did not change with it (48.1 ms without, 48.9 with), so none
  is recorded there. Nor on Windows, where the restore copies it too: 1,665 pages of 4 KiB, which saved about 1 ms
  of a container's start of 107 ms in one process.
- 3 ms of a container's start resumed from its template were the agent's two starts through kwtty (its session,
  its fork, the agent's exec, in a guest whose code was not translated yet). The template keeps the agent running
  (`rulidoc serve`), which the resumed machine's host asks on kwtty's protocol, and which runs its own commands
  without an exec (containers.md, The guest agent): 56.1 ms where it was 59.1, 80 runs of each in turns.
- 4 ms of `run --rm` came after its command, deleting the container: its disk's blocks freed, which a file system
  that discards online trims before the unlink returns (ext4 mounted with `discard`: a wait for each of its 31
  extents), and as long again for each anonymous volume. The directory is moved into the store's `trash/` (a
  rename) and deleted on the thread pool while the helper reports the exit (`StoreTrash`; containers.md,
  milestone 3), and an AutoRemove container's exit is not recorded before it goes (0.4 ms). 40 runs of each in
  turns, against the executable before: `run --rm alpine:3.21 true` 41.1 ms where it was 44.7,
  `cat /etc/alpine-release` 47.7 where it was 52.9, and with an anonymous volume (`-v /data`) 52.0 where it was
  63.0.

What is left is the guest. Its kernel is at `/init` 27 ms after it is entered, of which 5 to 10 ms are the CPU
engine's start (below). User space then takes 70 ms to the first program's result: the base's init and its
scripts run some 45 processes, which together execute 4.5 million instructions, a few milliseconds' worth. The
time is what a process costs (a fork and an exec are 0.5 to 0.9 ms of the kernel's own code, 2,000 page faults)
and code that runs once: the engine translates 10,000 blocks (85,000 instructions) in 31 ms and most of them run
a handful of times.

| | Before | Now |
|---|---|---|
| A machine of a process that has run some, to its first program's result | 187–226 ms | 105–136 ms |
| A restore, to its first program's result | 77–94 ms | 25–34 ms |
| The first machine of a process, to its first program's result | 0.47–0.73 s (median 0.70) | 0.41–0.67 s (median 0.57) |
| CLI: `--distro none --precompile --exec 'uname -r'`, process start to exit | 0.67 s (0.60–0.91) | 0.62 s (0.49–0.78) |

The guest's code runs as it did: nothing of the CPU engine or of the kernel's compiled code changed. The shell
workloads of Performance, three runs of each build in turns (the third round of a run: a 100,000-iteration
shell loop, 20,000 reads of `/proc/uptime`, `seq 100000 | sort -r`, `sha256sum` of 16 MiB, 300 runs of
`/bin/true`), took 0.52–0.68, 0.33–0.40, 0.31–0.38, 0.15–0.20 and 0.08–0.15 s before and 0.54–0.66, 0.34–0.47,
0.29–0.42, 0.14–0.21 and 0.12–0.13 s after.

**A restore now**, in a process that has run machines (30 ms): 4 ms on the host before the kernel is entered
(the memory, the pooled kernel, the instance), 5 ms for the copy of 11 MiB, 6 ms for the CPU engine's start,
7 ms for the kernel to resume (its tasks unparked, each on a new thread) up to the kwtty server's answer, and
7 ms for the first program, whose code is translated anew (a restored machine's engine starts with none).

**A new process** pays for more than the machine. The host's code is CIL that the runtime compiles as it is
first run: `rulidot --exec` compiles 1,600 methods (0.27 s of the JIT's time, some of it on other threads), half
of them before the kernel is entered, and the kernel's precompiled code binds its calls as they are first made,
so the same boot takes 240 ms in a new process and 100 ms in one that has booted before. Two things are for
that. `LinuxMachine.PreloadKernelAsync` loads the kernel ahead of the first machine, on other threads (the file
parsed, the saved or precompiled assembly loaded and kept as one that was handed back), for a process that
knows it will run a machine and has something else to do first: a container's helper process does it while it
opens its store (containers.md, The CLI). And the tools can be published with their own code precompiled
(`dotnet publish -r RID -p:PublishReadyToRun=true`; the single files of a release are published with
`-p:RulidotSingleFile=true`, which has it by default: `eng/RulidotTool.targets`). As single files, `rulic run`
of a small container took 0.82 s without it and 0.50 s with it, `rulic ps` 0.14 s and 0.09 s, and
`rulidot --exec` on the base shell 0.65 s and 0.49 s, for a file of 59 MB where it was 53. A build in the
repository and the tools as .NET tools are CIL for every platform and have none of it.

**What a new process paid besides** was found by listing what its runtime compiled (`DOTNET_JitDisasmSummary`)
and by timing each step of a start (`RULIDOT_TRACE_START`), in the single file with the precompiled kernel:

- 100 ms were five methods of the kernel's compiled by the JIT when they were first called, in every process:
  the kernel's entry, process creation and the device ioctls, and parts of these, 20 KB of machine code each. A
  saved assembly marks the functions it splits for the JIT, and their parts, for aggressive optimization (the
  tiers would run them unoptimized for seconds), and crossgen2 compiles no method that asks for that: it says
  "skipped", and the image has no code for it. The image is made of the saved assembly since the kernel's CPU is
  in it, so it had none for these nine methods (the zstd decoder and the engine's loop without blocks are the
  others). The precompiler clears the flag in the copy it hands to crossgen2
  (`KernelPrecompiler.ClearAggressiveOptimization`); the functions are then in the image like the others, and
  tiered up like them when they are hot. The guest's boot in a new process went from 230 ms to 115.
- Binding the kernel's assembly to its module (`WasmCompiler.Load`) took 13 ms, and 10 in the Native AOT
  executable, most of it the kernel's 14,000 methods looked up by name, of which a host calls a dozen. They
  are looked up as they are asked for (`CompiledModule.GetFunctionMethod`; a saved assembly records how many
  functions a class holds, so the class is known): 8 ms and 2.
- 11 ms were the SHA-256 of the kernel file in the compilation ID. It is of the file's mebibytes now, each hashed
  on one of a few threads (3 ms). The threads are the hashing's own: a process's first `Parallel.For` took 15 to
  30 ms in the single file, longer than the work (`Shares` runs the restore's copy of a snapshot's memory and
  the read of the kernel file on threads that it starts, for the same reason).
- The table fill took the address of every function, of which the function table holds half; and the kernel
  file (12 MB) and a snapshot's memory were read into more memory than the reading needed (the file on one
  thread; the snapshot a chunk to an array, 175 of them, where a few arrays laid out as the file is are read in
  one read each).
- 150 ms of a run of the CLI's default machine (Alpine, with the network) were none of the machine's: every run
  asked the release for its `distros.json` before it looked for the image in the cache. An image that is there
  and verified is taken by the index as it was read less than a day ago
  (`DistroFetchOptions.IndexMaxAge`), and the run waits for no network.
- 25 to 40 ms were what the saved assembly's metadata says (its ID, its memory, whether it is split, the CPU's
  sources), which names the precompiled image: the first use of the metadata reader in the process, for four
  values of a 12 MB file. A process that runs the precompiled kernel leaves them in a note beside the images
  (`kernels/saved-KEY.txt`, by the file's path, length and time: `KernelAssembly.Prime`), and the next takes
  the note. An image found by a note that is wrong is still not loaded for another kernel: it carries its ID.
- 15 ms of JIT were lists, dictionaries and sets of tuples and integers in the kernel's CPU: the framework's
  code, instantiated over types that are no image's, so the runtime compiled 190 of their methods while each
  process's guest booted. The CPU's own assembly (`Rulidot.Kernel.Cpu.dll`) is a file beside the application
  and not a reference, so the single file's composite image had nothing of it. It is among the assemblies the
  single file precompiles now (`eng/RulidotTool.targets`), the composite has those instantiations, and the copy
  of the CPU that is in the kernel's image finds them there: 368 methods compiled at run time became 202.

Those two took the single file's `uname -r` on the base shell from 237 to 223 ms and the default machine's
command from 298 to 281 ms (21 and 15 runs of each in turns), and `rulic run` from 410 to 402 ms, which is
within what its runs differ by.

Tried, and of no use. `DOTNET_EnableDiagnostics=0`: the first thread that a start creates after the hashing's
threads have ended takes 10 to 30 ms to run with the runtime's debugger and diagnostics server on and 2 ms with
them off, but the start as a whole takes as long (222 ms against 222): what is waited for there is waited for
elsewhere otherwise. For the same reason hashing the kernel on one thread, or on the thread pool's, changes
where a start's time shows and not how much there is. `EventSourceSupport=false` changes nothing either.

The same commands, the working tree against main before it, 15 runs of each in turns (medians):

| Process start to exit | Before | Now |
|---|---|---|
| Single file, base shell: `--distro none --no-net --precompile --exec 'uname -r'` | 329 ms | 231 ms |
| Single file, the default machine: `--precompile --exec 'cat /etc/alpine-release'` | 601 ms | 286 ms |
| Native AOT (the spike below), base shell | 109 ms | 89 ms |
| Native AOT, the default machine | 275 ms | 122 ms |
| `rulic run --rm alpine cat /etc/alpine-release`, single file | 465 ms | 397 ms |

In one process (`eng/start-bench.cs machines --precompile`, three runs of each in turns): the first machine of
the process took 596, 379 and 419 ms before and 290, 280 and 269 ms now; a machine after it 83–99 ms and a
restore 21–27 ms either way. The guest runs as it did: the shell loop, the reads of `/proc/uptime`, `sort`,
`sha256sum`, 300 pipelines of two processes, 250 MB through two pipes and 64 MB of tmpfs took 0.51, 0.26, 0.29,
0.15, 0.09, 1.54 and 0.44 s before and 0.51, 0.25, 0.29, 0.15, 0.09, 1.52 and 0.44 s now (five runs of each in
turns, rounds two and three, medians), and 0.52, 0.25, 0.29, 0.15, 0.08, 1.53 and 0.44 s in the Native AOT
executable.

**The kernel file, as far as a start takes it.** A process that has the kernel compiled (the precompiled image,
the saved assembly, or the kernel linked into a Native AOT executable) still read all of the kernel file and
parsed it, and then hashed all of it: 12 MB into an array, 14,000 function bodies and as many names made into
objects, and the SHA-256 of every mebibyte for the compilation ID, which says that the compiled kernel is this
file's. A start takes of the file the sections that say what the module is, its data (1.5 MB) and the initramfs
(1.5 MB); the code (6 MB) is for a compiler, the names for a trace, and the SMP kernel's patch (2 MB) for a
machine of several CPUs.

- The file is opened, not read (`WasmModule.OpenFile`): a module reads its bytes in blocks of 64 KiB as its
  parts are asked for, parses what running compiled code takes, and leaves its code (`Bodies`) and its names
  until somebody asks, which reads them then. A custom section's contents are read when the section is asked for
  by its name. A start reads 3.4 MB in 10 reads; `Bytes`, which a compiler's ID and the SMP patch take, reads
  the rest. The file is not kept open: each read opens it, and reads nothing of a file that has another length
  or time than the one that was opened (a kernel file that is replaced is another file, and a machine made
  after that opens it anew).
- What identifies the bytes is noted beside the images (`kernels/file-KEY.txt`, by the file's path, length and
  time: `KernelFile.Identify`): the digests of the mebibytes, and the ID that this build of the compiler makes of
  them. A process that runs the precompiled kernel or the linked one takes the note (`WasmCompiler.Recall`) and
  hashes nothing; the one that finds no note hashes the file once and leaves one, and a note by another build of
  the compiler holds for the bytes, of which the ID is made anew. Nothing else says what the bytes are once they
  are not read: a kernel file that is changed and given the length and the time it had is taken for the file it
  was, as it always was by the machines of one process.
- The table of the functions' method names (`FunctionNames`: the name section's names, with a function's index
  after a name that an earlier function has) was made of all 14,000 names to find the dozen methods that a host
  calls, 2 ms. The first few names that are asked for are found in the name section's bytes, by the table's rules
  where they are simple (a plain name is another function's only as that function's own name); anything else,
  and a compiler, which asks for every name, has the table.

By the marks of a start (`RULIDOT_TRACE_START`), set against the command's own start, in the Native AOT
executable on the base shell (21 runs of each in turns, medians):

| ms after the command's start | Before | Now |
|---|---|---|
| The kernel file is opened and the machine starts | 12.6 | 7.3 |
| The linked kernel is bound to the module | 21.7 | 10.7 |
| The instance is made | 26.5 | 15.7 |
| The kernel is entered | 27.4 | 16.7 |
| The process ends | 102.4 | 93.4 |

The guest boots as it did: by the kernel's own log, init starts 15.4 ms after the kernel's clock before and 14.3
now, and the first program runs at 59.5 and 57.5. (Of the 11 ms that the kernel is entered sooner, 2 come back
before the kernel's clock starts: the hashing was the process's first use of the system's cryptography, whose
library is loaded then, and the kernel's first request for random bytes is that now.) Process start to exit,
15 runs of each in turns:

| Process start to exit | Before | Now |
|---|---|---|
| Native AOT, base shell | 109 ms | 98 ms |
| Native AOT, the default machine | 142 ms | 125 ms |
| Single file, base shell | 245 ms | 230 ms |
| Single file, the default machine | 319 ms | 295 ms |
| `rulic run --rm alpine cat /etc/alpine-release`, single file | 403 ms | 391 ms |

In one process (`eng/start-bench.cs machines --precompile`, four runs of each in turns) the first machine took
357, 320, 348 and 292 ms before and 327, 280, 282 and 288 ms now, and a machine after it as long as before.

**A new CPU's engine is not emptied again.** `kw_cpu_init` made the CPU's engine and then reset it, as the contract
asks, and the reset forgot the engine's code: it emptied and filled again tables that the new engine had just filled or
had not touched yet, a table of the host's of a page's code by slot (8 MiB of references), the slots (4 MiB) and the
jump cache (8 MiB). By probes in the Native AOT executable `kw_cpu_init` took 9.5 ms of a boot, 5.4 of them that reset
(3.6 the first touch of the 8 MiB table). A reset of a CPU whose engine is made for it there leaves the engine as it
is, since a new engine's tables are what forgetting its code leaves (`KernelCpu.Seat.ResetCore`); a CPU that has run
forgets its code as before. It is the same for `kw_host_reset`, which a restored kernel's `kw_resume` calls for a CPU
whose engine it makes, and for every CPU of an SMP kernel.

The same commands, main against this, 21 runs of each in turns (medians):

| | Before | Now |
|---|---|---|
| Native AOT, base shell, process start to exit | 97.7 ms | 90.6 ms |
| Native AOT, the default machine | 135.2 ms | 130.6 ms |
| By the kernel's log: from the root file system mounted to the CPU ready | 10.6 ms | 5.0 ms |
| By the kernel's log: `/init` | 19.6 ms | 13.7 ms |
| By the kernel's log: the first program | 64.0 ms | 59.3 ms |

In one process (`eng/start-bench.cs machines --precompile`, three rounds in turns) a machine after the first took 86,
92 and 81 ms before and 84, 86 and 79 now, and a restore 30, 30 and 30 ms before and 25, 28 and 25 now.

**The CPU's tables are empty as zero.** The jump cache and the data TLBs are 10 MiB that every engine filled with ones
when it was made: an entry that is all ones matches nothing it is compared with. Zero does as well in the engine's new
memory but where zero is what an entry may be compared with: the address 0, whose place is the first entry of each,
and for the TLBs the last page, whose access may end in the first page, where the page of its last byte (which the
entry is compared with) is zero. Those three entries are made all ones, and the rest of the memory is left as it is
(`CpuEngine.EmptyAtZero`). Flushes still empty entries with ones; what fills a TLB entry lists one that was zero for
the flushes as it lists one that was all ones (an entry that is not listed would outlive a flush of all and a change
of address space: `KernelContractTests` has a test for each of those, for the address 0 and the end of the address
space, and for a jump to 0; each fails, or the test process falls, without its part of this).

The kernel's log has the CPU ready 1.6 to 2.0 ms sooner after the root file system is mounted (5.37 against 3.47 ms,
5.58 against 3.54, 5.49 against 3.62 and 4.89 against 3.25, in four comparisons of 21 to 31 runs of each in turns in
the Native AOT executable). The boot as a whole gains less than its runs differ by: its first program ran 0.5 to 3.4 ms
sooner, and the process took as long, from start to exit. The memory is given its pages when the guest's code first
looks into the tables, which it does from `/init` on, so most of what filling them cost (the system giving 2 MiB pages
and clearing them) comes then instead; giving them on a thread of their own while the kernel boots
(`MADV_POPULATE_WRITE`) was tried and made no difference. In one process (`eng/start-bench.cs machines --precompile`,
three rounds in turns) a machine and a restore take what they took, and the process's largest resident set was 229,
244 and 235 MiB where it was 239, 250 and 240.

**The kernel file is not read.** The kernel file is beside the application so that its code can be compiled when a
machine starts. A process that has the code compiled still read 3.4 MB of it at every start (strace: the sections
at its start, the 1.5 MB of data, the names, and the initramfs of 1.6 MB), into a buffer of the file's 12 MB, parsed
them, copied the data into the kernel's memory and the initramfs into an array, from which the kernel copied it
again. The saved assembly keeps the module now (The saved kernel assembly, above), and a process that has the
kernel linked into it takes the module from there when the kernel file is noted as the one the assembly was saved
from: by the file's path, length and time (`KernelFile.NotedDigests`, the note a process leaves that hashed the
file), and the digests and length the assembly has (`LinkedKernel.KeptModule`). They are compared as they are, with
nothing hashed: a first version made the kept module's ID anew, and loading the system's cryptography library for
one SHA-256 took the 3 ms that not reading the file had gained. The kernel file is found and its length and time
are looked at, and no more; without a note it is read and hashed once, as before. The initramfs is given to the
kernel where the module has it (`WasiHost`'s files are memory, not arrays). A process that runs the precompiled
kernel does the same with the image it loads, for one CPU and for several (strace: no `unkernel.wasm` opened from
the second start on), and a machine runs with no kernel file at all (The saved kernel assembly, above). Such a
process's start is 0.5 s of which the runtime's own compiling is most, and is no shorter for it that could be
told (`--precompile --distro none`: 484 to 550 ms where it was 454 to 562; with two CPUs, where the file was read
whole and patched, medians of 717 and 937 ms in two rounds of seven where they were 899 and 1,080).

That alone gained nothing. By the marks of a start the kernel was entered 3 ms sooner (20.4 ms after the command's
start, then 17.3), and the process took as long as before, because of the one garbage collection a start has. The
buffer of 12 MB was more than a new process may put on the large object heap, so the collection came while the file
was parsed: a background one, 1 ms. Without the buffer it came when the CPU's engine was made, in the middle of the
kernel's boot, by the engine's own large arrays (10 MiB and more: a page of code for each of a million slots, the
slots' ages, a chunk of source words, the flushes by page, the records for a virtual machine), with the kernel's
threads to stop and their stacks to walk: 2 to 6 ms. A collection forced before the kernel is entered did not keep
the second away, nor a larger gen0 budget, nor the latency modes; a region without collections
(`GC.TryStartNoGCRegion`) starts with one of 2 to 3 ms; and a higher threshold for large objects
(`System.GC.LOHThreshold`) took the collection away and gained 1 ms or nothing. So the engine has no large objects
when it is made (guest-cpu-engine.md, Machine code of hot code only): a boot of the base shell has no collection.

Both together, the Native AOT executable before and after in turns, 41 runs of each, medians, on a host that was
busier than in the tables above:

| `--distro none --no-net --exec true` | Before | Now |
|---|---|---|
| The kernel is entered, after the command's start | 22.8 ms | 18.3 ms |
| The first program's server answers | 95.9 ms | 89.9 ms |
| Process start to exit (`dmesg` as the program) | 107 ms | 102 ms |
| Garbage collections in the start | 1 (1 to 6 ms) | 0 |

The executable is 29.3 MB where it was 25.8. Five workloads in the base shell (the loop, 20,000 reads of
`/proc/uptime`, `seq | sort`, `sha256sum`, 300 runs of `/bin/true`), three runs of each build in turns, took what
they took within what the runs differ by (the third round: 0.74 to 0.91, 0.34 to 0.43, 0.36 to 0.61, 0.22 to 0.28
and 0.05 s before, 0.80 to 0.95, 0.32 to 0.47, 0.36 to 0.60, 0.21 to 0.28 and 0.04 to 0.06 s after). Not run: the
.NET SDK, Node.js, a browser, and anything but Linux x64.

**A snapshot's memory mapped from its file.** A restore read the snapshot's file into arrays (11 MB for a booted
base) and copied them into the guest's memory. The file's chunks now start at a multiple of the system's page
(version 2 of the format: Snapshots, Format), stay in the file when a snapshot is loaded, and are mapped into the
guest's memory, copy on write (Linux, a guarded memory). In the Native AOT executable a restore of a booted base
shell that runs `uname -r`, process start to exit, 31 runs of each in turns:

| | Median |
|---|---|
| Before (arrays, copied) | 58.7 ms (48 to 72) |
| Mapped from the file | 46.9 ms (40 to 57) |
| Read from the file into place (`RULIDOT_SNAPSHOT_MAP=0`), with 4 ms of a wrapper script | 50.9 ms (44 to 62) |

Most of the 12 ms is the file no longer read into arrays; reading it straight into the guest's memory gains about
as much as mapping it. Mapping was chosen for what it shares between machines of one file and leaves unread; what
it costs is the large pages of the mapped part. Five workloads in the restored base shell (a loop, `seq 300000 |
sort`, `sha256sum` of 32 MiB, 300 runs of `/bin/true`, an awk that fills an array), three runs of each way in
turns, took what they took within what the runs differ by (the third rounds: 0.62 to 0.68, 1.11 to 1.39, 0.35 to
0.42, 0.03 to 0.08 and 2.34 to 3.14 s before; 0.63 to 0.68, 1.23 to 1.57, 0.35 to 0.50, 0.03 to 0.05 and 2.36 to
2.71 s mapped; 0.61 to 0.88, 1.17 to 1.58, 0.35 to 0.43, 0.03 to 0.05 and 2.86 to 3.09 s read into place). A
container's start from its template is no shorter for it (the container tool's Native AOT spike with this in it:
`run --rm alpine` 214.6 ms where it was 213.5, 21 runs of each in turns; redis's first PONG 295 ms where it was
285, 11 runs). Its helper has the template loaded 20 ms sooner (29 ms after its start where it was 49) and
resumes the machine when it did (68 ms): the start waits for the container's disk, made meanwhile, of which the
grown disk image of 9 MB is read into memory, written to the container's file and synced (23 ms). Not measured: a
restore in a process that has run machines, a snapshot of hundreds of megabytes, whose small pages a long-running
guest would feel more, and anything but Linux x64.

**A snapshot in memory mapped as a file's is.** A snapshot taken in a process (`SnapshotAsync`) kept its chunks in
arrays, and each restore of it copied them into the new machine's memory: 4 ms of its start for the booted base
shell's 11 MiB, on four threads, and 27 to 29 ms for a snapshot of 136 MiB. The chunks are in an anonymous file in
memory now (Linux: Snapshots, A file's chunks stay in the file), mapped into each restored machine as a snapshot
file's are. In one process (Release, the precompiled kernel), from `LinuxMachine.Create` to the result of
`/bin/true` as `eng/start-bench.cs` takes it, 30 restores of one snapshot after three machines, three runs of each
build in turns (medians):

| | Before | Now |
|---|---|---|
| The base shell's snapshot, 11 MiB kept | 26.1, 24.6, 23.0 ms | 21.5, 21.3, 21.9 ms |
| Of which before the kernel is entered | 6.9, 6.7, 6.1 ms | 3.2, 3.3, 3.0 ms |
| Of which the kernel's resume and the first program | 18.7, 17.6, 16.0 ms | 18.3, 18.3, 19.1 ms |
| With 125 MB written to a tmpfs before the snapshot, 136.5 MiB kept | 49.7, 46.7, 47.6 ms | 24.2, 24.3, 25.2 ms |

What the copy took is gone from the start; the guest takes back a part of it for the small snapshot, whose pages it
now faults in as it touches them, and small ones, where the copy had given it large pages that were there already.
The larger a snapshot, the more of it a restore does not touch. Taking a snapshot is as it was: the copy at the
consistent point took 16 ms before and 15 to 18 ms now for the first snapshot of a process, and 6 to 13 ms before, 4
to 9 now, for the ones after it (four processes of each, four snapshots each), the arrays of the copy no longer
allocated. A first version wrote the chunks through a shared mapping of the file, which took a fault for each of its
pages: `SnapshotMemory.Copy` alone of 136 MiB took 98 to 104 ms where the arrays took 51 to 54 (medians of 15), so
they are written with `pwrite` (52.9 and 55.8 ms), the file mapped for reading once they are all there.

In a Native AOT executable with the kernel linked in (the same steps, published as the start-up program of docs/perf
is, 31 restores in a process, five processes of each build in turns, on main as it is with this and without;
medians), a restore of the base shell's snapshot took 15.2 to 15.5 ms before and 13.1 to 13.8 now (1.7 to 1.9 ms of
it before the kernel is entered, where it was 4.9 to 8.9), and of the snapshot of 136 MiB 27.1 to 30.7 ms before and
14.6 to 15.0 now (three processes of each). The process's largest resident set was 132 to 157 MiB before and 92 to 96
now with the small snapshot, 396 to 399 and 217 to 219 with the large one, of which taking the snapshot took 86 to
134 ms before and 55 to 63 now. `rulidot --restore` of a file, `uname -r`, process start to exit, is as it was (46.6
and 46.7 ms, 24 runs of each in turns, on main before #63): a file's chunks were mapped before. Its `{suspend=FILE}`
parks and copies in 11 to 16 ms where it took 15 to 33, and writes the file in 15 to 24 ms where it took 12 to 15,
the chunks now read through the mapping of the file in memory (six runs of each). Not measured: many machines
restored from one snapshot at once (the pages they share), and anything but Linux x64.

**A restore's threads kept and started ahead.** A restore starts every task of the snapshot afresh at once (the
kernel resumes them from their park points, each on a fresh stack: Snapshots), and each task's stack is a thread of
the host's (Task switching): the base shell's snapshot has 27 tasks, and the restore started 28 threads, its first
program a few more. By the probes of a restore in a process that has run machines, the starts took 5.4 to 8.7 ms of
a restore of 15 to 18 ms (the single file's JIT; 0.1 to 0.4 ms each, and up to 2.7 ms where the new thread, which
starts on the starting one's processor, wanted the switcher's lock that the start held), and in the Native AOT
executable some 4.5 ms of 14 (a temporary build that took every task's thread from threads kept across machines).
A machine's threads are kept for the process's next machine now, a snapshot says how many tasks it had parked, and
a restore has as many threads started ahead while it makes the machine (Task switching; `TaskThreadPool`,
`KernelHost.PrepareRestore`). Restores in one process (31 of one snapshot after six machines, as
`eng/start-bench.cs` takes them, five processes of each build in turns, medians; main 9940e40 against this):

| | Before | Now |
|---|---|---|
| Native AOT, the base shell's snapshot | 11.8 to 14.3 ms | 8.9 to 9.6 ms |
| Native AOT, the same, the interpreter (three processes) | 14.7 to 15.6 ms | 12.2 to 12.8 ms |
| Native AOT, a snapshot of 136 MiB (three processes) | 11.2 to 12.3 ms | 8.7 to 9.0 ms |
| The runtime's JIT, `eng/start-bench.cs machines --precompile` (three runs) | 23, 23, 25 ms | 14, 13, 15 ms |

A process's first restore has no threads kept, and those started ahead are ready some 0 to 4 ms after the kernel is
entered: `rulidot --restore` of the base shell's snapshot, `uname -r`, process start to exit, took 27.7 ms before and
24.7 now (Native AOT, 40 runs of each in turns, medians), and a boot as long as before (66.9 and 66.4 ms). Two or
three threads that start them side by side made it no shorter (26.0 and 26.4 ms where one took 25.2). A container's
helper starts them when it has read the template: there the kernel's resume to the first program's server took 7.3 to
8.7 ms before and 5.2 to 6.2 now (medians of 31 to 50 runs, five comparisons), and `rulic run --rm alpine cat
/etc/alpine-release` as long as before within what its runs differ by (72.0 against 72.3 ms, 81.1 against 77.0),
the container's own setup after it (its root, its main process) being most of the helper's 40 ms. Starting a new
task's thread outside the switcher's lock or under it made no difference that the restores could tell (10.3 and 10.2
ms). Not measured: Windows and macOS, where a thread's start costs more, and SMP machines.

**What is left**, by what it would gain:

- The code that a start runs once. A third of a boot's time in user space is translating blocks that run a few
  times, and a restored machine translates again what the saved one had. Translations kept across the machines
  of a process (the base's BusyBox is the same pages in each) or with a snapshot would take most of that; the
  engine's code is made for one engine's tables and addresses today (guest-cpu-engine.md).
- What a Native AOT process does before the kernel runs, 17 ms now: 5 are the runtime's start and the command
  line; 3 the instance (the data copied, the function table filled); 2 the imports, where the stubs of the
  imports nobody answers are expression trees, which such a process interprets; and the first call of a
  function of the C library looks the library up by several names. In the boot, 2 ms are the system's
  cryptography library, loaded for the kernel's first random bytes. At the other end, 8 ms pass between the
  first program's answer and the process's end.
- A boot that is not run at all: the containers' machines resume a saved one (containers.md, Templates). The
  same would serve a machine that boots a read-only distro image without a data disk, which is what the CLI does
  by default: the snapshot of the first boot, kept by the kernel, the image and the options, resumed by the
  next run. (With a data disk it cannot be: a snapshot is bound to its disks as they were.) What it would give
  is what `--restore` gives by hand: 21 to 27 ms in one process where a boot is 83 to 99, and 56 ms from process
  start to exit in the Native AOT executable where a boot is 89.
- What a new process's runtime still compiles: 200 methods in the single file (the lists of the CPU's own
  structures, which are the kernel image's types and no composite's; the boxes of async methods; the
  framework's vectorized searches), 25 ms of a start. crossgen2 compiles few of them into the kernel's image
  even when it may take code from every module (`--opt-cross-module:*` was tried: 374 methods became 316, and
  the start no shorter).
- The processes themselves. `rulic ps` takes 85 ms and `rulic create` 125 to 145 ms, with no machine in either:
  the runtime is up 40 to 60 ms after the process starts, and the command's own work compiles 156 methods. A
  container's start is two such processes (the command and its helper), of whose 400 ms the machine's own
  start is 25. Below that is only a process that is there already (the daemon and its helpers kept ready) or
  code that is linked ahead of time with nothing to bind, which the kernel as a loaded assembly is not: the
  spike below, with which `rulic run` takes 67 ms and `rulic ps` 10.

**The kernel linked ahead of time** (first a spike, `eng/aot` for `rulidot` and `eng/aot-rulic` for `rulic`; now how
the CLIs are released: `dotnet publish src/Rulidot.Cli -c Release -r linux-x64 -p:RulidotAot=true`, with
`eng/LinkedKernel.targets` imported by `eng/RulidotTool.targets`, and docs/development.md, Native AOT Tools & Binaries).
`rulidot` as a Native AOT executable that references the kernel's saved assembly (`kernel/unkernel.cil.dll`, the
CPU engine in it) and keeps all of it, so that the compiler that makes the program's machine code makes the
kernel's with it. Nothing is loaded, compiled or bound to its callers when a machine starts, and the runtime is
up in a few milliseconds. The guest's code is translated as it runs, as in every other build: the CPU engine
writes machine code itself and calls it through function pointers, which asks nothing of a runtime's JIT. A
process that can load no assembly (`RuntimeFeature.IsDynamicCodeSupported` is false) runs the kernel that its
application names in its assembly metadata (`Rulidot.LinkedKernel`; `LinkedKernel` in Rulidot.Host), and
nothing else of the host had to change but the distro index, which was read with reflection (it has a
source-generated reader now).

`--distro none --no-net --exec 'uname -r'`, process start to exit, 15 runs of each in turns on the machine of the
numbers above (median, and the range), as the spike was first made (the table above has what a boot takes
now):

| | Boot | `--restore` of the booted shell |
|---|---|---|
| The repository's build, `--precompile` | 526 ms (477–683) | 410 ms (381–521) |
| The single file (ReadyToRun), `--precompile` | 400 ms (357–482) | 287 ms (250–351) |
| Native AOT, the kernel linked in | 133 ms (124–184) | 88 ms (78–109) |

With the network (the default) the boot is 158 ms. Of a boot's 135 ms, 17 are the way to the machine's start
(the runtime, the kernel file read and parsed), 23 the linked kernel bound to the module, 5 the imports and the
instance, 81 the guest up to the kwtty server's answer, and 9 the program and the exit. A restore has the
reading of its file (11 MiB into arrays: some 20 ms in a process that has allocated nothing yet), 4 ms of copy
and 16 to 19 ms from the resume to the answer in place of the 81. The 23 ms of binding are the host's own doing
and need not be: 13 are the SHA-256 that tells that the assembly was saved from this kernel file (with the load
of the system's crypto library, which nothing else of the run needs), which an executable that carries its
kernel file, or a cheaper identity of it, would not compute; 10 are the kernel's 14,000 methods looked up by
name (`WasmCompiler.Load`), of which the host asks for the few exports it calls. Without them a boot would be at
110 ms and a restore at 65. (Both are gone since: the hash is of the file's pieces on a few threads and the
methods are looked up as they are asked for, and a boot is at 89 ms, a restore at 56.)

The guest runs no slower. Six runs of each build in turns (rounds two and three of a run, median): the shell
loop 0.54 s (0.55 for the single file with the runtime's JIT compiling the kernel, 0.55 for the repository's
build with `--precompile`), 20,000 reads of `/proc/uptime` 0.27 s (0.33, 0.34), `sort` 0.30 s (0.31, 0.30),
`sha256sum` 0.15 s (0.15, 0.16), 300 runs of `/bin/true` 0.10 s (0.11, 0.10); and of work that is the kernel's,
four runs: 500 MB through two pipes 3.25 s (3.33, 3.39), 96 MB written to tmpfs and read back 0.74 s (0.77,
0.77), 200 pipelines of two processes 0.13 s (0.14, 0.14). The reads of `/proc/uptime`, a few system calls
each, are the one workload that differs by more than its runs do among themselves; why was not looked into.

What such an executable does not do, and what the spike leaves open:

- One machine of each kernel at a time. The host reserves the linked assembly for a machine
  until that machine is taken apart. The SMP kernel's saved assembly (`kernel/unkernel.smp.cil.dll`) is
  linked beside it (`Rulidot.LinkedKernel.Smp` in the application's metadata), so that a machine of more than one
  CPU runs it: its code takes its state as an object (see Several CPUs), and every CPU of the machine runs its
  one compiled module (`LinuxMachine` takes its module for such a machine where the kernel file, or the lack of
  one, is the linked kernel's). It too is one machine's at a time, as a loaded one is.
- The kernel that is linked, and no other: no compiling at start-up, no `--precompile`, no `--kernel` of
  another build (the check says so). Neither executable needs a kernel file: without one (`LinuxMachine.FindKernel`
  then names where it would be beside the application) a machine runs the linked kernel as it is, and so do
  `rulic`'s containers, whose templates and grown disks are then told by the linked kernel's identity and whose
  data disk's template and kernel release are its module's (`SandboxKernel` in Rulidot.Containers). A kernel
  file, where one is found, is to be the one the linked kernel was saved from, and nothing of it is read once
  that is noted (The kernel file is not read, above).
- Machine code or the interpreter for the guest: the engine's blocks as CIL (`--cpu-engine il`) need the runtime's
  JIT. The engine's x64 back end asks for AVX2, LZCNT and BMI1, which code compiled ahead of time for the least
  x64 CPU answers with no, so the executable is built for x86-64-v3 (`IlcInstructionSet`) and does not start on
  an older CPU. The interpreter alone (`--cpu-engine interpreter`) runs as fast here as where the JIT compiles the
  same code; it took a third to a half again as long, till its forms read nothing from static fields (The
  interpreter's forms compiled ahead of time, below).
- Tried on Linux x64 only: the base shell and Alpine with the network, a host directory, the data disk, a host
  command, stdin and exit status, a snapshot saved and resumed. Not tried: arm64, Windows and macOS, the
  graphics card and the desktop, .NET in the guest, and the test suites, which run the other builds. A release
  builds and starts them on each of its platforms (`linux-x64`, `linux-arm64`, `osx-arm64`, `win-x64`,
  `win-arm64`: a command in the base shell, and `rulic version`), and on macOS checks that they are signed with the
  hypervisor's entitlement (`.github/workflows/release.yml`); a release of them is the first run on those.
- Their sizes are 48 MB (`rulidot`) and 55 MB (`rulic`; its single file is 64 MB), of which the SMP kernel is
  19 MB, and nothing is to be beside them (the kernel file is 12 MB). Without the SMP kernel they were 29 and 36 MB,
  and they start as soon (`rulic version` 10.4 ms with it and 10.8 without, `ps` 11.0 and 11.6, `run --rm` of
  Alpine 81 and 86 ms, in turns).

**`rulic` that way** (then `eng/aot-rulic`, now `src/Rulidot.Containers.Cli` with `-p:RulidotAot=true`) is where it gains most, because a container's start is two processes,
the command and its helper, and neither has a runtime to bring up or code to compile. Its sources are
`src/Rulidot.Containers.Cli`'s as they are, and nothing of the libraries had to change. A helper per container
suits one machine per process as it is: the helper is the executable again (`rulic __sandbox`). The single
file (`eng/publish-binary.sh rulic`) against the Native AOT executable, the same sources, 15 runs of each in turns
on a store with no other containers (medians, and the range):

| | Single file | Native AOT |
|---|---|---|
| `rulic run --rm alpine:3.21 cat /etc/alpine-release` | 313 ms (285–372) | 67 ms (61–83) |
| `rulic run -d redis:7-alpine`, to its first `PONG` (9 runs) | 386 ms (361–401) | 124 ms (117–129) |
| `rulic create` | 138 ms (122–158) | 18 ms (15–20) |
| `rulic ps` | 82 ms (75–94) | 10 ms (10–12) |

Where the time of a container's start goes in this build, and what was done about it, is in
[containers.md](containers.md) (The sandbox, The guest agent): its measurements "in the container tool's Native AOT
spike" are of it. The containers run no slower: workloads in an Alpine container, timed in the guest, three runs
of each build in turns (medians, the single file first) took 1.88 and 1.83 s (a shell loop), 0.30 and 0.28 s
(20,000 reads of `/proc/uptime`), 3.30 and 3.21 s (`sort` of 300,000 numbers), 0.64 and 0.62 s (`sha256sum` of
64 MB) and 0.06 and 0.05 s (300 runs of `/bin/true`).

Run with it by hand on Linux x64, the executable alone in a directory, run from one with no kernel above it and
on a new store (so with no kernel file anywhere): `pull`; `run --rm` with `-e`, `-w`, `-i` and standard input, and
its exit status; `uname -r` in a container; a detached container with `exec` (and `-e`, `-w`), `cp` both ways,
`logs`, `stop` and `start` (its files kept); a new volume across two containers and a read-only host directory; a
published port; `ps`, `images`, `inspect`, `network ls`, `volume ls`; the daemon on a Unix socket, with the kernel's
version it tells and a container created, started, waited for (its exit code), read and deleted through the Docker
Engine API. Containers of 2, 4 and 8 CPUs: `nproc` in them, `exec`, work on all of their CPUs, `stop` and
`start`, and `NanoCpus` through the API; a first container of each count, which makes its template, in 0.35 to
1.2 s (twelve runs, each on a store without the template). `rulic run --rm --cpus 2` of Alpine took 109 ms
(98–395) where the single file of the same sources took 354 (321–420), 15 runs in turns, and `rulidot --distro
none --no-net --exec true` 72 ms on one CPU, 327 on two and 351 on four (nine runs; the kernel brings the other
CPUs up once init has idled, and the shell's server answers once they are all online). Not run: the containers' test suites (they run the library in the test
process, on the runtime's JIT), Testcontainers and Aspire through the daemon, arm64, Windows, macOS.

**The profile of the linked kernel** (static PGO: `eng/aot-pgo.mibc`, which `eng/LinkedKernel.targets` gives the
compiler, so `rulidot` and `rulic` have it as a release builds them, for every runtime identifier; `eng/aot-pgo.cs`
makes it, and `eng/update-kernel` runs that once it has saved the kernel's assemblies; `-p:RulidotAotPgo=false`
leaves it out). Code
compiled ahead of time is compiled once, from its IL alone: what the runtime's tiers learn as a process runs (the
counts of dynamic PGO, by which the last tier lays out blocks, inlines and guesses the targets of calls) is not
there to learn. A profile gives the compiler those counts from a run of the same IL where a JIT counts them: the
build that the publish compiles (`dotnet build src/Rulidot.Cli -r RID --self-contained -p:RulidotAot=true`: the same assemblies, the kernel's
saved assemblies as references and linked as in the executable, the switches of the executable, and the runtime of
the compiler's own version, 10.0.16 here, whose JIT is the compiler's) runs workloads in the base shell, with the
tiers instrumenting every method at their first tier (`DOTNET_TieredPGO_InstrumentOnlyHotCode=0`, and
`DOTNET_ReadyToRun=0` for the framework), and the runtime writes the JIT's events with the counts to an EventPipe
trace (`DOTNET_EnableEventPipe`, `Microsoft-Windows-DotNETRuntime:0x1F000080018:5`). `dotnet-pgo`, the runtime's
tool for it, makes a profile of each trace and merges them; it is not on nuget.org, and the script installs the
build of the runtime's version from the .NET team's public feed (`dotnet10-transport`). The workloads: guest code
on machine code, on the interpreter alone, on two CPUs (the SMP kernel) and through a host directory, BusyBox's
shell, `awk`, `sort`, the digests, `gzip` and `bzip2`, hundreds of processes, pipes and files; about a minute in
all, four traces of 16 to 19 MiB, a profile of 680 KB. Made on Linux x64, it has nothing of what only another
platform runs (the engine's arm64 back end, the hosts of Windows and macOS), which those builds compile as they
would without it; the rest of it is theirs too.

- The kernel's saved assemblies ask the JIT to optimize 13 of their methods at once (14 in the SMP kernel: the split
  functions and their parts, the engine's loops), and the tiers neither instrument nor count such a method. The
  copies that the run uses have the flag taken off as the precompiler takes it off for crossgen2 (`KernelPrecompiler`);
  their IL and tokens are unchanged, so the counts are the executable's methods' too. The interpreter's forms keep
  it (`JitOnly`): they jump from one to the next only where they are optimized, and are straight code.
- Of the 70,000 methods that the compiler makes, 3,000 have the profile as it was counted ("Static PGO" by
  `--codegenopt JitDisasmSummary=1`), and 4,000 more had it and kept its branches' likelihoods while their weights
  were made consistent again after inlining ("Synthesized PGO", which is not a profile thrown away: the engine's
  `Loop`, `Interpret` and `Decode` are among them, `Decode` with the 9,929 calls that the run counted). Four fifths
  of them are the kernel's (its functions and its engine). The executable is 0.3 MB larger (48.6 MB).
- What it changed, the executable without and with the profile in turns (medians, and the ratio of each pair of
  adjacent runs, median): the kernel's own work gains most, 1,000 `sh -c true` in 0.84 of the time (shorter in
  every one of ten pairs) and 50,000 reads of `/proc/uptime` in 0.93 (eight of ten); the guest's own code on
  machine code is as it was (a shell loop 1.00 to 1.02, `awk` 0.98 to 1.01, `sha256sum` 1.00, `gzip` 1.02; `sort`
  and `md5sum` 0.93 and 0.94, within what the runs differ by); `--distro none --no-net --exec true` from the
  process's start to its exit 94 ms for 95 (98 for 105 with the network, 25 runs each). The interpreter alone is
  as it was (0.99 to 1.03 in every workload long enough to tell; so too with its forms as they are now, below).

**The interpreter's forms compiled ahead of time.** In the build that the profile is made with (the same sources
and runtime, and the runtime's JIT) the interpreter alone took 0.64 to 0.77 of the Native AOT executable's time,
where guest code on machine code took the same in both. The difference was in the forms
(CpuEngine.Interpreter.Threaded.cs), which run once for every guest instruction: `Form_Add64` was 207 bytes of
machine code compiled ahead of time and 78 from the JIT. A form read where the forms' code is counted from, and
`GoOn`'s code, from static readonly fields, which the JIT has as constants and code compiled ahead of time reads
behind a check that the type's static constructor has run, whose call into the runtime, rarely taken, made 207
of the 209 forms save six registers around their few instructions; and a call through a function pointer looked
first whether the pointer was a "fat" one (a method with a generic context), keeping the op on the stack across
that branch. A profile changed neither (and has nothing of the forms, which are not counted). The forms read
both from the interpreter's lap now (`Lap.Forms`, `Lap.GoOn`, which `LoopThreaded` fills), and their call is in a
type named `RawCalliHelper`, which the compiler makes no such look in: `Form_Add64` is 71 bytes, the JIT's 75,
and the interpreter alone takes 0.62 to 0.80 of the time it took, as long as with the JIT, on one CPU and on two.
The JIT's build takes what it took, and so does guest code on machine code. The details and the numbers are in
[guest-cpu-engine.md](guest-cpu-engine.md) (The forms as methods that jump to one another: Compiled ahead of time).

## Performance

Indicative numbers on a 4-core Linux x64 container, .NET 11 runtime, Release build.

| | Rulidot `--precompile` | Rulidot | Upstream (Node.js 24) |
|---|---|---|---|
| Preparing the kernel | 40 ms to load the image (11 s to build it, once) | about 2 s to compile it to CIL | — |
| Kernel start to `/init` (kernel time) | about 0.22 s | about 0.65–0.8 s | about 0.05 s |
| CLI: `--exec 'uname -r'` on Alpine, process start to exit | about 1.2 s | about 5.5 s | — |

Downloading 8 MB from the host through the NAT (`wget` in the guest) takes about 0.9 s (kernel compiled at start-up).

Guest SIMD (Alpine with the `openssl`, `xz` and `zstd` packages; `openssl speed -seconds 10 -bytes 16384 -evp ...`,
warm-up included; one run each; default is the repository's saved kernel assembly JIT-compiled, upstream the npm
package's CLI on Node.js 24.23):

| Workload | `--precompile` | default | default `--no-jit-simd` (3 s) | Upstream | `--precompile` / upstream |
|---|---|---|---|---|---|
| AES-128-GCM | 112 MB/s | 88 MB/s | 1.9 MB/s | 128 MB/s | 0.88 |
| AES-128-CBC (encryption) | 178 MB/s | 170 MB/s | 2.8 MB/s | 170 MB/s | 1.05 |
| SHA-1 | 305 MB/s | 146 MB/s | 2.7 MB/s | 328 MB/s | 0.93 |
| SHA-256 | 182 MB/s | 98 MB/s | 2.6 MB/s | 200 MB/s | 0.91 |
| SHA-512 | 193 MB/s | 157 MB/s | 0.85 MB/s | 317 MB/s | 0.61 |
| ChaCha20 | 403 MB/s | 185 MB/s | 0.99 MB/s | 360 MB/s | 1.12 |
| `zstd -19` of 2.6 MB of text | 8.8 s | 10.4 s | 14.0 s | 9.8 s | 0.90 of the time |
| `xz` of 1.3 MB of text | 4.5 s | 5.4 s | 6.4 s | 5.4 s | 0.82 of the time |
| `md5sum` of 32 MiB (no SIMD) | 0.14 s | 0.17 s | 0.22 s | 0.20 s | |

With the SIMD instructions as helper calls, and the operator APIs as calls (see Generated code), GCM ran at 13 MB/s
and SHA-256 at 12 (3 s runs). What separates the default from `--precompile` in this table is the kernel: its
interpreter, decoder and instruction loop were functions that the JIT compiled with MinOpts (see Huge functions), and
guest code returns to them between compiled blocks and for what kwemu leaves to the interpreter (a quarter of the
samples of SHA-256). With those functions split, as they are by default now, most of it is gone (a later session,
3 s runs, two rounds of the three kernels in turns): ChaCha20 runs at 270 MB/s against the precompiled kernel's 341,
SHA-1 at 214 against 251, SHA-512 at 206 against 222, SHA-256 at 123 against 128, GCM at 85 against 89 and CBC at
151 against 149, where the kernel with whole functions ran them at 131, 107, 131, 73, 59 and 140 MB/s. SHA-512, the one clearly behind upstream with `--precompile`, spends its time in the compiled
module itself (lane-by-lane translations of the SHA-512 instructions in a method of more locals than the JIT tracks;
`DOTNET_JitMaxLocalsToTrack=4000` gains another 4%).

The base shell's workloads of the table below, nine rounds of both in turns (ratio of the times within a round,
median, measured with the SIMD helpers): awk 0.78 of the time (a third of its modules use SIMD), the shell loop
1.04, sort 0.99, md5sum 0.89 and gzip 1.03, the last four within the runs' spread (±16%).

Guest workloads in the base shell (seconds of guest time, `time` in the guest; the three columns with the guest JIT
are medians of four runs taken in turns, Rulidot's two without it of three; Upstream `--no-jit` is from an earlier
session, medians of three runs or one run; this container's timings vary by ±10% from run to run and drift by as
much within minutes, and between sessions). The default is the kernel that the JIT compiles, its huge functions
split; whole, it took 1.29, 4.8, 2.2, 0.21 and 1.6 s with the guest JIT in the same rounds, and 4.2, 34.9, 11.8,
1.93 and 3.4 s without:

| Workload | `--precompile --no-jit` | `--precompile` | `--no-jit` | default | Upstream `--no-jit` | Upstream |
|---|---|---|---|---|---|---|
| A 20,000-iteration shell loop (`while [ $i -lt 20000 ]; do i=$((i+1)); done`) | 2.7 | 0.93 | 2.7 | 1.10 | 2.9 | 1.25 |
| `seq 1 300000 \| awk '{s+=$1} END {print s}'` | 16.0 | 4.1 | 17.0 | 4.3 | 16.2 | 5.1 |
| `seq 1 100000 \| sort -r \| tail -1` | 5.0 | 1.6 | 5.7 | 1.8 | 5.7 | 2.1 |
| md5sum of 32 MB | 0.94 | 0.16 | 0.97 | 0.17 | 1.14 | 0.23 |
| gzip of 1.3 MB of text | 1.5 | 0.70 | 1.7 | 1.02 | 1.8 | 1.04 |

Guest code with the guest JIT runs faster than upstream's. With the kernel precompiled, the shell loop takes 0.72
of upstream's time, awk 0.80, sort 0.76, md5sum 0.70 and gzip 0.68 (0.77 ± 0.01 together, by the ratios within each
round); by default 0.84, 0.85, 0.85, 0.76 and 0.99 (0.86 ± 0.01 together), where it took 1.03 ± 0.02 with the
kernel's huge functions whole. These short runs include the warm-up, which is
longer here (see compile latency below); with three times as much work each, the shell loop takes 2.5 s against
upstream's 3.3, awk 14.4 against 16.1, sort 6.3 against 7.5 and gzip 2.1 against 3.2 (with the kernel precompiled;
medians of five runs taken in turns in an earlier session, before the last of the changes below). kwemu's
interpreter runs within 6%
of its speed on V8. Before the changes described above the guest JIT's runs took 2.6, 13.1, 4.1, 0.25 and 1.8 s, two
to nearly three times upstream's:

- Guarded memory: 1.3–1.7 times as fast with the guest JIT, 10–30% interpreted. A bounds check cost far more than
  its compare (reloads of static fields, IL size, two basic blocks each).
- Chaining: another 10–20%. An entry into compiled code runs 17 guest instructions on average in the shell loop, and
  two thirds of the entries run a single block, so the way from one module to the next matters as much as the code.
- Smaller IL, so that the big modules are compiled whole: another 15–25% (sort gained nothing). The modules past the
  JIT's limits were the hot ones, and a region method costs its copies of locals at every entry.
- Entering a module at its code instead of through the runtime's stub for the method: the shell loop 20%, awk 15%,
  sort 7%. Sampled in the shell loop, the stubs' jumps had 1.9% of the time and the first instruction of the
  modules, where a processor waits when it has mispredicted the jump to it, 9.0%; afterwards 0.1% and 1.3%.
- Direct branches between the members of a region instead of the dispatch table: the shell loop 14%.
- Task switches that wake the next task's thread on the same processor, without spinning, and threads that are
  reused (see Task switching): awk 11%, sort 6%, gzip 5% (each is a pipeline, whose processes take turns), and
  half the time of a loop of `fork` and `exec`.
- The function table as one array of entries behind an address instead of two arrays (entry points, type IDs): a
  chained exit's lookup went from twelve instructions with six loads (two array references, two lengths, the type,
  the entry point) to eight with three, and from 1.25 to 1.0 ns in a benchmark of nothing but chained exits. In the
  workloads it is worth about 2%, less than the runs vary: four of them with three times the work took 28.5 s
  together before and 27.9 s after (medians of five interleaved runs).
- The guest's registers in kwemu's register file instead of in locals (see Guest JIT): gzip 20% less time, sort
  9–14%, awk 8–13%, the shell loop up to 5%. The six workloads of the table took 8.9 ± 1.4% less together (the old
  code, the new and upstream in turns, eight rounds), those with three times the work 11.5 ± 3.1%. md5sum, whose
  working registers keep their locals, runs as before once it is warm (1.03 ± 0.06 of the time); its 0.2 s in the
  table, most of them warm-up, went from 0.17 to 0.19.
- Reading a register that the same stretch of code has just written from the temporary the store took it from
  instead of from the register file: about 3% (four comparisons of six or eight rounds gave 5.8 ± 1.9%,
  2.5 ± 2.5%, and twice nothing within ± 3–6%), with the shell loop and sort ahead. In the profile below, taken
  before it, such reads were 1.6–2.8% of the time in the modules.
- The kernel's huge functions split where the JIT compiles the kernel, which is the default (see Huge functions;
  the precompiled kernel keeps them whole): half the time interpreted (0.51 ± 0.01 for the table's workloads), and
  with the guest JIT 0.83 ± 0.02 for the table's short runs and 0.72 ± 0.01 with four repeats of each, within 3% of
  the precompiled kernel there (1.027 of its time).

The first of these gains were measured with runs in a fixed order (the old code, then the new, several times). A
later session showed that the place of a run in such a round can be worth several percent either way on this
machine, more than some of the differences: the large ones stand (profiles and counts show them too), the ones of a
few percent are less certain than they read. Since then two builds are compared in rounds whose order rotates, by
the ratio within each round.

Where the time goes was measured by stopping the kernel's thread with ptrace every 0.7 ms and attributing its
instruction pointer to the JIT's listings (`DOTNET_JitDisasm` with code bytes, the perf map for the addresses). The
runtime's own sampling profiler stops a thread at its next safepoint, which in this code is the kernel's clock
function, wherever the time went.

What remains, as far as it is understood:

- Compile latency. kwemu grows a region one member at a time and compiles it again each time (upstream's host
  compiles a module in under a millisecond, synchronously); here each compile takes 10–60 ms in the background, and
  the region runs interpreted meanwhile. It costs less than it looks: with a single compiler thread instead of three
  (`JitCompilerThreads`, CLI `--jit-threads`) the benchmark's workloads take 7% longer together, and with two the
  same as with three, so the compilers keep up. A loop of `fork` and `exec` shows the latency most: 1,500 processes
  take 1.2–1.5 s in its first rounds with the guest JIT and 0.8–0.9 s without it, where upstream's JIT makes the
  loop faster (0.75 s against 0.9–1.0 s). The old code cannot bridge the gap: kwemu frees the slot
  first, and a member's place in the new region's dispatch table need not be its place in the old one.

  Of a compile, the JIT takes 85–90% and the rest is emitting the IL. The emitter's share was halved (a tree of the
  function's blocks was built for every function though only the largest are ever split; every declared local became
  an IL local though a function uses a third of them), which together with 8% fewer IL instructions (the address
  bases) makes compiles 11% shorter in place and 20% in a benchmark of three threads compiling kwemu's modules. The
  JIT's time is its own: sampled, it goes to register allocation (16%), building SSA (15%, most of it adding phi
  arguments, which is quadratic in a block's predecessors, and kwemu's single exit has 150 to 270 of them), value
  numbering and assertion propagation (8% each), redundant branches (6%), and thirty smaller phases. Compiling without
  optimization would take a third of the time and give code slower than kwemu's interpreter. The registers in the
  register file leave a compile as long as it was: the methods have a third fewer locals and 3% more IL, the JIT
  takes 2–4% less, and the emitter's two passes that choose and check the registers add 15–25% to its own time.
- The code of the modules themselves: 92% of awk's time on the processor in the steady state, 98% of the shell
  loop's, 97% of sort's and 78% of a loop of gzip runs (the rest is the kernel's own code: kwemu's helpers for
  exclusive loads, block validation and the instructions it does not translate, and system calls). Sampled by
  instruction, with the registers in the register file and, in the same session, in locals (in parentheses where
  that differs by more than a point):

  | Share of the time in the modules | awk | Shell loop | gzip | sort |
  |---|---|---|---|---|
  | Loads from and stores to the frame | 16% (26%) | 11% (24%) | 8% (25%) | 7% (32%) |
  | Loads from and stores to the register file | 13% (6%) | 14% (5%) | 11% (12%) | 19% (3%) |
  | Arithmetic, logic and `lea` | 20% | 23% (20%) | 20% (15%) | 21% (17%) |
  | Compares, `setcc`, `cmov` and conditional branches | 15% | 16% | 17% (13%) | 14% (12%) |
  | Zero and sign extensions between registers (`i32.wrap_i64` mostly) | 11% | 11% | 14% (10%) | 13% (11%) |
  | Guest memory and kwemu's state | 6% | 6% | 6% | 8% |
  | The soft TLB's entries (a `cmp` with one, an `add` from one) | 6% | 6% | 4% | 6% |
  | Constants | 6% | 5% | 5% | 5% |
  | Copies between registers | 5% | 5% | 7% | 4% |
  | Pushes, pops and the stack pointer at the entry and the exits | 2% | 3% | 5% (3%) | 1% |

  The frame and the register file together went from 29–36% to 19–29%. With the registers in locals the frame was
  where most of them lived (more than half of them were stored there as soon as the prologue had loaded them, 14 of
  23 in awk's hottest module), and the prologue's loads and the exit's stores came on top, 8–9% of the time. What the
  frame holds now are kwemu's temporaries, the Wasm locals in which it computes addresses, TLB entries and flags.
  Each is one local of the method, assigned in hundreds of places and alive in none for long, and the JIT gives such
  a local a slot in the frame instead of a register: 72–94% of the loads from the frame read a slot that the code
  stored within the sixty instructions before, and a method's frame is still 300–900 bytes. Of the loads from the
  register file, a fifth to a half read a register that the code has read or written within sixty instructions. A
  method pushes six registers at its entry as before: it still uses all there are. The soft TLB's compares (a `cmp`
  with memory and a `setcc` each, combined without short-circuit as in the Wasm), the extensions and the constants
  are in kwemu's code as upstream's engine compiles it too. (The profile is from before a register that was just
  written was read from its store's temporary.)

  Why the temporaries are in the frame: few of the fourteen registers do the work. In awk's hottest module (6,500
  instructions) four registers take 4,000 of the 4,600 writes to registers; the others hold, for the whole method,
  the memory's base, the four parameters (`x` and `irqp` are named nine and seven times, at the entry and the
  exits), the parameters' address bases and the guest registers that keep their locals. The JIT weighs a value by
  where it is used, and what is used at a method's entry and exits outweighs what one member of sixteen computes
  and uses three instructions later; a higher limit on the locals it tracks changes nothing. What was tried against
  that is below.

The runtime's stubs on the kernel's side. Where the kernel's own code runs (the interpreter; system calls, `fork`
and `exec` with the guest JIT), samples in the runtime's stubs were 1.6–2.7% of the time, of three kinds:

- Calls of `WasmOps` helpers from the precompiled image, up to 1.5% (one `select` in the interpreter's loop had
  1.4%): gone, the helpers are inlined now (see the precompiled kernel above).
- The stub that every method eligible for tiered compilation is called through (a jump through a pointer, so that
  the runtime can replace the code): 0.9–1.8% in the kernel's functions, in direct calls and in the table's entry
  points alike. Only turning tiered compilation off for the process removes it, and then nothing is recompiled:
  measured (`DOTNET_TieredCompilation=0`), a loop of `fork` and `exec` and small reads and writes ran 6–11% faster,
  directory listings and pipes 7% slower, the interpreter the same. It stays on.
- The helper that returns the address of a class's static fields, which precompiled code calls once per method
  that uses a static field (a global, the memory's base): up to 0.8%. Fields of another assembly are no way around
  it (precompiled code calls a helper per field for those); passing the instance's base to every function would
  be.

Things that were tried and made no difference: a higher limit on the locals the JIT tracks for the guest JIT's
modules, compiling the newest request first instead of the oldest, telling kwemu that compiles are costly (its
compile threshold doubles), and a cheaper clock read (the sampling profiler attributes 5% to the kernel's clock
function, but that is where a kernel thread is first stopped after a slice of guest code, not where it spends time).
For the precompiled kernel: compiling it for the x86-64-v3 instruction set (crossgen2's `--instruction-set`). The
process without dynamic PGO (`DOTNET_TieredPGO=0`, which changes the code of the guest JIT's modules too, though
they are never instrumented) was on this list while the interpreter ran from the image's code: some runs were up to
25% faster, but not when repeated in another order, and gzip was 10% slower. With the loop in tier-1 code it is a
gain, and gzip is no slower: see Huge functions: split for the JIT, whole for crossgen2.
For the registers: loading them per member instead of per region (every member loads what it uses when it is
entered and stores what it wrote when it leaves for another member or the exit) made the workloads 11% slower
together, sort 33%, with 27% more IL; keeping what two members share in locals across a direct transfer between
them, 6% slower. The transfers between members are the frequent case (70% of them are part of a cycle), and for them
kwemu's one load per region is right; what costs is that the registers are locals at all. Leaving only the seldom
used registers in the register file (those with at most four uses in a function and none in a loop of the guest's
code, a quarter of them) gained nothing measurable (2 ± 3%): the gain comes with few locals left. Every register in
the register file, the working registers of a long computation too, made md5sum 36% slower. Taking kwemu's word
for what its helpers read and write instead of checking each call (a sixth more registers, those written in regions
with a slow path for floating point) made no measurable difference.
For the temporaries in the frame: a temporary of its own, per stretch of code, for every local that is assigned
(`stloc` to it, `ldloc`, `stloc` to the local, and reads from it up to the next label) is 11–15% more IL, two
instructions per assignment. Without regard for that, 40 to 55 of a run's modules passed the JIT's limit of 20,000
instructions and were split, and sort took 15–19% and gzip 6–9% longer; applied only where a function stays within
the limits, the temporaries for kwemu's own locals gained nothing measurable (1 ± 3%), and those for all locals
7.6 ± 2.3% in one comparison and 1.6 ± 3.0% in the next. What gains is the part that costs no IL, the registers in
the register file (above). Keeping the first read of a register in such a temporary too, and with that every
register in the register file instead of the limit of sixteen uses, gained nothing (5% more IL, a module split).
Copying the parameters that are hardly read to the frame (a local read through its address with a `volatile.` load,
which the JIT keeps out of registers; `x` and `irqp` then hold no register) made the shell loop 5–8% faster and
gzip 8–10% slower: a store per parameter at every entry and a load at every exit, which weigh more the shorter the
entries are. Limited to the functions that call (where the parameters cannot stay in the registers they arrive
in), it gained nothing. Forming the address bases of `cpu` and `irqp` at each access instead of once at the entry
(94% of the accesses through `cpu` are inside an `if`, and `irqp`'s base is made for about twelve accesses a
function) takes 25 bytes off a module's frame and a sixth off its loads from the frame, for 0.7% more instructions,
and gained nothing: 0.0 ± 0.8% in forty pairs, the shell loop and sort a little faster, md5sum and gzip a little
slower (dotnet-guest-performance.md, Attempts that are not in).
For the JIT's time: keeping all but the most used locals out of registers (their address taken in a block that never
runs: 15% less JIT time at best, within the noise, and no faster code), and routing the branches to a label with many
of them through relay blocks of sixteen each, to shorten the phi lists (no difference). For the code: starting each
module's code at a different offset (every collectible assembly has a code heap of its own, so the code of every
module starts 32 bytes into a 64 KiB boundary and their prologues compete for the same cache sets; a padding method
of varying size compiled first made no measurable difference).

## Next steps

Performance:

- Start-up: what a start still costs and what would take it away is in Start-up, What is left (the code a start
  runs once, the CPU engine's tables, a restore's copy, a boot kept for machines that are no containers', the
  processes' own start, what a new process's runtime still compiles), and what a Native AOT executable with the
  kernel linked in gains is measured there (the CLIs of a release are built that way: `-p:RulidotAot=true`).
- The guest CPU engine (`kernel/cpu`; `--cpu-native` then, the only CPU now): AArch64 translated straight to the host's machine
  code, in place of kwemu's Wasm modules and of nearly all its interpreter runs. It is there for x64 Linux (and for
  x64 Windows, run under Wine and not yet on a Windows machine; for arm64 hosts a first stage of a back end that
  copies most instructions, run on emulated CPUs, on Windows on Arm and on macOS), with an engine for every guest CPU, 3 to 4 times as fast as the default on the .NET SDK workload, on Node.js and on
  the shell workloads above, and 7 times on a headless Chromium; [guest-cpu-engine.md](guest-cpu-engine.md) has
  its design, its measurements and what is left
  (the size of its code, an optimizing tier, code shared by the CPUs, other hosts).
- The registers that the modules' long-lived values hold (see the profile): kwemu's temporaries would fit in
  machine registers if the parameters, their address bases and the memory's base did not hold eight of them for a
  whole method. The cheap ways around the JIT's choice were tried and cost elsewhere, and so was not having two of
  those values (the address bases of `cpu` and `irqp` formed where they are used: no gain); what is left is a
  profile for the JIT to weigh by, which methods compiled at full optimization at once do not get.
- The native compiler (see Native compilation): it compiles more than ten times faster than RyuJIT but its code
  runs 7–20% slower, for want of a register allocator by live ranges (registers per member of a region would be the
  first step). As a first tier ahead of the CIL backend it would install code at once and leave the hot modules to
  RyuJIT. It frees no code yet, and runs on x64 Linux only.
- Shorter compiles for the guest JIT. What is left outside the JIT is small: about 0.25 ms per module for its
  dynamic assembly, type and entry point (a `DynamicMethod` would be cheaper to create but has no function pointer
  for `calli`), and the emitter itself (an IL writer of its own in place of `ILGenerator` might halve that, a few
  percent of a compile).
- SIMD: with `--precompile` the crypto workloads run at 0.61–1.12 of upstream's speed, and by default at 0.8–1.0
  of the precompiled kernel's. SHA-512 is the one behind with `--precompile`:
  its module's methods have more locals than the JIT tracks (the guest's vector registers are v128 locals, the
  register homes being for i64 locals only), and its translations work lane by lane. The SIMD instructions that
  still call a helper (`SimdInstructions.IsDirect`) could follow if a workload needs them.
- What the split of the kernel's huge functions still costs. The decoder's dispatch went into a region (the first
  of its `br_table`'s nested blocks that fits, with twenty locals to give back), so a decoded instruction is two
  calls: regions made of the arms, with the dispatch left where it is, would be one. What the precompiled kernel
  still has over the default is the start (no compiling, and nothing to optimize while the first programs run:
  0.75 against 0.83 of the whole kernel's time for the table's short runs) and some 5% for the interpreter.
- Remove old precompiled images from the cache.
- Several CPUs: the guest JIT per CPU makes programs that start and stop slower on two CPUs than on one (see Several
  CPUs). Sharing compiled code between CPUs is kwemu's to do: the host sees different modules. What the host could
  still do: ending the threads of CPUs that wait in the kernel when the session ends (they stay parked until
  the process exits), and those of the CPUs that the kernel holds at a snapshot's consistent point when the machine
  stops there, which spin on in a wait that the tear-down does not end (a container's template of several CPUs is
  made without stopping there: containers.md, Templates), and waits on Windows by address (`WaitOnAddress`) in place of the table
  (`RULIDOT_PORTABLE_WAITS=1` runs the table's waits on Linux too, which is how that path is tested).

Features:

- Pty sessions (an interactive shell over vsock). Host commands: signals, resizes and raw terminals, which need kwcmd
  changes upstream ([host-commands.md](host-commands.md), Protocol extensions); `xdg-open` in the desktop app.
- Managed devices: `mmap` of a shared region, the caller's memory for pointers inside an ioctl's argument, snapshots,
  and a CLI option (the later milestones of [managed-devices.md](managed-devices.md)).
- Managed file systems: a deadline per request, device nodes in a tree, a tree of objects (the open questions of
  [managed-file-systems.md](managed-file-systems.md)).
- GUI apps: the Windows clipboard (the relay announces its selection cache), input methods (text-input), primary
  selection, xdg-activation, drag and drop; showing the apps' pixels without copying them.
- GL apps: the readback at each commit is what there is to gain next (see Wayland desktop). In steps: read only the
  commit's damage; read asynchronously (a pixel buffer object, or the renderer's thread delivering the picture) so
  that a slow frame does not hold the UI thread; and present the texture itself, shared with Direct3D, in place of
  the bitmap, which also takes WPF's software rendering in a Remote Desktop session out of the path. The frame
  clock could then follow the display. The graphics card's 3D on arm64 Windows has to be run once, and on other
  hosts it needs GL contexts that are not WGL's (EGL on Linux). The KMS scanout has no window of its own yet (the
  API gives its picture), and the cursor queue is ignored.
- Disks over HTTP (range requests) and persistent copy-on-write overlays.
- Guest programs and port forwards across a snapshot's restore (upstream keeps its detachable terminal sessions: see
  Snapshots).
- Windows x64 / Arm64 testing and CI.

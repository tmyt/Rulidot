# Process starts and system calls

A guest that starts many short processes (a shell script, `configure`, a build's small tools) or makes many small
system calls spends little of its time in guest code that stays hot, which is what
[guest-cpu-engine.md](guest-cpu-engine.md) measures and tunes. This document is the study of that other kind of
workload: what a system call, a fault, a task switch and a process start cost on the kernel's CPU engine
(`--cpu-engine jit` and `il`), beside upstream unkernel on Node.js and beside QEMU, where the time went, and what was
changed.

## In short

- **Upstream was ahead where the kernel is entered and left often.** A `getppid` took 55 ns on upstream (kwemu
  inside the kernel, V8) and 230 to 270 ns on the engine's machine code; a `fork` with the child's exit and the
  parent's wait 28 µs and 64 µs; a byte through a pipe and back 4.9 µs and 8.0 µs. A shell that starts `/bin/true`
  took 0.3 ms a process on the machine code and 0.6 ms with blocks made as CIL, for upstream's 0.4 to 0.46 ms.
- **Most of it was not the guest's code, nor the kernel's.** In a loop of `fork` and `exec` on Debian, generated
  code was 22% of the kernel threads' time and the guest's kernel 30%; the engine's own bookkeeping for address
  spaces that come and go was 40%, the hand-over between the threads of tasks 6%.
- **Six things were found and changed** (What was changed, below). The largest: the runtime's code for vectors of
  256 bits and more leaves the upper halves of the host's vector registers in use, and the next instruction of the
  old SSE encoding costs a hundred nanoseconds for it, which the way into generated code paid at every system
  call; the interpreter's decoded form of a page was compared word by word whenever the page was looked at; every
  flush of everything cleared a table of 128 KiB; a hand-over between two tasks made four system calls of the host
  where two do.
- **Now**: a system call's way through the kernel and back takes 90 to 120 ns on the machine code (0.41 to 0.45 of
  what it took) and 70 to 85 ns with blocks as CIL; `fork` 38 µs (0.59); the pipe's round 5.6 µs (0.70); the shell's
  loops 0.29 to 0.45 of their time: `/bin/true` in 0.12 ms on the machine code and 0.28 to 0.34 ms as CIL. On
  Debian, where programs are linked at run time, a process start takes 0.62 to 0.79 of what it took on the machine
  code and 0.60 to 0.77 as CIL (`perl -e 1` there as before). With the kernel precompiled (`--precompile`) the
  same: 0.33 to 0.66. The machine code is ahead of upstream in every loop of process starts measured here, by 1.6
  to 5 times on Debian; behind it are still the bare system call (1.7 times upstream's time), the calls that walk
  a path (`stat`, `open`: twice), `fork` (1.3 times) and the start of the least program (1.2 times).
- **QEMU's system emulation is no measure for this**: on the same host its `getppid` takes 2.2 µs and a `fork`
  1.7 ms, since it emulates the guest's kernel instruction by instruction.
- **One thing found was wrong, not slow**: the kernel's flushes are counted in 32 bits, which a machine that faults
  pages all day counts through in half a day, and after that a page of code could be taken for compared when it was
  not (The count of flushes).
- **Later, the memory64 kernel** took up to a seventh more for the system calls that are the kernel's own code
  (`stat` and `mmap` 15%), which a method that the host's changes of speed do not blur showed, and of which
  half or more was not the mask of its addresses: fills and copies that were no longer inlined, and constants
  that were masked. With both changed it is 6 to 7% for those two and 4% for `open` and `fork`, under the JIT and
  in the Native AOT executables alike (The memory64 kernel's system calls).
- **What is left**, by size: the host's predictor of returns, which a way out of generated code leaves out of
  step (50 ns a system call); a page of code compared with what it was in every process that maps it (7% of a
  loop of process starts); the stack of a task that has died, unwound by an exception (5 µs a process); and the
  guest kernel's own work, a third of the time, which is the runtime's code for the kernel's Wasm.

## Measured

The host: 4 cores of a Xeon at 2.3 GHz (family 6, model 173) in a virtual machine, Ubuntu 24.04, .NET 11.0.1. Its
own kernel is slow at what is measured here (its `fork` takes 114 µs, a pipe's round 26 µs), so "native" below says
little, and its timings vary by a tenth from run to run and by more within minutes. Two builds are therefore
compared by runs taken in turns (`eng/a64x/bench/os/ab.py`), and a number is the median of those runs.

`osb` (`eng/a64x/bench/os/osb.c`, static, glibc, the same source for every system) times one thing in a loop. The
shell loops start a process each time round (`shell-loops.sh`: busybox in the base shell, which is one static
program; `deb-loops.sh`: Debian's dynamically linked programs from bash).

The base shell (`--distro none`), before and after, seven rounds in turns on the machine code and five as CIL;
upstream is unkernel 0.3.0-261207 from npm on Node.js 24.24 (three runs, their median), QEMU is
`qemu-system-aarch64` 8.2.2 (`-M virt -cpu neoverse-n1 -accel tcg`, Alpine's 6.12 kernel, the same initramfs
programs; one run):

| | `jit` before | `jit` now | `il` before | `il` now | Upstream | QEMU, system | The host itself |
|---|---|---|---|---|---|---|---|
| `getppid` | 225 ns | 93 ns | 112 ns | 70 ns | 55 ns | 2,151 ns | 71 ns |
| `clock_gettime` (a system call: no vDSO) | 328 ns | 183 ns | 215 ns | 151 ns | 172 ns | 231 ns | 21 ns |
| `read` of a byte of /dev/zero | 295 ns | 125 ns | 178 ns | 110 ns | 93 ns | 2,865 ns | 94 ns |
| `write` of a byte to /dev/null | 287 ns | 100 ns | 141 ns | 72 ns | 73 ns | 2,434 ns | 75 ns |
| `stat` | 486 ns | 418 ns | 442 ns | 353 ns | 201 ns | 8,057 ns | 249 ns |
| `open` and `close` | 792 ns | 807 ns | 884 ns | 943 ns | 415 ns | 14.0 µs | 491 ns |
| `mmap` and `munmap` | 1.80 µs | 1.60 µs | 2.13 µs | 2.25 µs | 1.52 µs | 23.6 µs | 1.11 µs |
| A page's first write (a fault) | 1.99 µs | 1.71 µs | 1.84 µs | 1.72 µs | 1.76 µs | 5.02 µs | 1.64 µs |
| A byte into a pipe and out, one process | 625 ns | 346 ns | 359 ns | 348 ns | 264 ns | 7.12 µs | 252 ns |
| A byte to another process and back | 7.98 µs | 5.62 µs | 7.56 µs | 6.41 µs | 4.87 µs | 113 µs | 26.3 µs |
| `sched_yield` | 298 ns | 148 ns | 119 ns | 111 ns | 169 ns | 3.54 µs | 161 ns |
| `fork`, exit, `wait` | 64.1 µs | 37.8 µs | 65.6 µs | 41.1 µs | 28.6 µs | 1,714 µs | 114 µs |
| `vfork`, exit, `wait` | 21.8 µs | 18.0 µs | 22.6 µs | 20.0 µs | 11.8 µs | 263 µs | 45 µs |
| `fork` and `exec` of the least program | 79.3 µs | 42.6 µs | 72.2 µs | 50.2 µs | 35.6 µs | 2,717 µs | 193 µs |
| `fork` and `exec` of a static glibc program | 186 µs | 169 µs | 381 µs | 312 µs | 388 µs | 4,508 µs | 760 µs |
| `vfork` and `exec` of it | 160 µs | 96 µs | 311 µs | 174 µs | 311 µs | 3,511 µs | 769 µs |
| `posix_spawn` of it | 197 µs | 131 µs | 398 µs | 181 µs | 357 µs | 4,232 µs | 798 µs |
| A thread made and joined | 23.0 µs | 19.9 µs | 33.2 µs | 26.1 µs | 29.7 µs | 323 µs | 45.7 µs |
| A signal to oneself, handled | 1.36 µs | 0.79 µs | 0.81 µs | 0.73 µs | 0.70 µs | 18.7 µs | 1.40 µs |
| sh: `/bin/true`, a process | 326 µs | 120 µs | 640 µs | 280 µs | 460 µs | | |
| sh: `( : )` | 266 µs | 86 µs | 473 µs | 180 µs | 266 µs | | |
| sh: `x=$(echo x)` | 326 µs | 93 µs | 573 µs | 200 µs | 353 µs | | |
| sh: `echo x \| cat` | 666 µs | 300 µs | 1,093 µs | 546 µs | 960 µs | | |

(`clock_gettime` is no system call since: the kernel has a vDSO, and a read takes a quarter of the time,
[guest-cpu-engine.md](guest-cpu-engine.md), The guest's clocks without a system call.)

(The interpreter alone, `--cpu-engine interpreter`, three rounds: the shell's loops in 0.52 to 0.68 of their time,
`/bin/true` 500 µs to 290 µs. And the machine code once more with everything of What was changed in, five rounds
on the host a day's work later, when it was a fifth slower: `getppid` 0.35 to 0.39 of its time before, the pipe's
round between two processes 0.59, `fork` 0.70, the shell's loops 0.42 to 0.53.)

Debian (`--distro debian --mem 1024`), a process each time round, four rounds in turns; upstream two runs:

| µs a process | `jit` before | `jit` now | `il` before | `il` now | Upstream |
|---|---|---|---|---|---|
| `/bin/true` | 1,184 | 904 | 2,032 | 1,561 | 1,480 to 1,840 |
| `( : )`, which is bash's `fork` | 769 | 482 | 1,573 | 942 | 750 to 820 |
| `x=$(echo x)` | 968 | 598 | 2,055 | 1,310 | 1,230 to 1,340 |
| `ls / >/dev/null` | 1,692 | 1,303 | 3,277 | 2,286 | 3,650 to 4,040 |
| `sh -c :` | 1,226 | 882 | 2,230 | 1,574 | 2,030 to 2,260 |
| `bash -c :` | 1,891 | 1,428 | 3,496 | 2,698 | 5,300 to 5,430 |
| `echo x \| cat >/dev/null` | 2,056 | 1,475 | 4,047 | 2,447 | 3,740 to 3,860 |
| `echo hello \| sed s/l/L/` | 2,474 | 1,698 | 4,466 | 3,277 | 5,110 to 5,450 |
| `perl -e 1` | 3,265 | 2,095 | 6,810 | 6,540 | 8,530 to 10,910 |

## Where the time went

Sampled on the host (`perf record -e cpu-clock -g`, with `DOTNET_PerfMapEnabled=1` and
`DOTNET_EnableWriteXorExecute=0` so that the runtime's code has names), the threads that run the kernel, once the
loop is warm. A loop of 2,000 `/bin/true` from bash on Debian, machine code, before:

| Share of the kernel threads' time | Before | Now |
|---|---|---|
| Guest code (generated machine code) | 22% | 29% |
| The engine: pages of code looked at again (`Refill`, `Validate`, `CheckOps`, the comparison) | 22% | 10% |
| The engine: blocks looked up, jumps linked, the run loop | 11% | 10% |
| The engine: the kernel's flushes, changes of the address space | 5% | 3% |
| The engine: TLB entries filled | 2% | 3% |
| Hand-overs between tasks (futex, processors allowed, a dead task's stack unwound) | 6% | 7% |
| The guest's kernel: `fork`, `execve`, exit, faults, `mmap`, the scheduler, the rest | 30% | 37% |

A process there is 155,000 guest instructions (the dynamic linker's, mostly) in 150 calls of `kw_run`, of which 93
end in a fault and about 50 in a system call, and it leaves generated code 544 times: 171 times for a jump into a
page whose slot is empty, 185 times to fill a TLB entry, 60 times for an indirect branch. Every process is an
address space that the engine has not seen, in which every page of code has its slot filled once (306 of them).

A loop of `fork`, exit and `wait` (`osb fork`), before: hand-overs between tasks 29% (of which the exception that
unwinds the dead task's stack 7% and `sched_setaffinity` 7%), `CpuEngine.ForgetSpaces` 8%, `CheckOps` 6%, the
guest's kernel 38%.

A loop of `getppid`, before, 244 ns a call: 42 ns in the runtime's helper that a method with an unmanaged call
begins with (`CORINFO_HELP_INIT_PINVOKE_FRAME`) and 64 ns at the first instructions of `CpuEngine.LookupOrMake`,
which runs next, each at one instruction that stores a vector register.

## What was changed

### The upper halves of the vector registers

On this host an instruction of the old SSE encoding (no VEX prefix) that runs while the upper halves of the vector
registers are in use costs a hundred nanoseconds, with the next VEX instruction after it: the CPU puts the upper
halves aside for the one and brings them back for the other. "In use" is what an instruction of 256 or 512 bits
that writes a register leaves behind until a VZEROUPPER. `eng/a64x/bench/os/vex-mix.c` measures it, a loop
iteration each:

| | ns |
|---|---|
| SSE `xorps`, then VEX `vxorps` of 128 bits | 0.3 |
| A store of a ZMM register that a VEX instruction of 128 bits zeroed, then those | 0.6 |
| A load into a YMM register, then those | 115 |
| A load into a YMM register, VZEROUPPER, then those | 0.5 |
| `vxorps ymm0, ymm0, ymm0`, then those | 114 |

The last row is what .NET 11's `SpanHelpers.ClearWithoutReferences` does for more than 64 bytes: it zeroes a
register by the instruction's 256-bit form and returns without VZEROUPPER, as managed code may, since managed code
is VEX code. The JIT puts a VZEROUPPER before the unmanaged calls of a method that uses such vectors itself; it
does not know what the methods before it left. And the runtime's own native code is SSE code: among it the
helper `CORINFO_HELP_INIT_PINVOKE_FRAME`, which a method that calls an unmanaged function with the runtime's
transition calls first of all, and which clears its frame with `xorps` and `movups`.

`CpuEngine.RunBlocks` is such a method (generated code is entered as an unmanaged function), called at every
`kw_run`. And `KernelCpu.Core.RunCore` forgot the last tables of its page table walks before each of them by
`Array.Clear` of 512 bytes. Together: a hundred nanoseconds at every entry from the kernel, more than the kernel
takes for a small system call. The kernel's own copies and fills of a few hundred bytes (`memory.copy` and
`memory.fill` are the runtime's vectors too) did the same for whatever native code of the runtime came next.

Changed: the walks are forgotten by a count, not by clearing (`KernelCpu.Core.ForgetWalks`), and the engine runs a
VZEROUPPER of its own before it calls `RunBlocks` (`CpuEngine._cleanUpper`: two instructions in the code cache,
called without the runtime's transition, x64 only), so that whatever ran before, the runtime's set-up of the call
starts with the upper halves not in use. Generated code itself was entered through VZEROUPPER already.

Not changed: the runtime's knobs (`DOTNET_PreferredVectorBitWidth=128` takes the penalty away as well, `getppid`
in 100 to 120 ns) are the process's, and are meant for tests. The host's own unmanaged calls (the futex and
`sched_setaffinity` of a hand-over) still begin with that set-up, after whatever the kernel ran: a tenth of a
microsecond in a hand-over of three.

The penalty is the CPU's: it is documented for the processors before Skylake, was a small one from Skylake on, and
is large again on the Xeon at hand (and, by reports, on Intel's cores since Alder Lake). An arm64 host has no such
thing.

### A page's ops compared at every look

The interpreter runs most instructions by a decoded form (16 bytes an instruction, a page of ops for a page of
code: The interpreter on a decoded form, in guest-cpu-engine.md). Whenever a page's blocks were compared with the
page, so were its ops, one by one: a thousand comparisons and 20 KiB of memory read, more than a microsecond. A
page is compared when its slot is filled after a flush that named its address, which is once for every page of
code in every new process, and in the shell that forks, after every `fork` (the kernel flushes everything of the
parent's). The machine code has ops for the hundred pages in which something was interpreted once; blocks as CIL
and the interpreter alone have them for every page. `CheckOps` was 13% of the Debian loop on the machine code and 20% of
the shell's loops as CIL.

Changed: the page's snapshot, which says by one comparison that no block of the page needs a look, says so of
the ops too (`SourcePage.OpsOfSnapshot`: every op is of the word that the snapshot holds at its place). The
decoder ends that where it makes an op of another word (`CpuEngine.Decoded`), and then the ops are compared one
by one the next time, against the snapshot. So a page that changes and changes back cannot keep an op made in
between: `DecodedFormTests.AnOpMadeOfAWordThatWasThereInBetweenDoesNotOutliveIt`.

### Flushes that forgot by clearing

`CpuEngine.FlushAll` forgot what the address spaces that are away had in use (`ForgetSpaces`), and with that
cleared a table of 128 KiB (`_rememberedCode`: how many remembered pages of code have a page number that ends so),
by which a flush of a range found whether to search every remembered address space's list for the pages it named.
The kernel flushes everything at every `fork` (the parent's pages become copy-on-write) and at every exit: 2.6 µs
each, 8% of a loop of forks. And a flush of a range is what the kernel does for every page it maps (93 a process
on Debian), each of which searched up to sixteen lists where the table said so, which with programs that start at
the same addresses it nearly always did.

Changed: a flush forgets nothing in the address spaces that are away. Flushes are counted already
(`_flushClock`, `_flushedAllAt`, `_flushedAt` by the end of a page's number); an address space notes the count
when it leaves (`Space.LeftAt`), and when it returns nothing comes back if everything was flushed since, and no
page of code whose address a flush has named since (`CpuEngine.Return`). The table and the searches are gone.

### The count of flushes

That count has 32 bits. A machine that starts a thousand processes a second flushes a hundred thousand ranges a
second, and has counted through them in twelve hours. From then on a page compared at a count near the end
counted as compared after every flush, whose counts were small again: the engine would have run code that the
kernel had replaced. Nothing was seen to fail by it; `AddressSpaceTests.
TheCountOfTheKernelsFlushesStartsAgainWithNothingTakenOnTrust` fails on the engine as it was.

Changed: before the count starts again (`CpuEngine.NextFlush`), no page counts as compared, and nothing comes back
with an address space that left before.

### Hand-overs between tasks

A task is a thread of the host, and a switch from one to another wakes the one and puts the other to sleep
(`TaskBaton`: a futex each). So that the woken thread runs where the kernel's data is in the caches, the thread
that hands over first allowed it only its own processor, and the woken thread allowed itself all of its
processors again as soon as it ran: four system calls a hand-over, of which the two `sched_setaffinity` were half
the time.

Changed: a woken thread stays where it was woken until the kernel's first read of its clock half a millisecond
after it woke up (`TaskBaton.Settle`, from `clock_time_get`: at every scheduler decision and at the end of every
slice of guest code, so a little later than the half millisecond). The thread that hands over allows the sleeper
its processor only if the sleeper is not there already. Two tasks that take turns faster than that (a pipe's ends, a shell and its child) make the futex's two
calls and no more: the pipe's round went from 6.9 µs to 5.0 with it, `fork` from 47 to 38 µs. A task that
computes is moved by the scheduler as before, half a millisecond later.

Two things beside it, which the other workloads asked for (Other workloads, below):

- A thread that is about to wait for the host, not for a task (the kernel idles: `KernelHost.Idle`), allows
  itself its processors first (`TaskBaton.Unplace`). What wakes it is the host's thread that has its answer, on
  another processor or on its own, where it would wait for that thread to leave: `npm ls`, which reads a few
  thousand files through a mount, took a twelfth longer without this.
- Only a machine's one CPU has its tasks stay (`TaskSwitcher`'s `stayPlaced`). With several CPUs each CPU's
  threads run at once, a CPU that idles waits inside the kernel, where nothing tells its thread to let go, and two
  CPUs' threads could stay on one processor: there a woken thread allows itself its processors as soon as it
  runs, as before.

### The way into the engine and out of it

What a `kw_run` does before and after generated code, which a small system call is mostly made of:

- `Engine.Monitor = null`, at every entry and at every `kw_clear_reservation` of the kernel's: a tuple that may be
  none, 24 bytes written in two overlapping halves and read back in one, which the host's CPU waits for (10 ns
  each, a fifth of a system call as CIL). Now `CpuEngine.CloseMonitor`: two stores.
- The methods between the kernel's `user_mode_loop` and `RunBlocks` (`Seat.Run`, `Core.Run`, `CpuEngine.Run`) are
  parts of their callers now: three returns fewer on the way back, each of which the host has wrong after
  generated code (What is left, below).
- Whether the JIT has compiled blocks meanwhile (blocks as CIL) was asked of the queue at every block looked up;
  it is a count now.

## Other workloads

What the changes do to programs that compute, by the scripts of [guest-cpu-engine.md](guest-cpu-engine.md), the
build before and the build after in turns (`ab.py`; every step of the Node.js script printed the same on both, in
every round):

| | Rounds | Before | After | After by before |
|---|---|---|---|---|
| Node.js script (`node-bench.sh`), `jit` | 6 | 9.90 s | 9.34 s | 0.94 |
| the same, `--precompile` | 3 | 9.86 s | 8.74 s | 0.89 |
| the same, `--cpus 2` | 4 | 10.89 s | 10.91 s | 1.00 |
| the same, `il` | 4 | 31.5 s | 30.1 s | 0.96 |
| .NET SDK script (`sdk-bench.sh`), `jit` | 3, and 4 again | 44.6 s, 43.8 s | 44.9 s, 43.4 s | 1.01, 0.99 |
| the same, `il` | 1, three times | 117 s, 156 s, 174 s | 121 s, 153 s, 160 s | 1.03, 0.98, 0.92 |
| Shell loop, awk, sort, md5sum, gzip (`shell-work.sh`), `jit` | 4 | | | 0.88 to 1.07 |
| the same, `il` | 6 | | | 0.91 to 1.02 |
| `kb` without a kernel (`eng/a64x`) | 3 | 1.25 to 1.35 s | 1.21 to 1.44 s | the same 12,356,389,499 host instructions |

By step, the Node.js script on the machine code: `npm ls` 0.97, zlib 0.96, the JavaScript 0.85 to 0.99, crypto
1.06 (258 ms and 272 ms), the workers 0.85. The SDK's: `build` 1.04 and 1.00 in the two comparisons, `restore`
0.96 and 0.95. As CIL a run of the SDK's script differs from the next by a tenth (how far the runtime's JIT is
behind decides what is interpreted meanwhile), and the host was slower by a third for the last two pairs. Nothing
here is beyond what two runs of one build differ by on this host, but for the Node.js script, which gains a
little where it starts programs and reads files (`npm ls` four times over in one boot: 0.92 to 0.99, and 0.95 to
1.01 with two CPUs).

Two things were found on the way and are in What was changed: tasks that stayed on a processor through the
kernel's idle wait cost `npm ls` 5 to 8%, and with two CPUs the same script was 2% slower with tasks that stay.

In the comparisons above the build before was run from the checkout of the build after, where the CLI finds the
kernel: its saved assembly there holds the engine after, so the build before compiled the kernel when the machine
started and ran its own engine beside it (One file with the kernel, in guest-cpu-engine.md). What the scripts time
begins after the boot, and the numbers before are those of the build run from its own checkout; `ab.py` runs each
build from its own now. So compared once more, after main's engine for macOS was merged in, main and the merge
(the host a fifth slower by then): the Node.js script 0.98 of main's time in five rounds, the SDK's 1.01 in
three, `getppid` 0.36 to 0.47, `fork` 0.80 to 0.87, the shell's loops 0.46 to 0.62.

## What is left

By what the profiles and experiments above say, largest first for a system call, then for a process start.

1. **The host's predictor of returns.** A guest call is a host call, so that the host predicts the guest's
   returns (a tenth of Node.js's script: The engine on Windows, in guest-cpu-engine.md). When generated code is
   left, the calls that have not returned are dropped from the stack, and their entries stay in the predictor:
   every return of the host from there up to the kernel's loop is predicted to go to a block, 20 cycles each.
   With `RULIDOT_CPU_CALLRET=0` (no host calls for guest calls) `getppid` takes 49 ns for 92 to 110: upstream's
   time. What would keep both: leaving through the returns themselves when the calls are few (each return site
   beginning with a jump that is taken only then, by a flag that a guest's return never leaves set), for the ways
   out that go to the kernel. A change to the translator's code for calls, on x64 and arm64; not built.
2. (Done since: The kernel says which pages hold other code, below. It was more than the profile above gave it:
   the comparisons also took the caches from what ran next.)
3. **A dead task's stack** is unwound by an exception, which costs 1.3 µs and 0.3 µs a frame on this runtime
   (`eng/a64x/bench/os/unwind.cs`): 5 µs a process. Managed code has no other way to leave ten frames. Since
   tasks stay on a processor, the thread unwinds on the one where it has just woken the next task, and not
   beside it on another. Letting it go first (a system call there, and one more when the thread gets its next
   task) was tried before the wake-up and after it: a loop of forks took 0.92 to 1.02 of its time and loops of
   fork and exec 0.78 to 1.19, six rounds each, which is nothing either way. Left as it is.
4. **Ways out of generated code in a new address space**: 400 a process on Debian (171 for a jump into a page
   whose slot is empty, 185 for a TLB entry). Each is the unmanaged call's return and the next one's set-up
   beside the work itself.
5. **The guest kernel's own code** is a third of a process start and most of `fork`: Wasm compiled by the
   runtime's JIT, where upstream has V8's. With `--precompile` (crossgen2) the calls that walk a path take half
   (`stat` 290 ns, `open` 520 ns: the kernel's functions optimized from the first call) and `fork` 32 to 34 µs,
   while the shell's loops take a fifth to a third longer (`/bin/true` 170 µs for 125): not looked into.
6. **Blocks as CIL**: code that runs once in every process is interpreted in every process, and what is hot is
   compiled by the runtime's JIT on other threads. A process start as CIL takes twice the machine code's time.
7. **Windows and macOS** hand tasks over by a semaphore, with nothing placed: not measured here.

## The kernel says which pages hold other code

A page's code may run while the page holds what the code was made from, and the kernel had one word for "I wrote
code myself": a flush of the mapping (When is a block's code right?, in guest-cpu-engine.md). It also flushed every
page that a fault mapped (`update_mmu_cache_range`, 850 calls a process on Debian with the pages mapped around a
fault), because a page that it freed and gave other contents arrives in an address space so; and a fork flushes
everything of the parent's. The engine could not tell these apart, so it compared a page of code with its snapshot
whenever its slot was filled after a flush that named its address: every page of code in every new process, and all
of a shell's after each of its forks. With counters (`deb-loops.sh`, 4,600 processes): 2.15 M slots filled, 0.74 M
of them compared, 4 KiB against 4 KiB of memory that is in no cache.

Version 5 of the kernel's contract with its CPU (`kernel/patches/0009`, kernel/SOURCE.md) takes the question from
the mappings to the pages, as arm64's kernel answers it for its instruction cache:

- The kernel keeps a flag for the folios that the CPU has been told of (`PG_dcache_clean`). A page that is allocated
  has it clear, and `flush_dcache_folio()` clears it where the kernel writes into a folio that users may map (a
  `write` into a file's page: the generic code calls it there already, and it was nothing on this architecture).
- `set_ptes()` tells the CPU of a folio without the flag that is mapped for a user to execute:
  `kw_flush_icache(cpu, phys, size)`, a new function of the contract. ptrace's writes into code tell their page
  the same way.
- A flush speaks of mappings alone (`CpuEngineOptions.FlushesTellContents` is off for the kernel's engine), and
  `update_mmu_cache_range` calls nothing: the engine caches only what allowed an access, so a PTE that gains
  access has nothing stale to lose.
- The engine's end is `CpuEngine.ContentsChanged`: the page's code counts as not compared, its slots are emptied,
  and the other CPUs' engines are told as for IC IVAU.
- The CPU may set the accessed and dirty bits of an entry that allows the access the guest makes
  (`IGuestPages.Accessing`), as hardware that keeps them does. The kernel set them at a fault and sent the guest
  back: 162,000 of the 761,000 faults of those loops, most in the children of forks, whose entries the kernel
  makes old.

What is not said, as on hardware: code that a guest has the kernel write into a page that stays mapped (`read`
into its own code) is the guest's to announce, by IC IVAU.

Checked: a program made anew at the same path forty times (`cp` of another binary of the same layout, whose pages
are the freed ones had again) runs the new code each time, and so does one written over in place (`dd
conv=notrunc`), which a prototype that only watched for freed pages got wrong one time in three. Every step of the
Node.js script prints what it printed. `ContentsTests` has the engine's side.

The Debian loops, the commit before and this one in turns (`ab.py`, 1,500 processes a loop, seven rounds, each
build with its own kernel and saved assembly; µs a process, the least of the rounds, which the host's noise
leaves standing):

| | Before | Now | |
|---|---|---|---|
| `/bin/true` (twice) | 742, 485 | 539, 364 | 0.73, 0.75 |
| `( : )` | 276 | 144 | 0.52 |
| `x=$(echo x)` | 392 | 207 | 0.53 |
| `ls / >/dev/null` | 997 | 757 | 0.76 |
| `sh -c :` | 582 | 436 | 0.75 |
| `bash -c :` | 964 | 793 | 0.82 |
| `echo x \| cat >/dev/null` | 998 | 647 | 0.65 |
| `echo hello \| sed s/l/L/` | 1,234 | 1,115 | 0.90 |
| `perl -e 1` | 295 | 268 | 0.91 |

(By the medians: 0.51 to 0.88. The Node.js script, which starts few programs, takes what it took: 1.00 by the
median of five rounds and 0.97 by the least, every step printing the same.) Tried on the way and not kept: taking in every page that the kernel maps at once,
its TLB entries and its slot, which was 3 to 12% slower than leaving them to be asked for (most pages mapped
around a fault are not used).

The other workloads, the commit before and the kernel built from this one (its saved assembly with it) in turns,
by `ab.py`: the median of each, and the least in brackets.

| | Rounds | Before | Now | Now by before |
|---|---|---|---|---|
| Base shell: `/bin/true` | 5 | 133 µs (106) | 86 µs (86) | 0.65 |
| `( : )` | 5 | 86 µs (66) | 60 µs (53) | 0.70 |
| `x=$(echo x)` | 5 | 106 µs (86) | 66 µs (66) | 0.62 |
| `echo x \| cat` | 5 | 313 µs (273) | 166 µs (160) | 0.53 |
| `osb`: `fork`, exit, `wait` | 5 | 36.8 µs (33.7) | 33.7 µs (31.0) | 0.91 |
| `fork` and `exec` of a static glibc program | 5 | 140 µs (118) | 115 µs (103) | 0.82 |
| `vfork` and `exec` of it, `posix_spawn` of it | 5 | 95, 97 µs (84, 89) | 84, 84 µs (72, 77) | 0.89, 0.86 |
| `getppid`, `write`, `sched_yield` | 5 | 127, 112, 147 ns | 126, 106, 146 ns | 0.99, 0.95, 0.99 |
| Debian loops, once more | 7 | | | 0.46 to 0.96 (by the least: 0.52 to 0.88) |
| .NET SDK script (`sdk-bench.sh`) | 4 | 47.2 s (45.2) | 44.3 s (42.3) | 0.94 |
| its `build`, `build --no-incremental`, `restore` | 4 | 13.6, 12.8, 5.4 s | 13.0, 11.6, 5.0 s | 0.95, 0.91, 0.92 |
| Node.js script (`node-bench.sh`) | 5 | 10.77 s (10.34) | 10.67 s (10.12) | 0.99 |
| Shell loop, awk, sort, md5sum, gzip (`shell-work.sh`), second round | 5 | | | 0.97 to 1.03 |

The Node.js script and the shell's workloads print the same on both in every round. `osb`'s small system calls are
where they were; its `clock`, `read`, `stat`, `mprotect`, a page's first write and a pipe's round came out at 1.08
to 1.22 by the median and within a twentieth by the least, which on this host says nothing either way. A first
run of the Debian loops in that session, five rounds, had medians from 0.40 to 1.38 with the least of each loop
alike: the seven rounds above were taken again for it and agree with the table before. Not run: a browser, and
several CPUs (their tests pass).

## The memory64 kernel's system calls

Since then the kernel is the wasm64 module as it is built, of a memory64, and no longer upstream's lowering of it
to a 32-bit memory ([architecture.md](architecture.md), Guarded memory): only a memory64 can be larger than
4 GiB. Its code masks an address where the lowered kernel's wrapped it to 32 bits, which was first put at 4 to 5%
of a system call. It was more, and most of it was not the mask.

### Measured beside a reference loop

The comparisons above are medians of runs taken in turns, on a host whose timings "vary by a tenth from run to
run and by more within minutes". Looked at closer, a virtual machine of this kind does three things to a loop of
system calls, each larger than the difference looked for:

- **The host's CPU is a quarter faster for some seconds now and then** (1.28 times: a loop of pure arithmetic
  takes 61 ms or 75 ms). Every time measured moves with it, from one round of a loop to the next.
- **What the host's other tenants do** takes the CPU's caches and the other hardware thread of its core: `stat`
  took 290 ns, then 470 to 590 ns for seconds, while a loop of arithmetic that waits for one multiplication after
  another slowed down by a tenth.
- **Free page reporting**: what the guest frees is given back to the host every two seconds and found again page
  by page. A `stat` took 250 to 550 ns from round to round with it, and 314 to 318 ns without
  (`--no-free-page-reporting`).

`eng/a64x/bench/os/sysr.c` therefore times every round of a system call's loop between two runs of a reference
loop in the same process: the guest's own work and no system call, made so that the host's CPU is as busy with it
as with a kernel's code (four chains that do not wait for each other, loads from 256 KiB, a branch that depends on
the data), which the first two show in. `abr.py` boots the builds in turns, without free page reporting, and
keeps the rounds whose reference loop ran at the host's usual speed (within 2% of where most of a run's rounds
are); a round is its time as a multiple of its loop, a boot the median of its rounds, a build the median of its
boots. On a host that is disturbed half of the time, half of the rounds count, and the boots of one build then
agree within 1 to 2% (`stat`: 275 to 279 ns in five boots), where the plain medians of the same boots were 280 to
460 ns.

### What it cost

The commit before the memory64 kernel, that commit and the changes below, each with its own kernel and saved
assemblies, eight boots of each in turns (30 rounds a mode; ns at the host's usual speed, where the reference loop
takes 15.0 ns; one x64 host, .NET 11.0.1):

| | Lowered kernel | memory64 kernel | Now | memory64 by lowered | Now by lowered |
|---|---|---|---|---|---|
| `getppid` | 83.0 | 82.9 | 82.4 | 1.00 | 0.99 |
| `read` of a byte of /dev/zero | 112.8 | 112.9 | 112.3 | 1.00 | 1.00 |
| `write` of a byte to /dev/null | 98.6 | 98.4 | 96.8 | 1.00 | 0.98 |
| `stat` | 277.2 | 319.7 | 293.9 | 1.15 | 1.06 |
| `open` and `close` | 447.5 | 486.2 | 466.7 | 1.09 | 1.04 |
| A byte into a pipe and out, one process | 303.5 | 314.2 | 308.9 | 1.04 | 1.02 |
| `sched_yield` | 162.7 | 167.4 | 160.5 | 1.03 | 0.99 |
| `mmap` and `munmap` | 992.5 | 1,142 | 1,063 | 1.15 | 1.07 |
| A signal to oneself, handled | 639.7 | 709.0 | 675.3 | 1.11 | 1.06 |
| A byte to another process and back | 5,340 | 5,485 | 5,408 | 1.03 | 1.01 |
| `fork`, exit, `wait` | 31,945 | 33,478 | 33,186 | 1.05 | 1.04 |

(A page's first write is the host's own fault under it, 0.85 to 0.9 µs in some boots and 1.0 µs in the others
on every one of the three.)

The way into the kernel and out of it is the engine's and the host's, and did not change; the calls that are the
kernel's own code took up to a seventh longer.

### Where it went

By variants of the compiler on the one memory64 kernel (an experiment's switches, not in the repository), five to
six boots of each in turns, `stat` as the example: 314.8 ns masked; 300.6 with `memory.fill` and `memory.copy`
inlined; 288.3 with the constants of addresses left to their accesses as well; and with the addresses wrapped to
32 bits as the lowered kernel's are, 281.9 and 275.4, for the lowered kernel's 277.6.

- **`memory.fill` and `memory.copy` as calls**: 4.5% of `stat`, 2 to 2.5% of `sched_yield`, a signal and `fork`.
  In a profile (`perf record -e cpu-clock`) the memory64 kernel's `stat` had `WasmOps.MemoryFill64` and the
  runtime's `SpanHelpers.Fill` at 1.2% of all samples where the lowered kernel's had neither: `vfs_getattr_nosec`
  clears 188 bytes, `filename_lookup` 224, the system call itself 192 and 88, and each was a call of the general
  loop where the lowered kernel's code had three vector stores. Nothing in the kernel differed for it: the JIT
  inlines the 32-bit memory's helper by its own estimate and not the memory64's.
- **Constants under the mask**: 4% of `stat` and `open`, 3% of `sched_yield`, 7% of `mmap`. A field's offset is an
  add before the load in this kernel's code, not the load's offset (the kernel is compiled with wrapping pointer
  arithmetic), so every field of a structure had a mask of its own, and so had every variable at a constant
  address.
- **The mask of a pointer**, which is what is left: 4 to 7% of `stat`, `open`, `mmap` and a signal.
- Not in it: the table64 (an indirect call's index is compared as 64 bits), and what `wasm-opt` makes of the kernel
  without the lowering. The memory64 kernel compiled with wrapped addresses and inlined fills is the lowered
  kernel's speed.

What was changed, and why the second change is exact for a kernel, is in architecture.md (Guarded memory). The
kernel's file is the same; its saved assemblies are compiled again.

### The Native AOT executable

The released executables have the same saved assemblies compiled ahead, with a profile
(`eng/aot-pgo.mibc`). The three commits published so (`dotnet publish -r linux-x64 -p:RulidotAot=true`, each with
its own profile), six boots of each in turns (the reference loop 14.8 ns):

| | Lowered kernel | memory64 kernel | Now | memory64 by lowered | Now by lowered |
|---|---|---|---|---|---|
| `getppid` | 81.8 | 82.3 | 82.2 | 1.01 | 1.00 |
| `read` of a byte of /dev/zero | 110.5 | 112.5 | 110.0 | 1.02 | 1.00 |
| `write` of a byte to /dev/null | 97.0 | 98.8 | 97.4 | 1.02 | 1.00 |
| `stat` | 248.2 | 283.8 | 256.1 | 1.14 | 1.03 |
| `open` and `close` | 409.1 | 443.3 | 426.2 | 1.08 | 1.04 |
| A byte into a pipe and out, one process | 276.5 | 291.7 | 282.5 | 1.06 | 1.02 |
| `sched_yield` | 149.5 | 165.2 | 154.5 | 1.10 | 1.03 |
| `mmap` and `munmap` | 923.9 | 1,013 | 970.7 | 1.10 | 1.05 |
| A signal to oneself, handled | 548.6 | 605.4 | 589.5 | 1.10 | 1.07 |
| A byte to another process and back | 4,890 | 5,034 | 5,032 | 1.03 | 1.03 |
| `fork`, exit, `wait` | 31,995 | 32,869 | 32,652 | 1.03 | 1.02 |
| A page's first write (a fault) | 975.1 | 992.8 | 981.0 | 1.02 | 1.01 |

The memory64 kernel cost there what it cost the JIT's code, and the changes take off as much. Without the profile
(`-p:RulidotAotPgo=false`), five boots: `stat` 276.3, 321.4 and 294.6 ns, `open` 439.2, 489.1 and 470.0,
`mmap` 989.1, 1,144 and 1,064, a signal 682.1, 696.1 and 678.1 (the profile is a fifth of a signal, and less of
the others).

This compiler inlined the memory64's fills and copies already, by its profile, where the JIT did not. What it
showed is how a helper's failure has to be written. The first form of the inlined helpers called a method for it
that does nothing but throw (`void`, not to be inlined): the block of the call is not known to end there, so
what the function has in registers is kept across it. Under the JIT that was a few moves. In the Native AOT
executable with its profile a signal took 23% longer than on the memory64 kernel as it was (841.7 ns for 685.7,
in every boot; the host was slower for these runs, its reference loop at 17.0 ns), and only there: 3% without
the profile, and nothing with either change alone (668.5 ns with the constants alone, 698.0 with the helpers
alone). All of it was in `kw_user_addr`, which walks the page table for
each user address the kernel accesses, where `arch_do_signal_or_restart` calls it to write the signal's frame:
9,849 samples for 6,421 in a profile (`perf record -e cpu-clock`), on the loads of the walk, in a function
whose machine code was the same in both, called 33 times a signal in both (counted with a debugger's
breakpoints), with nothing else in the profile changed. What differed was the caller: its frame was 0x178 bytes
for 0x118, with the values kept across the four calls that never return. Moving every thread's stack (a
preloaded library with a block in the static TLS, 64 to 3,072 bytes) changed nothing, nor did 4 KiB pages for the
guest's memory (`RULIDOT_HUGEPAGES=0`); what the caller's code does to the callee's loads was not found. With
the trap thrown in place, as generated code throws its own (`throw WasmOps.BulkOutOfBounds(...)`), the
executable's signal is the memory64 kernel's less 3%, and the JIT's code gained as well (`stat` 282.8 ns for
292.5, `mmap` 1,068 for 1,090, a signal 667.8 for 682.6, six boots).

## Reproducing

```bash
eng/a64x/bench/os/build.sh              # osb, the least program, vex-mix: gcc-aarch64-linux-gnu, libc6-dev-arm64-cross
B=eng/a64x/bench/os/out
dotnet run --project src/Rulidot.Cli -c Release -- --distro none --no-net --mount $B:/b:ro \
  --exec 'cp /b/osb.a64 /tmp/osb; cp /b/true.a64 /tmp/true; sh /b/run-osb.sh /tmp/osb /tmp/true; sh /b/shell-loops.sh 1500'
dotnet run --project src/Rulidot.Cli -c Release -- --distro debian --mem 1024 --no-net --mount $B:/b:ro \
  --exec 'bash /b/deb-loops.sh 500'
$B/vex-mix                              # the SSE and AVX transition, on the host
dotnet run eng/a64x/bench/os/unwind.cs -c Release    # an exception through N frames
```

`--cpu-engine il` and `interpreter` for the other kinds of the engine; `-v` for the engine's counters. Two
builds in turns: `BASE=<a build's directory> NEW=<another's> python3 eng/a64x/bench/os/ab.py 7 '<the guest's
command>' [-- <options of the CLI>]`. System calls by rounds beside a reference loop (The memory64 kernel's system
calls): `BASE=... NEW=... python3 eng/a64x/bench/os/abr.py 6 30 ['stat:120000 open:60000']`, with `BUILDS` and
`NAME_ENV` as for `ab.py` and `DUMP=FILE.json` to keep the rounds (`abr.py FILE.json` makes the table of them again).
A build's directory may also be one of a Native AOT executable (`dotnet publish src/Rulidot.Cli -c Release -r
linux-x64 -p:RulidotAot=true -o DIRECTORY`; `-p:StripSymbols=false` for `perf` and `objdump` to name its functions). The other workloads so: `BENCH=eng/a64x/bench ... ab.py 6 'sh
/b/node/node-bench.sh /node' -- --distro debian --mem 2048 --mount <node-v22.12.0-linux-arm64>:/node:ro`, and
`'sh /b/sdk-bench.sh /sdk /tmp/w'` with `--mount artifacts/guest-sdk:/sdk:ro` (`eng/fetch-guest-sdk.sh`).

Upstream: `npm install unkernel@0.3.0-261207-8a09fc1 node@24`, then `node_modules/.bin/node
node_modules/unkernel/dist/cli.mjs --distro none --no-net --mount $B:/b:ro --input-delay 3 --input '<the
command>; poweroff -f\n'`. QEMU: `qemu-system-aarch64 -M virt -cpu neoverse-n1 -accel tcg,thread=single -smp 1 -m
1024 -nographic -nic none -kernel vmlinuz-virt -initrd <an initramfs with busybox, the programs and an init that
runs them>` (Alpine's `netboot/vmlinuz-virt` for aarch64).

A profile: `DOTNET_PerfMapEnabled=1 DOTNET_EnableWriteXorExecute=0 perf record -F 2000 -e cpu-clock -g -- dotnet
src/Rulidot.Cli/bin/Release/net10.0/Rulidot.Cli.dll ...`, and `perf script -F comm,time,ip,sym,dso`, of which the
threads named `kernel ...` are those that run the kernel and the guest.

# The kernel and its source

| File | What | License |
|---|---|---|
| `unkernel.wasm` | Linux with the `rulidot_cpu`, `rulidot_input` and `rulidot_net` imports, base initramfs, command line, disk template and SMP patch. See [the manifest](../upstream/manifest.json) and the build provenance below. | GPL-2.0-only |
| `unkernel.cil.dll` | `unkernel.wasm` compiled to CIL by Rulidot's compiler (`eng/kernel-modules`, for a guarded memory, the functions too large for the JIT split), with the CPU, input and network modules in the same assembly (`eng/update-kernel`) | GPL-2.0-only (the CPU's part GPL-2.0-or-later) |
| `unkernel.smp.cil.dll` | The SMP kernel that `unkernel.wasm` carries as a patch (its custom section `unkernel.kernel.smp.kwpatch`, applied by `KernelPatch`), compiled to CIL the same way | GPL-2.0-only |
| `cpu/` | The AArch64 CPU engine built into both saved kernels and available as `Rulidot.Kernel.Cpu.dll` for startup compilation. | GPL-2.0-or-later |
| `patches/` | Rulidot's changes to unkernel's sources, as patches to the pinned commit: the contract with the kernel's CPU (the size of a CPU's block, and what the kernel and its CPU tell each other of code and of the clock), and patches added to unkernel's Linux series (rlcdev, free page reporting, the vDSO, the TCP relay, input, Ethernet) | GPL-2.0-or-later, as the file of unkernel it changes; a patch for Linux GPL-2.0-only, as Linux |
| `modules/`, `samples/` | Standard evdev and Ethernet drivers, C# module API and example library for Linux initialization and procfs, linked by [the module linker](../eng/kernel-modules/) ([instructions](../docs/kernel-modules.md)) | GPL-2.0-only |
| `COPYING` | The text of the GNU General Public License, version 2 | |

The binaries are covered by the GNU General Public License, version 2 ([COPYING](COPYING)). See
[../THIRD-PARTY.md](../THIRD-PARTY.md) for what they contain.

## The kernel's CPU (`cpu/`)

Rulidot implements the Linux CPU contract in [KernelCpu](cpu/KernelCpu.cs). The engine translates
AArch64 guest code to the host's machine code or CIL and has its own interpreter. It was written
from the architecture specification and the upstream interface. It contains no upstream kwemu code.
See [the engine documentation](../docs/guest-cpu-engine.md).

[The module linker](../eng/kernel-modules/) connects Linux to `rulidot_cpu`. Both saved kernels
call `KernelCpu.Seat` directly. Each CPU has its own instance and attaches the machine's memory.
The host sends options and receives reports through a shared page. The exports are
`rulidot_cpu_words`, `rulidot_cpu_option`, `rulidot_cpu_text` and `rulidot_cpu_close`.
The host can also compile the Wasm at startup using the same module beside the application.

## Input (`modules/Input/`)

[RulidotInputDriver](modules/Input/RulidotInputDriver.cs) provides the keyboard, relative mouse and absolute pointer.
[InputImports](modules/Input/InputImports.cs) connects the managed driver to Linux. The saved
assemblies include both. Startup compilation uses `Rulidot.Kernel.Modules.dll`.
See [the module API](../docs/kernel-modules.md) for device configuration and replacement.

## Ethernet (`modules/Net/`)

[RulidotNetDriver](modules/Net/RulidotNetDriver.cs) owns device setup, interrupts, NAPI polling and TX.
[Linux](modules/Net/Linux.cs) binds calls to the current CPU's Linux instance.
[NetHost](modules/Net/NetHost.cs) binds the machine's network operations on CPU 0.
Both drivers ship in `Rulidot.Kernel.Modules.dll` for startup compilation.

## Provenance of build 750bbf18ec55

Both kernels were built from Linux 7.3.8 by `eng/build-kernel.sh` at Rulidot commit
`1fee8686bf4c`. Both include the in-kernel TCP relay. The Linux link used the generated CPU archives for UP and SMP.
The module linker added CPU, input and network control exports to each lowered kernel before the upstream
bundler computed the SMP patch. The initramfs, command line and disk template came
from the pinned upstream release bundle. Rulidot adjusted the X.Org identifiers as
described below.

## What is changed of upstream (`patches/`)

In the contract's header, `0001` makes a CPU's block (`KW_CPU_SIZE`, which the kernel reserves in its
memory for each CPU) one page where upstream has 9 MiB. kwemu keeps its TLBs, its decoded blocks and its JIT's
tables there; this kernel's CPU keeps its own outside the kernel's memory and uses 144 bytes of the block (the
public fields of `struct kw_cpu`, and the optional parts of the instruction set that the kernel left on, for a
snapshot). The guest has the 9 MiB again, for each CPU.

And `0007` adds a driver to Linux: rlcdev, the guest's side of managed devices
([../docs/managed-devices.md](../docs/managed-devices.md)): character devices that the host names and whose file
operations its C# code answers. It adds a patch to unkernel's Linux series (`kernel/patches/linux/`, after
`kw_defconfig`) with the driver (`drivers/char/rlcdev.c`), its wire format (`include/uapi/linux/virtio_rlcdev.h`)
and `CONFIG_RLCDEV=y`. The device is a virtio device of a private ID on kwvirtio; a host that does not offer it
gets the kernel it had.

And `0008` turns on Linux's free page reporting: `CONFIG_VIRTIO_BALLOON=y` in `kw_defconfig` (which selects
`CONFIG_PAGE_REPORTING`), by a patch to unkernel's Linux series after rlcdev's. The stock `virtio_balloon` driver
then tells a host that offers a balloon over kwvirtio which blocks of pages are free, and Rulidot's host gives their
memory back to the operating system ([../docs/architecture.md](../docs/architecture.md), Free page reporting); a
host that does not offer it gets the kernel it had.

And `0009` is version 5 of the contract with the kernel's CPU (`KW_ABI_VERSION`), in the header and in a patch added
to unkernel's Linux series (`arch/wasm`). A CPU that translates guest code may run what it made of a page's code only
while the page holds that code, and upstream's kernel has one word for "I wrote code myself": a flush of the mapping,
which it also makes for every page a fault maps, since a page that it freed and gave other contents arrives so. The
CPU then compared every page of code with what it had made of it in every new process, and all of them after every
fork. Now the kernel says which pages hold other contents: `kw_flush_icache(cpu, phys, size)`. It keeps a flag for
the folios the CPU has been told of, as arm64's kernel does for its instruction cache (`PG_dcache_clean`, which is
`PG_arch_1`: clear in a page that is allocated, cleared by `flush_dcache_folio()` where the kernel writes into a
folio users may map), and tells a folio without it when `set_ptes()` maps it for a user to execute; ptrace's writes
into code tell their page. A flush speaks of mappings alone, `update_mmu_cache_range()` calls nothing, and the CPU
may set the accessed and dirty bits of an entry that allows the access it makes, where it raised a fault for the
kernel to set them ([../docs/process-start-performance.md](../docs/process-start-performance.md), The kernel says
which pages hold other code).

And `0010` is version 6 of the contract, with a vDSO for the guest, again in the header and in a patch added to
unkernel's Linux series. Upstream's user mode has no vDSO: the counter that the guest's code can read
(`CNTVCT_EL0`) counts kwemu's instructions, which is no clock, so every `clock_gettime()` of a C library is a system
call. This kernel's CPU can make that counter the kernel's own monotonic clock, which it is told by the kernel's
host, and says so: `kw_counter_is_clock(cpu)`. The kernel then gives every process arm64's vDSO, Linux's generic one
(`lib/vdso`: `__kernel_clock_gettime`, `__kernel_gettimeofday` and `__kernel_clock_getres` of the version
`LINUX_2.6.39`, which musl and glibc look up), with the pages of its data before it (`[vvar]`, `[vdso]`,
`AT_SYSINFO_EHDR`), and has it read the time from the counter; where the CPU says that its counter is no clock,
the vDSO's functions make the system call themselves. The vDSO is the guest's code: AArch64, in a kernel that is
Wasm. `arch/wasm/kernel/vdso` builds it with the same clang called for `aarch64-linux-gnu`, as `arch/arm64` builds
its 32-bit vDSO with a second compiler, from the kernel's own headers, and the image is data of the kernel that is
copied into pages at boot. `kw.vdso=0` on the kernel's command line leaves it out, to compare
([../docs/guest-cpu-engine.md](../docs/guest-cpu-engine.md), The guest's clocks without a system call).

And `0011` is version 7 of the contract, with the kernel's CRC-32C computed by its CPU, in the header and in a
patch added to unkernel's Linux series. The kernel is Wasm without SIMD and without an instruction for a CRC, so
Linux's `crc32c()` was the generic one there, a table and a byte at a time, and ext4 and its journal compute it over
every block of metadata they read or write: from a fifth to two thirds of the kernel's time where a file system
is busy with files. Every architecture that has such an instruction gives it to Linux by the same hook (`CONFIG_CRC32_ARCH` and
`lib/crc/<arch>/crc32.h`; arm64's uses the CRC32C instructions of its CPU), and `arch/wasm` now does too: `crc32c()`
of 16 bytes or more is `kw_crc32c(crc, p, len)`, which the CPU answers with the CRC32C instructions of the host's
processor. Shorter ones are the table's, where the way out of the kernel's code would cost more than the bytes, and
the other two CRC-32s (`crc32_le()`, `crc32_be()`) stay the generic ones, since nothing that was measured computes
them much ([../docs/guest-cpu-engine.md](../docs/guest-cpu-engine.md), The kernel's CRC-32C).

And `0012` gives the kernel its memory barriers again, by a patch added to unkernel's Linux series. They were
`__atomic_thread_fence()`, which is `atomic.fence` in Wasm, and upstream's build lowers the kernel to a 32-bit
memory with `wasm-opt -O2` (as this one optimizes the kernel with it, without the lowering), whose optimizer takes
every `atomic.fence` out: the kernel for several CPUs had 6,869
before the lowering and none after it. `smp_mb()` then did nothing on any host, and on a host that does not order
stores (arm64) `smp_wmb()` and `smp_rmb()` did nothing either, so a seqcount's reader could see new data under the
old count: on four CPUs of a Mac a clock that the guest reads from the vDSO went back by a tick's 10 ms now and
then. A barrier is now an atomic read-modify-write of a word of the stack, as x86's is a locked operation there:
the optimizer keeps it, and it is a full barrier on every host (`Interlocked.Or` in the kernel's CIL). The kernel
for one CPU is built without atomics and has nothing for it, as before.

Rulidot's CPU implements the latest version of this contract.

`0013` adds a TCP relay to the Linux series (`net/vmw_vsock/kwrelay.c`, `CONFIG_KWVSOCK_RELAY=y`). When
kwvsock has a host, the relay listens on vsock port 1017. Only the host (CID 2) may request a connection to
`127.0.0.1` in the guest's initial network namespace. Each vsock stream carries `RLT1` and a TCP port, then the
reply (zero or a positive Linux errno), then the TCP data in both directions. The port and reply are little-endian
32-bit words. A work item wakes on either socket and buffers up to 64 KiB per direction, as kwtty does: a page at a
time made every loopback segment and every vsock packet of a bulk transfer 4 KiB, and the relay slower than kwtty. A half-close leaves
the other direction open. Once the host closes both directions, the relay gives a stalled TCP receiver up to
eight seconds to drain the remaining data. The Wasm export `kw_tcp_relay_v1` identifies kernels that support this
protocol so the host can still use kwtty with older kernels.

`0014` replaces the upstream Linux patch for `kwinput.c` by Pooya Parsa.
It selects `CONFIG_INPUT_RULIDOT` in the Wasm defconfig and builds
`drivers/input/rulidot_input.c`. That file owns the Linux
objects and exposes typed operations to the C# input module. Device configuration,
registration, the open mask transitions and interrupt processing are in C#.
The host wire protocol and IRQ number stay unchanged. The standard driver uses
`Rulidot` device names and `rulidot-input/inputN` physical paths.

`0015` replaces the upstream Linux patch for `kwnet.c` by Pooya Parsa.
The Wasm defconfig selects `CONFIG_RULIDOT_NET` and builds `drivers/net/rulidot_net.c`.
Linux keeps the netdev, NAPI and skb structures and supplies the scatter/gather
array address to the linked driver. The driver calls the host through typed
delegates for batch RX and scatter/gather TX. IRQ 2 is unchanged.

`0016` lets the kernel have more than 16 GiB. The kernel as upstream builds it is a wasm64 module, whose memory
is a memory64 (and whose table is a table64); upstream lowers it to a 32-bit memory and table for the engines
without memory64, and this repository runs it as it is built, since only a memory64 can be larger than 4 GiB (see
Building). Upstream's linker wrapper (`kernel/tools/fake-llvm`) gives a wasm64 module's memory a maximum of 16 GiB,
the usual limit of a JavaScript engine; the patch makes it 1 TiB. The maximum is all it changes: the kernel takes the
memory's size for its RAM, and Rulidot's host gives it the memory a machine is given.

Until the kernel was built without kwemu, `patches/` held six changes to kwemu itself (a larger nursery and block
table, a later compile threshold, the interpreter's loop apart from its cold paths, a larger exec TLB, the next
block read ahead, shared data-TLB lookups in compiled code). They went with kwemu; the repository's history has
them, and [../docs/dotnet-guest-performance.md](../docs/dotnet-guest-performance.md) what each was measured to
give. Upstream's own kernel, which has kwemu in it, does not run on Rulidot's host any more: the host serves no
JIT of kwemu's.

## Corresponding source

The complete corresponding source of `unkernel.wasm` is:

- **unkernel** at the commit `kernel.commit` of [../upstream/manifest.json](../upstream/manifest.json):
  <https://github.com/pithings/unkernel>. It holds unkernel's patches to Linux (`kernel/patches/linux`), the
  contract with the kernel's CPU (`include/kw_emu.h`), the patched toolchain (`kernel/patches/llvm`,
  `kernel/tools`) and the scripts that build the kernel (`kernel/build.sh`). (kwemu, in its `src/`, is no part of
  this kernel.)
- [Rulidot's patches](patches/), [the CPU ABI generator and module linker](../eng/kernel-modules/),
  [the CPU module](cpu/), [the input and Ethernet modules](modules/) and [the build script](../eng/build-kernel.sh).
- **Linux** 7.3.8, the stable release from <https://www.kernel.org/>, to which unkernel's patches apply.
- For the base initramfs, command line and data disk template from `dist/unkernel.wasm`
  of the pinned npm package `unkernel`, see **unkernel** at
  that release's commit (`release.commit`; the guest tools and the base initramfs are in `guest/`), and **BusyBox**
  1.37.0 as packaged by Alpine Linux (`busybox-static`, pinned in unkernel's `guest/base/pins.sh`):
  <https://busybox.net/> and Alpine's [aports](https://gitlab.alpinelinux.org/alpine/aports/-/tree/master/main/busybox).

During bundling, `eng/build-kernel.sh` changes only the three X.Org device identifiers
in the initramfs file `kw/layer/etc/X11/xorg.conf.d/20-kw-input.conf`. The evdev paths,
command line and data disk template are unchanged.

The corresponding source of `unkernel.cil.dll` and `unkernel.smp.cil.dll` is the source of `unkernel.wasm` above
together with this repository at the same commit: they are built from `unkernel.wasm` (the SMP kernel is the same
source tree built with `CONFIG_SMP`, carried in the file as a patch) by `src/Rulidot.Runtime` and
`src/Rulidot.Host` (`KernelPatch`) with `eng/update-kernel.sh` (or `eng/update-kernel.ps1`).

## Building

The Linux source build requires the .NET 10 SDK. `eng/build-kernel.sh` checks out
`kernel.commit`, applies `patches/*.patch` and generates the Linux CPU imports from
`include/kw_emu.h`. Clang compiles this code into UP and SMP archives. The upstream
`KWEMU` and `KWEMU_SMP` variables select those archives for `kernel/build.sh kernel` and
`kernel/build.sh smp`. The script takes the `vmlinux` of each build, the wasm64 module whose memory is a memory64
and whose table is a table64, and optimizes it with Binaryen's `wasm-opt -g -O2` as upstream's lowering to a 32-bit
memory and table does (`vmlinux32.wasm`, which upstream's script makes too and which is not used), without the
lowering: the kernel can have more than 4 GiB of memory. The linker adds the CPU, input and network control exports
to both before upstream's `kernel/tools/bundle.mjs` generates the SMP patch. The script records the
bundle hash and Linux banner in the manifest.

The other prerequisites are clang 21 or later, lld and the LLVM tools, cmake, ninja, gcc, make,
flex, bison, bc, m4, perl, python3, git, curl and Node.js. Clang must
have the AArch64 target as well as the WebAssembly one, and `ld.lld` beside it or on the path, for the vDSO
(LLVM's release binaries and the distributions' packages do). The first run
builds unkernel's patched wasm-ld, about 20 minutes on 4 cores; a run after that takes a few minutes.

The committed build used Clang 22.1.8 from [LLVM's Ubuntu 24.04 packages](https://apt.llvm.org/)
and Binaryen 133. Its `wasm-ld` was built by the default toolchain build, which compiles LLVM from
source: `lld` at `llvmorg-22.1.8` with all three patches in unkernel's `kernel/patches/llvm/`. Different compiler or linker version strings change the Linux banner and the
bundle hash even when the kernel sources are the same.

Fresh builds derive a common build number for UP and SMP from the upstream commit,
Rulidot patches, Linux patch series, wasm-ld patches, compiler version, generated imports,
module linker sources and the C# sources under `modules/`.

The kernel's release (`uname -r`, and the banner's `Linux version ...`) names the commit of this repository the
kernel was built from, where upstream's has a `+`: `7.3.8-rulidot-g<12 hex digits of the commit>`, with `-dirty`
when `patches/`, `modules/`, `eng/kernel-modules` or `eng/build-kernel.sh` differ from that commit. It does not name Rulidot's
version, which is decided when a release is made, after the kernel was built, and which a kernel outlives. So a
build of the same sources at another commit of this repository differs from the committed file in that string. `LOCALVERSION` in the environment takes precedence (empty for `7.3.8` alone).

## Updating

1. For a newer upstream (Linux, its patches, the contract): set `kernel.commit` in `upstream/manifest.json`. A
   contract of another version (`KW_ABI_VERSION`) is one that `cpu/` must answer first (`KernelCpu.AbiVersion`).
   When the patch of `patches/` no longer applies, apply it by hand in a checkout of that commit and export it
   again (`git format-patch`).
2. For a newer upstream release (the base initramfs and the distro images that go with it): set `release` in the
   manifest (npm version, commit, hashes) and `DistroImages.DefaultReleaseUrl`, and update the versions above and in
   [../THIRD-PARTY.md](../THIRD-PARTY.md).
3. Run `eng/build-kernel.sh`, then `eng/update-kernel.sh` (or `eng/update-kernel.ps1`), which saves
   `unkernel.cil.dll` and `unkernel.smp.cil.dll` again, and makes the profile of the Native AOT executables of
   them (`../eng/aot-pgo.mibc`) again.
4. Commit `kernel/`, `eng/aot-pgo.mibc` and `upstream/manifest.json`.

`unkernel.cil.dll` and `unkernel.smp.cil.dll` are tied to the source of `src/Rulidot.Runtime`: after any change to
it, the files are stale and Rulidot compiles the kernel at start-up as it would without them (the integration tests
`TheRepositorysKernelAssemblyIsCurrent` and `TheRepositorysSmpKernelAssemblyIsCurrent` report that as skipped). Save
them again with `eng/update-kernel` when they should be current, typically for a release, rather than with every
change: each version stays in the history.

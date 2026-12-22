# Built-in C# kernel modules

The standard Rulidot kernel includes the AArch64 CPU engine and Linux input and Ethernet
drivers written in C#. The CPU keeps its dedicated call path. A library can use the public module API to
replace the input driver, run Linux initialization callbacks or register read-only procfs files.
Modules share per-CPU setup, memory attachment and shutdown. The guest needs no .NET installation.

The set of modules is fixed at build time. There is no `insmod` interface for DLLs or Linux
`.ko` files. A module runs with the privileges of the **host process**. Build only trusted code.

## Run the standard kernel

From the repository root with the .NET 10 SDK and runtime, run

```sh
dotnet run --project src/Rulidot.Cli -c Release -- \
  --cpus 2 --distro none --exec 'nproc; uname -m; uname -v'
```

Expect `2`, `aarch64` and the Linux build number. Use `--cpus 1` for the uniprocessor kernel.
Add `--cpu-engine interpreter` before `--exec` to disable translation of guest instructions into
host code. The shipped assemblies already contain all three modules. Setting
`LinuxMachineOptions.UseKernelAssembly = false` compiles Wasm at startup and uses
`Rulidot.Kernel.Cpu.dll` and `Rulidot.Kernel.Modules.dll` beside the application.

`eng/update-kernel.sh` and `eng/update-kernel.ps1` refresh the checked-in assemblies and
Native AOT profile. To build a separate pair for local tests, run

```sh
dotnet tool restore
dotnet run --project eng/kernel-modules -c Release -- --standard
dotnet run --project src/Rulidot.Cli -c Release -p:RulidotKernelModules=standard -- \
  --kernel artifacts/kernel-modules/standard/unkernel --cpus 2 --distro none --exec 'nproc; uname -m'
```

The old `--cpu-only` option and `RulidotKernelModules=cpu-only` still work with their original
output directory. They also include the standard input and network drivers.

## Use Ethernet

Set `LinuxMachineOptions.Network` to a `NetStack` or another `INetworkDevice` to
create `eth0`. Without a host device, the driver leaves the interface absent.
The guest IRQ is named `rulidot-net`. The initial MTU can be set with
`rulidot_net.mtu=` on the Linux command line.

The shared API, including `IInputDriver`, remains in `Rulidot.Kernel.Modules`.
The built-in implementations live in the `Input` and `Net` subnamespaces of
that assembly. [RulidotNetDriver](../kernel/modules/Net/RulidotNetDriver.cs) handles
registration, interface lifecycle, NAPI, packet ordering and delivery.
[Linux bindings](../kernel/patches/0015-kernel-managed-net.patch) provide
access to Linux structures, macros and callbacks. Driver state lives in
Linux memory and survives snapshot restore. The host reattaches the network
device, with fresh connections. See [the packet path](architecture.md#network-rulidot-net)
and [the loopback measurements](../eng/network/README.md).

### Prototype for direct host services

Linux calls `rulidot_net.Poll`, `Transmit` and `Drain` as before. The driver has
two sets of delegates, each bound to one running instance.

| Binding | Target | Examples |
|---|---|---|
| `BindExports` | This CPU's Linux instance | Allocate an skb, submit it to GRO, map a fragment |
| `BindHostServices` | This machine's network device on CPU 0 | Read the MAC, detach an RX batch, send a frame |

Each machine has its own [KernelHostServices](../src/Rulidot.Host/KernelHostServices.cs).
During construction, [NetDevice](../src/Rulidot.Host/Networking/NetDevice.cs)
registers its resolver for `rulidot_net` on CPU 0. Other devices can register
their own module and CPU pairs. Duplicate registrations fail at construction.
[KernelHost.StartParts](../src/Rulidot.Host/KernelHost.cs) looks up the exact
pair for each part. For a match, [KernelPart.Start](../src/Rulidot.Host/KernelPart.cs)
invokes the optional `BindHostServices(Func<string, Delegate> resolve)` after
memory attachment. The network resolver exposes only six operations.
[NetHost](../kernel/modules/Net/NetHost.cs) checks
their delegate types at binding time and keeps the typed delegates. The
packet path does no reflection or name lookup. Standard `Func` types work
across the saved kernel's load context and the standalone provider without
adding a reference from either driver to the host assembly.

Each start and restore creates fresh bindings, including when the compiled
kernel is reused. `Close` releases them. Linux passes the vector address
along with each TX or drain callback, so C# needs no private Linux layout.
Secondary CPUs have Linux bindings and can enqueue skbs. Only CPU 0 can
consume batches or send packets through the host.

To try another device, have the device call
`services.Register(module, cpu, resolve)` for each CPU it serves and cache
matching delegates in its provider. A new host operation
requires no Linux change when the driver already has its arguments.
The names and types still form a contract between host and provider.
The prototype checks it at startup. Registration is internal to the host.
The CPU engine keeps its dedicated path.

Use the host, driver and kernel from the same build. The host provides
Ethernet services exclusively through the per-machine registry.

See [the comparison with the Wasm relay](../eng/network/host-services.md).

## Use virtual input

Set `LinuxMachineOptions.EnableInput = true` to offer the virtual devices. By default
`LinuxMachine.Input` is null and Linux registers none. The host application supplies all events.
Console input continues to use the tty. No host keyboard or mouse is captured.

| Device | Open flag | Methods | Values |
|---|---|---|---|
| `Rulidot keyboard` | `KeyboardOpen` | `Key` | Linux key codes 1–255 |
| `Rulidot mouse` | `MouseOpen` | `Move`, `Button`, `Wheel` | Signed relative deltas |
| `Rulidot tablet` | `TabletOpen` | `MoveTo`, `TabletButton`, `TabletWheel` | Normalized coordinates from the top left, mapped to 0–32767 |

The standard driver registers the keyboard, mouse and tablet in that order. Their
physical paths are `rulidot-input/input0`, `rulidot-input/input1` and `rulidot-input/input2`.
The bundled X.Org configuration opens `/dev/input/event0` through `event2` in the same order.
Guest udev rules or scripts matching upstream `kwinput` names or physical paths must
use the new values.

A guest program must open the corresponding evdev device first. For example, on a standard
machine the first device is the keyboard. The following reads a press and release of `KEY_A`,
each followed by `SYN_REPORT`, as four 24-byte AArch64 `input_event` records.

```csharp
using Rulidot;

using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
var token = timeout.Token;
await using var machine = LinuxMachine.Create(new LinuxMachineOptions { EnableInput = true });
await machine.StartAsync(token);
var input = machine.Input!;
var read = machine.ExecuteAsync("dd", ["if=/dev/input/event0", "bs=24", "count=4"],
    cancellationToken: token);
while (!input.KeyboardOpen && !read.IsCompleted) await Task.Delay(5, token);
if (!input.Key(30, true) || !input.Key(30, false)) throw new IOException("Keyboard unavailable");
byte[] records = (await read).StandardOutputBytes;
```

Button codes are `0x110` (left), `0x111` (right) and `0x112` (middle). Positive wheel steps
scroll up. Calls return false when the device is closed or a queue limit prevents delivery.
Use `ReleaseAll()` when a window loses focus. The queue reserves room for releases. Snapshots
preserve the open mask and queued reports, then release held keys and buttons on restore.
Set the same `EnableInput` value on both machines.

## Include the example module

```sh
dotnet tool restore
dotnet run --project eng/kernel-modules -c Release
dotnet run --project src/Rulidot.Cli -c Release -p:RulidotKernelModules=true -- \
  --kernel artifacts/kernel-modules/unkernel --distro none \
  --exec 'cat /proc/rulidot_hello /proc/rulidot_clock'
```

Example output

```text
Hello from a C# kernel module!
monotonic_ns 719930287
```

The [example](../kernel/samples/Example.cs) also logs `Rulidot C# example initialized` once
per boot. Read it with `dmesg` in the guest. The argument to `--kernel` is the base path. Its
saved assemblies, `unkernel.cil.dll` and `unkernel.smp.cil.dll`, each contain the kernel,
selected modules and base initramfs. Use the
default guarded memory and kernel function splitting. Rebuild after changes to the runtime,
kernel, linker, CPU or modules. The files under `kernel/` stay unchanged.

The CLI build property `RulidotKernelModules` skips the stock kernel package and both standalone
providers. On CoreCLR the path selects the kernel, so an ordinary CLI build
can also run either set of assemblies. Omit the property for stock builds and packaging.

## Native AOT

CoreCLR JIT-compiles the saved CIL. Native AOT compiles the modules and kernel ahead of time
with the CLI. On Linux x64 with the [Native AOT prerequisites](https://learn.microsoft.com/dotnet/core/deploying/native-aot/),
publish the standard executable with the checked-in assemblies and profile.

```sh
dotnet publish src/Rulidot.Cli -c Release -r linux-x64 -p:RulidotAot=true \
  -o artifacts/kernel-modules/standard-native
artifacts/kernel-modules/standard-native/Rulidot.Cli --cpus 2 --distro none --exec 'nproc; uname -m'
```

For the separate builds, generate the desired pair of assemblies above before publishing.

```sh
dotnet publish src/Rulidot.Cli -c Release -r linux-x64 -p:RulidotAot=true \
  -p:RulidotKernelModules=standard -p:RulidotAotPgo=false -o artifacts/kernel-modules/standard/native
artifacts/kernel-modules/standard/native/Rulidot.Cli --kernel artifacts/kernel-modules/standard/unkernel \
  --cpus 2 --distro none --exec 'nproc; uname -m'

dotnet publish src/Rulidot.Cli -c Release -r linux-x64 -p:RulidotAot=true \
  -p:RulidotKernelModules=true -p:RulidotAotPgo=false -o artifacts/kernel-modules/native
artifacts/kernel-modules/native/Rulidot.Cli --kernel artifacts/kernel-modules/unkernel \
  --distro none --exec 'cat /proc/rulidot_hello /proc/rulidot_clock'
```

The executable runs only its linked kernels. For an experimental build in the checkout,
specify the matching base path to avoid auto-selecting the stock kernel. If both the executable and the working directory
are outside the checkout and the host finds no other kernel, omit `--kernel`. The CPU engine
can still translate AArch64 user code at runtime independently of .NET's JIT.

## How the CPU is linked

1. [The Linux build](../eng/build-kernel.sh) runs the module linker with `--emit-cpu`.
   [CpuContract](../eng/kernel-modules/CpuContract.cs) reads the patched `include/kw_emu.h`
   and generates an archive input for the twelve Linux CPU operations. Clang checks the C
   declarations. For example, the kernel's `kw_run` calls `rulidot_cpu.Run`.
   The Linux layouts, the ABI version check, the profiler stub and a 4 KiB message page remain.
   The upstream build variables `KWEMU` and `KWEMU_SMP` select the generated archives.
2. After `wasm-opt -O2` has optimized each `vmlinux` (the memory64 kernel, which is not lowered to a 32-bit memory),
   `--link-builtins` runs [KernelLinker](../eng/kernel-modules/KernelLinker.cs) on each kernel. It keeps the
   kernel's memory64 and table64 (a lowered kernel's 32-bit memory and table too). It adds three control calls per built-in module and generates the exports for options,
   reporting and shutdown. [KernelPart](../src/Rulidot.Host/KernelPart.cs) uses these and the
   page address exported by Linux. It serializes access to the page across CPUs and modules.
   The upstream bundler then computes the SMP patch.
3. When saving the kernel, [KernelModule](../eng/kernel-modules/KernelModule.cs) checks
   the Wasm signatures against the public instance methods returned by `Open()`.
   `WasmCompiler.Save` binds the methods via `StaticImports`. UP keeps its state in static
   fields to avoid an extra argument on every kernel call. SMP passes one state object per CPU.
   With `OpenImportProviders` both modes open a fresh `KernelCpu.Seat` per CPU and attach its
   memory. The generated CIL calls
   methods such as `Seat.Run` directly. ILRepack combines the kernel and module implementations.
4. Compiling the Wasm at startup uses the same `KernelCpu.Open()` and `Seat.Imports`. This
   path needs both standalone assemblies. Old Wasm files importing `kw_emu` need relinking.

The standard assemblies keep the pinned kernel's identity and the source hashes of both assemblies. Adding
callback imports shifts Wasm function indices while preserving the original table slots. The custom
kernel identity includes the selected assemblies' hashes. Its Linux build number changes so that
a snapshot from another build cannot silently reuse a different callback table. Recheck symbols
and Wasm layout after a kernel update.

## Link your own library

Create a .NET 10 class library. Reference
[`Rulidot.Kernel.Modules.csproj`](../kernel/modules/Rulidot.Kernel.Modules.csproj). The library
needs no reference to the linker, CPU, host or Linux headers. For example, from the repository root
on Linux, create a library in a temporary directory.

```sh
work=$(mktemp -d)
dotnet new classlib --name GuestInfo --output "$work" -f net10.0
dotnet add "$work/GuestInfo.csproj" reference kernel/modules/Rulidot.Kernel.Modules.csproj
```

Save this as `$work/GuestInfo.cs`.

```csharp
using System;
using System.Globalization;
using Rulidot.Kernel.Modules;

public static class GuestInfoHooks
{
    [KernelInit]
    public static int Start(Span<byte> output, long monotonicNanoseconds)
    {
        ReadOnlySpan<byte> line = "GuestInfo ready"u8;
        line.CopyTo(output);
        return line.Length;
    }

    [ProcFile("rulidot_seconds")]
    public static int Seconds(Span<byte> output, long monotonicNanoseconds)
        => System.Text.Unicode.Utf8.TryWrite(output, CultureInfo.InvariantCulture,
            $"{monotonicNanoseconds / 1_000_000_000}\n", out int written) ? written : -28;
}
```

Build the library and pass its DLL to the linker. With explicit `--module` arguments only the
listed libraries supply optional hooks. The standard input driver stays in use unless a library
declares a replacement. Repeat the argument to combine libraries.
Use a distinct output directory for each configuration.

```sh
dotnet build "$work/GuestInfo.csproj" -c Release
dotnet tool restore
dotnet run --project eng/kernel-modules -c Release -- \
  --module "$work/bin/Release/net10.0/GuestInfo.dll" --output "$work/kernels"
dotnet run --project src/Rulidot.Cli -c Release -- \
  --kernel "$work/kernels/unkernel" --cpus 2 --distro none \
  --exec 'cat /proc/rulidot_seconds; dmesg | grep "GuestInfo ready"'
```

For the experimental Native AOT command above, use the default output directory by omitting
`--output`. This replaces the example kernels in `artifacts/kernel-modules`. Rebuild the
example before running its integration tests. The linker merges the module libraries and the
shared API. Keep module dependencies to the API and .NET framework libraries. Rebuild the
kernels after changing a library.

### Callback contract

- Use one attribute per public static method on a public, non-generic type. The linker checks
  the signature shown above. The time is the guest kernel's `ktime_get()` in nanoseconds.
- Write UTF-8 into the supplied span and return the byte count or a negative Linux errno.
  The bridge clears the buffer before every call. Exceptions and invalid counts become `-EIO`.
- `[KernelInit]` runs during Linux boot after `proc_version_init`, once per machine. It does
  not run again on snapshot restore. Up to 511 bytes become one kernel log message. Omit the
  final newline and embedded NUL bytes. Zero produces no message. A negative return ends the
  initcall before any module files are registered. Linux can continue booting after an error.
- `[ProcFile("name")]` registers a file under `/proc` with mode 0444 and a 512-byte buffer.
  Linux handles partial reads, seeks and copying to user memory. Choose an unused root name
  with up to 255 ASCII letters, digits, dots, underscores or hyphens. Duplicate names within
  the selected libraries, numeric names, `.` and `..` are rejected at link time.
- Keep callbacks short, synchronous and stateless. Linux can repeat reads or issue them
  concurrently on multiple CPUs. The buffer is valid only during the call. The .NET heap
  lives outside snapshots and the kernel assembly can be reused across machines.

[ModuleCatalog](../eng/kernel-modules/ModuleCatalog.cs) discovers hooks in library order, then
by type name and method metadata order. It generates a provider with direct references to the
callbacks. [HookLinker](../eng/kernel-modules/HookLinker.cs) wraps the original initcall,
runs the init hooks and registers the files with `proc_create_single_data`. A fixed format
string passes init messages to `_printk`. Each procfs callback gets a Linux table slot and uses
`seq_write` for the returned bytes. Module code never needs the layout of a Linux structure.

### Replace the input driver

Use the same library project and `--module` command as above. Mark one public class with
`[KernelInput]`. It must implement [IInputDriver](../kernel/modules/InputDriver.cs) and have
a public parameterless constructor. A library may contain just the driver. For example, this
keyboard registers a single key and maps host `KEY_A` to guest `KEY_B`.

```csharp
using Rulidot.Kernel.Modules;

[KernelInput]
public sealed class MyInput : IInputDriver
{
    public void Configure(InputSetup devices)
    {
        var keys = devices.Create(0, "Custom keyboard", "custom/input0", 123, 456);
        keys.Key(48);
    }

    public int Change(int mask, int slot, bool open) => open ? 1 : 0;

    public void Interrupt(InputEvents events)
    {
        while (true)
        {
            var batch = events.Read();
            foreach (var e in batch)
                events.Report(e.Type == 1 && e.Code == 30 ? new InputEvent(e.Slot, e.Type, 48, e.Value) : e);
            if (batch.Length < InputEvents.BatchSize) break;
        }
    }
}
```

The linker selects one driver for both UP and SMP. [RulidotInputDriver](../kernel/modules/Input/RulidotInputDriver.cs)
is the standard implementation. It keeps the device IDs, capabilities and event codes of
unkernel's `kwinput.c` by Pooya Parsa. Linux patch `0014` selects `CONFIG_INPUT_RULIDOT`
and builds `rulidot_input.c`, which owns Linux objects, routes calls to CPU 0 and exports typed operations.
The C# module handles registration, cleanup on failure, the open mask and IRQ 5 processing.
It calls Linux through delegates bound to the current kernel instance.

- `Configure` declares slots 0 (keyboard), 1 (mouse) and 2 (tablet) or a subset. Each name
  and physical path must fit in 63 UTF-8 bytes. Linux registers the devices after setup.
- `Change` receives the current mask, slot and first open or last close. Return the next
  mask with one bit per device the host should accept input for.
- `Interrupt` runs synchronously in interrupt context. Avoid blocking. Read up to 64 host
  records per call, forward synchronization events, and drain until a short batch. The
  span is valid until the next read or the callback returns.
- Keep callbacks stateless. Restore creates a fresh driver and binds it to the restored
  Linux memory. The kernel resumes with the existing devices without calling `Configure`.

## Tests

Run `dotnet test --project tests/Rulidot.Kernel.Modules.Test -c Release` for registration
and buffer checks. The [integration tests](../tests/Rulidot.Test/KernelModuleTests.cs) run the
built-in modules from both the saved assemblies and Wasm. [Input tests](../tests/Rulidot.Test/InputTests.cs)
read real evdev records and exercise snapshot restore. Build the example above to enable the
optional procfs tests. [Ethernet tests](../tests/Rulidot.Test/ManagedNetTests.cs)
exercise interface restart and snapshot restore.

```sh
dotnet test --project tests/Rulidot.Test -c Release -- --filter-class Rulidot.Test.KernelModuleTests --filter-class Rulidot.Test.InputTests --filter-class Rulidot.Test.ManagedNetTests
```

## Startup with the built-in input driver

These runs compare the standard saved kernels before the change (`4982074`) and with the
driver linked (sources at `3d21e62`, build `098b60fe0b43`). Input was disabled, the default.
Each sample ran in a fresh CoreCLR process on Linux x64 with .NET 10.0.16, workstation GC,
tiered PGO disabled, a two-CPU quota, a 256 MiB guest and the base initramfs. The order of
the two builds alternated between pairs. The host file cache was warm. Each series discarded
one warm-up pair. Both times start just before `LinuxMachine.Create`. The first ends when
`StartAsync` returns, the second when the guest finishes `/bin/true`.

| Measurement | Guest CPUs | Pairs | Median ms, before → after | p90 ms, before → after |
|---|---:|---:|---:|---:|
| StartAsync | 1 | 80 | 262 → 260 | 326 → 328 |
| First command | 1 | 80 | 1546 → 1549 | 1692 → 1764 |
| StartAsync | 2 | 15 | 413 → 417 | 483 → 474 |
| First command | 2 | 15 | 2225 → 2267 | 2519 → 2468 |

The median changes were within 2%. The one-CPU first-command p90 rose by 4.3%.
A paired bootstrap over the 80 pairs put the 95% interval for that change at
−2.4% to +12.1%. The timings leave uncertainty about slower starts, especially
with only 15 pairs on SMP. This comparison measures the default startup path.
It does not measure input latency or throughput.

## Startup measurements before the input module

This comparison covers the **standard CPU-only kernels** before the module link (`a9930ab`)
and after restoring static UP state (`4d22e09`). Both revisions run the C# CPU engine.
The test host ran Linux x64 on a Xeon Platinum 8573C with a two-CPU quota, .NET 10.0.16
and Release builds. The guests used 256 MiB, the saved kernels and the base initramfs.
The runs alternated which revision went first and discarded one warm-up pair. The host
file cache was warm. CoreCLR used workstation GC with tiered PGO disabled.

| Measurement | Guest CPUs | Pairs | Median ms, before → after | p90 ms, before → after |
|---|---:|---:|---:|---:|
| CoreCLR first machine | 1 | 20 | 1436.4 → 1445.3 | 1615.9 → 1612.0 |
| CoreCLR first machine | 2 | 20 | 2112.5 → 2108.1 | 2243.8 → 2345.7 |
| CoreCLR repeated boot | 1 | 66 | 176.2 → 168.7 | 279.3 → 215.8 |
| CoreCLR restore after boot | 1 | 360 | 17.1 → 17.3 | 31.8 → 29.8 |
| CoreCLR restore after workload | 1 | 66 | 19.0 → 20.6 | 31.9 → 41.6 |
| Native AOT process | 1 | 80 | 91.8 → 89.6 | 141.3 → 141.4 |
| Native AOT process | 2 | 80 | 345.1 → 324.5 | 847.3 → 885.0 |

CoreCLR times run from `LinuxMachine.Create` through the result of `/bin/true`. Each
first-machine sample starts in a fresh .NET process. Native AOT times include launching
the standalone CLI with `--cpus N --distro none --exec true` and waiting for it to exit.
Each build used its own checked-in Native AOT profile.

With two CPUs, p90 rose by about 4.5% on both runtimes. The 95% paired bootstrap
intervals for the change in p90 were −5.0% to +14.6% for CoreCLR and −3.0% to +11.3%
for Native AOT. The Native AOT median also varied widely (−28.6% to +21.2%). Recheck
on a dedicated host before drawing conclusions about SMP latency.

The repeated boots and post-workload restores used six process pairs with eleven samples
per process after the first boot or restore. The last machine in each process ran
`seq 1 120000 | awk '{sum += $1} END{printf "%.0f\n",sum}'` before taking the snapshot.
The median command time over 36 pairs after warm-up was 650.0 → 560.2 ms. Variation between
processes was high for this workload and the subsequent restores. A separate test took
the snapshot immediately after the first `/bin/true`. Across twelve process pairs with
thirty restores each after warm-up, the median changed by 0.2 ms.

To check first and repeated CoreCLR starts and snapshot restores locally, run

```sh
dotnet run --file eng/start-bench.cs -c Release -- machines --cpus 1 --count 11
dotnet run --file eng/start-bench.cs -c Release -- machines --cpus 2 --count 11
```

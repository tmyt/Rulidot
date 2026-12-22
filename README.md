<!--
  Documentation guideline: Keep README.md concise and focused as a front door
  (overview, highlights, quick start, feature matrix, packages, and links).
  Put detailed option tables, tutorials, and deep dives in docs/:
    - CLI: docs/cli.md | Containers/Aspire/Testcontainers: docs/containers-guide.md
    - Library API: docs/library.md | GUI apps: docs/desktop.md | Dev/Build: docs/development.md
  When updating highlights, quick-start tool commands, or the package list, keep eng/package/README.md in sync.
-->

# Rulidot

**Run Linux — and Dockerless OCI containers — natively on .NET.**  
No Docker. No WSL. No native runtime. No hypervisor required. It runs anywhere .NET runs including Windows, macOS, and Linux.

Rulidot compiles the WebAssembly Linux kernel of [unkernel](https://github.com/pithings/unkernel) straight to CIL on CoreCLR and runs AArch64 Linux user space (Alpine, Debian, BusyBox, or OCI container images) through a custom C# CPU engine (`kernel/cpu`) that translates AArch64 instructions directly to x64/ARM64 machine code — or CIL on any other host.

```text
$ rulidot
[    0.000000] Linux version 7.3.8-rulidot-gf23d7e64f8d0 ...
[    0.377477] kwblk: wda: 3 MiB, ro
[    0.752467] erofs (device wda): mounted with root inode @ nid 128.
Welcome to Alpine Linux v3.24 on unkernel (aarch64)
~ ⇒ uname -a
Linux unkernel 7.3.8-rulidot-gf23d7e64f8d0 #f4f23b1ef649 Thu Dec 10 17:13:54 UTC 2026 aarch64 Linux
```
```text
C:\>dnx rulic run -it --rm busybox uname -a
Linux fb9a1de38536 7.3.8-rulidot-0.1.0-ga3e7a9dc4e16 #7ed72b0b7aa0 Mon Dec 14 05:51:58 UTC 2026 aarch64 GNU/Linux
```

![Chromium (Debian arm64) and foot running as native windows via Rulidot Desktop on Windows](docs/images/desktop-chromium.png)

## Highlights

- **Pure managed .NET** — Boots Linux 7.3 with no Node.js, Wasmtime, Docker daemon, or hypervisor required (optional host hypervisor supported via `--hypervisor`).
- **Fast execution & instant boot** — Custom AArch64-to-x64/ARM64 JIT runs **3–4× faster** than upstream `kwemu` (**~3×** QEMU user-mode on .NET SDK, **5.7×** on Speedometer); in-process VMs boot in **~105–136 ms** and restore from snapshot in **~25–34 ms**.
- **Dockerless Aspire & Testcontainers** — Runs `linux/arm64` OCI containers in template-restored micro-VMs with shared `erofs` layers and a built-in Docker Engine API 1.48 server.
- **Programmable Linux from C#** — Mount Plan 9-style C# file systems, expose C# methods as guest executables, serve custom `/dev/*` devices, forward ports, and snapshot/restore live VMs.
- **SMP & host memory reclamation** — Up to 16 guest CPUs, guarded memory, and `virtio_balloon` free page reporting to return freed memory to the host OS.
- **Real workloads, CLI to GUI** — Runs .NET (CoreCLR, Native AOT, ASP.NET Core, SDK), Node.js, PostgreSQL, Redis, nginx, and Wayland GUI apps (GTK 3, `foot`, Chromium) on Windows, Linux, and macOS. (GUI support is currently experimental.)

## Quick Start

### 1. Boot Linux from the terminal (`rulidot`)

Install as a global .NET tool (requires .NET 10 SDK+; a Native AOT executable with the kernel linked in on Linux x64/Arm64, macOS Apple silicon and Windows x64/Arm64, framework-dependent elsewhere), download a standalone Native AOT binary from [GitHub Releases](https://github.com/mayuki/Rulidot/releases), or run from source:

```bash
dotnet tool install -g Rulidot.Cli
rulidot                                       # interactive Alpine shell (Ctrl-] quits)
rulidot --exec 'cat /etc/os-release; id'      # run a command and exit with its status
rulidot --mount .:/work --exec 'ls -la /work' # mount a host directory (9P over vsock)
```

From a clone of this repository: `dotnet run --project src/Rulidot.Cli -c Release -- --exec 'uname -a'`.  
See the full [CLI Reference](docs/cli.md) for all options, snapshots, and running .NET apps inside the guest.

### 2. Run Containers Without Docker (`rulic`, Aspire & Testcontainers)

#### Docker-like CLI & Engine API Daemon (`rulic`)

```bash
# Run directly without installing (.NET 10+):
dnx rulic -- run --rm -it alpine

# Or install globally:
dotnet tool install -g rulic
rulic run --rm -it alpine
rulic run -d --name cache -p 6379:6379 --health-cmd 'redis-cli ping' redis:7-alpine
rulic exec cache redis-cli ping

# Expose a Docker Engine API 1.48 socket for the standard `docker` CLI:
rulic daemon &
```

#### Bundles — an image as one executable

`rulic bundle` writes an image and Rulidot into a single executable. Run it like a program: its arguments go to the container, and its stdin/stdout and exit code are the container's. Nothing is installed or extracted.

```bash
rulic bundle busybox -o busybox.exe && ./busybox.exe ls -la
rulic bundle nginx:alpine -p 8080:80 -o nginx.exe && ./nginx.exe
./nginx.exe --rulidot --info    # what it runs, its ports and mounts
```

Needs the Native AOT `rulic`; not yet for macOS. Host files and variables a bundle uses are asked for before it runs. See [Bundles](docs/containers-guide.md#bundles-an-image-as-one-executable-rulic-bundle).

#### Aspire — one line, zero Docker

Add `Rulidot.Aspire.Hosting` to your AppHost project and call `UseRulidotContainers()`:

```csharp
var builder = DistributedApplication.CreateBuilder(args);
builder.UseRulidotContainers(); // runs linux/arm64 containers in-process on Rulidot

var cache = builder.AddRedis("cache");
builder.AddContainer("web", "nginx", "alpine")
    .WithHttpEndpoint(targetPort: 80)
    .WithReference(cache)
    .WaitFor(cache);

builder.Build().Run();
```

Set `--Rulidot:Containers:Enabled=false` (or `Rulidot__Containers__Enabled=false`) to switch back to Docker.

#### Testcontainers — add one package, change zero tests

Reference `Rulidot.Testcontainers` from your test project; a generated module initializer starts Rulidot in-process before any test runs:

```xml
<PackageReference Include="Rulidot.Testcontainers" Version="..." />
```

```csharp
await using var postgres = new PostgreSqlBuilder("postgres:17-alpine").Build();
await postgres.StartAsync(); // runs on Rulidot; set RULIDOT_TESTCONTAINERS=false for Docker
```

See [Containers, Aspire & Testcontainers](docs/containers-guide.md) for volumes, networks, `cp`, daemon usage, and the `ContainerEngine` .NET API.

### 3. Embed Linux in .NET (`LinuxMachine`)

```bash
dotnet add package Rulidot
```

```csharp
using Rulidot;
using Rulidot.Host;
using Rulidot.Networking;

string alpine = await DistroImages.FetchAsync("alpine");
using var network = new NetStack(new NetStackOptions { HostLoopback = true });

await using var machine = LinuxMachine.Create(new LinuxMachineOptions
{
    DistroImage = alpine,
    Network = network,
    Commands =
    [
        // Expose a C# method as a guest executable
        new HostCommand("/usr/local/bin/myapp", async ctx =>
        {
            await ctx.Out.WriteLineAsync($"Hello from C#: {string.Join(' ', ctx.Arguments)}");
            return 0;
        }),
    ],
});
await machine.StartAsync();

var result = await machine.ExecuteAsync("sh", ["-c", "myapp world && uname -r"]);
Console.WriteLine(result.StandardOutput);

await using var mount = await machine.MountAsync(".", "/work", readOnly: true);
using var forward = machine.ForwardPort(8080, 80);
```

See [Using Rulidot as a .NET Library](docs/library.md) for streaming processes, managed file systems, managed `/dev/*` devices, snapshots, and tuning.

### 4. Linux GUI Apps (Windows, Linux & macOS) - Experimental

```bash
# Windows, Linux or macOS (Avalonia)
dotnet run --project src/Rulidot.Desktop.Avalonia -c Release -- \
  --run-root "apt-get update && apt-get install -y foot gtk-3-examples" --run foot

# Windows (WPF)
dotnet run --project src/Rulidot.Desktop.Windows -c Release -- \
  --run-root "apt-get update && apt-get install -y foot gtk-3-examples" --run foot
```

Each Linux app window opens as a native window via Rulidot's C# Wayland compositor, with optional host GPU 3D acceleration through `virglrenderer` on Windows. See [Linux GUI Apps](docs/desktop.md).

## Performance

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/perf/benchmark-dark.svg">
  <img alt="Rulidot vs go-linux vs cs-linux on one x64 host: an Alpine container's start-up from the CLI, the .NET SDK's new, restore and build, and Redis SET throughput, each sorted best first" src="docs/perf/benchmark-light.svg">
</picture>

Rulidot, go-linux and cs-linux on the same x64 host with the same `linux/arm64` images: an Alpine container started from the CLI, the .NET SDK creating and building a console app, and Redis's SET throughput. Each is a single run; every number measured, the method, and the script that draws this chart are in [docs/perf](docs/perf/README.md).

## Feature Matrix

| Category | Feature | Status | Details |
|---|---|---|---|
| **Kernel & CPU** | Linux 7.3 Wasm kernel (`memory64`) | ✅ Supported | Bundled `unkernel.wasm` (wasm64: 64-bit linear memory and table), saved CIL assemblies (`unkernel.cil.dll`), and ReadyToRun precompilation (`--precompile`); kernels lowered to a 32-bit memory (`vmlinux32.wasm`) still run, up to 4 GiB |
| | More than 4 GiB of guest memory | ✅ Supported | `--mem` / `MemoryMiB` up to 1 TiB; the host hypervisor modes are limited by the host's physical address width |
| | Guest AArch64 CPU engine | ✅ Supported | Direct AArch64→x64 (Linux, Windows) and AArch64→ARM64 (Linux, Windows, macOS) JIT, CIL backend, and interpreter |
| | Optional host hypervisor (`--hypervisor`) | ✅ Supported | Off by default; opt-in Windows x64 WHP, Linux x64 KVM, and, with unchanged AArch64 guest code, Windows Arm64 WHP and macOS Apple silicon Hypervisor.framework, with `latency` / `efficiency` modes |
| | Multi-CPU (SMP) | ✅ Supported | Up to 16 guest CPUs (`--cpus N`) via the bundled SMP kernel patch |
| | Free page reporting (`virtio_balloon`) | ✅ Supported | Reclaims freed guest memory back to the host OS (`madvise` / `DiscardVirtualMemory`), enabled by default |
| | Snapshots & restore | ⚠️ Partial | Preserves memory (excluding free pages), processes, and 9P mounts with disk generation checks, plus reusable `PlaceholderBlockDevice` templates (restore in ~25–34 ms); active `--exec` sessions, port forwards, live TCP sockets, GPU, and managed devices are not preserved |
| **Host & Devices** | Console & guest processes (`kwtty`) | ⚠️ Partial | Interactive/scripted console and `ExecuteAsync`/`SpawnAsync` stdio + exit status; PTY sessions over vsock are not supported yet |
| | Host directory mounts (9P2000.L) | ✅ Supported | Read-write or read-only mounts over vsock (`--mount`, `MountAsync`), preserved across snapshots |
| | Managed file systems (C# / Plan 9) | ✅ Supported | Virtual `ManagedFileSystem`, `ManagedFileTree`, `ManagedFile.FromPipe`, concurrent 9P requests, snapshot-aware ([guide](docs/library.md#host-directories--managed-file-systems-plan-9-style), [design](docs/managed-file-systems.md)) |
| | Host commands (`kwcmd`) | ⚠️ Partial | Expose C# methods or host binaries by name (`/run/kw/bin`) or path, dynamic add/remove, snapshot-aware; signals other than exit and raw terminal/resize are not supported yet ([design](docs/host-commands.md)) |
| | Managed character devices (`/dev/*`) | ⚠️ Partial | `open`, `read`, `write`, `ioctl`, `poll`/`select`/`epoll`, `O_NONBLOCK`, `SIGIO`, hot-add/remove via `rlcdev`; `mmap` and snapshots are not supported yet ([design](docs/managed-devices.md)) |
| | Block devices (`kwblk`) | ✅ Supported | File-backed, in-memory, copy-on-write overlays, distro images (Alpine, Debian), persistent `/data` disk |
| | Networking (`rulidot-net`) & port forwarding | ⚠️ Partial | User-mode TCP/UDP NAT (DHCP, DNS, `host.docker.internal`), TCP & UDP port forwarding; IPv6 is not supported |
| | Graphics (`virtio-gpu`) & Wayland GUI | ⚠️ Partial | Software 2D KMS + C# Wayland compositor with Avalonia (Windows, Linux, macOS) and WPF (Windows) desktop apps; 3D OpenGL via `virglrenderer` on Windows (verified on x64, built for arm64); clipboard and IME are not supported yet |
| | Sound (`kwsnd`) | ⚠️ Partial | ALSA `hw:0,0` and OSS `/dev/dsp` (8/16-bit, 1–2 channels, 8–48 kHz, one stream at a time) on the host's speakers and microphone via `Rulidot.Audio` (played on Windows with WASAPI, macOS with AudioQueue, and Linux with PulseAudio and ALSA), WAV files or C# sinks and sources; snapshots keep the streams ([design](docs/sound.md)) |
| | Other devices | ❌ Not supported | Input, camera, serial, USB, Bluetooth |
| **Containers** | OCI container runtime (`rulic`) | ⚠️ Partial | `linux/arm64` images only, `rulic load` of `docker save` and OCI archives, shared `erofs` layers, volumes, bind mounts, tmpfs, `cp`, DNS networks, TTY (`-it`), health checks, restart policies; `docker build` and `rulic top` are not supported yet |
| | Bundles (`rulic bundle`) | ⚠️ Partial | An image and Rulidot as one executable: container arguments, `--rulidot` options, ports, volumes, consent for host access; tested on Linux, not yet for macOS ([guide](docs/containers-guide.md#bundles-an-image-as-one-executable-rulic-bundle)) |
| | Docker Engine API daemon | ✅ Supported | Docker Engine API 1.48 over Unix socket, Windows named pipe, or TCP, with built-in Testcontainers Ryuk emulation |
| | Aspire (`Rulidot.Aspire.Hosting`) | ✅ Supported | In-process Dockerless `UseRulidotContainers()` with bundled Native AOT `docker` shim (`linux/arm64` images; container tunnel off) |
| | Testcontainers (`Rulidot.Testcontainers`) | ✅ Supported | In-process auto-start module initializer with zero test changes (`linux/arm64` images; Testcontainers 4.14+) |

## Packages

| Package | Description | License |
|---|---|---|
| `Rulidot` | `LinuxMachine` public API (depends on `Rulidot.Kernel`) | MIT |
| `Rulidot.Kernel` | Linux kernel (`unkernel.wasm`, saved CIL assemblies) and AArch64 CPU engine | GPL-2.0 |
| `Rulidot.Host` | Kernel host: WASI, task switcher, devices (block, vsock, 9P, net, gpu, balloon, rlcdev, sound) | MIT |
| `Rulidot.Runtime` | WebAssembly-to-CIL compiler and linear memory runtime | MIT |
| `Rulidot.Audio` | The host's speakers and microphone for the guest's sound card (WASAPI, AudioQueue, PulseAudio, ALSA) | MIT |
| `Rulidot.Containers` | OCI container engine: images, registries, shared erofs layers, sandboxes, volumes, networks | MIT |
| `Rulidot.Containers.DockerApi` | Docker Engine API 1.48 server (with Testcontainers Ryuk emulation) | MIT |
| `Rulidot.Aspire.Hosting` | Dockerless Aspire integration (`UseRulidotContainers()`) with bundled Native AOT `docker` shim | MIT |
| `Rulidot.Testcontainers` | Dockerless Testcontainers integration (auto-start module initializer) | MIT |
| `Rulidot.Cli` | `rulidot` global .NET tool (bundles the kernel) | MIT + GPL-2.0 |
| `rulic` | `rulic` global .NET tool (bundles the kernel) | MIT + GPL-2.0 |

## Documentation

### User Guides

| Guide | What it covers |
|---|---|
| [CLI Reference (`rulidot`)](docs/cli.md) | All options, snapshots, exit codes, cache paths, and running .NET apps in the guest |
| [Containers, Aspire & Testcontainers](docs/containers-guide.md) | `rulic` CLI, `rulic daemon`, Aspire, Testcontainers, and `ContainerEngine` .NET API |
| [Using Rulidot as a .NET Library](docs/library.md) | `LinuxMachine`, processes, mounts, managed file systems, host commands, managed devices, snapshots, tuning |
| [Linux GUI Apps](docs/desktop.md) | `Rulidot.Desktop.Avalonia` (Windows, Linux, macOS), `Rulidot.Desktop.Windows` (WPF), options, and 3D OpenGL setup |
| [Building, Testing & Packaging](docs/development.md) | Repository layout, running tests, rebuilding/updating the kernel, NuGet packing, and Native AOT releases |

### Architecture & Deep Dives

| Document | Topic |
|---|---|
| [Architecture & Design Decisions](docs/architecture.md) | Wasm-to-CIL compiler, task switching, host devices, SMP, snapshots, and Wayland desktop |
| [Guest CPU Engine](docs/guest-cpu-engine.md) | The AArch64-to-x64/ARM64/CIL engine (`kernel/cpu`), interpreter, benchmarks, and macOS/Windows notes |
| [Guest Interpreter Performance](docs/interpreter-performance.md) | Decoded dispatch and code pages, allocation measurements, JIT and Native AOT workloads, and database benchmarks |
| [Containers: Research & Design](docs/containers.md) | Micro-VM-per-container design, erofs layers, guest agent, networking, and Engine API |
| [Bundles: Research & Design](docs/bundles.md) | `rulic bundle`: an image and its runtime as one executable, its file format, options, ports, and data |
| [Host Commands](docs/host-commands.md) | Exposing C# methods as guest programs (`kwcmd` over vsock) |
| [Managed File Systems](docs/managed-file-systems.md) | Serving Plan 9-style C# file trees over 9P2000.L |
| [Managed Devices](docs/managed-devices.md) | Serving guest `/dev/*` character devices from C# (`rlcdev`) |
| [Sound](docs/sound.md) | Playing and recording through the guest's sound card (kwsnd) on the host's audio devices |
| [.NET Guest Performance Study](docs/dotnet-guest-performance.md) | Profiling and performance investigation of .NET workloads in the guest |
| [Process Starts & System Calls](docs/process-start-performance.md) | Profiling and optimizing process creation, syscalls, and task hand-overs on the CPU engine |
| [Exits of the Hypervisor Modes](docs/hypervisor-exits.md) | What a hypervisor exit costs on each host, ways to make the efficiency mode's exits cheaper or fewer, and lanes on macOS |
| [Kernel Source & Build](kernel/SOURCE.md) | Upstream `unkernel` pinning, patches, GPL-2.0 source, and kernel build steps |

## Requirements

- **.NET 10 SDK or later** (not required when using the standalone single-file `rulidot` / `rulic` binaries from [GitHub Releases](https://github.com/mayuki/Rulidot/releases)).
- Optional: `eng/fetch-virglrenderer.ps1` for host-GPU 3D OpenGL acceleration on Windows. See the [Feature Matrix](#feature-matrix) above for current platform and feature support.

## License

Rulidot's own code is licensed under the [MIT License](LICENSE). Third-party components retain their upstream licenses (see [THIRD-PARTY.md](THIRD-PARTY.md)):

- Parts of the host are ports of upstream `unkernel`'s JavaScript SDK (MIT, © Pooya Parsa).
- The Linux kernel and base initramfs in `kernel/` (`unkernel.wasm`, `unkernel.cil.dll`, `unkernel.smp.cil.dll`) are **GPL-2.0-only**, and the guest CPU engine in `kernel/cpu/` is **GPL-2.0-or-later** (see [kernel/SOURCE.md](kernel/SOURCE.md) and [kernel/COPYING](kernel/COPYING)).
- Distro images, `crossgen2`, and `virglrenderer` are downloaded on demand under their own licenses and are not included in this repository.

### Does GPL affect my application?

First, as a general premise, if you do not distribute your application to third parties, the GPL is unlikely to pose a practical issue.

The question mainly arises when distributing your application. Like `unkernel`, Rulidot separates the Linux kernel (and its embedded CPU emulator) from everything else (the SDK). This separation is designed to leave room for the interpretation that the SDK is merely an execution engine that runs the kernel binary data, rather than linking against the kernel itself.

This is analogous to how a Linux kernel is a GPL binary, while the VM that executes it — or the UEFI and firmware on a physical machine — is not subject to the GPL.

However, this is only one possible interpretation. There may still be arguments that loading and invoking the kernel on the CLR triggers GPL obligations, or that Native AOT changes the analysis. I am not a lawyer, and this is not legal advice — please consult a qualified legal professional for an accurate determination.

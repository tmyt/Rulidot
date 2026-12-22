# Building, Testing & Packaging

## Prerequisites

- **.NET 10 SDK** or later (`global.json` selects Microsoft.Testing.Platform / xUnit v3).
- The repository already contains the compiled Linux kernel (`kernel/unkernel.wasm`) and its saved CIL assemblies (`kernel/unkernel.cil.dll`, `kernel/unkernel.smp.cil.dll`), so you can build and run immediately without a C/LLVM toolchain.
- Optional:
  - **OpenGL 3D on Windows:** run `eng/fetch-virglrenderer.ps1` (see [Linux GUI Apps](desktop.md#3d-acceleration-virglrenderer)).
  - **Building the kernel from source (Linux):** clang 21+ (with the WebAssembly and AArch64 targets) with lld/LLVM tools, cmake, ninja, gcc, make, flex, bison, bc, m4, perl, python3, and Node.js (see [kernel/SOURCE.md](../kernel/SOURCE.md)).

## Repository Layout

### Libraries & Applications (`src/` & `kernel/cpu/`)

| Project | Description |
|---|---|
| `src/Rulidot.Runtime` | WebAssembly parser, Wasm-to-CIL compiler (`Reflection.Emit`, dynamic or saved assemblies), linear memory, instantiation |
| `src/Rulidot.Host` | Kernel host: WASI, `unkernel` imports, task switching, IRQs, console, devices (block, vsock, 9P, network, shm, virtio-gpu, virtio-balloon, rlcdev) |
| `src/Rulidot` | Public API: `LinuxMachine`, guest processes, port forwarding, mounts, host commands, distro images, kernel precompiler |
| `src/Rulidot.Kernel` | NuGet packaging project for `kernel/` (`unkernel.wasm`, saved CIL assemblies) and both standalone kernel providers (`buildTransitive`) |
| `kernel/cpu` | Guest AArch64 CPU engine (`Rulidot.Kernel.Cpu.dll`, GPL-2.0-or-later) as the standard CPU module |
| `kernel/modules` | Input and network drivers and public C# module API (`Rulidot.Kernel.Modules.dll`, GPL-2.0-only) |
| `src/Rulidot.Cli` | The `rulidot` console CLI |
| `src/Rulidot.Containers` | OCI container engine: image references, registry client, erofs layer store, per-container sandboxes, guest agent, volumes, networks |
| `src/Rulidot.Containers.Cli` | The `rulic` Docker-like CLI and daemon command |
| `src/Rulidot.Containers.DockerApi` | Docker Engine API 1.48 server (HTTP/1.1 over Unix socket, named pipe, or TCP) with built-in Testcontainers Ryuk emulation |
| `src/Rulidot.Containers.DockerCli` | Native AOT `docker` CLI look-alike over the Engine API for Aspire's DCP |
| `src/Rulidot.Aspire.Hosting` | Aspire integration (`UseRulidotContainers()`) with bundled `docker` shim (`buildTransitive`) |
| `src/Rulidot.Testcontainers` | Testcontainers integration with auto-start module initializer (`buildTransitive`) |
| `src/Rulidot.Wayland` | Platform-independent Wayland compositor over vsock + `kwshm` |
| `src/Rulidot.Desktop.Windows` | Windows WPF desktop host for Linux GUI apps |
| `src/Rulidot.Desktop.Avalonia` | Cross-platform Avalonia desktop host for Linux GUI apps (Windows, Linux, macOS) |
| `src/Rulidot.Tools.Inspect` | Prints Wasm imports, exports, and instruction statistics as JSON |

### Tests, Samples & Tooling

| Path | Description |
|---|---|
| `tests/Rulidot.Runtime.Test` | Wasm-to-CIL compiler unit tests |
| `tests/Rulidot.GuestCpu.Test` | Guest CPU engine unit tests and Unicorn-recorded golden fuzz tests |
| `tests/Rulidot.Host.Test` | Task switcher, devices, 9P, managed filesystems, network stack, virtio, GPU, and snapshot unit tests |
| `tests/Rulidot.Test` | End-to-end kernel boot, SMP, snapshots, devices, host commands, and guest .NET integration tests |
| `tests/Rulidot.Containers.Test` | Container engine, registry, network, Docker Engine API, and Testcontainers integration tests |
| `tests/Rulidot.Aspire.Hosting.Test` | Aspire integration tests (options, cleanup, `docker` shim, and live DCP run) |
| `tests/Rulidot.Testcontainers.Test` | Testcontainers auto-start module initializer end-to-end tests |
| `tests/Rulidot.Wayland.Test` | Wayland compositor unit tests against a scripted relay |
| `tests/Rulidot.Desktop.Avalonia.Test` | Avalonia desktop window, popup, and input unit tests on Avalonia's headless platform |
| `tests/guest` | Guest .NET test apps (runtime checks and ASP.NET Core app), built into `artifacts/guest`, and `vdsotest`, a C program that checks the kernel's vDSO in the guest (`eng/build-guest-vdsotest.sh`) |
| `samples/Rulidot.Aspire.Sample` | Aspire AppHost using `UseRulidotContainers()` (not in solution; requires Aspire CLI) |
| `samples/Rulidot.Containers.AspireCheck` | Self-checking Aspire AppHost against `rulic daemon` (not in solution; requires Aspire & Docker CLIs) |
| `samples/Rulidot.Samples.FileSystems` | Managed file system examples (in-memory tree with live log, directory cache, inter-VM wormhole) |
| `kernel/` | `unkernel.wasm`, saved CIL (`unkernel.cil.dll`, `unkernel.smp.cil.dll`), `cpu/`, `patches/`, `SOURCE.md`, `COPYING` |
| `upstream/manifest.json` | Pinned upstream `unkernel` commit, release version, and SHA-256 hashes |
| `eng/` | Tool/packaging targets, `pack.sh`, `publish-binary.sh`, kernel build/update scripts, `build-docker-cli.sh`, `a64x` CPU harness, `cpu-bench` (BenchmarkDotNet micro-benchmarks of the CPU engine's own work), `start-bench.cs`, and `LinkedKernel.targets` (the kernel linked into the CLIs' Native AOT executables, compiled with the profile `aot-pgo.mibc`, which `aot-pgo.cs` makes), `pack-native-tool.sh` |

## Running Tests

```bash
dotnet test
```

Notes on test coverage and environment-dependent tests:
- Uses **Microsoft.Testing.Platform** (xUnit v3), configured in `global.json`.
- On non-Windows hosts, test projects can be run individually (as CI does) because `Rulidot.Desktop.Windows` is Windows-only:
  ```bash
  for project in tests/*/*.Test.csproj; do dotnet test --project "$project" -c Release; done
  ```
- Alpine and Debian integration tests download distro images on first run (skipped if offline).
- The Aspire DCP integration test runs when the Aspire CLI's DCP is on `PATH` (or `RULIDOT_DCP_PATH`), and is skipped otherwise.
- Guest .NET Native AOT tests require `eng/build-guest-aot.sh` first; the long-running guest SDK test requires `eng/fetch-guest-sdk.sh` and `dotnet test -- --explicit on`.
- The vDSO tests that run a program in the guest (`VdsoTests`) require `eng/build-guest-vdsotest.sh` first (clang with lld, or `aarch64-linux-gnu-gcc`), and are skipped otherwise.
- The data disk's checksum test (`DeviceTests.TheKernelsChecksumsOnTheDataDiskAreE2fsprogss`) also checks the image with the host's `e2fsck` where e2fsprogs is installed; without it the kernel's own checks are the test.
- 3D GPU tests run only when `virglrenderer` has been fetched and host OpenGL is available.

## Updating or Rebuilding the Kernel

The saved CIL assemblies (`kernel/unkernel.cil.dll` and `kernel/unkernel.smp.cil.dll`) are keyed to the source hash of `src/Rulidot.Runtime`. After modifying the compiler, Rulidot automatically falls back to compiling at startup until you refresh the saved assemblies:

```bash
# POSIX
eng/update-kernel.sh

# Windows PowerShell
eng/update-kernel.ps1
```

The script saves them on the .NET runtime of the projects' `TargetFramework` (.NET 10), whose `System.Private.CoreLib` they reference, and checks it with `eng/kernel-runtime.cs`, a file-based app of that `TargetFramework` that `dotnet run` starts as it starts the CLI that saves them: before anything is saved, that it runs on that .NET, and once they are saved (into a temporary directory), that they reference its `System.Private.CoreLib`; nothing is put into `kernel/` otherwise. Install that runtime beside the SDK, whichever SDK it is. The script then makes the profile that the Native AOT executables (`-p:RulidotAot=true`: what a release builds of `rulidot` and `rulic`) are compiled with again (`eng/aot-pgo.mibc`, static PGO; see [Architecture](architecture.md), The profile of the linked kernel), about a minute more: it is of the code it was counted on, and so of the assemblies just saved. Commit it with them. It installs `dotnet-pgo` from the .NET team's public feed once, under `artifacts/aot-pgo` (tried on Linux x64). When only the host's code has changed much, make the profile alone:

```bash
dotnet run --file eng/aot-pgo.cs -c Release
```

To rebuild `kernel/unkernel.wasm` from upstream `unkernel` + `kernel/patches/` + `eng/kernel-modules` (Linux), run `eng/build-kernel.sh`. See [kernel/SOURCE.md](../kernel/SOURCE.md) for full details.

### Built-in C# kernel modules

[Built-in C# kernel modules](kernel-modules.md) describes the CPU, input and network modules,
how to link C# libraries with evdev, Linux initialization and procfs callbacks, and how to build UP and SMP kernels
for CoreCLR and Native AOT.

## Packaging & Releases

### Packing NuGet Packages Locally

```bash
eng/pack.sh artifacts/packages -p:Version=0.1.0
```

Version defaults to `VersionPrefix` in `Directory.Build.props` (override with `-p:VersionSuffix=preview.1` or `-p:Version=...`).

| Package | Project | License | Notes |
|---|---|---|---|
| `Rulidot.Runtime`, `Rulidot.Host`, `Rulidot`, `Rulidot.Containers`, `Rulidot.Containers.DockerApi` | `src/` | MIT | Core libraries (`Rulidot` depends on `Rulidot.Kernel`) |
| `Rulidot.Kernel` | `src/Rulidot.Kernel` | GPL-2.0-only (CPU: GPL-2.0-or-later) | Places `kernel/` and both standalone kernel providers beside apps via `buildTransitive` (`RulidotKernelFiles=false` / `RulidotKernelCpuBeside=false` opt out) |
| `Rulidot.Cli` (`rulidot`), `rulic` | `src/Rulidot.Cli`, `src/Rulidot.Containers.Cli` | MIT + GPL-2.0 | RID-specific .NET tools (`eng/RulidotTool.targets`): Native AOT executables with the kernel linked in (`<id>.<rid>`) and a framework-dependent fallback bundling the kernel (`<id>.any`); see below |
| `Rulidot.Aspire.Hosting` | `src/Rulidot.Aspire.Hosting` | MIT | Includes framework-dependent and per-RID Native AOT `docker` shims (`eng/build-docker-cli.sh`) |
| `Rulidot.Testcontainers` | `src/Rulidot.Testcontainers` | MIT | Includes auto-start module initializer (`RulidotTestcontainersAutoStart=false` opts out); requires Testcontainers 4.14.0+ |

`Rulidot.Wayland`, `Rulidot.Desktop.Windows`, `Rulidot.Desktop.Avalonia`, and `Rulidot.Tools.Inspect` are not packed.

### Native AOT Tools & Binaries

`rulidot` and `rulic` are released as Native AOT executables with the kernel's saved assemblies linked in (`-p:RulidotAot=true`, `eng/LinkedKernel.targets`): no .NET runtime, no kernel file beside them, and nothing loaded or compiled when a machine starts (`rulic run --rm alpine` ~70 ms where the single file took ~310 ms; see [architecture.md](architecture.md), Start-up). Native AOT builds only for the OS it runs on, so each RID is built on its own machine:

```bash
# A release archive (rulidot-<version>-<rid>.tar.gz / .zip) with the executable and the licenses
eng/publish-binary.sh rulidot linux-x64 0.1.0 artifacts/binaries
# The tools' packages for one RID (Rulidot.Cli.<rid>, rulic.<rid>)
eng/pack-native-tool.sh linux-x64 artifacts/packages -p:Version=0.1.0
# eng/pack.sh packs the pointer packages (Rulidot.Cli, rulic) and the framework-dependent fallbacks (<id>.any)
```

A plain `dotnet publish -p:PublishAot=true src/Rulidot.Containers.Cli` (with or without `-r`) links the kernel in as well: a Native AOT process can neither load nor compile a kernel, so a `rulic` or `rulidot` without it would run no machine, and a bundle made of it none either (`rulic bundle` refuses such a `rulic`).

The RIDs are `linux-x64`, `linux-arm64`, `osx-arm64`, `win-x64` and `win-arm64` (`RulidotAotRuntimeIdentifiers`). `dotnet tool install` (.NET SDK 10+) picks the package of the machine's RID and falls back to `<id>.any` (framework-dependent, with the kernel as files) elsewhere, e.g. `osx-x64`, where the CPU engine makes no machine code and needs the runtime's JIT. `RULIDOT_AOT=false eng/pack.sh` packs the tools as one framework-dependent package each, as before.

They are compiled with a profile of what the kernel, its CPU engine and the host do (`eng/aot-pgo.mibc`, static PGO, which `eng/update-kernel` makes again with the kernel's saved assemblies; `-p:RulidotAotPgo=false` leaves it out): process starts and system calls take a tenth to a quarter less time with it. It is made on Linux x64 and serves every RID.

What the executables cannot do: one machine of each kernel (UP, SMP) at a time per process (`rulic` runs each container in a helper process anyway), only the linked kernel (no `--precompile`, no `--kernel` of another build), and no `--cpu-engine il`. The x64 executables are built for x86-64-v3 (AVX2, BMI1, LZCNT) and do not start on older CPUs, and the Linux ones for glibc: a musl system (Alpine) gets the `linux-x64`/`linux-arm64` package by the RID graph, which does not start there (no musl package yet).

**macOS.** Hypervisor.framework needs the entitlement `com.apple.security.hypervisor`. `Directory.Build.targets` signs the Native AOT executable ad hoc with `eng/hypervisor.entitlements` right after it is linked (`RulidotSignNativeBinary`), so the archive and the `osx-arm64` tool package carry the signed executable and an installed tool needs no `codesign` of its own; the release workflow checks the entitlement on both. An ad hoc signature is not notarized: an archive downloaded with a browser is quarantined, and `xattr -d com.apple.quarantine rulidot rulic` lets it start.

With `SINGLE_FILE=1`, `eng/publish-binary.sh` publishes the previous self-contained single file instead (`-p:RulidotSingleFile=true`), for a RID without a Native AOT build. It extracts its bundle (~100 MB) on first launch to `~/.net` (`%TEMP%\.net` on Windows, or `DOTNET_BUNDLE_EXTRACT_BASE_DIR`), since the host loads the kernel, CPU engine, and runtime assemblies as files, and its own code is precompiled with ReadyToRun.

### Release Workflow

Releases are triggered manually via [`.github/workflows/release.yml`](../.github/workflows/release.yml) (`Actions → Release → Run workflow`):
1. Builds Native AOT `docker` shims for `linux-x64`, `linux-arm64`, `osx-arm64`, `osx-x64`, `win-x64`, and `win-arm64`.
2. Builds and smoke-tests Native AOT `rulidot` and `rulic` on each target OS/arch (`linux-x64`, `linux-arm64`, `osx-arm64`, `win-x64`, `win-arm64`): the release archives and the tools' RID-specific packages, checking the hypervisor entitlement on macOS.
3. Runs the test suite, packs all NuGet packages (with the tools' pointer and `any` packages), checks the tool packages, and installs the tools from them.
4. Pushes packages to nuget.org (via Trusted Publishing) and creates GitHub release `v<version>` with packages, binaries, and `SHA256SUMS.txt`.

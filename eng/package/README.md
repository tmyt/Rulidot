# Rulidot

**Run Linux — and Dockerless OCI containers — natively on .NET.**  
No Docker. No WSL. No native runtime. No hypervisor required.

Rulidot compiles the WebAssembly Linux kernel of [unkernel](https://github.com/pithings/unkernel) to CIL on CoreCLR and runs AArch64 Linux user space (Alpine, Debian, BusyBox, or OCI container images) through a custom C# CPU engine (`kernel/cpu`) that translates AArch64 directly to x64/ARM64 machine code (or CIL).

## Highlights

- **Pure managed .NET** — No Node.js, no Wasmtime, no Docker daemon, and no hypervisor required (optional host hypervisor supported on Windows WHP, Linux x64 KVM, and macOS Apple silicon).
- **Fast execution & sub-second boot** — Custom AArch64-to-x64/ARM64 JIT (3–4× faster than upstream `kwemu` on .NET SDK / Node.js workloads); in-process micro-VMs boot in ~105–136 ms and restore from snapshot templates in ~25–34 ms.
- **Dockerless Aspire & Testcontainers** — Run `linux/arm64` OCI containers in-process, each in its own micro-VM, with shared `erofs` layers and a built-in Docker Engine API 1.48 server.
- **Programmable Linux from C#** — Mount host directories or Plan 9-style C# file systems, expose C# methods as guest executables, serve custom `/dev/*` character devices, forward TCP/UDP ports, and return freed guest memory to the host OS via free page reporting.

## Packages

| Package | Description |
|---|---|
| `Rulidot` | `LinuxMachine`: boot Linux, run guest processes, mount directories or C# file systems, forward ports, add host commands and `/dev/*` devices, snapshot/restore |
| `Rulidot.Kernel` | Linux kernel (`kernel/unkernel.wasm`, saved CIL assemblies) and C# CPU, input and network modules, copied beside your app on build/publish (GPL-2.0) |
| `Rulidot.Host` | Kernel host: WASI, task switcher, devices (block, vsock, 9P, network, virtio-gpu, balloon, rlcdev, sound) |
| `Rulidot.Runtime` | WebAssembly-to-CIL compiler and linear memory runtime |
| `Rulidot.Audio` | The host's speakers and microphone for the guest's sound card: WASAPI, AudioQueue, PulseAudio or ALSA |
| `Rulidot.Containers` | OCI container engine: images, registries, shared erofs layers, micro-VM sandboxes, volumes, networks |
| `Rulidot.Containers.DockerApi` | Docker Engine API 1.48 server over `Rulidot.Containers` (with Testcontainers Ryuk emulation) |
| `Rulidot.Aspire.Hosting` | Aspire without Docker: `builder.UseRulidotContainers()` runs AppHost containers in-process on Rulidot |
| `Rulidot.Testcontainers` | Testcontainers without Docker: auto-starts Rulidot in the test process with zero test changes |
| `Rulidot.Cli` | `rulidot` global .NET tool: boot Linux with an interactive or scripted console |
| `rulic` | `rulic` global .NET tool: Docker-like CLI and Engine API daemon for containers, and `rulic bundle` (an image as one executable) |

```bash
# Run rulic directly without installing (.NET 10+):
dnx rulic -- run --rm -it alpine

# Or install globally:
dotnet tool install -g Rulidot.Cli   # rulidot
dotnet tool install -g rulic         # rulic

# Bundle an image and Rulidot into one executable (Native AOT rulic; not yet for macOS):
rulic bundle nginx:alpine -p 8080:80 -o nginx.exe && ./nginx.exe
```

## Aspire Without Docker

Reference `Rulidot.Aspire.Hosting` in your AppHost and call `UseRulidotContainers()` (`linux/arm64` images):

```csharp
var builder = DistributedApplication.CreateBuilder(args);
builder.UseRulidotContainers();

var cache = builder.AddRedis("cache");
builder.AddProject<Projects.Api>("api").WithReference(cache).WaitFor(cache);

builder.Build().Run();
```

Pass `--Rulidot:Containers:Enabled=false` (or `Rulidot__Containers__Enabled=false`) to switch back to Docker.

## Testcontainers Without Docker

Reference `Rulidot.Testcontainers` in your test project — a generated module initializer starts Rulidot before any test runs:

```xml
<PackageReference Include="Rulidot.Testcontainers" Version="..." />
```

```csharp
await using var postgres = new PostgreSqlBuilder("postgres:17-alpine").Build();
await postgres.StartAsync(); // runs on Rulidot
```

Set `RULIDOT_TESTCONTAINERS=false` to run the same tests on Docker.

## Licenses

Rulidot's own code is under the [MIT License](https://github.com/mayuki/Rulidot/blob/main/LICENSE). The kernel (`Rulidot.Kernel` and the copy bundled in `Rulidot.Cli` / `rulic`) is under **GPL-2.0**; its corresponding source and build steps are in [`kernel/SOURCE.md`](https://github.com/mayuki/Rulidot/blob/main/kernel/SOURCE.md) and [`upstream/manifest.json`](https://github.com/mayuki/Rulidot/blob/main/upstream/manifest.json). See [THIRD-PARTY.md](https://github.com/mayuki/Rulidot/blob/main/THIRD-PARTY.md).

Full documentation, guides, and architecture notes: <https://github.com/mayuki/Rulidot> ([User Guides](https://github.com/mayuki/Rulidot/blob/main/docs/README.md))

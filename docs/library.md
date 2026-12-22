# Using Rulidot as a .NET Library

Install the `Rulidot` NuGet package:

```bash
dotnet add package Rulidot
```

`Rulidot` depends on `Rulidot.Kernel`, which automatically places the Linux kernel (`kernel/unkernel.wasm`, saved CIL assemblies, `Rulidot.Kernel.Cpu.dll` and `Rulidot.Kernel.Modules.dll`) beside your application on build and publish so `LinuxMachine.FindKernel()` locates it automatically.

## Quick Example

```csharp
using Rulidot;
using Rulidot.Host;
using Rulidot.Networking;

string alpine = await DistroImages.FetchAsync("alpine");
using var network = new NetStack(new NetStackOptions { HostLoopback = true });

await using var machine = LinuxMachine.Create(new LinuxMachineOptions
{
    DistroImage = alpine,
    DataDiskPath = "data.img",
    Network = network,
    // Expose a C# method as a guest executable
    Commands =
    [
        new HostCommand("/usr/local/bin/myapp", async context =>
        {
            await context.Out.WriteLineAsync(
                $"{string.Join(' ', context.Arguments)} from {context.WorkingDirectory}");
            return 0;
        }),
    ],
});
await machine.StartAsync();

// 1. Run a guest program (waits for the guest's kwtty server during boot)
var result = await machine.ExecuteAsync("sh", ["-c", "uname -a; exit 3"]);
Console.WriteLine($"{result.StandardOutput} (exit code {result.ExitCode})");

// 2. Stream stdin/stdout/stderr
await using var process = await machine.SpawnAsync("cat");
await process.StandardInput.WriteAsync("hello\n"u8.ToArray());
await process.StandardInput.DisposeAsync();
Console.WriteLine(await new StreamReader(process.StandardOutput).ReadToEndAsync());

// 3. Dynamically add and remove host commands while the machine is running
await machine.Commands.AddAsync("hello", async context =>
{
    string name = await context.In.ReadLineAsync() ?? "nobody";
    await context.Out.WriteLineAsync($"hello, {name}");
    return 0;
});
Console.WriteLine((await machine.ExecuteAsync("sh", ["-c", "myapp a b; echo you | hello"])).StandardOutput);
await machine.Commands.RemoveAsync("hello");

// 4. Forward a host port to the guest's loopback
using var forward = machine.ForwardPort(8080, 80);

// 5. Mount a host directory in the guest
await using var mount = await machine.MountAsync(".", "/work", readOnly: true);
Console.WriteLine((await machine.ExecuteAsync("ls", ["/work"])).StandardOutput);

// 6. Snapshot and restore (in this process or another)
await machine.SnapshotAsync(new SnapshotOptions
{
    Commit = (s, ct) => s.SaveAsync("alpine.snap", ct),
});

await using var restored = LinuxMachine.Create(new LinuxMachineOptions
{
    DistroImage = alpine,
    DataDiskPath = "data.img",
    Network = network,
    Restore = await KernelSnapshot.LoadAsync("alpine.snap"),
});
await restored.StartAsync();
```

---

## Core Capabilities

### Console Automation
Use `ConsoleOutput` on `LinuxMachineOptions` to receive raw console bytes, and `SendConsoleInput` / `WaitForConsoleOutputAsync` on `LinuxMachine` for expect-style console automation.

### Block Devices
Custom disks implement `IBlockDevice`:
- `FileBlockDevice` — file-backed disk image
- `MemoryBlockDevice` — in-memory disk or copy-on-write overlay over another `IBlockDevice`
- Or implement `IBlockDevice` directly.

### Host Directories & Managed File Systems (Plan 9 Style)
`machine.MountAsync(hostDir, guestPath, readOnly)` shares a host directory over 9P2000.L on vsock.

You can also mount a C#-backed `ManagedFileSystem` — files do not need to exist on disk. Directories can be computed on listing, files generated on read, writes answered dynamically, and reads can block awaiting host data:
- `ManagedFileTree` — in-memory filesystem with computed and custom-opened files
- `ManagedFile.FromBytes` / `ManagedFile.FromPipe` — quick helpers for byte buffers and bidirectional pipes
- Sample: [`samples/Rulidot.Samples.FileSystems`](../samples/Rulidot.Samples.FileSystems)
- Design doc: [Managed File Systems](managed-file-systems.md)

### Host Commands (C# Methods as Guest Programs)
`HostCommand` registers a C# handler callable from inside Linux either by name (placed in `/run/kw/bin`, first on `PATH`) or at an absolute path (`/usr/local/bin/myapp`, `/bin/myapp`):
- `HostCommandContext` provides `Arguments`, `Environment`, `WorkingDirectory`, terminal state, `StandardInput` (pulled per guest read), UTF-8 `Out`/`Error` writers, `Aborted` (`CancellationToken` triggered if the guest process exits), and `TryGetHostPath` for resolving mounted paths.
- Return an exit code or a signal (`HostCommandResult.Killed("TERM")`). Unhandled exceptions write their message to stderr and return exit code `1`.
- Helpers: `HostCommand.Create`, `HostCommand.FromText`, and `HostCommand.FromProcess` (delegates to a host executable).
- Existing guest files at the target path are refused unless `ReplaceExisting` is set (in which case `kwbox` is bind-mounted over the file while the command is registered).
- **Security note:** Every guest process can invoke any registered host command and self-reports its user/PID. Treat host commands as capabilities granted to the entire guest and their arguments as untrusted input.
- Design doc: [Host Commands](host-commands.md)

### Managed Devices (`/dev/*` Served by C#)
Configure `LinuxMachineOptions.ManagedDevices` (or call `machine.ManagedDevices.AddAsync(...)` at runtime) to expose real Linux character devices (`/dev/NAME`) backed by C# `ManagedDevice` / `ManagedDeviceFile` classes:
- Supports `open`, `read`, `write`, `ioctl`, `poll`/`select`/`epoll`, `O_NONBLOCK`, `SIGIO`, and cancellation on guest signals.
- Includes `ManagedDevice.FromPipe` (`System.IO.Pipelines`) and `_IOR`/`_IOW` ioctl helpers.
- Design doc: [Managed Devices](managed-devices.md)

### Graphics Card (`virtio-gpu`)
Set `Gpu = new VirtioGpuOptions { Virgl = VirglMode.Preferred }` to expose a `virtio-gpu` display (`/dev/dri/card0`, `renderD128`) with optional 3D acceleration via `virglrenderer` on Windows. Read display frames, GPU resources, and counters through `machine.Gpu`.

### Virtual keyboard, mouse and tablet

Set `EnableInput = true` and use `machine.Input` to send Linux key codes, relative motion,
absolute coordinates, buttons and wheel steps to guest evdev readers. Wait for the relevant
`KeyboardOpen`, `MouseOpen` or `TabletOpen` flag. Call `ReleaseAll()` on focus loss. Input is
disabled by default. See [the evdev example](kernel-modules.md#use-virtual-input).

### Sound Card (`kwsnd`)
Set `Sound = new SoundOptions { Output = ..., Input = ... }` to give the guest a sound card (ALSA `hw:0,0` and OSS `/dev/dsp`): its playback goes to an `ISoundSink` and, with `Input`, its capture comes from an `ISoundSource`, both called on the kernel's thread with spans over guest memory.
- `Rulidot.Audio`'s `HostAudio.OpenOutput()` / `OpenInput()` give the host's default speakers and microphone (WASAPI, AudioQueue, PulseAudio or ALSA, with format conversion and drift correction); `null` where the host has no audio system.
- `SoundSinks.Null`, `SoundSinks.Wav(path)`, `SoundSinks.Create(...)`; `SoundSources.Silence`, `Tone(...)`, `Wav(path)`, `FromSamples(...)`, and `MonoSoundSource` for float sources.
- `machine.Sound` gives the streams' state and counters; snapshots keep the streams' state.
- Design doc: [Sound](sound.md)

```csharp
await using var speakers = HostAudio.OpenOutput();
await using var machine = LinuxMachine.Create(new LinuxMachineOptions
{
    DistroImage = alpine,
    Sound = new SoundOptions { Output = (ISoundSink?)speakers ?? SoundSinks.Null },
});
```

### Snapshots & Restore
`machine.SnapshotAsync(options)` captures a running machine (excluding free pages reported by the kernel):
- **No options:** saves the snapshot and lets the machine continue running (the next disk write invalidates restoring against that disk).
- **`Stop = true`:** stops the machine right after copying state.
- **`Commit` callback:** pauses at the snapshot point while your callback persists the snapshot, stopping only if `Commit` succeeds (throws `SnapshotCommitException` and resumes if it fails or times out).
- Disks participating in snapshots implement `ISnapshotBlockDevice` (`FileBlockDevice`, or an unwritten `MemoryBlockDevice`).
- **Template snapshots (`PlaceholderBlockDevice`):** save a booted machine with a placeholder disk and resume it repeatedly with a different disk substituted on each restore (used by `Rulidot.Containers` to start containers in ~1/3 of a boot). In-process restore returns its first command result in ~25–34 ms vs. ~105–136 ms for a fresh boot (see [Architecture](architecture.md)).
- Restore mounts via `RestoreMounts` (`new HostMount(hostDirectory, guestPath)` or `new HostMount(managedFileSystem, guestPath)`), inspected via `machine.Mounts`.

---

## Performance & Runtime Tuning

| Setting | Default | Notes |
|---|---|---|
| `UseKernelAssembly` | `true` | Uses the pre-saved CIL assembly (`unkernel.cil.dll` / `unkernel.smp.cil.dll`) beside the kernel when current; set `false` to always compile at startup |
| `Precompile` | `false` | Compiles the kernel to native ReadyToRun code with `crossgen2` once and caches it (`KernelPrecompiler.PrecompileAsync` pre-builds ahead of time). Faster boot and execution |
| `GuardedMemory` | `true` | Reserves 8 GiB of inaccessible guard address space behind guest memory to eliminate bounds checks. Set `false` for checked memory (traps instead of process access violation on bugs) |
| `FreePageReporting` | `true` | Enables `virtio_balloon` free page reporting so freed guest memory returns to the host OS (`madvise` / `DiscardVirtualMemory`) |
| `Cpus` | `1` | Number of guest CPUs (1–16). Values > 1 use the bundled SMP kernel |
| `CpuEngine` | Best available | `GuestCpuEngine`: `Default`, `Jit`, `Il`, or `Interpreter` |
| `Hypervisor` / `HypervisorMode` | `Off` / `Latency` | Opt-in host hypervisor (`RULIDOT_HYPERVISOR`, `RULIDOT_HYPERVISOR_MODE`): Windows WHP (x64, and Arm64 from Windows 11 24H2), Linux x64 KVM (`/dev/kvm`), or macOS Apple silicon Hypervisor.framework |
| `RULIDOT_HUGEPAGES=0` | Enabled on Linux | On Linux, guarded guest memory requests transparent huge pages (~7% faster SDK boot); set `RULIDOT_HUGEPAGES=0` to disable |
| `<TieredPGO>false</TieredPGO>` | Set in repo apps | Optional MSBuild property in host projects |

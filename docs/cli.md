# CLI Reference (`rulidot`)

`rulidot` boots the Linux kernel on .NET with a console, networking, host mounts, port forwarding, host commands, and snapshots.

## Installing or Running

Install as a global .NET tool (requires .NET 10 SDK or later):

```bash
dotnet tool install -g Rulidot.Cli
rulidot
```

Or download a standalone single-file binary (`rulidot-<version>-<rid>.tar.gz` / `.zip`, no .NET installation required) from [GitHub Releases](https://github.com/mayuki/Rulidot/releases).

Or run directly from source:

```bash
dotnet run --project src/Rulidot.Cli -c Release
```

By default, `rulidot` boots Alpine Linux with user-mode networking. When started from a terminal, it runs interactively:
- Press **`Ctrl-]`** to quit.
- **`Ctrl-C`** is sent to the guest.

## Examples

Run a one-off command and exit with its status:

```bash
rulidot --exec 'cat /etc/os-release; id'
```

Boot the minimal BusyBox base shell with a persistent `/data` disk:

```bash
rulidot --distro none --data data.img
```

Mount a host directory into the guest (9P over vsock):

```bash
rulidot --mount .:/work --exec 'ls -la /work'
```

Expose a host executable as a command inside the guest:

```bash
rulidot --mount .:/work --command /usr/local/bin/hostgit=git --exec 'cd /work && hostgit log -1 --oneline'
```

Forward TCP or UDP ports from host loopback to the guest:

```bash
rulidot --forward 8080:80 --forward 5353:53/udp
```

Save and restore a running machine snapshot:

```bash
rulidot --data data.img --mount work:/work --input 'echo hello > /tmp/note\n{4}{suspend=alpine.snap}'
rulidot --data data.img --mount work:/work --restore alpine.snap --exec 'cat /tmp/note; ls /work'
```

> When running from source, pass `--` before options, e.g. `dotnet run --project src/Rulidot.Cli -c Release -- --exec 'uname -a'`.

## Options

### Boot, Memory & Storage

| Option | Description |
|---|---|
| `--kernel PATH` | Path to `unkernel.wasm` (bundle), `vmlinux` (wasm64) or `vmlinux32.wasm` (lowered to a 32-bit memory, at most 4 GiB). Default: `RULIDOT_KERNEL`, else `kernel/unkernel.wasm` beside the tool or in the repository. A saved `unkernel.cil.dll` next to it is used when current |
| `--mem MiB` | Guest memory in MiB (default: `256`; at most 1 TiB with the bundled memory64 kernel, 4 GiB with a `vmlinux32.wasm`). The host's memory is taken as the guest touches it |
| `--append "ARGS"` | Kernel command line (default: the bundled one) |
| `--initrd FILE\|none` | Initramfs image (default: the bundled one) |
| `--distro NAME\|FILE\|none` | Distro image: `alpine` (default), `debian`, an image file, or `none` for the BusyBox base shell. Named images are downloaded once and cached |
| `--disk FILE[:ro]` | Attach a disk image (`/dev/wda`, `wdb`, ... after the distro; repeatable). Without a distro or initrd, boots `root=/dev/wda` |
| `--snapshot` | Keep writes to `--disk` images in memory (copy-on-write) |
| `--data FILE` | Attach a persistent data disk mounted at `/data`, created from the kernel's template if missing |

### Processes, Mounts & Host Commands

| Option | Description |
|---|---|
| `--exec "COMMAND"` | Run `sh -c COMMAND` in the guest over vsock, relay stdin/stdout/stderr, and exit with its status |
| `--user NAME` | Guest user for `--exec` (default: the distro's default user, e.g. `user` on Alpine, `root` in the base shell; pass `--user root` for `apk add`) |
| `--mount HOSTDIR:GUESTPATH[:ro]` | Mount a host directory in the guest via 9P2000.L over vsock (repeatable) |
| `--command NAME\|PATH=PROGRAM` | Expose a host program to the guest as `NAME` (in `/run/kw/bin`, first on `PATH`) or at `PATH`. Runs `PROGRAM` with the guest's arguments in the matching mounted host directory (or current directory), relaying stdio and exit code (repeatable). Note: the guest can pass arbitrary arguments to `PROGRAM` |

### Networking & Devices

| Option | Description |
|---|---|
| `--forward HOSTPORT:GUESTPORT[/udp]` | Forward host `127.0.0.1:HOSTPORT` to guest `127.0.0.1:GUESTPORT` over vsock (TCP), or with `/udp` forward UDP datagrams to the guest's `GUESTPORT` via the virtual network (repeatable) |
| `--no-net` | Disable networking. By default, user-mode NAT assigns guest `10.0.2.15`, gateway `10.0.2.2` (maps to host `127.0.0.1`), and DNS `10.0.2.3` |
| `--net-mtu N` | Set the MTU handed out by DHCP |
| `--no-vsock` | Do not offer the vsock device (`--exec`, `--forward`, `--mount`, and `--command` require vsock) |
| `--shm` | Offer `kwshm` (`/dev/kwshm`, guest shared memory read in place; required by the Wayland relay) |
| `--gpu` | Offer a `virtio-gpu` device (`/dev/dri/card0` and `renderD128`, 1280×800 display, software rendering) |
| `--gl` | Offer `virtio-gpu` with 3D acceleration via `virglrenderer` on Windows (see [Linux GUI Apps](desktop.md#3d-acceleration-virglrenderer)). Falls back to `--gpu` if unavailable |
| `--no-free-page-reporting` | Disable the `virtio_balloon` free page reporting device (enabled by default so freed guest memory returns to the host OS) |
| `--sound[=host\|null]` | Offer a sound card (ALSA `hw:0,0` and OSS `/dev/dsp`: 8 or 16 bit, 1 or 2 channels, 8 to 48 kHz) whose playback goes to the host's default output (`host`, the default: WASAPI, AudioQueue, PulseAudio or ALSA; `RULIDOT_AUDIO` names one or `none`) or is dropped (`null`). See [Sound](sound.md) |
| `--sound-wav FILE` | A sound card whose playback is written to `FILE` as a WAV (the first stream's format; later streams converted, gaps not recorded) |
| `--sound-in[=host\|tone]` | Capture on the card (`/dev/snd/pcmC0D0c`, reads of `/dev/dsp`; implies `--sound`) from the host's default input (`host`, opened only while the guest records) or a 440 Hz tone (`tone`) |
| `--sound-in-wav FILE` | Capture on the card that records `FILE` (8 or 16 bit PCM WAV, mixed to mono, resampled to the program's rate) once, then silence |

### CPU Engine, Performance & Memory

| Option | Description |
|---|---|
| `--cpus N` | Number of guest CPUs (default: `1`, max: `16`). Values > 1 run the bundled SMP kernel with dedicated threads per CPU |
| `--cpu-engine NAME` | Guest AArch64 execution mode: `jit` (native x64/arm64 machine code with interpreter fallback), `il` (interpreter + CIL for hot blocks), or `interpreter` (interpreter only). Default: the best mode available (`jit` on Linux/Windows x64 and Linux/Windows/macOS arm64). On macOS, `jit` requires the app's own executable (`rulidot`, `dotnet run`), not `dotnet Rulidot.Cli.dll` — see [Guest CPU Engine](guest-cpu-engine.md#the-engine-on-macos) |
| `--hypervisor off\|auto\|required` | Run guest code in a host hypervisor VM (`auto` when available, `required` to fail if unavailable). Supported on Windows x64 (WHP), Linux x64 (KVM `/dev/kvm` — see [Generated code in a virtual machine on x64](guest-cpu-engine.md#generated-code-in-a-virtual-machine-on-x64)), Windows Arm64 from Windows 11 24H2 (WHP running unchanged AArch64 code — see [The guest's code unchanged on Windows on Arm](guest-cpu-engine.md#the-guests-code-unchanged-on-windows-on-arm)), and macOS Apple silicon (Hypervisor.framework running unchanged AArch64 code; requires `com.apple.security.hypervisor` entitlement — see [The guest's code unchanged on macOS](guest-cpu-engine.md#the-guests-code-unchanged-on-macos)). Default: `RULIDOT_HYPERVISOR`, else `off` |
| `--hypervisor-mode latency\|efficiency` | Hypervisor execution mode: `latency` (vCPU stays entered on a dedicated core while guest runs; fastest) or `efficiency` (exits per syscall/fault; no spinning core). Default: `RULIDOT_HYPERVISOR_MODE`, else `latency` |
| `--precompile` | Run the kernel precompiled to native ReadyToRun code with `crossgen2` (~10 s on first run, then cached per kernel). Optimizes all kernel functions regardless of size and speeds up boot |
| `--no-kernel-split` | Compile every kernel function as a single CIL method (by default, oversized functions are split so CoreCLR's JIT can optimize them; `--precompile` always compiles them whole) |
| `--checked-memory` | Bounds-check every guest memory access (slower). By default, guard address space is reserved behind guest memory for unchecked accesses (the memory's size rounded up to a power of two, at least 4 GiB, plus 4 GiB: 8 GiB for up to 4 GiB of memory), and the kernel's addresses are masked to it (an out-of-bounds kernel/JIT bug causes an access violation instead of a trap exit) |

### Automation, Snapshots & Diagnostics

| Option | Description |
|---|---|
| `--input "TEXT"` | Script console input: `\n` = Enter, `^C` = Ctrl-C, `{N}` = wait `N` seconds, `{save=FILE}` = save snapshot and keep running, `{suspend=FILE}` = save snapshot and stop |
| `--restore FILE` | Resume a snapshot instead of booting. Requires the same kernel, unchanged `--disk`/`--data` images, matching devices (`--no-net`, `--no-vsock`, `--shm`, `--no-free-page-reporting`, a sound card with or without capture), matching `--cpus`, and `--mount` entries for each saved mount. `--mem`, `--initrd`, and `--append` do not apply |
| `--timeout SECONDS` | Stop after `SECONDS` (exit code `124`) |
| `-v`, `--verbose` | Print timings, task-switch/CPU-engine statistics, free page reporting and sound counters, and host diagnostics |
| `--save-assembly PATH` | Compile the kernel to CIL, save the assembly, and exit (used by `eng/update-kernel`). Respects `--checked-memory`, `--no-kernel-split`, `--cpus` (for SMP), and `--cpu-in-assembly` |

## Snapshots

When a snapshot includes a writable `--disk` or `--data` image, Rulidot writes an `IMAGE.kwsnap` sidecar file recording its write generation. The guest's first write after a snapshot or restore advances the generation, so restoring a snapshot against a modified disk is refused rather than corrupting the filesystem.

- **Preserved across restore:** guest memory (excluding pages reported free — e.g., ~23 MiB for a 256 MiB base shell, saved in ~25 ms), running processes, and 9P mounts (including open file handles) when re-supplied via `--mount`.
- **Not preserved across restore:** active `--exec` sessions, port forwards, and live guest TCP connections (guest sockets are reset).

## Exit Codes

Exit codes match upstream `unkernel`:

| Code | Meaning |
|---|---|
| `0` | Power off (or `--exec` command exited 0) |
| `1` | Halt |
| `2` | Restart (or invalid CLI arguments) |
| `124` | Timed out (`--timeout`) |
| `253` | Kernel panic |
| `254` | Wasm trap |
| `255` | Host fatal error |

With `--exec`, `rulidot` exits with the guest command's exit code.

## Running .NET Inside the Guest

The guest user space is Linux on AArch64 (`linux-arm64` for Debian, `linux-musl-arm64` for Alpine — Alpine also needs `apk add libstdc++`).

The Debian image includes everything CoreCLR needs. Publish self-contained with invariant globalization (the distro images omit ICU) and mount the output directory:

```bash
dotnet publish MyApp -c Release -r linux-arm64 --self-contained -p:InvariantGlobalization=true -o out
rulidot --distro debian --mem 1024 --mount out:/app:ro --exec /app/MyApp
```

Tips:
- Add `--precompile` for significantly faster startup.
- CoreCLR apps (threads, GC, P/Invoke, sockets, `Process.Start`), Native AOT apps, ASP.NET Core (Kestrel via `--forward`), and the full .NET SDK (`dotnet new`, `dotnet build`, `dotnet run`) all run inside the guest.
- See `eng/build-guest-aot.sh` for a Native AOT cross-build example and `eng/fetch-guest-sdk.sh` to fetch the `linux-arm64` SDK for `--mount artifacts/guest-sdk:/sdk:ro`.
- See [Architecture](architecture.md) and [.NET Guest Performance Study](dotnet-guest-performance.md) for details.

## Cache Directory

Downloaded distro images and precompiled ReadyToRun kernels are stored in:
- Linux / macOS: `~/.cache/rulidot`
- Windows: `%LOCALAPPDATA%\Rulidot\cache`
- Override: `RULIDOT_CACHE_DIR`

A distro image that is in the cache is used without asking the release for its index when the index was read less than a day ago, so a run waits for no network before its machine starts.

The cache also keeps small notes of what the kernel file and its saved assembly are (by each file's path, length and time), so that a run with `--precompile` reads of the kernel file only what its start takes and does not hash it again. A kernel file that is replaced is read and noted anew.

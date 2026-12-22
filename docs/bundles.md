# Bundles: an image and its runtime as one executable

This document is the research and the design for `rulic bundle`: an OCI image, the container runtime and Rulidot
itself in one executable file, which runs the image's container when it is started and gives its arguments to the
container's command.

```text
rulic bundle nginx -p 8080:80 -o ./nginx.exe      # a server:  nginx.exe
rulic bundle busybox -o busybox.exe               # a command: busybox.exe ls -la
```

Milestones 1 to 3 are built, and run on Linux (see [As built](#as-built)); the decisions the design asked for were
taken as it proposed them ([Decisions](#decisions)). What is marked *measured* was run with this repository's `rulic`
as a Native AOT executable on Linux x64, with the commands in [Reproducing](#reproducing); nothing was run on Windows
or macOS, and what the design says of those is from their documentation and is marked so.

## In short

- **It is feasible, and most of it is there.** Three things that the Native AOT `rulic` already has make a bundle
  little more than a file format and a second way into the existing code:
  - *The executable needs nothing beside it.* The kernel is linked in, no kernel file and no runtime is looked for
    (architecture.md, The kernel linked ahead of time). A bundle is that executable, unchanged, with the image
    after it: `stub + payload`.
  - *An image's layers are disk images that are read in place.* `LayerDisk` lays the layers' erofs files end to end
    on one read-only disk and answers each read with a read of the file at an offset. Reading them at offsets of
    the executable's own file is the same code with another file and a base offset. Nothing is extracted, so the
    first start is like every other, and the layers are in the system's file cache once for every running copy.
  - *A container runs in the command's own process as fast as in a helper.* `RULIDOT_CONTAINERS_IN_PROCESS=1`
    is there, and one machine per process is all a linked kernel can have and all a bundle needs: 80 ms for
    `run --rm alpine` either way (measured).
- **A bundle is `rulic run`, deferred.** The image is pulled when the bundle is made. Everything else that `run`
  takes from its command line and its surroundings is either written into the bundle as its default or read when
  the bundle runs. So `rulic bundle` takes `run`'s options, with `run`'s meaning, and the three matters below
  (arguments, ports, data) are each a case of "what is fixed when it is made, and what is read when it runs".
- **Arguments.** All of them go to the container, by Docker's rule: they replace the image's `CMD` and follow its
  `ENTRYPOINT`. Rulidot's own settings (hypervisor, memory, CPUs) come from three places, each over the one
  before: the bundle's defaults (`rulic bundle --hypervisor auto -m 2g ...`), the environment (`RULIDOT_HYPERVISOR`
  as today, `RULIDOT_BUNDLE_OPTIONS`), and one reserved word that is looked for in the first argument only:
  `nginx.exe --rulidot -m 2g -p 9090:80 -- nginx -t`. A bundle can be made without the last two.
- **Ports.** `-p` when the bundle is made is its default and can be replaced when it runs. `-P` publishes the
  image's `EXPOSE`d ports under their own numbers where they are free. `-p auto` publishes what the container
  listens on, as it starts listening: the guest's listeners are in its `/proc/net/tcp` (measured), the host reads
  them with a process of the guest's, and adds and removes listeners of its own as they come and go.
- **Data.** Standard input, output and error are the bundle's own, with a terminal when it has one. The
  container's own disk is thrown away at the end (`--rm`), volumes are kept in a directory of the bundle's, and a
  host directory is mounted where `-v` says: an absolute path as written, a relative one from where the bundle
  runs (`-v .:/work -w /work` makes a command that works on the current directory). `-e NAME` passes the host's
  variable when the bundle runs, `-e 'AWS_*'` every one that matches.
- **What it costs.** The stub is 55 MB and the image is not compressed: `busybox.exe` is 59 MB, `nginx.exe` (Alpine)
  124 MB, PostgreSQL 361 MB. Its machine boots at each run (0.2 s for a command, measured); a bundle made or run
  with `--templates` resumes one from a template in the cache instead (0.09 s), which its first run makes.
  Only linux/arm64 images, emulated. The image is as it was when the bundle was made. macOS needs the executable's
  headers changed and a new signature, and Windows may not start an executable past 4 GB.

## What was checked

A 4-core Linux x64 virtual machine, `dotnet publish src/Rulidot.Containers.Cli -c Release -r linux-x64
-p:RulidotAot=true` of this commit (54.6 MB), a store of its own. Process start to exit, in turns, medians and
ranges:

| | | |
|---|---|---|
| `rulic run --rm alpine:3.21 cat /etc/alpine-release`, a helper process (the default) | 80.8 ms (73 to 92) | 31 runs |
| The same in the command's own process (`RULIDOT_CONTAINERS_IN_PROCESS=1`) | 79.9 ms (69 to 87) | 31 runs |
| The same, the executable with 300 MB of random bytes appended to it | 76.7 ms (68 to 86) | 21 runs, against 78.2 ms (69 to 92) without |
| `rulic version`, with the 300 MB and without | 9.7 and 10.2 ms | 21 runs |
| The first run on a store without a template, and the second | 215 to 225 ms, 170 to 183 ms | 3 rounds; 69 to 92 ms from the third run on |
| `run --rm -p 127.0.0.1:P:80 nginx:alpine` in the command's process, to its first `HTTP/1.1 200` | 142 ms (136 to 156) | 11 runs; Debian's `nginx` 162 ms (156 to 172) |
| The same, SIGTERM to the process's exit | 32 ms | 11 runs |

So: an ELF executable does not mind what follows it (the loader maps the segments its program headers name, and
the file's length is not among what it reads); one process is enough; and a bundle of a small server answers a
seventh of a second after it is started. Why the second run after a template is made is slower than the later ones
was not looked into.

What a bundle would hold (`rulic images`' sizes are the layers' erofs images, which is what goes into it):

| Image | Layers | In the bundle | With the stub |
|---|---|---|---|
| `busybox` | 1 | 4.4 MB | 59 MB |
| `alpine:3.21` | 1 | 8.4 MB | 63 MB |
| `redis:7-alpine` | 7 | 40.7 MB | 95 MB |
| `nginx:alpine` | 8 | 69.8 MB | 124 MB |
| `nginx` (Debian) | 7 | 195 MB | 250 MB |
| `postgres:17-alpine` | 9 | 306 MB | 361 MB |

The layers of all six deflate to 36% (620.8 MB to 226.8 MB, level 6), the stub to 47% (25.5 MB), a sandbox's
template to 11% (24.5 MB to 2.7 MB) and the grown data disk image to 1% (9.0 MB to 0.1 MB): a bundle in a zip is
about 40% of itself.

The guest's listeners: in an `nginx:alpine` container, `/proc/net/tcp` has `00000000:0050 ... 0A` (0.0.0.0:80,
listening) as soon as nginx listens, and `/proc/net/udp` is there. The container is in its machine's network
namespace (containers.md, The guest agent), and nothing of the base listens on TCP (kwtty is on vsock), so every
listener there is the container's. There is no `/proc/net/tcp6` (no IPv6 in the kernel).

In the code, what a bundle would use as it is: `LayerDisk` (files at offsets on one disk), `Sandbox` (boot or
resume, `prepare`, `start`, `Forward`, `ForwardUdp`, `MountAsync`), `SandboxTemplates` (keyed by the linked kernel's
identity where there is no kernel file, so every bundle of one build shares a template), `MemoryBlockDevice` (a
copy-on-write disk over an image), `KwsparseImage` (the grown disk), `ContainerFlags` (the options of `run`),
`ConsoleTerminal` (raw mode, resizes), and `LinuxMachine.ForwardPort`, which adds a listener to a running machine.

From Microsoft's documentation:

- Native AOT [does not compile for another operating system](https://learn.microsoft.com/dotnet/core/deploying/native-aot/cross-compile),
  and needs the platform's linker where it runs. `rulic bundle` cannot compile an executable for the image on the
  user's machine; it can only put together one that a release built. That is why a bundle is a stub with data
  after it and not a new program with the image as a resource.
- The [PE format](https://learn.microsoft.com/windows/win32/debug/pe-format) names every part of an image that is
  loaded in its section table; what follows the last section is not mapped. An Authenticode signature is in the
  attribute certificate table, which is "at the very end" of the file, 8-byte aligned, at the file offset the
  optional header's Certificate Table entry gives. A PE32+ image is limited to 2 GB as it is loaded, which a
  payload that is no section does not count toward. (That page says the bytes past the last section are not in the
  signature's hash; the Authenticode specification it links hashes them. A bundle signed after it is made is to be
  checked with `signtool`.)
- .NET's own [single-file deployment](https://learn.microsoft.com/dotnet/core/deploying/single-file/overview) is
  the same shape (a native host with the bundle after it) and finds itself with `Environment.ProcessPath`. On
  macOS the SDK [signs the host ad hoc](https://learn.microsoft.com/dotnet/core/install/macos-notarization-issues)
  after it writes it.
- [WSL 2](https://learn.microsoft.com/windows/wsl/wsl-config#wslconfig) does by default what `-p auto` would
  (`localhostForwarding`: "ports bound to wildcard or localhost in the WSL 2 VM should be connectable from the
  host via `localhost:port`"), runs `wsl ls` in the caller's [working directory](https://learn.microsoft.com/windows/wsl/filesystems#run-linux-tools-from-a-windows-command-line),
  and passes only the environment variables that [`WSLENV`](https://learn.microsoft.com/windows/wsl/filesystems#share-environment-variables-between-windows-and-wsl-with-wslenv)
  names. They are the precedents for the three defaults proposed below.
- On Windows a console's closing is `CTRL_CLOSE_EVENT`, which .NET delivers as `SIGHUP`, and the process has
  [5 seconds](https://learn.microsoft.com/windows/console/handlerroutine#timeouts); since .NET 10 the runtime
  [handles neither that nor SIGTERM](https://learn.microsoft.com/dotnet/core/compatibility/core-libraries/10.0/sigterm-signal-handler)
  by itself. `rulic` registers SIGINT and SIGTERM today.
- The Windows Hypervisor Platform is there from [Windows 10 1803 on x64 and Windows 11 24H2 on Arm64](https://learn.microsoft.com/virtualization/api/hypervisor-platform/funcs/whvcreatepartition#requirements),
  and only where the feature is turned on: a bundle's default for `--hypervisor` can be `auto` at most, never
  `required`, if it is to start everywhere.

Not checked: that Windows refuses to start an executable file past 4 GB (widely reported; the PE specification
does not say so), what an antivirus does at the first start of an executable of hundreds of megabytes, a Mach-O
executable with data after it, and a template that is made on one machine and resumed on another.

## Goals and non-goals

Goals, in order:

1. One file that runs a container like a program: arguments, standard streams, a terminal, the exit status,
   Ctrl-C, with nothing installed and nothing left behind by default.
2. The same for a server: its ports on the host, its data in a place that outlives a run.
3. Made by one command from an image name, on the machine it is for and, with a release's stub, for the others.

Not goals (now): several containers in one bundle (a pod, compose); running in the background or as a service
(the system's own means do that with a foreground program); `exec` into a running bundle; an icon and version
resource of the bundle's own; graphical programs (a bundle of the desktop host); isolation beyond what a
container's machine gives.

## The design

### A bundle is `rulic run`, deferred

`rulic bundle [OPTIONS] IMAGE [COMMAND...] -o FILE` reads as `rulic run [OPTIONS] IMAGE [COMMAND...]` whose
container starts each time FILE is run. That one sentence decides most of what follows:

- What `run` takes from the registry and the store is taken when the bundle is made: the image, by its digest.
- What `run` takes from its command line is the bundle's default: `-e K=V`, `-p`, `-v`, `-w`, `-u`,
  `--entrypoint`, `-m`, `--cpus`, the command.
- What `run` takes from its surroundings is taken when the bundle runs, from the bundle's surroundings: the
  current directory (relative paths of `-v`), the environment (`-e NAME` without a value), the terminal (its
  size, whether there is one), the signals.
- What a container of `run` leaves in the store, a bundle does not leave: it is `--rm`, always, and what is to stay
  is a volume.

`ContainerFlags` (the options of `run` and `create`) is used for both, with three differences in how its values
are read: a bind's source and a variable without a value are kept as written and resolved when the bundle runs
(`DockerSpecs.ParseBind` resolves `.` and `~` and makes the directory as it parses, and `AddEnv` reads the
variable); `-i` and `-t` default to what the bundle's standard streams are; and `-d`, `--rm`, `--restart`, the
health checks and user networks are refused (there is no store and no second container). `--name` names the
bundle.

### The file

```text
0            the stub: rulic for the target, as its release built it, byte for byte
             (zeros to a multiple of 64 KiB)
payload      the layers' disk: their erofs images, lowest first, each at a multiple of 4 KiB as LayerDisk lays them
             out, so that the disk is one stretch of the file
             [a sandbox template (.kwsnap, its chunks page-aligned)]      optional, see State
             [the grown data disk's image (.kwsparse)]                    optional
             the manifest: JSON
             the footer: 64 bytes, its end at a multiple of 16
             [a signature the platform's tools append: Authenticode's certificate table, Mach-O's signature]
```

- **Sections start at multiples of 64 KiB**: a template's chunks are mapped from its file (architecture.md,
  Snapshots; on Linux today), which needs the page's alignment (4 KiB, 16 KiB on Apple silicon, 64 KiB on some Arm64
  Linux) and, should that come to Windows, a view's offset at the allocation granularity (64 KiB).
- **The footer** is found with one read, and says where the manifest is:

  ```csharp
  internal readonly record struct BundleFooter(int Format, long PayloadOffset, long ManifestOffset, long ManifestLength);

  internal static class BundleFile
  {
      public const int FooterLength = 64;
      private static ReadOnlySpan<byte> Magic => "RLDBNDL\n"u8;

      /// <summary>The payload in an executable's file, or null: a plain rulic.</summary>
      public static BundleFooter? Find(SafeFileHandle file)
      {
          // The file's length, or where the signature that follows the payload starts (the PE header's Certificate
          // Table entry, Mach-O's LC_CODE_SIGNATURE): both are in the executable's headers
          long end = PayloadEnd(file);
          Span<byte> footer = stackalloc byte[FooterLength];
          if (end < FooterLength || RandomAccess.Read(file, footer, end - FooterLength) != FooterLength) return null;
          if (!footer.StartsWith(Magic)) return null;
          return new(
              Format: BinaryPrimitives.ReadInt32LittleEndian(footer[8..]),
              PayloadOffset: BinaryPrimitives.ReadInt64LittleEndian(footer[16..]),
              ManifestOffset: BinaryPrimitives.ReadInt64LittleEndian(footer[24..]),
              ManifestLength: BinaryPrimitives.ReadInt64LittleEndian(footer[32..]));
      }
  }
  ```

  The offsets are the file's own, so a signature that is appended later moves nothing. A place in the stub that is
  patched with the offset (what .NET's host has) was not chosen: the compiler may fold a read of constant data, and
  a search of 55 MB at each start is what the footer spares.
- **The manifest** (source-generated `System.Text.Json`, as the executable has no reflection): the format's number;
  the bundle's name; this build of Rulidot and the stub's runtime identifier; the image's reference, digest and
  OCI config as pulled; each section's offset, length and SHA-256; the `ContainerSpec` that `run` would have made,
  with the deferred values as written; the machine's settings (`--hypervisor`, its mode); and what a run may
  change (below).
- **Nothing checks the payload at a start**: hashing 70 MB is tens of milliseconds of a start of 80.
  `--rulidot --verify` checks the sections against the manifest; a signature of the platform's covers the file
  where there is one.
- **Per platform.**
  - *Linux (ELF)*: as above, measured. The stubs are built for glibc and x86-64-v3, as `rulic` is.
  - *Windows (PE)*: the payload is past the last section, where the loader maps nothing. A bundle is signed after
    it is made; the certificate table then follows the footer, and `PayloadEnd` reads its offset from the header.
    A bundle made from a signed stub drops the stub's signature (the table is at the end of the file by
    definition). If Windows does refuse files past 4 GB, larger images are refused when the bundle is made, until
    the payload can be compressed.
  - *macOS (Mach-O)*: every executable on Apple silicon is signed, the stub with the hypervisor's entitlement
    (`Directory.Build.targets`), and a signature covers a file that ends with its `__LINKEDIT` segment. So the
    payload is put inside `__LINKEDIT` (the segment's and the symbol table's sizes raised to the new end, as tools
    that append to Mach-O executables do), and the file is signed again, ad hoc, with `eng/hypervisor.entitlements`,
    by the system's `codesign`. That makes macOS bundles something a Mac makes, until a signer of our own exists.
    Not verified; it is its own milestone.

### Making one

```text
rulic bundle IMAGE [OPTIONS] -o FILE [-- COMMAND [ARG...]]      (options before IMAGE too)

  -o, --output FILE         the executable to write
      --name NAME           the bundle's name: its messages, its data directory (default: FILE without extension)
      --target RID          linux-x64, linux-arm64, osx-arm64, win-x64, win-arm64 (default: this machine's)
      --stub FILE           the rulic executable to make it of (default: this one; for another target, its release's)
      --pull missing|always|never

  the bundle's defaults, as run takes them:
  -e, --env K=V|NAME|PATTERN   --env-file FILE     -w, --workdir   -u, --user   --entrypoint   -h, --hostname
  -p, --publish SPEC|auto[:IP] -P, --publish-all   -v, --volume    --mount      --tmpfs        --add-host
  -m, --memory   --cpus   --network bridge|none   --stop-signal   --stop-timeout   -i   -t
  --hypervisor off|auto|required   --hypervisor-mode latency|efficiency

  --templates                      resume its machine from a template in the cache (default: boot it); a run's too
  --runtime-options all|env|none   what a run may change with --rulidot and RULIDOT_BUNDLE_OPTIONS (default all)
  --data-dir user|exe|PATH         where its volumes are kept (default user)
```

1. The image is pulled as `run` pulls it (`--pull`), and its layers' erofs images are made if they are not there
   (`ImageService.GetLayerImagesAsync`). An image with a layer that has no erofs image (`.unsupported`) is refused:
   a bundle has no way to unpack a root.
2. The options are checked as `create` checks them, and the manifest is made.
3. The stub: this process's own executable where it is a Native AOT `rulic` of the target (its payload left out,
   if it is a bundle itself: any bundle can make another). Otherwise (`--target` of another platform, or `rulic` as
   the framework-dependent tool) the release's archive of the same version and that runtime identifier, checked
   against the release's `SHA256SUMS.txt` and kept in the cache directory, or `--stub`. The payload is the same for
   every target: the guest is linux/arm64 whatever the host.
4. The file is written to a temporary name beside FILE and moved into place, executable.
5. What the user should know is said: the size; the image's digest; the image's `VOLUME`s that no `-v` covers
   ("`/var/lib/postgresql/data` is thrown away at each exit: `-v pgdata:/var/lib/postgresql/data` keeps it");
   absolute host paths in `-v` (they are this machine's); and that the values of `-e K=V` are in the file for
   anyone to read.

### Running one

`rulic`'s `Program.cs` asks `BundleFile.Find` for its own file's payload before anything else (one open and one
read; `rulic version` takes 10 ms today), and with one it is the bundle's program and not the CLI:

1. The manifest is read; the first argument is looked at for `--rulidot` (below); the effective options are the
   manifest's, then `RULIDOT_BUNDLE_OPTIONS`', then `--rulidot`'s.
2. The deferred values are resolved: binds, variables, the terminal.
3. A sandbox is made directly on `Sandbox` (`BootAsync` with the layers as segments of this file, `SetupAsync`,
   `MountAsync`, `PrepareRootAsync`, the forwards, `StartAsync`), without `ContainerService`: there is no record,
   no log file, no network of the store's, no helper. The network is the machine's NAT with the host's names
   (`host.docker.internal`), which `ContainerNetworkBackend` answers today and a bundle needs without the
   networks.
4. The streams are relayed, the signals proxied, and the process ends with the container's exit status.

What differs from a container of `rulic run`:

- **The kernel** is the linked one, and no file is looked for. `LinuxMachine.FindKernel` looks at `RULIDOT_KERNEL`
  and for `kernel/` above the current directory, and a linked executable that finds a file wants it to be its
  own: a command must not behave by where it is run, so a bundle gives the path of no file.
- **The standard streams.** Standard input is kept open (`-i`; a bundle made with `--interactive=false` closes it),
  and there is a terminal (`-t`: raw mode, the window's size and its changes) when standard input and output are
  both one. So `busybox.exe` alone is a shell, `echo hi | busybox.exe wc -c` a filter, and `busybox.exe ls >
  files.txt` writes a plain list. `docker run` is told with `-it`; a program looks.
- **Signals.** Ctrl-C is the container's SIGINT, a second one SIGKILL, SIGTERM stops it, as `run` does. A bundle
  adds SIGHUP: a closed console on Windows leaves 5 seconds, so the stop's wait is cut to fit (the stop signal,
  3 seconds, SIGKILL, the disks synced).
- **Exit status.** The container's. What the bundle itself fails at is 125, as `docker run` has it (126 and 127
  are the agent's already: a command that cannot be run, or is not found).
- **Messages.** Nothing is printed that the container did not print, except errors, and the ports that were not
  published as asked (below). `--rulidot --verbose` shows the machine's log and the start's marks
  (`RULIDOT_TRACE_START`).

**State.** Three things a container's machine has on disk today, and where a bundle has them:

- *The container's disk* (`rw.img`, the overlay's upper directory) is made anew for each run and thrown away: a
  file in a directory of the run's own under the cache directory (not the temporary one, which is memory on many
  Linux systems), removed at the end, and at the next start of any bundle if the run was killed (a lock file says
  whose it is). It is the code path of today (the grown image copied file to file, beside the machine's resume).
  Later, a copy-on-write disk in memory over the grown image (`KwsparseImage.ToMemoryDevice`), which writes no file
  at all and spares the 12 ms the file takes, with a limit to what it holds, for bundles that are commands.
- *The template and the grown disk image*, with `--templates` only (when the bundle is made, as its default, or when
  it runs, over that), are the cache's (`RULIDOT_CACHE_DIR`, `bundles/templates/`), keyed as today. The key has the
  linked kernel's identity and the build, not the image, and the layers' disk is 1 TiB for every image, so all
  bundles of one Rulidot build and one shape (memory, CPUs, volumes) share one template: the first run of any of
  them makes it (0.2 s), and a cache that cannot be written means a boot every time (0.2 s), not a failure. By
  default a bundle's machine boots and nothing stays in the cache after a run: a template is some 25 MB of a
  machine's memory and a grown disk of 9 MB written where the user did not ask for anything to be kept, every
  machine resumed from it shares what the first one's boot made up (the kernel's hash seeds; containers.md,
  Templates), and a program that is run now and then gains little from 0.1 s. A template in the bundle itself (2.7 MB more in a zip, 24.5 MB in the file) would make the first
  run like the others; it waits for the check that a template resumes on another machine than the one that made
  it (in the hypervisor's modes that run the guest's code unchanged, that code may see the host's CPU).
- *Volumes* are in the bundle's data directory: `%LOCALAPPDATA%\Rulidot\bundles\NAME\volumes\` or
  `~/.local/share/rulidot/bundles/NAME/volumes/` (`--data-dir user`), a directory `NAME.data` beside the
  executable (`--data-dir exe`, for a program on a stick), or a path. NAME is the bundle's name as it was made,
  not the file's, which users rename. It is not `rulic`'s store: a bundle depends on nothing installed, and
  `rulic volume rm` must not be what deletes a program's data. A volume is one machine's at a time, as today, so
  a second copy of a bundle with a volume fails with `VolumeInUseException`'s message; bundles without volumes run
  side by side as often as wanted.

### Arguments, and the runtime's own options

**Every argument is the container's.** `nginx.exe A B` is `rulic run IMAGE A B`: the arguments replace the
default command and follow the entrypoint; without arguments the default command runs. kwtty carries the arguments
as an array, so nothing is quoted again. What makes a bundle feel like the program inside is the entrypoint, which
is the bundle's maker's to choose:

```text
rulic bundle busybox -o busybox.exe                       busybox.exe ls -la        (no entrypoint: the arguments are the command)
rulic bundle nginx -p 8080:80 -o nginx.exe                nginx.exe                 (the image's entrypoint and command)
rulic bundle nginx --entrypoint nginx -o nginx.exe        nginx.exe -t              (nginx -t)
rulic bundle python:alpine --entrypoint python3 -v .:/work -w /work -o python.exe
                                                          python.exe script.py      (python3 script.py, in this directory)
```

`--entrypoint` takes one program in Docker's CLI. For a fixed first part of several words, `bundle` takes a JSON
array too, as a Dockerfile does (`--entrypoint '["git","-c","safe.directory=*"]'`); nothing else is added to
Docker's model. (A later nicety, busybox's own: a bundle made with `--command-from-name` runs the name it was
started under as the command, so that hard links `ls.exe`, `grep.exe` to one `busybox.exe` are those programs.)

**Rulidot's options** (the hypervisor and its mode, the memory, the CPUs; for a look inside, the CPU engine and
the log) and the container's (`-p`, `-v`, `-e`, `-w`, `-u`) come from three places, each over the one before:

| | Where | For |
|---|---|---|
| 1 | The bundle: `rulic bundle --hypervisor auto -m 2g --cpus 2 -p 8080:80 ...` | what its maker knows the program needs |
| 2 | The environment: `RULIDOT_HYPERVISOR`, `RULIDOT_HYPERVISOR_MODE` (read by the machine today) and `RULIDOT_BUNDLE_OPTIONS="-m 4g -p 9090:80"` (the options of 3) | a machine's or a service's settings, scripts, anything that wraps the program |
| 3 | The command line, when the **first** argument is `--rulidot`: options up to `--`, the container's arguments after it | a person at a prompt, above all on Windows, where a variable for one command is clumsy |

```text
nginx.exe --rulidot --hypervisor auto -m 2g -p 9090:80
nginx.exe --rulidot -p 9090:80 -- nginx -g "daemon off; worker_processes 2;"   (the arguments replace the image's CMD)
busybox.exe --rulidot -v C:\data:/data -- ls /data
nginx.exe --rulidot --info          (also --help, --version, --licenses, --verify)
```

- Only the first argument is looked at, for that one word. An argument `--rulidot` anywhere else is the
  container's, and `prog.exe --rulidot -- --rulidot` passes it as the first.
- The options are `run`'s, parsed by the same code, so there is one thing to learn and to document. An option of
  the same kind replaces the bundle's: `-p` by container port, `-e` by name, `-v` by target, `-m` and `--cpus`
  whole.
- `--runtime-options env` makes a bundle whose command line is the container's alone, `none` one that takes
  nothing from its surroundings but what its maker deferred. That is for a command's cleanliness, not a lock:
  whoever runs a program can do what the program can.
- `--hypervisor` is `off` unless the bundle says otherwise, as `rulic`'s is; `auto` is a reasonable thing to bake
  in, `required` is not. `--cpu-engine jit|interpreter` would be new to `rulic` (the main CLI has it): those two
  are what a linked executable has, and the second is for finding out whether a fault is the translator's.

Considered and not chosen: options with a prefix anywhere (`--rulidot-memory=2g`), which means reading every
argument of another program's command line; a block in GHC's manner (`+RTS ... -RTS`), the same with more to type;
the environment alone, which is the right way for a service and a poor one for `cmd.exe`; and a file beside the
executable, which is no longer one file (it can be added later, between 1 and 2).

### Ports

Three ways, which can be combined:

1. **`-p [IP:][HOST:]PORT[/udp]`**, when the bundle is made or when it runs: `run`'s, with `run`'s meaning (all
   addresses unless one is given; a port that is taken is an error, 125, with Docker's message).
2. **`-P`**: the image's `EXPOSE`d ports, known when the bundle is made and listened on before the container
   starts. `run -P` gives each a free port, which suits a test and not a program. A bundle asks for the same
   number on 127.0.0.1; where that cannot be had (taken, or below 1024 without the right), the number plus 8000
   for a port below 1024 (80 as 8080, 443 as 8443), then a free one; and it says where each port is when it is
   not where it was asked for:

   ```text
   nginx: port 80 is at http://127.0.0.1:8080
   ```

3. **`-p auto`** (or `-p auto:IP`): what the container listens on, as it listens (WSL 2's `localhostForwarding`).
   The host reads `/proc/net/tcp` of the machine (its network namespace is the container's) with a process of the
   guest's (BusyBox's `cat` over kwtty), every 20 ms in the container's first second, every 100 ms until the tenth,
   every second after, and adds a `PortForward` for each listener that came (the number and the address by the rule
   of `-P`) and disposes the one of a listener that went, saying so on standard error (`nginx: port 80 is at
   127.0.0.1:8080`). A port published otherwise is left to that. UDP is the same over `/proc/net/udp` and
   `UdpPortForward`, later. Listeners on the container's loopback are forwarded too: a published port reaches the
   guest's 127.0.0.1.

   The design had a command of the agent's that would read the table in a loop and write what changed
   (`rulidoc listeners`), which spares a process's start per read (some 2 ms of the guest's at first, less once its
   code is translated); a read by a process needs nothing new in the guest, and was built first. Two ways without
   polling, for later: a hook
   in the kernel that tells the host when a socket starts and stops listening (the kernel is ours, and
   `kernel/patches` has two drivers of that size), or a seccomp filter on `listen` with the agent as its
   supervisor (the kernel has `user_notif`; it costs a filter on every system call of the container and makes the
   agent something whose death stops the container's listens).

`-P` and `-p auto` listen on 127.0.0.1, not on every address: a program that someone downloaded and started
should not be reachable from the network without being told to, and on Windows a listener on every address asks
the firewall's question. `-p 0.0.0.0:80:80`, or `-p auto:0.0.0.0`, says so. Whether an explicit `-p 8080:80` in a
bundle should also mean 127.0.0.1 (against Docker's meaning, which `rulic run` has) is an open question.

Out of a container, nothing changes: the NAT, and `host.docker.internal` for the host's loopback.

### Mounts, volumes and the environment

**The principle is the deferred `run`'s**: what the maker writes is the default, what depends on where the bundle
runs is read there, and a run can add to both (`--rulidot -v ... -e ...`) unless the bundle was made with
`--runtime-options none`.

| | When it is made | When it runs |
|---|---|---|
| `-v /abs/dir:/target` (`C:\dir:/target`) | the path as written (the summary warns: it is this machine's) | mounted over 9P, as today |
| `-v ./dir:/target`, `-v .:/work` | kept as written | from the current directory; made if missing, as `run` makes it |
| `-v ~/dir:/target` | kept as written | from the user's home |
| `--mount type=bind,source=conf,target=/etc/app,relative-to=exe` | kept as written | from the executable's directory (`relative-to=cwd`, the default, or `home`) |
| `-v NAME:/target` | the name | a volume in the bundle's data directory, made at its first use with the image's content there (copy-up) |
| `--tmpfs /run` | as written | a tmpfs in the guest |
| `-e K=V` | the value (readable in the file) | set |
| `-e NAME` | the name | the host's variable, if it is set (what `run -e NAME` takes when it is typed) |
| `-e 'AWS_*'` | the pattern | every variable of the host that matches |
| `--env-file FILE` | the file's lines, each as an `-e` above | |
| nothing | | the image's environment alone |

- **"All or some".** The default is none: a container that sees nothing of the host but its streams. Some is the
  table. All is said by its maker in two words, not by a switch of its own: `-v /:/host` (every drive as
  `/host/c`, `/host/d` on Windows) and `-e '*'`. With `-e '*'` the variables that mean something else in the guest
  are left out (`PATH`, `HOME`, `USER`, `SHELL`, `PWD`, `TMP`, `TEMP`, `TMPDIR`, `LD_*`, `HOSTNAME`), since the
  image's own are what its programs need. Shells expand `~` and `$VAR` before `bundle` sees them; a maker who wants
  them deferred quotes them.
- **A command on the current directory** is `-v .:/work -w /work`: `python.exe script.py`, `busybox.exe ls`. Paths
  in arguments are not rewritten: `tool.exe C:\data\in.txt` passes that text. A bundle that mounts `/` can be
  given `/host/c/data/in.txt`.
- **Consent.** What the bundle's own options take of the host (its binds: `-v` or `--mount` of a host path, whatever
  path, `.` and `..` too; and the host variables it names, `-e NAME` and `-e 'AWS_*'`) is asked for before the run
  mounts or passes any of it, and before a missing directory of it is made. The run's own options (the
  environment's, `--rulidot`'s) are the runner's doing and are not asked about, and one of them on the same target
  or for the same variable takes the bundle's place. On a terminal (its standard input and error both one) the run
  lists each, short enough to be read at a glance (people skim a prompt, and a long one is misread), the host
  path as it is now and the variables by name, never their values, and asks: `y` this time, `a` always for this
  bundle, anything else no (exit code 125, nothing mounted or made):

  ```text
  tool wants access to:
    /home/u -> /data (read-write)
    /home/u/project/out -> /out (read-write, will be created)
    env AWS_* (AWS_ACCESS_KEY_ID, AWS_SECRET_ACCESS_KEY)
  Allow? [y]es, [a]lways, [N]o:
  ```

  Without a terminal it refuses, saying how to allow it:
  `--rulidot --allow-host-access` or `RULIDOT_BUNDLE_OPTIONS=--allow-host-access` (which a bundle's own options
  cannot carry: there they are ignored), `RULIDOT_BUNDLE_ALLOW_HOST_ACCESS=1` (any bundle, also one made with
  `--runtime-options none`), or `a` once on a terminal. "Always" is a file in the user's own directory
  (`.allowed/DIGEST.json` under `~/.local/share/rulidot/bundles/`), named by the digest of the bundle's manifest,
  never in the bundle's data directory, which may be beside the bundle and go with it; a bundle made again, or
  another of the same name, is asked anew, and deleting the file asks again (`--info` names it). `rulic bundle`
  lists what the bundle will take, as written (`host access (asked before it runs):`, then `.. -> /data
  (read-write)`, `env AWS_*`).
- **Bind mounts are 9P**, with its limits (containers.md: every file shows as uid 1000, `chown` is ignored, no hard
  links), and a database's data belongs in a volume, which is a disk.
- **Volumes and `VOLUME`.** An image's `VOLUME` paths get nothing by themselves: with `--rm` Docker's anonymous
  volumes would go with the container anyway. The maker is told (Making one, 5), and names the volumes that are
  to stay. `--rulidot --data-dir DIR` moves the bundle's data for a run.
- **Files in and out without a mount** are the standard streams (`tar`, a filter); `cp` needs a container that
  outlives a command and is not a bundle's.

### What a bundle tells of itself

`--rulidot --info`: the bundle's name, the image's reference and digest and when it was pulled, the Rulidot build,
the defaults (the command, the ports, the mounts, the variables' names and the deferred ones), what a run may
change, and the sizes. A bundle that mounts `/` or passes every variable says so here, for whoever is handed one.

`--rulidot --licenses`: the notices. A release's archive has `LICENSE`, `THIRD-PARTY.md`, `COPYING` and
`SOURCE.md` beside `rulic`, because the executable has the kernel in it (GPL-2.0, README.md, License). A bundle has
nothing beside it, so they are in it (resources of `rulic`, so in every stub) and this prints them. The image's programs have licenses of their own, and
handing a bundle to someone is distributing them too, as it is for the image; that is the maker's to see to, and
the summary says so.

## As built

Milestones 1 to 3, in `Rulidot.Containers` (`Bundles/`: the file, the manifest, making a bundle and running its
container) and `rulic` (`BundleCommands.cs`: `rulic bundle`; `BundleProgram.cs`: the options as a run reads them, and
the program a bundle is).

- **The file** is as designed: the stub byte for byte, the layers' disk from a multiple of 64 KiB (each layer at a
  multiple of 4 KiB from the first, as `LayerDisk.Layout` lays a disk of layers out), the manifest at a multiple of
  16, and a footer of 64 bytes with a mark at each end. The footer's payload offset is the stub's length, so a stub
  taken back out of a bundle (`rulic bundle --stub other.exe`) is the stub that went in. A PE stub with a signature
  goes in without its certificate table, the table's entry emptied; a PE bundle signed afterwards is read up to its
  table. A Mach-O stub is refused. The notices (`LICENSE`, `THIRD-PARTY.md`, `kernel/COPYING`,
  `kernel/SOURCE.md`) are resources of `rulic` itself, so every bundle has them in its stub and `--rulidot
  --licenses` prints them: they are not in the payload.
- **Running** is a `Sandbox` made by `ContainerBundle.StartAsync`, without `ContainerService`: the layers' disk is
  a `LayerDisk` over stretches of the bundle's own file (`SandboxOptions.LayersInFile`), the root is made of them
  alone (`Sandbox.PrepareLayersRootAsync`: no unpacking), and the network backend answers the host's names and goes
  out through the host's sockets (`BundleNetworkBackend`; `--network none` reaches the host's loopback alone, as
  `rulic run --network none` does). How a spec is laid over the image's config is the code that
  `ContainerService.CreateAsync` has always used, moved where both call it (`ContainerConfigs.Resolve`). The
  machine runs the linked kernel by a path where no file is, so that no `kernel/` near where it is run changes it.
- **A run's things** are in the cache directory (`RULIDOT_CACHE_DIR`, else `~/.cache/rulidot`,
  `%LOCALAPPDATA%\Rulidot\cache`): `bundles/runs/PID-XXXXXXXX/` for a run's disk and anonymous volumes, held by a lock
  while it runs and removed after it (a run that was killed leaves one, which the next run of any bundle removes),
  and, with `--templates`, `bundles/templates/` for the templates and grown disks, shared by every bundle of a build
  (`BundleRunOptions.SandboxTemplates`, false by default). Named volumes are
  in the data directory, under `volumes/NAME/` as a store has them, and each is one run's at a time.
- **The options** are `run`'s, parsed by `run`'s code (`ContainerFlags`) in a bundle's mode: a bind's host path and
  `-e NAME` are kept as written when the bundle is made and resolved when it runs, `-e` takes patterns, `--mount
  type=bind` takes `relative-to=cwd|exe|home`, `--entrypoint` takes a JSON array, `-p` takes `auto[:IP]`, and the
  options a bundle cannot take (`-d`, `--restart`, the health checks, `--label`, `--network-alias`, `--ip`, other
  networks) are refused with a reason. The manifest keeps them as words in the order they were written
  (`["--publish", "8080:80", "--env", "A=1"]`), read again at each run, after them the environment's
  (`RULIDOT_HYPERVISOR`, `RULIDOT_HYPERVISOR_MODE`, `RULIDOT_BUNDLE_OPTIONS`) and the command line's. `rulic bundle`
  takes its options before or after the image, and the command after `--`.
- **As main's containers have it since** (merged after the first build): the manifest is read and written by code
  of its own with `Utf8JsonReader` and `Utf8JsonWriter` (`BundleJson`), not by the serializer, its image's config
  being the config file as pulled, read as the store reads it (`OciJson.ReadImageConfig`); a run's directory is
  named with `HostRandom`, so a run loads no OpenSSL; and the container's main process, which now syncs the disks
  after its command, is waited for as `rulic` waits for it (its command's end is the container's for a stop, and
  the process has `Sandbox.SyncTimeout` after it).
- **Consent to the host** (Mounts, volumes and the environment: Consent) is `BundleConsent` and
  `BundleSettings.HostAccess` in `rulic`: the options are resolved first with nothing made
  (`ContainerFlags.CreateMissing`, `DockerSpecs.ParseBind(create: false)`), what of them is the bundle's own (by the
  layer it came from) is asked for, and only then are they resolved again, missing directories made, and the
  machine started. `--info`, `--help` and the like make nothing either. `ContainerBundle.ManifestDigest` (the
  manifest's SHA-256, by main's `ManagedSha256`: no OpenSSL) and `ContainerBundle.UserDirectory` name the record.
- **The stub must have the kernel linked in.** A `rulic` published with `-p:PublishAot=true` alone had none (the
  kernel was linked only with `-p:RulidotAot=true` and a runtime identifier), made bundles of itself that failed
  as they ran (`unkernel.wasm was not found`), and could not run a container itself either: such a publish now
  links the kernel in too (`eng/RulidotTool.targets`), `rulic bundle` refuses a `rulic` without it, and a bundle
  made of one says why it cannot run. A `--stub` is not looked into: it is to be a release's, or one published so.
- **Not built:** `--target` (a release's stub fetched by runtime identifier), Mach-O, UDP for `-p auto`, a template
  in the bundle, compression, and the start from a snapshot taken when the bundle is made.

**Measured**, on the 4-core Linux x64 virtual machine of What was checked, with `rulic` of this branch published
with Native AOT (55.1 MB) and the store of the measurements above. The machine was busier than when those were taken:
the comparisons in turns are what count. The first table was taken when bundles had templates by default, as
`rulic run` has them: it compares like with like.

| | | |
|---|---|---|
| `busybox.exe true` (a bundle of `busybox`, 59.3 MB), resumed from a template | 96.3 ms (86 to 124) | 31 runs, in turns with the next two |
| `rulic run --rm busybox true` in the command's process | 112.3 ms (97 to 188) | |
| `rulic run --rm busybox true` (a helper process) | 120.0 ms (99 to 167) | |
| `busybox.exe --rulidot --version` (the manifest read, no machine) | 16.0 ms (13 to 28) | 31 runs |
| `nginx.exe` (`nginx:alpine`, 124.2 MB) to its first `HTTP/1.1 200` | 180 ms (148 to 250) | 11 runs; `rulic run --rm` in process 178 ms (163 to 270) |
| SIGTERM to `nginx.exe`'s exit | 32 ms | 11 runs |
| A bundle of `nginx:alpine` with `-p auto`, to its first `200` on 127.0.0.1:80 | 190 ms (147 to 263) | 11 runs, in turns with `-p 127.0.0.1:8080:80`: 184 ms (156 to 216) |
| `busybox.exe true` on a cache without templates, then the next runs | 280 to 413 ms, 258 to 344 ms, then 90 to 142 ms | 3 rounds |

Templates off (the default) and on, with the Native AOT `rulic` of the change that turned them off, in turns:

| | Boots (default) | `--templates` | |
|---|---|---|---|
| `busybox.exe true` | 198.8 ms (180 to 229) | 86.7 ms (79 to 99) | 31 runs |
| `nginx.exe` to its first `HTTP/1.1 200` | 253 ms (238 to 289) | 156 ms (144 to 202) | 11 runs |
| What stays in the cache after a run | nothing (`bundles/runs/` empty) | 2 files, some 34 MB | |

After main's changes to a container's start were merged (JSON without the serializer, no OpenSSL, the compiler left
out of the executable, the agent kept running in a template; `-p:PublishAot=true`, 51.5 MB), `busybox.exe true`,
15 runs in turns: 131.1 ms (128 to 137) booted, 42.4 ms (39 to 47) with `--templates`.

By hand: arguments, exit codes and standard input (`echo piped | busybox.exe wc -c`); a terminal when there is one
(`script` gave `/dev/pts/0`, `24 80`, `TERM=xterm`) and none when standard input is not; `--rulidot -p ... --` and
`RULIDOT_BUNDLE_OPTIONS="-e GREETING='hi there' -m 512m"`; `-P` with port 80 taken on the host (`web: port 80 is at
127.0.0.1:8080`); `-v .:/work -w /work` on the current directory, and a named volume kept across runs; `--info`,
`--verify`, `--version`, `--licenses`; `-p auto` with nginx (`web: port 80 is at 127.0.0.1:80`); the guide's
`python:3-alpine` bundle with `--entrypoint python3 -v .:/work -w /work` running a script of the current directory
with its arguments, its files, and `sys.exit(42)` as the exit code. Signals, from a parent that does not ignore them: `sleep` as PID 1 ignores a
first SIGINT and a second ends it (137, in 30 ms); a shell that traps SIGINT or SIGTERM ends by its trap; SIGHUP
stops `sleep` in 4.1 s (3 s, then SIGKILL). Tests (`BundleTests.cs`): the file's format, PE stubs with and without
signatures, layers in one file read as layers in files, the options' layers and what a bundle refuses, and, in this
process's machines, a bundle of the tests' image run to its end (streams, exit code, hostname, the layers' whiteouts),
volumes kept and host directories mounted, published ports and the stop, ports published and closed as the container
listens, a volume one run's at a time.

## Alternatives

- **Extracting at the first start** (what the single file of `SINGLE_FILE=1` does with its 100 MB, to `~/.net`):
  twice the disk, a slow first run, files to clean up, a directory that must be writable. Reading in place needs
  none of it. Extraction comes back only with a compressed payload, and even then a disk that decompresses blocks
  as they are read (an index of chunks, decompressed on the host, which is native code where erofs' own
  compression would be the guest's) keeps the file whole.
- **A store in the bundle** (`images.json`, blobs and layers as the engine's store has them, and `ContainerService`
  over it): less new code at first, and `exec`, `logs` and `ps` for free, but a record, a log and locks written at
  each run, in a place that must be writable, and cleaned up after a kill. The design keeps that door open (a
  bundle could register its container in a store when asked to) without paying for it in a command's start.
- **A smaller stub.** `rulic` whole is 55 MB, 19 of them the SMP kernel, and the registry client, the Engine API
  server and the CLI are in it. A runtime of its own for bundles of one CPU would be 30 to 35 MB (a guess: `rulic`
  without the SMP kernel was 36 MB). `rulic` itself is
  proposed first: nothing new is built or released, any `rulic` can make a bundle of itself, and any bundle can
  make another.
- **One erofs image instead of the layers.** The layers as they are in the store cost a loop device and a mount
  each (nginx has eight) and keep what upper layers delete. Merged when the bundle is made (`ErofsReader` reads
  the overlay's view already), they are one mount and no overlay's lower stack. An optimization, after it is
  measured.

## Milestones

1. **A bundle that runs** (Linux, then Windows). *Built, Linux; not run on Windows.* The file's format and `BundleFile`; `LayerDisk` over segments of
   one file; the bundle's program on `Sandbox` (arguments, streams, the terminal, signals with SIGHUP, the exit
   status, 125); `rulic bundle` with this executable as the stub and the options that need nothing deferred (`-e
   K=V`, `-p`, `-w`, `-u`, `--entrypoint`, `-m`, `--cpus`, `--hypervisor`, the command); the run's own disk and its
   cleaning up; templates in the cache; `--rulidot --info`, `--help`, `--version`, `--licenses`. Tests: bundles of
   busybox, alpine and nginx made and run by the release's Native AOT build on Linux; a smoke test of one on each
   Windows runner (which is also the first check of the 4 GB and the antivirus questions).
2. **Options when it runs, and data.** *Built.* `--rulidot ... --` and `RULIDOT_BUNDLE_OPTIONS`, `--runtime-options`;
   deferred binds (relative, `~`, `relative-to`), `-e NAME` and patterns; volumes and `--data-dir`; `-P` by the
   bundle's rule and the line that says where a port is.
3. **Ports as they are listened on.** `rulidoc listeners`, forwards added and removed while the machine runs,
   `-p auto`; then UDP. *Built for TCP, by a process that reads the table (Ports, 3).*
4. **Other targets.** `--target` and `--stub` with the release's stubs; Mach-O (the segment, the signature) on
   macOS; a signed Windows bundle found and verified. *In part: `--stub` takes another platform's executable (ELF
   or PE, a signed PE's signature left out), and a signed bundle's footer is found before its certificate table
   (both by tests of the format only); `--target`, which would fetch the release's, and Mach-O are not built (a
   macOS stub is refused).*
5. **Smaller and sooner.** A template in the bundle; the run's disk in memory; one erofs image; a compressed
   payload; the stub without what a bundle does not use. Then the start that has no `prepare` at all: a snapshot
   taken when the bundle is made, after the root is assembled (its disk as it was then, in the bundle, under a
   copy-on-write disk at each run), and one day after the program is ready, for programs that take seconds to
   come up. The second needs a main process whose streams can be attached to again after a restore, which kwtty's
   sessions cannot do today (architecture.md, Snapshots).

## Decisions

Taken as the design proposed them:

1. **The reserved word** is `--rulidot`, as the first argument only (not a prefix on each option, not the
   environment alone).
2. **`-p 8080:80` in a bundle listens on every address**, as in Docker and `rulic run`: one meaning of `-p`
   everywhere. `-P` and `-p auto` listen on 127.0.0.1 unless told otherwise.
3. **`-p auto` is not a default**: the bundle's maker (or its runner) asks for it.
4. **Volumes are in the user's data directory**, by the bundle's name, unless the bundle is made with `--data-dir
   exe` or a path.
5. **The stub is `rulic` whole.**
6. **A bundle is not seen by `rulic`** (`ps`, `exec`, `logs`, `stop`): not in these milestones.
8. **What a bundle takes of the host is asked for at its run** (decided after the first build, where a bundle made
   with `-v ..:/data` mounted the parent of wherever it was run, read and written, without a word): a run asks on
   the terminal before it mounts a host path of the bundle's own options or passes a host variable they name, once
   or for good; without a terminal it refuses unless the run allows it. The maker is told what the bundle will
   take, as it is made (Mounts, volumes and the environment: Consent).
7. **Templates are off by default** (decided after the first build, which had them on as `rulic`'s containers do):
   a bundle's machine boots, and `--templates` asks for a template in the cache, when the bundle is made (its
   default) or when it runs (`--rulidot --templates`, `--rulidot --templates=false`, or
   `RULIDOT_BUNDLE_OPTIONS`), each over the one before.

## Open questions

What is not known:

- **Windows**: whether a file past 4 GB starts; what Microsoft Defender and SmartScreen make of an unsigned
  executable of 100 MB that listens on a port, and what its first start costs; that reading the running
  executable's own file with a second handle is as free as it is elsewhere.
- **macOS**: all of the Mach-O part, and whether a `__LINKEDIT` of a gigabyte is acceptable to the loader.
- **Templates across machines** (above), which decides whether a bundle can carry one.
- **Size.** A 55 MB floor is much for `busybox.exe`. Compression and the smaller stub are known ways down; neither
  is needed for a first version to be useful.
- **The image goes stale.** A bundle is its image at the day it was made, with whatever was wrong in it. `--info`
  says which, and making it again is one command; nothing updates by itself.

## Reproducing

```bash
dotnet publish src/Rulidot.Containers.Cli -c Release -r linux-x64 -p:RulidotAot=true -o /tmp/aot
export RULIDOT_CONTAINERS_DIR=/tmp/bundle-store
rulic=/tmp/aot/rulic
$rulic pull alpine:3.21 && $rulic pull busybox && $rulic pull nginx:alpine && $rulic images

# One process or two (medians of 31 runs of each, in turns)
$rulic run --rm alpine:3.21 cat /etc/alpine-release
RULIDOT_CONTAINERS_IN_PROCESS=1 $rulic run --rm alpine:3.21 cat /etc/alpine-release

# An executable with something after it
cp $rulic /tmp/rulic-plus && head -c 300M /dev/urandom >> /tmp/rulic-plus
RULIDOT_CONTAINERS_IN_PROCESS=1 /tmp/rulic-plus run --rm alpine:3.21 cat /etc/alpine-release

# The first run: without $RULIDOT_CONTAINERS_DIR/templates/*, then with them

# A server in the command's process, and what it listens on
RULIDOT_CONTAINERS_IN_PROCESS=1 $rulic run --rm -p 127.0.0.1:18080:80 nginx:alpine &   # poll :18080 for the first 200
$rulic run -d --rm --name web nginx:alpine && $rulic exec web cat /proc/net/tcp && $rulic stop web

# Bundles (As built)
$rulic bundle busybox -o busybox.exe && ./busybox.exe uname -a && echo piped | ./busybox.exe wc -c
$rulic bundle busybox --templates -o busybox-t.exe    # or: ./busybox.exe --rulidot --templates -- true
$rulic bundle nginx:alpine -p 8080:80 -o nginx.exe && ./nginx.exe --rulidot --info
./nginx.exe &          # poll :8080 for the first 200, then kill -TERM
$rulic bundle nginx:alpine -p auto --name web -o web.exe && ./web.exe     # web: port 80 is at 127.0.0.1:80
dotnet test --project tests/Rulidot.Containers.Test -c Release -- --filter-class '*Bundle*'
```

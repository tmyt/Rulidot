# Containers: research and design

This document is the research and the design for running OCI (Docker) images on Rulidot: pulling an image,
running it as a container, and connecting that to the ecosystem through a Docker-compatible API, so that
[Aspire](https://aspire.dev) and [Testcontainers for .NET](https://dotnet.testcontainers.org) can use Rulidot in
place of Docker. Milestones 1 to 7 are built (see [Milestones](#milestones)): images, containers in helper
processes, volumes and files, the Engine API daemon, networks, machines that are taken apart when they end (their
kernel kept for the next one, and helper processes kept ready by the daemon), terminals (`run -it`, `attach`,
`exec -it`), health checks and restart policies, and the `docker` CLI, Testcontainers and Aspire run against it; each part has an *As built* note below. What is marked *verified* was run in this repository's
guest, with the commands in [Reproducing](#reproducing).

## In short

- **It is feasible.** The guest kernel has what containers need: all eight namespaces, cgroup v2 (with the `pids`
  controller, `cgroup.freeze` and `cgroup.kill`), overlayfs, erofs, ext4, loop devices, veth, bridges, seccomp
  filters. Images of linux/arm64 run as they are: the official `alpine`, `redis` and `postgres` images were pulled
  from Docker Hub, unpacked and run in the guest in namespaces of their own, Redis answered the host through a
  forwarded port, and PostgreSQL ran `initdb` and accepted connections 3 s after it was started (12 s when guest
  code still ran on kwemu's JIT).
- **One micro-VM per container.** Each container is a `LinuxMachine` of its own (a sandbox), booted on the bundled
  base initramfs (`kw.root=base`, BusyBox and kwbox, no distro image), with the image's layers as read-only disks
  under an overlay and a writable ext4 disk. A machine with one CPU boots and runs a program in 0.3 s with the
  precompiled kernel, four run side by side in one process, and each costs some 95 MiB besides what its guest uses.
  Containers then get their own CPU thread, their own loopback (no port conflicts) and their own memory limit,
  which a shared VM on the UP kernel would not give them.
- **Images are pulled and converted on the host.** A C# client of the OCI distribution API pulls the linux/arm64
  variant (the guest runs aarch64 code only), and each layer becomes an erofs image once, cached by its chain ID.
  Unpacking in the guest works too (the prototype did it, and containers did until milestone 8) but takes seconds
  for `postgres:17-alpine` and a copy of the image on every container's disk.
- **The container is started by the guest's own tools.** A script on the base initramfs assembles the root,
  enters new mount, PID, UTS and IPC namespaces (`unshare`), moves the root in place (`mount --move` and `chroot`:
  `pivot_root` is not allowed out of an initramfs) and runs the entrypoint as PID 1. `docker exec` is `nsenter`
  into those namespaces. Both run over kwtty, so stdio, exit status and signals use what `LinuxMachine` already has.
- **Three layers of API.** A library (`Rulidot.Containers`: images, containers, networks, volumes), a Docker
  Engine API daemon on top of it (an HTTP/1.1 server of its own on a Unix socket, a named pipe or TCP), and a CLI
  (`rulic`) that a human uses like `docker`.
- **Testcontainers: feasible**, as a client of the Engine API: it pins API version 1.44 and uses some 30 endpoints.
  Its resource reaper (Ryuk) can be emulated by the daemon. What it cannot run is an image without a linux/arm64
  variant: SQL Server (`mcr.microsoft.com/mssql/server`, 2022 and 2025) and the classic Cosmos DB emulator among
  them. *Verified* with Testcontainers 4.17 (milestones 4 and 5): generic containers, networks with aliases, its
  PostgreSQL and Redis modules.
- **Aspire: feasible with the real `docker` CLI** pointed at the daemon (`DOCKER_HOST` or a docker context). Aspire's
  orchestrator (DCP) runs the `docker` executable from `PATH`, checks its version (25 or later) and parses its
  output, so a `docker` look-alike would have to reproduce Docker's output exactly; the daemon only has to answer
  the Engine API as Docker does, `/events` included. Aspire's container tunnel needs `docker build` and a binary of
  the host's architecture, so it is turned off (`ASPIRE_ENABLE_CONTAINER_TUNNEL=false`) and containers reach the
  host through `host.docker.internal`, which the guest's NAT already maps to the host's loopback. *Verified* with
  Aspire 17.0.1 under `aspire run` (milestone 5): Redis, PostgreSQL, nginx, a process on the host and containers
  that reach each other by their resource names, persistent containers across runs.
- **What it costs.** Guest code is emulated: start-up and CPU-bound work take seconds where Docker takes
  milliseconds (the numbers below). There is no `docker build` at first, no IPv6, and bind mounts go through 9p
  (files show as uid 1000, `chown` is ignored).

## What was checked

### The guest kernel

On the repository's kernel with Alpine (`--user root --exec`), then on the base shell (`--distro none`):

| Feature | Result |
|---|---|
| Namespaces | `cgroup ipc mnt net pid time user uts` in `/proc/self/ns`; `unshare -m -u -i -n -p -f --mount-proc` gives PID 1, its own hostname and its own loopback; `unshare -U -r` maps root |
| cgroups | cgroup v2 mounted by the base's `rc`; controllers: `pids` only; `cgroup.freeze`, `cgroup.kill`, PSI files |
| File systems | `overlay erofs ext2/3/4 squashfs 9p fuse tmpfs vfat exfat iso9660` (`/proc/filesystems`) |
| Block | kwblk disks (`/dev/wd*`, at most 16, attached at boot only: the driver has no hot-plug), `/dev/loop-control` and `losetup` |
| Network devices | `veth`, `bridge`, `dummy` created with `ip link add`; `/dev/net/tun`; `ip_forward`; no IPv6; `/proc/net/ip_tables_names` absent |
| Security | seccomp filters (`kill_process ... user_notif ... allow`), full capabilities as root |
| Root | an overlay of the distro image with `pivot_root` working (Alpine); the base shell's root is the initramfs (rootfs), out of which `pivot_root` fails with EINVAL, as on any Linux, so a container root there is moved in place with `mount --move` and entered with `chroot` |
| Tools | BusyBox 1.37 in the base initramfs: `unshare nsenter chroot switch_root pivot_root setpriv losetup mount ip brctl nc tar timeout`; kwbox (`tty serve`, `9p`, `vsock connect/listen`, `growfs`, `hotplug`, ...) |

### Running images (the prototype)

A Python script pulled the linux/arm64 manifests and layers from Docker Hub, the directory was mounted into the guest
(9p), and a shell script on the base shell unpacked the layers onto a tmpfs (`tar -xzf` per layer, whiteouts
removed), set up `/proc`, `/sys`, `/dev`, `/tmp` and `resolv.conf`, and ran the image's entrypoint and command in
`unshare -m -u -i -p -f` with the root moved in place and the image's working directory. 4-core x64 host,
precompiled kernel, `--mem 1024` (2048 for PostgreSQL); one run each:

| Image | What ran | Result |
|---|---|---|
| `alpine:3.21` | `cat /etc/os-release; ps; wget http://example.com` | PID 1 in its namespace, its own hostname, the NAT works; 2.3 s from the host's command line to exit, the CLI's start included |
| `redis:7-alpine` | `docker-entrypoint.sh redis-server` (which `chown`s `/data` and drops to `redis` with su-exec) | listening; the host's `PING`, `SET`, `GET` through `--forward 16379:6379` answered `+PONG +OK v` |
| `postgres:17-alpine` | `docker-entrypoint.sh postgres` with `POSTGRES_PASSWORD` (initdb, then the server) | ready 3 s after the start (12 s on kwemu's JIT, which the kernel had then). Unpacking its 296 MB in the guest took 9 s (15 s) |
| `redis:7-alpine` (running) | `nsenter -t PID -m -u -i -p -r -w sh -c ...` from the base shell | the exec sees the container's PIDs (it is PID 11, the container's init PID 1), hostname and root; `setpriv --reuid=999 --regid=1000` switches the user; SIGTERM to PID 1 without a handler is ignored (as in Docker), SIGKILL ends it |

Things the prototype showed that the design takes care of: an image's `WorkingDir` must be applied (Redis's
entrypoint `chown`s the current directory, which was `/`); the guest's default `RLIMIT_NOFILE` is 4,096 (Redis
lowered `maxclients`; Docker gives 1,048,576); IPv6 sockets fail (`errno 97`), which images tolerate.

Not verified: [crun](https://github.com/containers/crun) (a static arm64 binary of 1.8 MB) as the guest's OCI
runtime. Running it in the guest was refused by this session's permission policy, so whether kwemu runs it (it uses
`clone3`, the new mount API, and copies itself to a memfd) is open.

### Machines in one process

A file-based app (`#:project src/Rulidot`) started machines with `kw.root=base`, 512 MiB and the precompiled
kernel, and ran a shell loop of 20,000 iterations in each:

| | Wall time | Working set | Threads |
|---|---|---|---|
| 1 machine | 3.3 s | 164 MiB | 50 |
| 4 machines at once | 4.5 s | 447 MiB | 161 |

Starting and stopping machines one after another (`ExecuteAsync("true")`, 256 MiB) takes 0.27–0.39 s each, and the
process grows by about 85 MiB a machine (145 MiB after the first, 2,047 MiB after the 24th): kernel load contexts are
never unloaded (`KernelLoadContext`), and the threads of a stopped machine's tasks, with its memory, stay until
the process exits (architecture.md, Exit). From the 17th machine on, a start takes 1.2 s: past
`KernelHost.MaxCpus` loads, the precompiled image is loaded again without its native code and the JIT compiles the
kernel. A host that runs machines for a long time (the daemon) needs either the kernel's instances reused or a
process per machine: see [Processes](#processes). (Milestone 6 made the first: a disposed machine is taken apart and
its kernel taken by the next machine; 24 machines one after another leave the process at 134 MiB, and each starts in
0.18 s.)

### Images for linux/arm64

The registries' indexes, read on 2026-12-10:

| Image | linux/arm64 |
|---|---|
| `postgres`, `redis`, `valkey/valkey`, `rabbitmq`, `mongo`, `mysql`, `mariadb`, `nginx`, `nats`, `apache/kafka`, `confluentinc/cp-kafka`, `docker.elastic.co/elasticsearch/elasticsearch`, `quay.io/keycloak/keycloak`, `datalust/seq`, `axllent/mailpit`, `ollama/ollama`, `qdrant/qdrant`, `ghcr.io/microsoft/garnet` | yes |
| `mcr.microsoft.com/azure-storage/azurite`, `.../azure-messaging/servicebus-emulator`, `.../azure-messaging/eventhubs-emulator`, `.../cosmosdb/linux/azure-cosmos-emulator:vnext-preview`, `.../dotnet/aspire-dashboard`, `.../azurelinux/base/core:3.0` | yes |
| `testcontainers/ryuk:0.14.0`, `testcontainers/sshd:1.4.0` | yes |
| `mcr.microsoft.com/mssql/server:2022-latest` and `:2025-latest`, `mcr.microsoft.com/cosmosdb/linux/azure-cosmos-emulator:latest` | **no** (linux/amd64 only) |

The guest's user space is aarch64 code run by kwemu (or the guest CPU engine), and neither runs x86 code, so
images without a linux/arm64 variant are refused at pull time, as Docker on an arm64 machine without emulation
refuses them.

## Goals and non-goals

Goals, in order:

1. An embedded API: a .NET program pulls an image and runs, inspects, execs into, stops and removes containers,
   with ports, environment, volumes, bind mounts and networks, without Docker installed and without native code.
2. A CLI, `rulic`, that a human uses like `docker` (`pull`, `run`, `ps`, `exec`, `logs`, ...).
3. A Docker Engine API daemon complete enough for Testcontainers for .NET and, through the real `docker` CLI, for
   Aspire's run mode (`aspire run`, `dotnet run` of an AppHost).

Not goals (now): images of other architectures; `docker build` and BuildKit (later, see Milestones); Swarm,
plugins, checkpoints; Docker Compose beyond what the Engine API gives the `docker compose` plugin for free;
isolation against a hostile guest beyond what the machine already gives.

## Architecture

```text
 Aspire (DCP) ── docker CLI ──┐
 Testcontainers (Docker.DotNet)┼─► Docker Engine API daemon     Rulidot.Containers.DockerApi (HTTP/1.1:
 rulic (CLI) ───────────────────┘   (unix socket / npipe / tcp)   versioned routes, hijacked streams, events, Ryuk)
 a .NET program ─────────────────────────┐        │
                                         ▼        ▼
                              ContainerEngine                    Rulidot.Containers
            ┌──────────────┬──────────────┼──────────────┬───────────────┐
        ImageStore     Containers      Networks        Volumes        Events, logs
   (registry client,  (records,      (virtual nets,  (ext4 images,
    content store,     state, logs)   DNS, routing)   9p binds)
    layers → erofs)        │
                           ▼
                    ContainerSandbox  ── one per running (or created) container
                     LinuxMachine (kw.root=base, generated initramfs with the agent)
                       disks: rw ext4, volumes, the layers' erofs images (one disk)
                       NetStack with a ContainerNetworkBackend (DNS, routes to other sandboxes)
                       kwtty: the container's main process, exec, port forwards, 9p binds
                           ▼
                    guest: /kw/ctr scripts → losetup, overlay, mounts → unshare → mount --move, chroot → entrypoint
```

### Why a machine per container

| | A machine per container | One shared machine, containers as namespaces |
|---|---|---|
| CPU | each container runs on its own host thread (the UP kernel) | every container shares the UP kernel's one thread, or the SMP kernel's CPUs, which cost more per program (architecture.md, Several CPUs) |
| Ports | each container has its own loopback; the host forwards to it | containers share the guest's network, or each needs a netns, a veth and a relay for every published port |
| Limits | `--memory` is the machine's memory, `--cpus` its CPUs | the guest has no memory or CPU controller (only `pids`) |
| Disks | known at create time, attached at boot | the driver cannot add disks after boot, so layers pulled later need another path (9p, or a disk that grows) |
| Faults | a guest panic ends one container | it ends all of them |
| Cost | ~95 MiB and a kernel load per container; the guest JIT warms up per container | one kernel; the JIT's code is shared by containers of the same image |
| Precedents | Kata Containers, Apple's Containerization framework | Docker Desktop, Podman machine, Colima |

The first column is what Docker semantics need with the least work in the guest, and what makes parallel containers
(Testcontainers runs them by the dozen) actually run in parallel. The guest agent is written so that it could later
run several containers in one machine (a pod: `--network container:X`), but nothing depends on that.

### The sandbox

A sandbox is a `LinuxMachine` built for one container:

- **Kernel and root.** The bundled kernel with `kw.root=base` on the command line: the base initramfs's `init` skips
  the distro image and runs BusyBox `init`, whose `inittab` starts `kwbox tty serve` (kwtty on vsock port 1022). The
  initramfs is the bundled one with a second cpio archive appended (the kernel unpacks concatenated archives) that
  adds `/kw/ctr/` (the agent's scripts) and the container's spec files. Building a newc cpio in C# is a few dozen
  lines.
- **Disks.** `wda` is the image's layers (below), `wdb` the container's writable layer (an ext4 image made from the
  kernel's data disk template, `KwsparseImage`, 4 GiB sparse, its label patched so that `init` does not mount it on
  `/data`), `wdc` and on its named volumes. At most 16 disks.
- **Memory and CPUs.** `--memory` (default 1 GiB: images like PostgreSQL need more than the base's 256 MiB), `--cpus`
  (default 1).
- **Network.** A `NetStack` of its own (user-mode NAT; `HostLoopback`), with a backend that resolves and routes the
  names of the container's networks (see [Networking](#networking)).
- **Guest code.** The engine's options choose the precompiled kernel for every sandbox.
- **When it boots.** At `create`, not at `start`: a created container's machine is up with its root assembled and
  waits for `start`. Clients copy files into created containers (Testcontainers and Aspire both do, between create
  and start), may exec before start, and the 0.3 s boot overlaps with the client's next request. A created
  container left alone is shut down after a while and booted again when needed. An exited container has no
  machine: `start` boots a new one on the same disks, so its writable layer survives (Docker semantics), and
  `docker cp` from it boots one without starting the entrypoint.

**As built in milestone 2** (`Sandboxes/Sandbox.cs`), simpler than the above until the erofs layers come:

- The bundled initramfs as it is, with `kw.root=base`; the agent (`Sandboxes/Agent/rulidoc`, a program of the
  guest's built from `rulidoc.c`, and `agent.sh` for what goes by tar; embedded resources) is written to
  `/run/kw-ctr/` over kwtty after the boot, not appended as a cpio (The guest agent, below).
- One disk, the container's `rw.img`: the data disk template (ext4, label `kwdata`) made 16 GiB sparse. The base
  `init` mounts it on `/data` and grows the file system to the file (`kwbox growfs`). The image's layers are
  unpacked into `/data/rootfs` at the first start: the host decompresses each layer and streams the plain tar into
  `tar -x` in the guest, after removing what the layer's whiteouts delete (they are read on the host first). A
  marker file names the image, so later starts skip the unpack, and the files the container wrote survive.
  (Milestone 8 replaced this with the layers' erofs images under an overlay; see Images, As built in milestone 8.)
- The machine boots at `start`, not at `create`, and runs until the main process ends. About 0.6 s to boot with the
  precompiled kernel cached; alpine unpacks in 0.2 s. PostgreSQL is ready 17 s after `run`, initdb included.
- One `NetStack` per sandbox (`HostLoopback`); published ports are `PortForward`s on 0.0.0.0 unless an address is
  given, as in Docker.
- (Milestone 3) Volumes are further disks, `wdb` and on, in the order of the container's volume mounts, made from the
  same template but labelled `kwvol` so that `init` takes only the container's disk for `/data`. The agent mounts
  each on `/run/kw-ctr/vol/N` (growing it to its file), host directories come over 9p (`LinuxMachine.MountAsync`) to
  `/run/kw-ctr/bind/N`, and the container's init binds them, and mounts the tmpfs, into the root before it moves the
  root onto `/`. `start` returns once the init's root is the container's (the agent waits for it in the guest), so
  an exec or a copy right after it finds the mounts in place.

**Templates** (`Sandboxes/SandboxTemplates.cs`; `ContainerEngineOptions.SandboxTemplates`, on by default,
`RULIDOT_CONTAINERS_TEMPLATES=0` turns it off). A sandbox's boot is the same for every container of a shape: the
kernel's start, the base's init and its scripts, the agent's two files. In a process that has run machines that is
a tenth of a second, and in a new one (a container's helper process) several times as much, most of it code that
runs once. So the first container of a shape boots a machine that is no container's and saves it, and every
container of that shape resumes the saved machine instead of booting:

- **The shape** is what a snapshot is bound to: the kernel file (or the kernel linked into a Native AOT
  executable where there is no file: `SandboxKernel`), the memory, the CPUs, and the disks' sizes and
  kinds in their order (so the number of volumes). A machine's disks are attached when it boots and none can be
  added afterwards, so the template's machine boots with a placeholder for each (`PlaceholderBlockDevice` of
  `Rulidot.Host`: zeros, never written), and a restore takes any disk of a placeholder's shape in its place where
  it takes only the very disk for every other. That is sound because the guest knows nothing of a placeholder but
  zeros that it could not change, has nothing of it in use, and drops its file caches at the snapshot (a snapshot
  of a machine with a placeholder always does), so the resumed kernel holds no page of the disk and reads the
  other's content when it first asks. The disk of an image's layers has one size for every image (1 TiB, of which
  the layers take the start and the rest reads as zeros), so that images share a template.
- **What is in it**: the machine as it is once the agent is in `/run/kw-ctr`, with its network up (the
  address is the same in every sandbox, and so is the MAC). The container's disk is not mounted in it: the base's
  init found no disk labelled `kwdata` in the placeholder. After the restore the agent mounts it (`agent data DEV`:
  the init's own steps, `noatime,commit=1`, the file system grown to the disk, the dirty expiry), and everything
  after that is as after a boot.
- **Several CPUs**: the template's machine stops at the snapshot's consistent point where it has one CPU. One of
  more runs on after the snapshot, until a program has run in it, and is stopped then as any machine is: stopped
  at the consistent point, or as soon as the kernel lets its other CPUs go on, they spun in a loop that the
  machine's tear-down did not end, which gave up after 10 s with them spinning on in the process. A first
  container of two CPUs took 17.8 s with the single file, and takes 1.3 s now; one with the kernel linked in,
  which has its SMP kernel back only from a machine that is taken apart, could not resume the template at all.
- **Where it is**: `templates/KEY.kwsnap` in the store, some 20 MiB (the memory a booted base uses, most of it the
  kernel's page structures for the machine's memory), made by the first container of a shape and taken by every
  engine on the store; a process keeps the ones it used in memory. The key is a hash of the shape and of this
  build of the host and of the engine (a snapshot holds the host's side of the devices, and the agent's scripts
  are the engine's resources: a build's module version ID is a hash of its assembly, resources included), so a
  template is never resumed by another build; the least recently used are deleted past eight.
- **When there is none, or it fails**: a template that cannot be made, read or resumed is no error. The machine
  boots as it did before there were templates, the log says why, and the next sandbox of the shape makes the
  template anew (a kernel that was replaced behind the same file name is caught by the restore's own check of
  the kernel's banner).
- **What the machines of a template share** is what the base had made up when it was saved: the kernel's hash
  seeds, its boot ID if something had read it. The kernel reseeds its random generator when it is resumed (as for
  a virtual machine that was forked: `random: crng reseeded due to virtual machine fork`), so what is drawn after
  that differs: the stack protectors and addresses of the container's processes, `/proc/sys/kernel/random/uuid`.
  The clock is stepped to the host's. A container is a machine of its own all the same; where that sharing is
  not wanted, the option is off.

A container's new disk is the other thing every start repeated: `rw.img` is the kernel's data disk template (an
ext4 of 4 GiB) in a file of 16 GiB, and the base grew the file system to the file when it first mounted it, 60 ms
of a start. With templates the engine keeps the template as a guest has grown it once (`DataDisk.GrowAsync`: a
machine boots on a disk in memory that holds the template, its init mounts and grows it, the disk is unmounted,
and what the disk holds is saved, `templates/disk-KEY.kwsparse`, 9 MiB, by the kernel and the size; the
four last used are kept), and new disks and new volumes are made of that.

That image is copied into a new disk file to file. Every start read its 9 MB into memory, of a helper process
that has just started (8 ms for the read, and as much again for the memory's pages and for writing it out), and
the machine is not made before its disks are: the template's load ran beside it and ended sooner, so a start
waited for this. `KwsparseImage.OpenFile` reads the image's header and the blocks' indices and leaves the blocks
in the file, and `WriteImageFile` copies each run of them with the system's own copy between files (Linux's
`copy_file_range`: nothing of the data comes into the process), or reads and writes them where there is none
(`RULIDOT_KWSPARSE_COPY=0` asks for that). By the marks of a helper's start, 15 runs of each in turns in the
container tool's Native AOT spike: the grown image is there 0 ms after the start is asked for where it was 12,
the disks are made after 15 ms where it took 24, and the machine is resumed 10 ms sooner. `run --rm` of
`alpine:3.21` with `cat /etc/alpine-release`, process start to exit, 25 runs of each in turns: 168.8 ms (154 to
209) where it was 176.1 (160 to 209). What is left of making the disk is 12 ms, of which 7 are the file's sync.

And the new disks are made beside the machine, not before it. A machine that is resumed from a template asks
nothing of its disks until the agent mounts them (the template's machine had placeholders of their shapes, and a
restore takes a disk by its shape), so the container's new disk and each new volume's is a `DeferredDisk`: a disk
of the size the file will have, whose file is made on another thread as before (the image copied to a temporary
file, synced, and renamed), and whatever the guest first asks of it waits for the file. A machine that boots, with
templates off or where none could be resumed, has its disks made first as it had: its init reads their labels
at once. What failed in making a disk is the start's failure, once the agent is ready. In the same spike, by the
marks of a helper's start (15 runs of each in turns): the machine is resumed 49 ms after the command's start
where it was 61, with the container's disk made by 53 ms, beside it. Process start to exit, in turns:

| | Before | Disks made beside the machine |
|---|---|---|
| `run --rm alpine:3.21 cat /etc/alpine-release` (31 runs) | 189.4 ms (169 to 214) | 173.7 ms (149 to 202) |
| `redis:7-alpine`, which has a volume, command to first PONG (15 runs) | 276.9 ms (234 to 368) | 253.1 ms (213 to 332) |

**The pages a resumed machine writes, written ahead of it.** A page of the guest's memory has no frame of its own
until it is first written, and the system gives it one at that write: a copy of the snapshot's page where the
template is mapped (Linux), a page of zeros elsewhere. A container's machine wrote some 2,200 pages from its
resume to its command's end, 8.6 MiB, each a fault of 1.3 to 1.7 µs on the Linux VM of these numbers and nearly
all of them on the guest's one CPU, which does nothing else meanwhile: by perf, faults were a third of what the
guest's threads spent after the resume. And it writes the same pages every time, since the kernel that resumes
from one snapshot does the same things (three records of three starts differed in one page of 2,188). So the
first container resumed from a template records them (`WrittenPagesRecorder`, by `LinuxMachine.GetWrittenMemoryPages`:
`/proc/self/pagemap`'s pages present, of the process alone and of no file) once its agent answers, once its root
is prepared, once its command runs, and once the command has ended if it does within a second (at most 16 MiB of
that last step, 4,096 pages of 4 KiB: of a command that runs on or writes more, only what came before it is kept);
the store keeps them beside the template, `templates/KEY.pages`, each step's new pages after the ones before, by
address.
A machine resumed from the template afterwards has them written by a thread of their own from its restore on
(`SnapshotMemory.WrittenPages`, `MemoryPages` in Rulidot.Host), ahead of the guest, which finds them there. A page
is written by an atomic OR of zero into its first word: the fault is the writer's, and nothing the guest writes
meanwhile is changed. The system's own way of doing that for a range (`madvise` with `MADV_POPULATE_WRITE`) holds
the address space's lock while it goes, and whatever changes the address space meanwhile waits for it (the 31
threads the restore starts for the template's tasks, the CPU engine's tables), and the guest with them: with it
the first 4.5 ms of the guest took 1.5 to 2 ms longer, and the start gained 2.9 ms where the atomic writes gain
4.6. Written before the guest is let run, the pages took 4 ms more of the start than they saved afterwards.
Only Linux has a list recorded (macOS and Windows could tell which pages were touched, but gain little or nothing by
it: below); the writing itself is any system's. The Native AOT executable of this change against the one before it, 80 runs of each
in turns:

| | Before | The pages written ahead |
|---|---|---|
| `run --rm alpine:3.21 true`, process start to exit | 61.3 ms (57.1 to 65.6) | 56.5 ms (52.1 to 62.5) |
| the same, the difference of each pair of runs (median) | | −5.0 ms |
| from kwtty's answer to the root prepared (30 runs, marks of the helper) | 9.70 ms | 8.45 ms |
| from the root prepared to the command's start (the same) | 4.90 ms | 3.25 ms |

On macOS no list is recorded. The system can tell which pages a process has touched (`mincore`'s pages present or
compressed), and a list recorded that way was tried, but there is next to nothing to gain by it there. The restore
copies the template into the guest's memory rather than maps it, so the guest finds the template's pages in place
and waits only for those the template does not have, which the system gives a frame of zeros at their first touch,
a read as well as a write (macOS maps no page of zeros for a read); the pages that the restore put there itself (the
template's chunks, and those below the kernel image's end, which it reads through) are no writes of the guest's
(`SnapshotMemory.IsRestoredPage`, which leaves them out wherever a restore copied the template). What is left is a
few hundred pages of 16 KiB: the first container resumed from a template on an Apple M4 (macOS 27.2) recorded 266,
which the writer had written in 0.2 ms, before the guest was entered. That is all a start could gain, and it is less
than the starts vary by. And recording costs more there than on Linux: `mincore` takes about the memory's size
wherever its pages have tables, 6.5 ms for the 1 GiB of a container's guest, at each step of the first container
resumed from a template (27 ms of its start for `true`, whose end comes before the third step is done). A Native AOT
executable that recorded the list on macOS against the one before this change, which recorded none, in turns:

| macOS, Apple M4 | No list | The list recorded with `mincore` |
|---|---|---|
| `run --rm alpine:3.21 true`, process start to exit (80 runs) | 48.1 ms (44.9 to 54.5) | 48.9 ms (44.5 to 53.6) |
| the same, the difference of each pair of runs (median) | | +0.6 ms |
| from kwtty's answer to the root prepared (30 runs, marks of the helper) | 14.30 ms | 14.60 ms |
| from the root prepared to the command's start (the same) | 1.20 ms | 1.10 ms |

On Windows no list is recorded either, for the same reason. The process's working set tells which pages it has
touched (`QueryWorkingSetEx`: a page valid and not shared), and a list recorded that way was tried. The restore
copies the template there too, and Windows gives an untouched page its frame at its first read as at a write, so
what is left without the pages that the restore put there itself is the pages of zeros that the guest comes to
first: 1,665 of 4 KiB for `nginx` with `true` on an AMD Ryzen 7 255 (Windows 11), each a fault of about a
microsecond at scattered addresses. Written ahead, they saved about a millisecond of a container's start, a
hundredth of it in one process and less than one start differs from the next; and the working set takes 3.3 ms for
the 1 GiB of a container's guest at each step of the first container resumed from a template. Containers one after
another in one process (`eng/start-bench.cs`, with the runtime's JIT), the list written ahead of every other one,
480 of each in 6 processes (the ranges are the middle halves):

| Windows, AMD Ryzen 7 255 | Not written ahead | The list recorded with `QueryWorkingSetEx`, written ahead |
|---|---|---|
| `nginx` with `true`, from the container's making to its exit (median) | 107.0 ms (101.6 to 115.3) | 106.8 ms (100.5 to 112.8) |
| the same, the difference of each container and the next (median) | | −1.05 ms (faster in 264 of 480) |

**The helper without a garbage collection in a start.** What a container's start allocates in its helper process
(the kernel's instance and its CPU's engine, the snapshot's records, the protocol's buffers: 8 MiB in the Native AOT
executable, 3.3 MiB of it large objects, and 6 MiB with the runtime's JIT) was more than a new process has before
the garbage collector runs, and the helper's first collection came in the middle of the start: a blocking,
compacting one of the second generation that kept some 4 MiB and took 6 to 8 ms, with the guest's threads stopped
as well (the kernel is managed code), while the machine resumed or the agent prepared the container's root. The
environment's settings of the collector (`DOTNET_GCgen0size`, `DOTNET_GCLOHThreshold`) changed nothing in the Native
AOT executable. So the helper runs in a region without collections (`StartWithoutCollections`:
`GC.TryStartNoGCRegion`, with room for 32 MiB of small objects and 16 MiB of large ones) from the request to start
its container to the report of the main process's exit, for a second at most. The region is asked for without a
full collection, so it takes the room as it is at once (a full collection would be 1 ms for the heap of a new
process and 8 for one of 20 MiB), and where there is none to take the helper is as it was. A start that allocates
more than the room (one that makes the template, 50 to 100 MiB, or precompiles the kernel) has the collections it
would have had, the first of which ends the region, and so does a container that uses the room before its second is
over: Redis taking new connections allocates it in less than a second (some 200 KiB a connection to its published
port). One that does not, an idle server (Redis allocated 16 MiB in 30 s), has the region end after its second, and
the collector runs as before from then on, rather than keep its garbage until the room is used. Ended once the main
process had started, the region left the collection to come some 20 ms later, in the machine's end and the removal
that `run --rm` waits for, and gained about half as much. In the container tool's Native AOT spike, a store with no
other containers, in turns (the collection it no longer has was 4 to 8 ms on this host):

| | Before | Without a collection |
|---|---|---|
| `run --rm alpine:3.21 cat /etc/alpine-release`, process start to exit (31 runs) | 75.7 ms (68 to 140) | 69.5 ms (63 to 117) |
| `redis:7-alpine`, command to first PONG (21 runs) | 118.3 ms (110 to 150) | 113.6 ms (105 to 144) |
| `exec true` in a running container (21 runs) | 13.5 ms (12 to 16) | 13.8 ms (12 to 18) |

**No OpenSSL in a start, and JSON without the serializer.** On Linux, .NET's hashes and random bytes are OpenSSL's,
which a process starts (its two libraries and its configuration file) the first time it uses either: 2 to 3 ms in
each of a start's processes, for 32 random bytes in the command (the container's ID) and, in the helper, the SHA-256
of the template's key (a few hundred bytes, and rulidoc's 28 KiB) and the guest's entropy (`random_get`). Neither
process loads OpenSSL now. Random bytes are read from /dev/urandom through the runtime's own file calls
(`HostRandom`; a getrandom(2) by P/Invoke took 0.15 to 0.3 ms to find the C library by its names first), and the
SHA-256 of the names a start computes is managed code (`ManagedSha256`: the same digests, at some 200 MB/s, fine for
names; an image's layers keep the platform's). Rulidoc is not hashed at all: the template's key has the engine's
module version ID, which is a hash of its assembly, resources included. The JSON of a start (the store's files, the
helper's messages, the image's config) cost each of its processes some 5 ms of CPU, little of it reading or writing:
compiled ahead of time, System.Text.Json's serializer makes a contract of each type a process reads or writes, and
for each it looks for the type's polymorphism attributes and makes the type's converter by reflection (some 85 types
in the command, 70 in the helper; one context for the store's files, so that they shared their strings, lists and
times, took only 14 % of it). No JSON goes through the serializer now: each type reads itself with `Utf8JsonReader`
and writes itself with `Utf8JsonWriter` (`IJsonValue`, `Utf8Json`), the store's files and the helper's messages
byte for byte as the serializer wrote them (`JsonFormatTests` holds what it wrote, and reads it back), images' and
the registries' JSON as it read them (other properties skipped, comments and trailing commas passed over). A store
file is written at once, as it is read, not by the writer's asynchronous flush, whose continuation took a thread
pool's turn. A start's JSON is 0.2 ms of the command's CPU now, and 0.35 ms of the helper's. What the command-line
tools print, and the Docker API, are of `JsonNode`, which has no contracts. The container tool's Native AOT
executable, the three in turns (two rounds; CPU from `perf`, 12 runs):

| | Before | Without OpenSSL | And JSON without the serializer |
|---|---|---|---|
| `run --rm alpine:3.21 cat /etc/alpine-release`, process start to exit (31 runs) | 102.2 ms / 98.0 ms | 101.3 ms / 91.3 ms | 89.3 ms / 87.2 ms |
| `redis:7-alpine`, command to first PONG (15 runs) | 171.7 ms / 156.4 ms | 188.6 ms / 152.8 ms | 175.6 ms / 152.4 ms |
| `exec true` in a running container (21 runs) | 19.7 ms / 19.4 ms | 18.4 ms / 19.0 ms | 15.6 ms / 14.5 ms |
| CPU of a `run --rm`: the command / the helper | 32.5 ms / 146.0 ms | 28.8 ms / 137.4 ms | 20.7 ms / 129.7 ms |

Measured (4 cores, Release, the precompiled kernel, `alpine:3.21` with `cat /etc/alpine-release`; medians):

| | Before | Templates off | Templates |
|---|---|---|---|
| A container's start in a process that has run some (`StartAsync`, the second container on) | 340–390 ms | 200–300 ms | 107–128 ms |
| The same, from `CreateAsync` to the container's exit | 360–430 ms | 220–330 ms | 132–153 ms |

"Before" is without the changes to a machine's start that are not the containers' own
([architecture.md](architecture.md), Start-up). The first container of a shape takes longer than a boot, once:
it boots the template's machine, saves it (40 ms) and resumes it. Of a resumed start, the restore is 30 ms, the
container's disk 10 to 15 ms to make and 20 ms to mount, the agent's set-up 25 ms and the container's own init
45 ms (the mounts of its root, some forty processes of the guest).

### Images

**References.** `[registry/]repository[:tag][@digest]` with Docker's normalization: no registry means `docker.io`,
a single name on Docker Hub gets `library/`, no tag and no digest means `latest`, and Docker Hub is reached at
`registry-1.docker.io` (`ImageReference`, in the skeleton).

**Pulling.** The OCI distribution API (v2): `GET /v2/<name>/manifests/<ref>` with the OCI and Docker media types
in `Accept`, an image index (or Docker manifest list) resolved to `linux/arm64` (variant `v8` or none), then the
manifest, the config and the layers (`GET /v2/<name>/blobs/<digest>`), each checked against its digest.
Authentication: anonymous bearer tokens from the realm of `WWW-Authenticate`, basic and bearer credentials from
`~/.docker/config.json` (`auths`, `credHelpers`, `credsStore`: the helper `docker-credential-<name> get`), and,
through the daemon, the client's `X-Registry-Auth`. Media types: OCI and Docker v2 schema 2; layers `tar`,
`tar+gzip` and `tar+zstd` (`ZstandardStream`, in `System.IO.Compression` from .NET 11; on .NET 10 zstd layers are
refused). Schema 1 manifests and foreign (non-distributable) layers are refused.

**Store.** Under the engine's directory (`RULIDOT_CONTAINERS_DIR`; default `~/.local/share/rulidot/containers`,
`%LOCALAPPDATA%\Rulidot\containers` on Windows), not the download cache, since containers and volumes are data:

```text
blobs/sha256/<hex>          manifests, configs and compressed layers as pulled (kept for push and save; prunable)
layers/<chain-id hex>.erofs layers converted for the guest (.unsupported: one that cannot be, and why)
images.json                 images (ID = config digest, manifest, tags, digests pulled by, layers) and layers checked
pulls/<random>.txt          the blobs of a pull in progress, which garbage collection keeps
containers/<id>/            container.json (spec and state), rw.img, layers (its root is made of them), log (JSON
                            lines), archives to apply at start
volumes/<name>/             volume.json, volume.img
trash/<name>.<random>/      a container's or volume's directory that was removed, until it is deleted (StoreTrash)
networks/<id>.json
run/docker.sock             the daemon's socket (Linux, macOS)
```

The store is shared by the daemon and in-process users of the library; writes take a lock file per area.

**Layers for the guest.** Each layer is converted once, while it is pulled, into an erofs image: the tar stream
(`System.Formats.Tar`: PAX and GNU long names, hard links, devices, `SCHILY.xattr.*`) is decompressed, its diff ID
checked against the config's `rootfs.diff_ids`, file data written to the image as it comes, and the metadata
(extended inodes with uid, gid, mode and mtime; directories; xattrs; inline symlinks) after it. OCI whiteouts become
overlayfs ones: `.wh.NAME` a character device 0/0 named `NAME`, `.wh..wh..opq` the directory's
`trusted.overlay.opaque=y`. The writer is uncompressed erofs only, a few hundred lines; tests check it against
`fsck.erofs` from erofs-utils where it is installed and by mounting it in the guest. This is what containerd's erofs
snapshotter does, and erofs is what the distro images already are.

**The root in the guest.** The layers of an image are one disk: a `CompositeBlockDevice` (new) that lays the
layers' erofs files end to end at aligned offsets, read in place. The agent attaches each with
`losetup -r -o OFFSET` and mounts it, and the root is
`overlay lowerdir=lN:...:l1,upperdir=/kw/rw/upper,workdir=/kw/rw/work`. Layers are shared between images and never
copied. (Until the erofs writer exists, the first milestone unpacks the layers in the guest onto the writable
disk at the container's first start, as the prototype did.)

**As built in milestone 8** (`Images/Erofs.cs`, `Sandboxes/LayerDisk.cs`, the agent's `layers`):

- `ErofsLayerWriter` reads the tar once (`TarReader`, no copy of the data): each file's whole blocks go to the
  image as they come, its tail is kept (in memory, past 32 MiB in a temporary file) and written inline after its
  inode where it fits in the inode's block (a tail of 4033 to 4095 bytes gets a block of its own instead), and
  the metadata follows the data: an extended inode for every file (owner, mode with setuid and sticky bits, mtime
  to the nanosecond, links), extended attributes inline (`user.`, `security.`, and `trusted.` but overlayfs' own;
  not ACLs), directories' entries sorted by their bytes as the kernel's lookup needs, and the root at nid 1. Hard
  links share an inode; one to a file the layer does not have (OCI allows a lower layer's) makes the layer
  unsupported, and such an image's containers unpack their root instead. A directory the tar does not list (only
  files in it) takes the attributes it has in the layers below, read back with `ErofsReader` (overlayfs' view:
  whiteouts and opaque directories hide what is under them), or 0755 root's, as unpacking the layers one over the
  other would leave it. An image is named by its layer's chain ID (the layers below are part of what it is),
  written to a temporary file and moved into place, so that two processes making it at once both get it, and
  deleted by the garbage collection of `rmi` and `image prune` once no image has the chain. Tests read images back,
  check them with `fsck.erofs --extract` (erofs-utils, where installed) against the tar's files, and mount them in
  the guest.
- A pull makes the images after the downloads, lowest layer first, and reports Docker's `Extracting` with the bytes
  of the tar read (`PullProgressKind.Extracting`); a layer's `Pull complete` comes after it. An image pulled
  before is converted at its first container's start. `postgres:17-alpine`'s 295 MB layer takes 1.4 s.
- The container's machine gets the images as one more disk after the volumes' (`LayerDisk`: the files opened
  shared and read in place, so a container has at most 14 volumes), and the agent's `layers DEV OFFSET...` binds
  each to a loop device (`losetup -r -o`), mounts it read-only (`erofs`), and mounts the overlay on
  `/data/rootfs` with its upper and work directories on the container's disk (`/data/upper`, `/data/work`,
  `index=off`). The rest of the agent (`extract`, `archive`, `stat`, `init`) works on `/data/rootfs` as it did.
  `/data/kw-layers` on the disk and `containers/<id>/layers` on the host say that the container's root is made of
  the layers, so its later starts mount them again (making images that went missing); a container with a disk and
  no such file (made before) keeps its unpacked root, and `ContainerEngineOptions.ShareImageLayers`
  (`RULIDOT_CONTAINERS_SHARED_LAYERS=0`) makes new containers unpack theirs as before.
- Renaming a directory of a lower layer fails with `EXDEV` (the overlay's `redirect_dir` is off, as Docker's
  overlay2 has it by default) and `mv` copies instead.

`postgres:17-alpine` in process (4 CPUs, Debug build, precompiled kernel; `postgres --version`, so that the
entrypoint returns at once):

| | 1st container | 2nd and 3rd | Its disk |
|---|---|---|---|
| Unpacked | 5.65 s | 5.19 s | 342 MB |
| Shared layers | 2.40 s (the layers converted at this start: an image pulled before) | 1.40–1.51 s | 15 MB |

The layers take 306 MB once, for every container. PostgreSQL itself (`run -d` to the second "ready to accept
connections", initdb included) is ready in 13.9 s instead of 18.7 s, with 143 MiB of the guest's page cache in use
instead of 373 MiB (the unpacked root's files went through it). The loop devices read the disk through its page
cache (BusyBox's `losetup` cannot ask for direct I/O), so a file's data can be cached twice; that has not shown in
the numbers.

**Loading an archive** (`rulic load`, `docker load` against the daemon: `ImageService.LoadAsync`,
`Images/ImageArchive.cs`). An archive is read once from its start (a file, standard input, a request's body),
plain or compressed with gzip or zstd (xz and bzip2 are refused: the runtime has neither), and extracted into
`loads/` of the store, where nothing outside it is written (an entry with `..` is refused, a link is followed only
inside it). Two forms: `docker save`'s, by its `manifest.json` (each image's config and layers by their files, a
layer that an earlier image had as a link to it, and its tags; Docker 25 and later name the files by their digests,
which are then checked), and an OCI image layout, by its `index.json` (an index per platform resolved to
linux/arm64 as a pull resolves one, and the tag from containerd's annotation or the OCI one where that is a whole
reference). Every image is checked before any is taken: one without linux/arm64 is refused, and with it the
archive. Each blob is then checked against its digest where the archive gives one, each layer against the config's
diff ID (a plain tar is its own), and the files are moved into the blob store, not copied, the blobs kept by
garbage collection while the load lasts as a pull's are. An image that `docker save` gives without a manifest gets a
Docker manifest made for it. It is recorded and tagged as a pull records it (the same code: a tag taken from any
other image that had it), with no repository digest (as `docker load`), and its layers are made erofs images. Output
as Docker's: `Loaded image: alpine:3.21` for each tag, or `Loaded image ID: sha256:...`; the daemon answers with them
as `{"stream": ...}` messages and an image event `load` each. `nginx:alpine`'s 29 MB archive of eight layers loads in
0.5 s with the Native AOT `rulic`.

**What the engine keeps per image:** the config's `Env`, `Entrypoint`, `Cmd`, `WorkingDir`, `User`,
`ExposedPorts`, `Volumes`, `Labels`, `StopSignal`, `Healthcheck`, for inspect and for creating containers.

### The guest agent

The agent is `rulidoc`, rulidot-container (the c is runc's): the low-level part of Rulidot's container runtime, in
the guest, where `Rulidot.Containers` on the host is the high-level part. It is `Sandboxes/Agent/rulidoc.c`, run
over kwtty as root on the base initramfs: a static AArch64 program without a C library, built by a compiler alone
(`eng/build-rulidoc.sh`, clang with ld.lld or gcc for AArch64; 34 KiB), which the repository carries built and
`Rulidot.Containers` embeds. It does with system
calls what a container runtime's low-level part does (mounts, namespaces, the root, the user), in one process. The
binary holds the hash of the source it was built from (`rulidoc version`), and `TheRepositorysRulidocIsBuiltFromItsSource`
says when it is stale; a template's key has the engine's build, which a new binary changes, so a new build makes new
templates. What goes by tar (a root unpacked from layers that are not erofs images, and copying into and out of a
container that is not running) stays shell, on the base's BusyBox (`agent.sh`). Its commands:

- **`prepare`**: what a container's machine needs before the container's process runs, in one call. The host
  collects it as it is asked for (`Sandbox.SetupAsync`, `MountAsync`, the disks of `BootAsync`) and sends it with
  the root's step when the root is asked for (`PrepareRootAsync`), a step a line on stdin: the container's disk on
  `/data` where the machine was resumed from a template (as the base's init mounts it at a boot: `noatime,commit=1`,
  discard if the device has it, the file system grown to the disk with `EXT4_IOC_RESIZE_FS`, the dirty expiry), the
  volumes' disks (a new one emptied and marked for copy-up), the hosts, hostname and resolv.conf (and the
  container's address on the machine's loopback, by rtnetlink), the mounts' list, and the root: kept when it is
  the image's from before, else the image's layers on loop devices (`LOOP_CONFIGURE`), erofs, and the overlay. It
  says what became of the root; a step that fails ends it with the step's exit code and a message the host words.
- **`start`** is the container's main process (kwtty's OPEN carries the arguments, so no shell quoting, and the
  environment exactly). It makes the mount, UTS, IPC and PID namespaces and forks the container's init, which
  mounts `proc`, `sysfs`, a `tmpfs` `/dev` with the standard device nodes, the machine's `devpts`, `/dev/shm` and
  `mqueue` in the root, binds the hosts files and the container's mounts in (a new volume first gets what the
  image has at its path, Docker's copy-up, by the base's `cp -a`), raises `RLIMIT_NOFILE` to 1,048,576, moves the
  root onto `/` (`mount --rbind R R; cd R; mount --move . /; chroot .`) and execs the command in its working
  directory as the user: `USER[:GROUP]` or `UID[:GID]` resolved against the image's `/etc/passwd` and `/etc/group`
  as Docker does (exit code 126 and Docker's message for an unknown user, 127 for a command not in `PATH`),
  `HOME` from the user, no supplementary groups, exactly the container's environment. The command is then PID 1 of
  its namespace, as in Docker; `start` waits for it and ends as it ends (by the same signal, or with its exit code).
- **What `start` tells the host.** Before anything else it connects to the host on vsock (host port 1021,
  `Sandbox.AgentPort`, which the sandbox listens on before it starts it) and tells it, a line each, what the host
  would otherwise start a process of the agent's for:
  - `init PID`: the host's `docker start` returns once the container's command runs (exec and signals go to that
    PID). `start` learns that from a pipe whose end the init's exec closes. (It was a second call of the agent,
    `init-pid`, which waited for a file that `start` left in `/run/kw-ctr`, woken by inotify; before that a shell
    loop that looked every 5 ms.)
  - `ended`: the init has ended, and with it every process of its PID namespace. The host takes that as the
    container's end where it waits for one to stop it: there is nothing left to signal (`rulidoc signal` says so
    with exit code 3 for an init that has just ended), and a SIGKILL that ended it does not power the machine off
    while `start` syncs.
  - `synced`: `start` syncs the guest's file systems after the init's end, says so, and ends as the init did.
    The host, which syncs a container's disks before it takes its machine apart, then has nothing to do (it ran
    BusyBox's `sync` over kwtty, a process of its own). It still does when `start` did not say so (it ended
    otherwise), and when a machine runs no container's process (a copy out of a stopped container). A `start`
    that has not ended 30 s after `ended` (`Sandbox.SyncTimeout`, as long as the host's own sync may take) is
    not waited for: the container's exit is recorded as 255 with that error, and the host syncs.

  Without the two processes, in the container tool's Native AOT build, before and after in turns (medians of two
  rounds): `run --rm alpine:3.21 cat /etc/alpine-release` took 79.8 and 78.3 ms where it took 86.0 and 83.5 (31
  runs each), and `run -d alpine:3.21 sleep 600` returned in 55.8 and 59.9 ms where it did in 64.0 and 72.0 (15
  runs). redis:7-alpine's first PONG did not change (154.0 ms and 153.6, 31 runs): its command starts sooner, and
  the host's first tries to reach it come sooner too, in the guest's time while it starts.
- **Exec** (`rulidoc exec PID ...`, over a kwtty session of its own) enters the namespaces of the container's init
  and its root, forks into its PID namespace, and runs the command as `start` does.
- The base's BusyBox is still copied into the container's `/dev` tmpfs (`/dev/.kw/busybox`): the host runs it in
  the container for `docker cp` into and out of a running container and for `top`.
- **`serve`: the agent kept running.** A sandbox template's machine starts `rulidoc serve` after the agent is
  installed (`SandboxTemplates` format 2), and the template is saved with it running: a server on vsock port 1024
  (`Sandbox.ServePort`) that listens for the host alone (a connection whose peer is not CID 2 is closed, since
  what the agent runs it runs as root outside the containers' namespaces) and runs what it is asked as kwtty
  would, on kwtty's frames (`GuestProcessOptions.ServerPort`; OPEN, OPENED, DATA, STDERR, EOF, RESIZE, SIGNAL,
  EXIT, ERROR), on pipes or on a pseudo-terminal of its own (`/dev/ptmx`, the size from OPEN and RESIZE, `TERM`, a
  session of its own with the terminal as its controlling one, as kwtty gives it). Each connection is a process of
  the server's, which forks the program; rulidoc's own commands (`prepare`, `start`, `exec`, `signal`) run in that
  child without an exec, anything else is executed. What the host sends for stdin waits in the session until the
  program takes it, so neither side waits for the other to read. A machine resumed from a template asks it for
  everything the sandbox runs in it (`Sandbox.SpawnAsync`, `ExecuteAsync`); a booted machine has kwtty, as before,
  and so does a sandbox whose agent refuses the connection (`ServerPort` is not asked again: ECONNREFUSED at once),
  from then on. `RULIDOT_RESIDENT_AGENT=0` has the resumed machines go through kwtty too.

  What it spares a start is the agent's two starts through kwtty in a machine whose guest code is not translated
  yet: kwtty's session, its fork and the exec of rulidoc, for `prepare` and again for `start`. By the marks of a
  helper's start (30 runs of each in turns, the same executable): from the agent's first answer to the root
  prepared 7.70 ms where kwtty took 9.70, and from there to the command running 2.75 ms where it took 3.70. The
  Native AOT executable against the one before it, 80 runs of each in turns: `run --rm alpine:3.21 true` 56.1 ms
  (53.1 to 59.1) where it was 59.1 (56.1 to 62.2), −2.7 ms the median of the pairs' differences. `exec` of `true` in
  a running container, whose guest code is translated by then, takes what it took through kwtty (10.3 ms and 10.4,
  60 runs of each in turns): the program's own fork and exec are what is left of it.

Before it the agent was shell on the base's BusyBox (`agent.sh` and `exec.sh`): every `mount`, `mknod`, `ln`,
`cp` and `awk` a process, some 65 for a container's start, and every call of the agent a shell that reads the
script. In a machine resumed from a template the guest's code is not translated yet, and a process takes 1.9 ms
there whatever its program (a static program of 7.8 KB and BusyBox of 1.1 MB alike): the agent's calls were 68 ms
of the guest's time from its first to the container's command, and a spike that did `start`'s work in one process
took 3.4 ms where the shell took 39 (15 runs of each in a restored machine). By the marks of a helper's start
(21 runs), the agent's part of a container's start is now the `prepare` call, 19 ms, and 14 ms from the main
process's spawn to its init running the command. In the container tool's Native AOT spike, before and after in
turns, medians: `run --rm alpine:3.21 cat /etc/alpine-release` 114.3 ms (101 to 150, 31 runs) where it was 189.0
(162 to 233), redis:7-alpine's first PONG 187.2 ms (158 to 234, 15 runs) where it was 263.8 (239 to 320), and
`exec` of `true` in a running container 23.1 ms (18 to 26, 21 runs) where it was 30.1 (23 to 38). C without a C
library was chosen over the other ways to have a program in the guest because what costs is a process's start,
not its size: a runtime that starts with the program (Go's, .NET's, also with Native AOT) is paid at every call.

- **Signals.** `docker stop` sends the image's `StopSignal` (SIGTERM by default) to the container's PID 1
  (`rulidoc signal`, by the resident agent or over kwtty), waits the timeout, sends SIGKILL, and if the container's command still has not
  ended (`start` says when it has: above) the host powers the machine off. When the main process ends, kwtty
  reports its exit status (or signal: exit code 128+N) and the machine is stopped.
- **Network.** The container stays in the machine's network namespace: its `eth0`, its loopback. A port published
  on the host reaches the guest's 127.0.0.1, where a server bound to 0.0.0.0 or 127.0.0.1 accepts it, and a
  container's `/proc/net/tcp` shows its own listeners (Testcontainers' internal port check reads it).
- **Pause** freezes the container's cgroup (`cgroup.freeze`); **top** is `ps` in the namespace.
- **Terminals** (milestone 7). A container or exec with `Tty` runs on a pseudo-terminal of the resident agent's or
  of kwtty's (no PIPES; see architecture.md, vsock and guest programs): the size from `ConsoleSize` (80x24 without one), `TERM=xterm` added
  as Docker adds it unless the environment sets `TERM`. `init` bind-mounts the machine's `/dev/pts` into the root
  (Docker's options there too: `gid=5,mode=620,ptmxmode=666`), so the terminal kwtty opened is the container's
  `/dev/pts/0`; a new devpts instance (the fallback) would not show it. The session's leader is the agent, so
  the agent runs the program in a session of its own when its stdin is a terminal (`setsid`, `TIOCSCTTY`): the
  program leads it with the terminal as its controlling one, and Ctrl-C reaches it (and not the agent, which
  would otherwise end the session).

What the agent does not do yet: supplementary groups and capability sets for the user (Docker also sets the
user's groups from the image's `/etc/group` and a default capability set), seccomp profiles, and anything that
needs a long-lived process watching the container (health checks run from the host, so this is not urgent). Each
is a few system calls in `rulidoc` now where it was out of a shell's reach; crun with an OCI runtime spec generated
on the host remains the other way (not yet run in the guest).

### Networking

**Out.** Each sandbox's `NetStack` gives the container `10.0.2.15`, a gateway and DNS, and terminates its TCP and
UDP on host sockets: the container reaches what the host process reaches.

**To the host.** `host.docker.internal`, `gateway.docker.internal`, `host.containers.internal` and
`host.testcontainers.internal` resolve to the gateway, 10.0.2.2, which `HostLoopback` maps to the host's 127.0.0.1,
as Docker Desktop and OrbStack map `host.docker.internal` (Aspire's projects listen on the host's loopback).

**In: published ports.** `-p HOSTIP:HOSTPORT:PORT` is a `PortForward`: a host listener (127.0.0.1 or the given
address; a free port when HOSTPORT is empty or 0, which is how Testcontainers and Aspire publish everything) whose
connections go over vsock to the guest's 127.0.0.1:PORT (through the [kernel relay](architecture.md#in-kernel-tcp-relay)
by default, or kwtty CONNECT with an older kernel). The host can opt out of the relay with `RULIDOT_KERNEL_RELAY=0`.
`-p ...:PORT/udp` is a `UdpPortForward`
on the sandbox's `NetStack` (see As built in milestone 9): the guest's server gets the datagrams from the gateway.

**Between containers.** Docker networks are the engine's: a network has an ID, a name, a subnet (172.18.0.0/16 and
on), and members with an IP, a name and aliases. A sandbox's `NetStack` gets a `ContainerNetworkBackend` (an
`INetworkBackend`) that wraps `SocketNetworkBackend`:

- `LookupAsync(name)`: a container name, hostname or alias on one of this container's networks resolves to that
  container's IP; anything else goes to the host's resolver. (The guest's DNS server, 10.0.2.3, asks the backend.)
- `Connect(ip, port)`: an IP of a container on a shared network is connected over vsock to that container's
  sandbox (`ConnectGuestAsync(port)`), which needs no packet routing between machines: `NetStack` terminates the
  TCP connection anyway, since the address is not on its subnet. Other addresses go to host sockets.

So `postgres:5432` from one container reaches PostgreSQL in another with names and aliases, which is what Aspire
(`<resource>.dev.internal`) and Testcontainers (network aliases) use. UDP takes the same route without vsock: the
backend opens a flow into the other container's `NetStack` (milestone 9). What it does not give: the container's own
`eth0` says 10.0.2.15 while inspect says 172.18.0.N, so software that announces its own IP to its peers (Kafka's
advertised listeners left to default, cluster protocols) does not work yet.
`NetStack` with a configurable subnet (DHCP handing out the network IP, ARP answered for the peers) is the next
step, and an Ethernet switch between the stacks the one after.

**As built in milestone 5** (`Networks/NetworkService.cs`, `Networks/ContainerNetworkBackend.cs`):

- **Networks** are the engine's (`ContainerEngine.Networks`, `networks/networks.json` in the store, shared between
  processes like the other stores). `bridge` always exists (172.17.0.0/16, gateway 172.17.0.1, Docker's options of
  the default bridge); `host` and `none` are listed by the daemon and the CLI as Docker lists them, and
  `--network none` isolates a container, but `--network host` and `container:NAME` are refused. A user network
  gets the next free /16 of 172.18 to 172.31, then a /20 of 192.168, or the subnet and gateway asked for (refused
  when it overlaps another network or the NAT's 10.0.2.0/24); `--internal` networks have no way out. Addresses are
  given from .2 up, or as asked (`--ip`, `IPAMConfig.IPv4Address`).
- **A container** joins its networks when it is created (`ContainerSpec.NetworkMode` and `Networks`, from Docker's
  `HostConfig.NetworkMode` and `NetworkingConfig.EndpointsConfig`), and can be connected and disconnected later,
  running or not. Its `eth0` stays 10.0.2.15; its primary network's address is added to `lo` (`ip addr add
  ADDR/32 dev lo`) and its hostname maps to that address in `/etc/hosts`, so a server that binds the address, or
  a program that resolves its own name, sees it.
- **Routes** (`ContainerNetworkBackend`, the `INetworkBackend` of each sandbox's `NetStack`): the gateway of one of
  the container's networks and loopback go to the host's 127.0.0.1; the address of a running container on a
  network both are on is a connection into that container's guest (`ContainerService.ConnectPortAsync`:
  `LinuxMachine.ConnectGuestAsync` when the sandbox is in this process, otherwise the helper's `connect` request,
  which relays the bytes both ways with half-closes); any other address in a network's subnet is unreachable
  (refused at once, not a timeout); everything else goes to host sockets, unless the container is on `none` or
  on internal networks only. UDP to a container on a shared network goes into its guest (milestone 9, below).
- **Names** (the guest's DNS server, 10.0.2.3, asks the backend): the names, aliases and ID prefixes (12
  characters or more) of the running containers on the container's user-defined networks, without regard to case,
  as Docker's embedded DNS answers; on `bridge`, addresses only, as on Docker's default bridge.
  `host.docker.internal` and `gateway.docker.internal` answer 10.0.2.2; other names go to the host's resolver.
- **Not yet:** the network address on `eth0` (above), IPv6, `--network host` and `container:`, `--dns` options,
  and `/etc/hosts` entries for networks connected after the start.

**As built in milestone 9: UDP** (`NetStack.OpenInboundUdp`, `UdpPortForward` in `Rulidot.Host`;
`Networks/PeerDatagrams.cs`, `ContainerNetworkBackend.OpenUdp`, the helper's `udp` request):

- **Inbound flows.** A `NetStack` takes UDP from the host as well as giving it out: `OpenInboundUdp(source, port,
  events)` is a flow whose datagrams reach the guest's port from `source` (as the guest sees it: the gateway, or an
  address outside 10.0.2.0/24), and the guest's datagrams to that source go back to `events` before any route is
  looked up. It lives with the guest's own flows: idle for 60 s it expires, and the oldest goes beyond 256 flows.
  No relay runs in the guest, so its server sees a real source address and port (TCP, through vsock, sees
  127.0.0.1).
- **Published UDP ports** (`-p [IP:][HOSTPORT:]PORT/udp`, `PortBindings` `"PORT/udp"`, `PublishAllPorts` of an
  image's `EXPOSE PORT/udp`): a host UDP socket per binding (`Sandbox.ForwardUdp`, in whichever process runs the
  machine), and a flow for each client address and port, from 10.0.2.2 and a source port of its own, so answers go
  back to the client that asked. Inspect, `ps`, `port` and the Engine API show `PORT/udp` as Docker does;
  `Container.GetHostPort(port, "udp")` gives the host port.
- **Between containers.** A datagram of the guest to the address of a running container on a shared network
  (`ContainerNetworkBackend.OpenUdp`, given the guest's source port) becomes a flow into that container's
  `NetStack`, from this container's address on the network and the guest's own port: the other guest sees
  `172.18.0.N:PORT` as Docker would show it, and its answers come back on the flow. The other machine is reached as
  TCP reaches it (`ContainerService.OpenPeerUdpAsync`): directly when it runs in this process, otherwise through its
  helper's `udp` request, which carries one datagram per frame (type 3) both ways. A stack reports a flow's events
  under its lock, so both directions are queued (`DatagramQueue`, 256 datagrams, then dropped as a full socket
  buffer drops them) and no thread holding one stack's lock waits for another's. A container that is gone answers
  with ICMP port unreachable; one that does not listen on the port gets the datagrams and drops them.
- **Not yet:** broadcast and multicast between containers, and ICMP errors of the receiving guest (its port
  unreachable) passed back to the sender.

### Volumes, bind mounts, files

- **Named and anonymous volumes** are ext4 images (from the same template, 4 GiB sparse) attached as disks, so
  ownership, permissions, hard links and `fsync` behave (PostgreSQL insists that its data directory belongs to it,
  which 9p cannot give). An image's `VOLUME` paths get anonymous volumes, as in Docker, removed with the container
  by `rm -v`. A volume is in one running sandbox at a time; a second container that mounts a volume in use fails
  (Docker allows it; rare in the targeted uses).
- **Bind mounts** of host directories are 9p (`P9Server`, `kwbox 9p`), with its limits: every file shows uid and
  gid 1000, `chown` is ignored, no hard links, no device files. Windows paths (`C:\src`) are accepted as sources.
- **tmpfs mounts** are tmpfs in the guest.
- **Copying files** (`docker cp`, `PUT/GET /containers/{id}/archive`): into a running or created container, the tar
  stream goes to `tar -x` in the guest over kwtty (the created container's machine is up); reading one is
  `tar -c` there, with the `X-Docker-Container-Path-Stat` header from a `stat` of the path. For an exited
  container a machine is booted without the entrypoint.

**As built in milestone 3** (`Volumes/VolumeService.cs`, `Sandboxes/DataDisk.cs`, `ContainerService`):

- A volume is `volumes/<name>/volume.json` and `volume.img`, the image made at its first use (16 GiB sparse, like
  the container's disk; `volume ls` and `prune` count the bytes it takes on the host, not its length). A new
  volume is emptied and marked by the agent, and the container's init copies what the image has at the mount path
  into it before binding it (Docker's copy-up), once.
- `volume.lock` is held by the machine that has the volume attached: a second container that starts with a volume
  in use fails with `VolumeInUseException`, as `volume rm` of a volume a container (running or not) refers to does.
  A container's exit is recorded only after its machine has synced and let go of its disks, so whoever waits for
  it can start it again or use its volumes at once. An AutoRemove container's exit is not recorded: it is removed
  at its end while it is still listed as running, and whoever waits for it gets the exit from its run.
- Removing a container or a volume moves its directory into the store's `trash/` (a rename, some 30 µs) and
  deletes it after, on the thread pool (`StoreTrash`); the process waits for it before it ends (its engine's
  disposal), a helper once it has reported the exit, so `run --rm` does not wait for it. Deleting a disk image
  frees its blocks, which a file system that discards online trims before the unlink returns: 4 ms for a
  container's disk on ext4 mounted with `discard`, and as much for each anonymous volume. What cannot be moved
  (Windows renames no directory with an open file in it) is deleted in place, as before; what a process left in
  the trash (it ended first) goes with the next deletion of any process.
- Anonymous volumes (`-v /path`, `ContainerMount.Volume(null, ...)`) have 64-digit names and go with their
  container on `rm -v` and with `--rm`; named ones stay.
- Copying into a container that is not running is kept in `containers/<id>/archives/` and extracted at its next
  start (or before a copy out of it), the directory made if missing, so a copy between create and start costs no
  machine. Copying out of a stopped container boots a machine (0.3 s, 256 MiB) on its disk.
- Not yet: an image's `VOLUME` paths get no anonymous volumes (they are plain directories of the container's disk);
  copying out of a stopped container sees its own files, not what its volumes and bind mounts hold, and copying
  into a stopped container under a volume's mount point lands below the mount (except into a new volume, which
  copy-up then fills). (The erofs layers planned here came in milestone 8.)

### Logs, events, health

The host keeps each container's stdout and stderr as JSON lines (`{"log","stream","time"}`, Docker's json-file
format) next to its record; `logs` reads them with `follow`, `since`, `until`, `tail` and `timestamps`. The engine
raises Docker's events (container `create`, `start`, `die` with `exitCode`, `stop`, `kill`, `destroy`, `pause`,
`health_status`; network `create`, `connect` and `disconnect` with the `container` attribute, `destroy`; volume and
image events), which `/events` streams with filters. A `HEALTHCHECK` (image or request) runs from the host as an
exec on its interval and sets `State.Health`.

**As built in milestone 7** (`Containers/ContainerHealth.cs`, `ContainerService`):

- **Health checks.** `ContainerSpec.HealthCheck` over the image's `Healthcheck` (Docker's merge: the request's
  fields, the image's for those it leaves unset; `ContainerHealthCheck.None` for `--no-healthcheck`), checked as
  Docker checks it (`CMD`, `CMD-SHELL` in the image's `Shell` or `/bin/sh -c`, `NONE`; durations of 1 ms or more,
  retries not negative). The process that runs the container (the in-process engine, or its helper) runs the check
  as an exec, with the container's user, environment and working directory, first after one interval, then on each
  interval (the start interval in the start period): exit code 0 passes, anything else fails, and a check that takes
  longer than the timeout is killed and fails with exit code -1 and Docker's `Health check exceeded timeout (30s)`.
  The health is Docker's: `starting` from the start (the log of the runs before kept), `healthy` at a pass,
  `unhealthy` once `Retries` checks have failed in a row, failures in the start period not counted while it is
  still starting, the last five checks with their first 4096 bytes of output, and `unhealthy` once the container
  stops. It is in the container's record (`ContainerInfo.Health`), so every engine on the store sees it;
  `Container.WaitUntilHealthyAsync` waits for `healthy`.
- **Restart policies.** `ContainerSpec.RestartPolicy`: `no`, `always`, `on-failure[:N]`, `unless-stopped`, Docker's
  checks and messages (`can't create 'AutoRemove' container with restart policy`; a retry count only with
  `on-failure`). When the main process ends, the process that ran it reads the policy (as it is then, so `docker
  update --restart` applies to a running container) and, if it restarts, records the container as `Restarting`
  (`RestartCount` up by one), waits Docker's delay (100 ms, doubled for each restart in a row up to a minute, from
  100 ms again once a run lasted 10 s) and starts it again in the same process: a helper process stays for the
  restarts and makes them with the kernel it has loaded (milestone 6), and an attachment ends at each end as
  Docker's does (`docker run` returns at the first). A stop, or a kill with SIGKILL or the stop signal, ends the
  restarts until the next start by hand (which sets `RestartCount` to 0); any stop or kill by hand marks the
  container stopped for `unless-stopped`. A stop while it waits to restart calls the restart off. As in Docker, a
  restarting container counts as running for `ps`, `rm` (refused without force), `start` (304) and `prune`, and
  `kill` and `exec` answer `is restarting, wait until the container is running`.
  `ContainerService.StartByRestartPolicyAsync` starts what Docker's daemon starts when it comes up (`always`;
  `unless-stopped` not stopped by hand; `on-failure` after a failure with retries left), and `rulic daemon` calls it
  as it starts (`DockerApiOptions.StartContainersByRestartPolicy`), which brings such containers back after their
  helpers ended with the host. A helper that ends on its own (a crash) is not restarted until then.

### Processes

A guest bug in a machine on a guarded memory ends the whole process (architecture.md, Guarded memory), and the
measurements above show that a process keeps about 85 MiB for every machine it has run. So:

- The library runs sandboxes **in its own process** by default, which suits a program, a test run or the CLI's
  one-shot `run`.
- The daemon runs each sandbox in **a helper process** of its own (`rulic sandbox`, the role of a containerd shim):
  one `LinuxMachine`, the agent's host side, the port forwards, and a small RPC over a Unix socket or named pipe.
  A crash or a leak then stays with one container, the memory of a removed container goes back to the system,
  and sandboxes can outlive a restart of the daemon. It costs a .NET process start (about 0.1 s) per container.

  **As built (milestone 2b).** `ContainerEngineOptions.SandboxHelper` names the program (`rulic __sandbox`; any
  program that calls `ContainerSandboxHelper.RunAsync`). Starting a container launches it with
  `--store DIR --id ID`; it takes `containers/ID/helper.lock`, listens on a Unix socket (`run/ID12.sock` in the
  store, or under the temporary directory when that path is too long; Windows has `AF_UNIX` too), prints `ready`,
  and runs the container in its own engine, recording its own PID as the owner and the socket in the container's
  state. Requests are a JSON line each (`start`, `attach`, `kill`, `stop`, `exec`, `abandon`), answered with JSON lines
  (precompile progress, then the result); `attach` and `exec` then carry Docker's 8-byte-header frames both ways,
  with an exit frame at the end. The starting engine attaches before it asks for the start, so no output is
  missed. Any engine on the store finds the socket in the state, so `stop`, `kill`, `exec`, `attach` and `rm -f`
  work from any process. The helper ignores SIGINT, SIGHUP and SIGQUIT (the terminal's, not its own), stops the
  container on SIGTERM, ends 60 s after starting if nobody asks for the start, and ends with its container (once
  it has answered the stop or kill that ended it, up to 5 s). A start that its client gives up (Ctrl+C in
  `rulic run --rm -it` while the machine boots, or the client's process killed) leaves no helper behind: the client
  sends nothing after the `start` request, so the end of its side of the connection cancels the start in the
  helper, and a container that had started meanwhile is killed (and removed with `--rm`); a cancelled client
  half-closes it and waits, a while, for the helper's answer, so that `--rm` removes the container once the helper
  has let it go. Cancelled before it asked for the start, the client tells the helper (`abandon`), and a helper kept
  ready that was given a container (`bind`) stops waiting for its start when its pool's process goes (the end of its
  standard input); a helper started for the command (`PrelaunchSandboxHelper`) that no container took is killed
  when the command ends.
- **Tear-down and reuse (milestone 6).** `LinuxMachine.DisposeAsync` takes the machine apart once no thread runs
  its kernel: it clears the static fields of the kernel's generated code (which reached the machine and everything
  it holds), frees the guest's memory and hands the loaded kernel to the next machine of the process
  (architecture.md, Exit, Tear-down). The in-process mode no longer grows by a machine's worth for every container
  it has run, and a container started in a process that has run one before skips loading the kernel: `alpine true`
  five times in one process (`ContainerEngine` in process, the precompiled kernel) took 1.1 s for the first and
  0.7–0.85 s for each of the others from create to exit, and the process grew by 3 MiB a container, where it took
  1.6–2.2 s for each after the first and grew by 115 MiB a container (710 MiB after the fifth). A helper process
  runs one container and ends with it (a restart by hand is a new helper; one by the restart policy stays in the
  helper and takes its kernel), so the daemon's containers gained little from it until the daemon kept its helpers
  (milestone 7, Helpers kept ready, below).
  Measured with machines of `kw.root=base`, 256 MiB, the saved kernel assembly, one after another:

  | | Before | After |
  |---|---|---|
  | Process after the 6th machine | 570 MiB, 107 GiB of address space | 121 MiB, 57 GiB (the runtime's reservations) |
  | Process after the 24th machine | 2,047 MiB (measured with the precompiled image) | 134 MiB |
  | Start and `true`, 2nd machine on | 1.3–1.45 s (0.27–0.39 s with the precompiled image, 1.2 s from the 17th) | 0.18–0.29 s (either) |
- **Helpers kept ready (milestone 7).** `ContainerEngineOptions.WarmSandboxHelpers` (the daemon's
  `--warm-helpers`, 1 by default; 0 for none) keeps that many helper processes ready (`HelperPool`). Such a helper
  is started with `--pool` instead of `--id`: it opens its engine, boots a machine as a container's (256 MiB, a
  scratch disk) and takes it apart, so that the kernel is parsed, loaded and compiled, and the host's code for a
  machine has run, then says `ready` and waits on its standard input. A start writes `bind ID` to one, which takes
  `helper.lock` and the container's socket as a helper of `--id` does and answers `ready` (or `error: ...`, and
  stays ready); everything after is the helper protocol above, so other engines see no difference. When the
  container stops (its restart policy done with it), the helper says `free` and goes back to the pool, collects
  what the container left (a blocking, compacting, aggressive collection: some 10 MiB of garbage a container,
  which the collector would otherwise let pile up, 30 containers taking an idle helper from 63 MiB to 489 MiB of
  anonymous memory; with it, 70–130 MiB) and waits for the next. A start takes the helper that has served the most
  containers, its code the warmest, or starts one at once without the warm-up when none is ready (several
  containers at once); two seconds after a start, if fewer are ready than kept and none has come back meanwhile
  (as a short container's helper does), another is started; past the number kept, the one that has served the
  fewest ends. The helpers talk to the pool only on their standard input and output: they end with the pool's
  process once they have no container, so a container goes on after the daemon ends, and its helper then ends
  with it (a `free` that cannot be written, or the end of the input). A helper's other output goes to standard
  error, which is no longer read once it is ready.

  `docker run --rm alpine:3.21 true` against `rulic daemon`, one after another (4 CPUs, Debug build, precompiled
  kernel):

  | | 1st | 2nd to 6th |
  |---|---|---|
  | A helper per container (`--warm-helpers 0`) | 1.77 s | 1.26–1.50 s |
  | A helper kept ready (`--warm-helpers 1`) | 1.25–1.32 s (a helper that has only warmed up) | 0.74–0.92 s (the same helper each time) |
  | In process (`RULIDOT_CONTAINERS_IN_PROCESS=1`, for comparison) | 1.48 s | 0.75–0.85 s |

  A burst of four `docker run -d` at once took 1.74 s, with four helpers (the ready one and three started for it),
  one of which stayed ready afterwards.

### The Docker Engine API daemon

`Rulidot.Containers.DockerApi`, listening on a Unix socket (`run/docker.sock` in the store), a named pipe on
Windows (`\\.\pipe\rulidot_engine`) and optionally `tcp://127.0.0.1:PORT`, without TLS. `rulic daemon` runs it in
the foreground; `rulic context` prints the `DOCKER_HOST` line and the `docker context create` command.

- **Versions.** Routes are accepted with and without `/v1.NN`, from 1.44 (what Testcontainers pins) up to the
  version reported; `_ping` (GET and HEAD) answers `API-Version` with the highest
  version implemented, and the `docker` CLI negotiates down to it. `/version` reports `Os: linux`,
  `Arch: arm64`, `ApiVersion`, `MinAPIVersion: 1.44` and a component naming Rulidot. `/info` reports the store,
  counts, `OSType: linux`, `Architecture: aarch64`, `IndexServerAddress`, CPUs and memory.
- **Wire details.** JSON in either case (clients send `TTY`, `HostIp`); errors as `{"message"}` with Docker's
  statuses (404 for unknown objects, which clients branch on; 409 for a name in use or a running container) and
  Docker's message texts where clients match them (`No such container`, `... is already in progress`).
  Attach and exec start hijack the connection: 101 with `Upgrade: tcp`, then the raw stream, multiplexed with
  8-byte headers unless the container (or the exec) has a TTY. An exec's exit code is set before its stream is
  closed.
- **Endpoints.** What Testcontainers, the `docker` CLI's common commands and Aspire's DCP use:

| Area | Endpoints |
|---|---|
| System | `GET/HEAD /_ping`, `GET /version`, `GET /info`, `GET /events` (stream; filters `type`, `container`, `label`, `event`), `GET /system/df` |
| Images | `GET /images/json`, `GET /images/{name}/json`, `POST /images/create` (`fromImage`, `tag`, `platform`; progress as JSON messages), `POST /images/load` (an archive in the body; `Loaded image:` messages), `DELETE /images/{name}`, `POST /images/{name}/tag`, `POST /images/prune` |
| Containers | `GET /containers/json` (`all`, filters `label` (both forms), `name`, `id`, `network`, `status`), `POST /containers/create` (`name`, `platform`), `GET /containers/{id}/json`, `POST /containers/{id}/start`, `stop` (`t`, `signal`), `restart`, `kill` (`signal`), `pause`, `unpause`, `wait` (`condition`), `rename`, `DELETE /containers/{id}` (`force`, `v`), `GET /containers/{id}/logs`, `POST /containers/{id}/attach`, `PUT/GET/HEAD /containers/{id}/archive`, `GET /containers/{id}/top`, `GET /containers/{id}/stats` (`stream=false`), `POST /containers/{id}/resize`, `POST /containers/prune` |
| Exec | `POST /containers/{id}/exec`, `POST /exec/{id}/start`, `GET /exec/{id}/json`, `POST /exec/{id}/resize` |
| Networks | `GET /networks`, `GET /networks/{id}`, `POST /networks/create`, `POST /networks/{id}/connect`, `disconnect`, `DELETE /networks/{id}`, `POST /networks/prune` |
| Volumes | `GET /volumes`, `GET /volumes/{name}`, `POST /volumes/create`, `DELETE /volumes/{name}`, `POST /volumes/prune` |
| Later | `POST /build` and BuildKit's `/session` and `/grpc`, `GET /images/{name}/get`, `POST /images/{name}/push` |

- **Create.** The body's `Image`, `Cmd`, `Entrypoint`, `Env`, `WorkingDir`, `User`, `Hostname`, `Labels`,
  `ExposedPorts`, `Tty`, `OpenStdin`, `StopSignal`, `Healthcheck`; `HostConfig.PortBindings`, `Binds` and `Mounts`
  (bind, volume, tmpfs), `AutoRemove`, `RestartPolicy`, `ExtraHosts`, `Memory`, `NanoCpus`, `Privileged` (accepted,
  meaningless in a machine of its own), `NetworkMode`; `NetworkingConfig.EndpointsConfig` keyed by network name or
  ID, with `Aliases`. Unknown fields are ignored. Inspect returns Docker's shape with every field clients read
  (`State.Status` one of Docker's six values, RFC 3339 times, `Config`, `Mounts`, `NetworkSettings.Ports` and
  `Networks` with `NetworkID`, `IPAddress`, `Gateway`, `MacAddress`, `Aliases`).
- **Ryuk.** Testcontainers starts `testcontainers/ryuk` with the Docker socket mounted, privileged, and talks to it
  over TCP. The daemon recognises the image and runs the reaper itself, without a sandbox: a container record whose
  port 8080 is a host listener, whose log says `Started`, and which answers `ACK` to each `label=...` line and,
  10 s after its last connection closes, removes the containers, networks, volumes and images with those labels.
  (Running the real Ryuk would need the daemon's socket inside the guest, which a vsock relay could give later.)

**As built in milestone 4** (`DockerApiServer.cs`, `Http/`, the `*Endpoints.cs` files, `Reaper.cs`):

- **An HTTP/1.1 server of its own, not Kestrel.** Docker's clients ask for the upgrade (`Upgrade: tcp`,
  `Connection: Upgrade`) on requests with a body: `POST /exec/{id}/start` carries `{"Detach":false,"Tty":false}`,
  and they need 101 before they read the stream. Kestrel ignores the upgrade of a request with a body
  (`Http1MessageBody`: such a request is not upgradable, `IHttpUpgradeFeature.IsUpgradableRequest` is false), so
  Docker.DotNet's and the CLI's exec would fail on it. The server (about 700 lines, no ASP.NET Core) has keep-alive,
  `Content-Length` and chunked request bodies, `Expect: 100-continue`, chunked streamed responses, hijacking (101
  `UPGRADED`, or 200 and the raw stream for a client that does not ask), the half-close of a hijacked stream (the
  client sees the end of the output and can still send), and a watch for clients that go away during a long
  response (wait, followed logs, events, stats).
- **Versions.** API 1.47 (Docker 27) reported, 1.24 the minimum; any `/vN.NN` prefix is accepted, and the `docker`
  CLI negotiates down to 1.47. `/version` reports `27.5.1-rulidot`: a Docker version, so that tools comparing
  versions accept it, the one that goes with API 1.47, with Rulidot's own in `Components`
  (`DockerApiOptions.Version` changes it). `KernelVersion` is the bundled kernel's release, read from its banner
  (`ContainerEngine.KernelRelease`, `7.3.8+` now). `aspire doctor` warns below 28, which needs API 1.48: milestone
  5 moved to API 1.48 and `28.0.4-rulidot` (below).
- **Containers.** Create maps the body to a `ContainerSpec` (`DockerSpecs.FromCreateBody`): `Image`, `Cmd`,
  `Entrypoint` (`[""]` clears the image's), `Env`, `WorkingDir`, `User`, `Hostname`, `Labels`, `ExposedPorts`,
  `Tty` (a terminal since milestone 7, below), `OpenStdin`, `StopSignal`, `StopTimeout`, `Volumes`
  (anonymous volumes); `HostConfig.PortBindings` (`HostPort: ""` a free port, a range its first port),
  `PublishAllPorts`, `Binds`, `Mounts`, `Tmpfs`, `Memory` (raised to 128 MiB with a warning), `NanoCpus` and
  `CpuCount`, `ExtraHosts`, `AutoRemove`. `Privileged` is ignored (`NetworkMode` and `NetworkingConfig` were
  until milestone 5, `RestartPolicy` and `Healthcheck` until milestone 7). A start gives the clients that attached before it (`docker run` attaches,
  waits, then starts) the output from the first byte: such an attach is listed before its answer goes (since
  milestone 8; before, a start that came right after the answer could miss it, and the client got nothing). `wait` has Docker's three conditions: `removed` (what
  `docker run --rm` uses) waits for the removal and reports the last run's exit code. `archive` HEAD, GET and PUT
  with `X-Docker-Container-Path-Stat` (Go's `FileMode` bits); a PUT to `/` with absolute entry names, as
  Testcontainers sends it, creates the missing parents. `top` is `ps` in the container; `stats` reports the limits
  and zeros (no cgroup figures yet); `pause`, `unpause`, `rename` and `update` answer 501.
- **Images, volumes, networks.** Image list (filters `dangling`, `label`, `reference`, which narrows `RepoTags` as
  Docker does; `Manifests` with `manifests=1`, from which `docker images` takes its sizes), pull with Docker's
  progress messages (the `X-Registry-Auth` credentials for that pull only; an error before any output is a status,
  after it a message in the stream), inspect, history, tag, remove, prune; push, save, load and build answer 501.
  Volumes: all of them, driver `local` only. Networks: `bridge` alone (each machine's own NAT) in milestone 4.
- **Events.** create, start, kill, die (with `exitCode`), stop, restart, destroy, `exec_create`, `exec_start`,
  `exec_die`, volume create and destroy, image pull; the last 512 are kept for `since`.
- **Ryuk** as designed above; its image needs no pull either: image inspect answers for a Ryuk image the store does
  not have, and a pull of it is a no-op.
- **State.** Containers, images and volumes are the store's, and containers run in helper processes, so they
  outlive the daemon (and any `rulic` sees them); execs, events and reapers live in the daemon.
- **Tested** with the `docker` CLI 29 (`version`, `info`, `run` with and without `--rm`, `-d`, `-i`, exit codes,
  `ps`, `logs -f`, `exec` with `-i`, `-e`, `-w`, `-u`, `top`, `cp` both ways, `inspect`, `port`, `stop`, `restart`,
  `kill`, `wait`, `stats`, `volume`, `network ls`, `images`, `tag`, `history`, `rmi`, `events`), the tests of
  `DockerApiTests` (raw requests: the hijacked exec after a body, `docker run --rm`, archives, the reaper) and
  `TestcontainersTests` (Testcontainers 4.17 with its Ryuk: ports, exec, copies, logs, exit codes), and
  Testcontainers' PostgreSQL and Redis modules with Npgsql and StackExchange.Redis (both up in 20 s, most of it
  `initdb`).

**Added in milestone 5:**

- **Networks.** All the network endpoints above: list with Docker's filters (`name`, `id`, `driver`, `type`,
  `scope`, `label`, `dangling`) and `host` and `none` among them, inspect with the containers, create (driver
  `bridge`; IPAM with one IPv4 subnet, gateway; `Internal`, `Attachable`, `Labels`, `Options`; `201` with `Id`),
  connect (`Aliases`, `IPAMConfig.IPv4Address`), disconnect (`Force`), delete by name, ID or prefix, prune
  (`label`, `until`). Container inspect's `NetworkSettings.Networks` has `NetworkID`, `EndpointID`, `IPAddress`,
  `IPPrefixLen`, `Gateway`, `MacAddress` (`02:42:` and the address, as Docker makes it), `Aliases` and `DNSNames`,
  addresses only while the container runs, and the top-level `IPAddress`, `Gateway` and `MacAddress` are the
  bridge's, as in Docker. Statuses as Docker's: 404 for an unknown network, 409 for a name in use or an overlapping
  subnet, 403 for removing `bridge` or a network with running containers ("has active endpoints") and for aliases
  on `bridge`. Events `create`, `connect`, `disconnect` and `destroy` (type `network`, with the container), which
  DCP's `docker events --filter type=network` reads; Ryuk removes labelled networks too.
- **Versions.** API 1.48 and `28.0.4-rulidot`: `aspire doctor` wants Docker 28 or later. At 1.48 the `docker`
  CLI sends `EndpointsConfig: {"default": {}}` for a container created without `--network`; `default` is read as
  `bridge` (a 404 there would make the CLI pull the image and create again).

**Added in milestone 7:**

- **Terminals.** `Tty` in a create body or an exec gives the process a terminal (see The guest agent), sized from
  `HostConfig.ConsoleSize` (`[height, width]`, which inspect reports back) or the exec's `ConsoleSize` in its create
  or start body. The streams are raw, stdout and stderr one stream. `POST /containers/{id}/resize` and
  `POST /exec/{id}/resize` (`h`, `w`) resize it; an exec's resize waits up to 5 s for the exec to start, as Docker's
  does (the CLI resizes right after the start), and answers Docker's 500 `timeout waiting for exec session ready`
  after that. With a TTY, the end of an attachment's input detaches it rather than closing the container's stdin, and
  the detach keys (`detachKeys` on attach, `DetachKeys` on exec create; `ctrl-p,ctrl-q` by default, Docker's syntax
  and its error for a bad one) end the attachment, which the container survives. Without a TTY the detach keys are
  ignored, as in Docker.
- **Tested** with the `docker` CLI 29 on a pseudo-terminal: `run -it` (the size, `TERM`, a resize of the window,
  Ctrl-C), `attach` and its detach keys, `exec -it` with a resize, and `DockerApiTests` (raw attach, resize, detach
  keys, an exec's `ConsoleSize` and resize).
- **Helpers kept ready** (see Processes, Helpers kept ready): `rulic daemon --warm-helpers N` (1 by default),
  `DockerApiTests` and Testcontainers' tests run their containers that way.
- **Health checks and restart policies** (see Logs, events, health, As built). Create's `Healthcheck` (durations in
  nanoseconds) and `HostConfig.RestartPolicy`; inspect's `Config.Healthcheck`, `State.Health` (`Status`,
  `FailingStreak`, `Log` with `Start`, `End`, `ExitCode`, `Output`), `HostConfig.RestartPolicy`, `RestartCount`, and
  `State.Status` `restarting` with `Running` and `Restarting` true, as Docker reports it; `ps`'s `Up 5 minutes
  (healthy)`, `(health: starting)`, `(unhealthy)`, `Restarting (1) 2 seconds ago` and its `health` filter. Events:
  `health_status: healthy` and `health_status: unhealthy` at each change, and `die` then `start` for each restart
  (the record keeps the health's last changes, numbered, and a run is followed by when it started, so a change or a
  run that comes and goes between two looks is still told, in order). `POST
  /containers/{id}/update` changes the restart policy (`docker update --restart`) and refuses any other change (the
  zeros the CLI sends for the resources it was not given are not changes). Tested with `DockerApiTests` and
  Testcontainers' `UntilContainerIsHealthy`.

### The CLI

`rulic` (`Rulidot.Containers.Cli`) has Docker's command names and the flags that matter, so that a human types
what they would type for `docker`:

```text
rulic pull IMAGE                      rulic images | rmi | image inspect | image prune | load [-i FILE] [-q]
rulic run [-d] [-it] [--rm] [--name N] [-e K=V] [-p [IP:]HOST:PORT[/udp]] [-v SRC:DST[:ro]] [--network N]
         [--network-alias A] [--ip IP] [--entrypoint E] [-w DIR] [-u USER] [--memory M] [--cpus N]
         [--detach-keys K] [--restart P] [--health-cmd C] [--health-interval D] [--health-timeout D]
         [--health-retries N] [--health-start-period D] [--health-start-interval D] [--no-healthcheck] IMAGE [CMD...]
rulic create | start [-ai] | stop | kill | restart | rm | ps | logs [-f] | exec [-it] | attach | inspect | port | cp | top | wait
rulic update --restart P
rulic network create | ls | inspect | connect | disconnect | rm | prune
rulic volume create | ls | inspect | rm | prune
rulic system info | df | prune         rulic daemon [--socket PATH] [--tcp [ADDR:]PORT] [--warm-helpers N] [-D]    rulic context
```

It talks to the daemon over the Engine API when one is running (so the CLI is also a client test of the daemon), and
otherwise runs the engine in its own process: images and inspection work on the store directly, and containers run
in sandbox helper processes, so `run -d` and `start` leave them running and any `rulic` reaches them
(`RULIDOT_CONTAINERS_IN_PROCESS=1` keeps a container in the command's own process instead). Options for the machines (`--precompile`,
`--kernel`) are the main CLI's, but for the host's hypervisor: `--hypervisor off|auto|required` and `--hypervisor-mode
latency|efficiency` go before the command, as Docker's global options do (`rulic --hypervisor auto run ...`, `rulic
--hypervisor auto daemon`), and say whether containers' machines run the guest's code in a virtual machine of the
host's hypervisor, and how (`ContainerEngineOptions.Hypervisor`; docs/guest-cpu-engine.md, Generated code in a
virtual machine on x64, and The guest's code unchanged on macOS and on Windows on Arm). Helper processes are told them as arguments; without them, `RULIDOT_HYPERVISOR` and
`RULIDOT_HYPERVISOR_MODE` say, else no virtual machine. With a daemon running, the daemon's are what count.

A command that starts a container (`run`, `start`) starts the helper process first of all
(`ContainerEngineOptions.PrelaunchSandboxHelper`: a helper of the pool's kind, `--pool --no-warm-up`, which the
container is bound to once it is made), so that the helper's process, its store and its kernel are there by the
time the command has looked up the image and made the container: the two processes take a third of a second each
to get that far, most of it the runtime compiling their code, and now they take it side by side. The helper loads
the kernel while it waits (`LinuxMachine.PreloadKernelAsync`: the kernel file parsed, the precompiled image
loaded), and reads the template while the container's disk is made. A helper that no container took (the image
was not there, the command failed) ends with the command. `rulic run --rm alpine:3.21 cat /etc/alpine-release`,
the command's start to its end, on the machine of the table above: 1.34 s (1.26–1.42) before, 0.91 s (0.84–1.06) now, of
which the helper's early start is 0.2 s, the template 0.2 s and the machine's own start 0.1 s; `redis:7-alpine`
answers its first `PING` 1.23 s after `rulic run -d` (1.78 s before). What is left is mostly
the two processes' own start: the runtime compiles some 2,600 methods of the command and 3,500 of the helper
(0.2 s and 0.45 s of the JIT's time), which the tools with their own code precompiled spare in part: the single
file was published so, and takes 0.50 s for the same command where it took 0.82 s without
([architecture.md](architecture.md), Start-up). A Native AOT executable of the CLI, with the kernel linked in, has
neither to bring up (first a spike, `eng/aot-rulic`; now what a release builds of `rulic`:
`dotnet publish src/Rulidot.Containers.Cli -c Release -r linux-x64 -p:RulidotAot=true`; the SMP kernel is linked in
too, and it needs no kernel file): the same command takes 67 ms with it where the single file of the same sources
takes 313 ms, and the measurements of this document that say "the container tool's Native AOT spike" are of it.

With `-t` (`run`, `create`, `exec`) the container gets a terminal the size of the CLI's window. `run -it`, `start -ai`,
`attach` and `exec -it` then put the CLI's terminal in raw mode (`cfmakeraw` on Unix, VT input on Windows), so keys,
Ctrl-C included, go to the container as typed; a change of the window's size (SIGWINCH; polled on Windows) resizes
the container's terminal, and `--detach-keys` (`ctrl-p,ctrl-q` by default) detaches, leaving the container running.
The CLI's terminal is restored when it ends. Docker's `the input device is not a TTY` refuses `-it` when stdin is not
a terminal. On Unix the input is read from file descriptor 0, not `Console.OpenStandardInput()`, which on a terminal
reads lines with .NET's own echo and editing.

## Aspire

What Aspire 13.6 and 17.0 (and the DCP versions they ship) require, from their sources:

- **The runtime is the `docker` executable.** `ASPIRE_CONTAINER_RUNTIME` accepts `docker`, `podman` and `wslc`, and
  DCP runs that name from `PATH`; no path or other runtime can be configured. DCP's health check, every 5 s, is
  `docker --version` (it must say `Docker version X.Y.Z`, 25 or later) and
  `docker network ls --no-trunc --format "{{json .}}"`. `aspire doctor` also reads `docker version -f json` and
  warns below 28. So the real Docker CLI is needed, pointed at the daemon; a look-alike `docker` would have to match
  the CLI's output byte for byte (Podman needed 2,000 lines of its own parser in DCP).
- **What DCP runs.** `docker create` (with `--network name=<network ID>,alias=...`, `--mount`,
  `-p 127.0.0.1::PORT`, `-e`, `--label`, `--entrypoint`), `container inspect`, `container cp` (a tar into the
  created container), `container start`, `stop -t 10`, `rm -v`, `container ls` with label filters,
  `container logs --follow --timestamps`, `network create`/`inspect`/`connect`/`rm`, `volume create`/`inspect`/`rm`,
  `image pull`/`inspect`, `exec`, and two long-running `docker events --filter type=container|network` streams that
  drive its reconciliation. Every one of these is a plain Engine API call, listed above.
- **Networks and names.** One network per app (`aspire-session-network-...`, or `aspire-persistent-network-...` with
  persistent containers); containers join it by network ID with the aliases `<resource>` and
  `<resource>.dev.internal`, which other containers use. Published ports are random ports on the host's
  127.0.0.1, behind DCP's proxies.
- **Persistent containers** (`ContainerLifetime.Persistent`) are found again by name and a `lifecycle-key` label on
  the next run, and their networks and volumes are kept: the daemon keeps containers, networks, volumes and labels
  across its own restarts (a persistent container keeps running as long as the daemon, or its helper process,
  does).
- **The container tunnel** (on by default since 13.3) builds an image with `docker build` from
  `mcr.microsoft.com/azurelinux/base/core:3.0` plus a DCP binary built for the host's architecture, so it can run
  neither without a build nor, on an x64 host, in an arm64 guest. With `ASPIRE_ENABLE_CONTAINER_TUNNEL=false`
  containers reach the host's projects at `host.docker.internal`, which the guest resolves to the host's loopback.
- **Not available:** `AddDockerfile` and anything else that builds (until `docker build` is), SQL Server
  (`AddSqlServer`) and the classic Cosmos DB emulator (amd64 only), publishing (`aspire publish` and `deploy` use
  `buildx`, `push` and `compose`).

**Verified in milestone 5** with Aspire 17.0.1 (the Aspire CLI and the DCP it ships) and the `docker` CLI 29.
`samples/Rulidot.Containers.AspireCheck` is an AppHost that checks itself: Redis 7 (served over TLS, as Aspire 17
serves it once a developer certificate exists), PostgreSQL 17 with a database, nginx, a process on the host, a
container that pings Redis at `cache.dev.internal` with `redis-cli`, and one that fetches a page from the host
process at `host.docker.internal`; the AppHost then reads and writes Redis, queries PostgreSQL and fetches nginx's
page through DCP's proxies, and reads the two containers' logs through the `docker` CLI.

- Under `aspire run`: all resources running in 12 to 20 s, healthy in 33 to 38 s (most of it `initdb`), every check
  passed, and DCP removed its containers and its network when the AppHost stopped. DCP's own calls (the network
  and `docker create --network name=ID,alias=...`, `container cp`, the two `docker events` streams, followed
  logs, `stop`, `rm -v`) all went through the daemon unchanged.
- `aspire doctor` passes the container runtime check (Docker 28.0.4, API 1.48; 27.5.1 was warned about).
- Persistent containers (`ContainerLifetime.Persistent`): the same container on every run, found by its name and
  `lifecycle-key` label, with its data (a Redis counter went 1, 2, 3), also across a restart of the daemon.
- Running the AppHost's executable directly works too, given DCP's path (`--DcpPublisher:CliPath=`, the Aspire
  CLI's `versions/<version>/dcp/dcp`); `dotnet run` on the AppHost hands over to `aspire run`.

Set-up:

```bash
rulic daemon &                                   # or a service
export DOCKER_HOST=unix://$HOME/.local/share/rulidot/containers/run/docker.sock   # or `docker context use` (rulic context)
export ASPIRE_CONTAINER_RUNTIME=docker ASPIRE_ENABLE_CONTAINER_TUNNEL=false
aspire run
```

Verdict: feasible for apps whose containers have linux/arm64 images (PostgreSQL, Redis/Valkey/Garnet, RabbitMQ,
MongoDB, MySQL, Kafka, Azurite, the Service Bus and Event Hubs emulators, Keycloak, Seq, ...). Start-up takes seconds
per container rather than Docker's fraction of a second, and the container tunnel stays off.

### Without the Docker CLI

`src/Rulidot.Containers.DockerCli` builds a `docker` of Rulidot's own: a thin client of the Engine API (only the base
class library, Native AOT) that answers the commands above with the Docker CLI's output and exit codes, so that DCP
finds a runtime with no Docker installed. Put its directory first on `PATH` (it reads `DOCKER_HOST` and `-H` as the
Docker CLI does); nothing else changes.

```bash
dotnet publish src/Rulidot.Containers.DockerCli -c Release -r linux-x64 -p:PublishAot=true -o ~/.rulidot/bin
export PATH=$HOME/.rulidot/bin:$PATH             # `docker --version`: Docker version 28.0.4-rulidot, build rulidot
```

What it matches, checked against the Docker CLI 29.9.3 on the same daemon (every form DCP runs, from DCP's
`cli_orchestrator.go`): stdout, stderr and the exit code of each, including the partial failures DCP reads
(`start`/`stop`/`inspect`/`rm` of several objects with one missing, `network rm`'s `exit status 1`, `--force`
ignoring missing containers); the rows of `container ls`/`network ls --format "{{json .}}"` field for field (Go's
escaping of `<>&` in rows and not in `inspect`, sorted labels, `DisplayablePorts`, `HealthStatus`); attached `start`,
`run` and `exec` with the container's or process's exit code and stdout and stderr apart; `cp -` with a tar on stdin;
`events` as JSON lines; the implicit pull of `create --pull missing` on stderr only. `inspect` passes the daemon's
JSON through, so fields the Docker CLI adds (zero values of its Go types) or drops are not there; DCP reads none of
them. Not there: `build` (an error), `compose`, `buildx`, contexts other than the default, terminals in raw mode.

Verified with DCP itself: a Go test run inside a DCP checkout (`eng/dcp/rulidot_shim_test.go`) drives DCP's real
`DockerCliOrchestrator` through status, networks, volumes, images, create/start/inspect/list, a published port, exec
with stdin, `CreateFiles`, logs, network connect, attached start, run, stop, remove and both event streams; it passes
with the Docker CLI and with this `docker` alike. An AppHost on Aspire 17.0.1 and its DCP (Redis, nginx and a
container reaching `cache.dev.internal`, images from `mirror.gcr.io`) ran, checked and cleaned up with this `docker`
first on `PATH`. Started as DCP starts it every 5 s (`network ls --no-trunc --format "{{json .}}"`), the Native AOT
build takes 3 ms a run, the Docker CLI 15 ms, the JIT build 58 ms.

### In the AppHost's process (Rulidot.Aspire.Hosting)

The `Rulidot.Aspire.Hosting` package makes the daemon and the Docker CLI unnecessary: the AppHost references it and
calls `UseRulidotContainers()`, and its containers run on Rulidot in the AppHost's own process.

```csharp
var builder = DistributedApplication.CreateBuilder(args);
builder.UseRulidotContainers();
var cache = builder.AddRedis("cache");
builder.AddProject<Projects.Api>("api").WithReference(cache).WaitFor(cache);
builder.Build().Run();
```

How it works:

- **On build**, the package's `buildTransitive` targets lay Rulidot's `docker` (the look-alike above) in
  `rulidot/bin/` under the AppHost's output: the Native AOT build for the machine's runtime identifier when the
  package has one (`tools/docker/<rid>/`), else the framework-dependent `docker.dll` with an apphost the SDK makes for
  the machine (`tools/docker/any/`), so that every machine .NET runs on has one. The kernel comes beside the AppHost
  as for any application of `Rulidot` (`Rulidot.Kernel`).
- **When the builder is set up** (run mode only), it sets three of Aspire's settings, which DCP's options read when
  they are first resolved: `DcpPublisher:ContainerRuntime=docker` (ahead of `ASPIRE_CONTAINER_RUNTIME`),
  `ASPIRE_ENABLE_CONTAINER_TUNNEL=false`, and `DcpPublisher:WaitForResourceCleanup=true`, so that the AppHost waits
  for DCP to remove its containers before it stops.
- **On `BeforeStartEvent`**, before DCP is started, it opens a `ContainerEngine` on the store (the one `rulic`
  uses), removes what an AppHost that ended without cleaning up left (below), starts a `DockerApiServer` on a socket
  of its own (`/tmp/rulidot-aspire-<pid>-<n>.sock`; a named pipe on Windows), checks it with
  `docker version`, and sets `DOCKER_HOST` and `PATH` (`rulidot/bin` first) in the process's environment, which DCP
  and the `docker` commands it runs inherit. The store's containers with a restart policy are left to
  `rulic daemon` (`StartContainersByRestartPolicy=false`).
- **Containers run in the AppHost's process** (sandboxes in process, not helper processes), so they end with it.
  When the AppHost stops, DCP removes its containers and networks; the containers it leaves (persistent ones) are
  stopped (`StopTimeout`, 10 s), then the server and the engine are disposed and the environment put back.
- **An AppHost that was killed** leaves its containers exited (their machines ended with the process) and its
  network. DCP removes, when it starts, the containers of its creator labels whose creator process is gone, but
  lists running ones only (`container ls` without `--all`); so at start the integration removes the containers
  that are created or exited, have no process of the store running them, carry DCP's creator labels with
  `persistent=false`, and whose creator process is not running, and the sockets of AppHosts that are gone. DCP
  itself removes the network.

Settings, from the configuration section `Rulidot:Containers` (`--Rulidot:Containers:Enabled=false` on the command
line, `Rulidot__Containers__StoreDirectory` in the environment, `appsettings.json`), then from the callback
(`UseRulidotContainers(o => o.Engine = o.Engine with { ... })`):

| Setting | What |
|---|---|
| `Enabled` | `false` leaves the AppHost to Docker (or to `rulic daemon` with the settings above): the same AppHost runs on either |
| `StoreDirectory` | The store (`ContainerEngineOptions.StoreDirectory`; default `RULIDOT_CONTAINERS_DIR`, else `~/.local/share/rulidot/containers`, which `rulic` uses too) |
| `KernelPath` | The kernel (default `kernel/` beside the AppHost) |
| `DockerCliDirectory` | The directory of the `docker` DCP runs (default `rulidot/bin` beside the AppHost) |
| `Engine` (callback) | The rest of `ContainerEngineOptions`: registries, credentials, the HTTP client, logs |
| `StopTimeout` (callback) | How long a container left running at the end has to stop before it is killed (10 s) |

In the AppHost's project, `RulidotDockerCli` chooses the `docker` laid: `auto` (the default: native where the
package has one), `native` (or an error), `framework`, or `false` (none; `DockerCliDirectory` then says where one
is). The package has the native builds that `eng/build-docker-cli.sh` put in `artifacts/docker-cli/<rid>/` when it
was packed; the Release workflow builds linux-x64, linux-arm64, osx-arm64, osx-x64, win-x64 and win-arm64, each on
its own platform (Native AOT does not build for another operating system).

**Verified** on Linux x64 with Aspire 17.0.1 and its DCP, an AppHost that references the package from a local feed
and nothing else of Rulidot (images from `mirror.gcr.io`):

- Redis, nginx and a container that reaches `cache.dev.internal`: every check passed, all resources running in 5.4
  to 5.9 s whether DCP ran the native `docker` or the framework-dependent one, 4.9 s under `aspire run`, and 5.8 s
  from an empty store (the pulls included). The first run on a machine first precompiles the kernel (17 s, once).
  Nothing was left after it stopped: no containers, networks, volumes or sockets.
- The checks of `samples/Rulidot.Containers.AspireCheck` (Redis over TLS, PostgreSQL 17 with a database, nginx, a
  process on the host reached at `host.docker.internal`, a container reaching `cache.dev.internal`) in an AppHost that
  calls `UseRulidotContainers()`: every check passed, in 11.3 s.
- Aspire 13.6.5, the lowest version the package takes, with its DCP (0.26.6): the same checks passed.
- An AppHost killed with `SIGKILL`: its three containers (exited), its network and its socket were left, and its DCP
  stayed a few minutes; on the next run DCP removed the network and the integration the containers and the socket.
- A persistent Redis with a data volume: its counter went 1, then 2 on the next run. The container itself is made
  again on each run (below); the data is the volume's.
- `tests/Rulidot.Aspire.Hosting.Test` runs an AppHost in the test process with the Aspire CLI's DCP: a container of
  the tests' own image, its log through Aspire's resource logs, its endpoint through DCP's proxy, and nothing left
  after.

Limits:

- **Containers end with the AppHost.** A persistent container (`ContainerLifetime.Persistent`) is found again on the
  next run but is not running, so DCP removes it and makes it again: what it keeps across runs has to be in a
  volume (`WithDataVolume`). With `rulic daemon` (and `Enabled=false`), persistent containers keep running between
  runs.
- **Run mode only.** Publishing is left as it is; `AddDockerfile` and the container tunnel need `docker build`,
  which there is not.
- **linux/arm64 images**, as everywhere in Rulidot. Docker Hub limits anonymous pulls: log in (`docker login`'s
  credentials are read) or use a mirror. A pull that fails is a warning in the AppHost's log
  (`Rulidot.Aspire.Hosting.RulidotContainerRuntime`), and the resource fails to start.
- **The AppHost's environment** has `DOCKER_HOST` and `PATH` changed while it runs, and the projects and executables
  DCP starts inherit them: a `docker` or Testcontainers in them reaches the AppHost's engine.
- **Only Linux x64 has been run.** Windows (the named pipe, `docker.exe`) and macOS (the socket under `/tmp`, the
  native builds) have not.
- **The kernel is GPL-2.0** (`Rulidot.Kernel`), laid beside the AppHost as for any application of `Rulidot`.

## Testcontainers

What Testcontainers for .NET 4.17 (and `main`, 4.18) requires, from its sources and its client's
(`Docker.DotNet.Enhanced`):

- **Finding the daemon.** `DOCKER_HOST` (or `docker.host` in `~/.testcontainers.properties`): `unix://PATH`,
  `npipe://./pipe/NAME` and `tcp://HOST:PORT` all work; `npipe:////./pipe/NAME`, the form `docker` takes, works from
  `Docker.DotNet.Enhanced` 4.5 (Testcontainers 4.17 has 4.3.3: "The endpoint is not a npipe URI"). Docker contexts
  are consulted only after `/var/run/docker.sock`, and never on Windows, so `DOCKER_HOST` is the reliable way.
- **API.** Version 1.44 pinned (every path is `/v1.44/...`); only `_ping` must answer for discovery; `/version`'s
  `Os` must be present (it is searched for "Windows"). The endpoints are the ones above: image inspect and pull with
  `X-Registry-Auth` always sent, create with `PortBindings` `HostPort: ""` for random ports and `Mounts` (never
  `Binds`), archive PUT after create and before start (absolute entry names; parents created), archive GET with
  `X-Docker-Container-Path-Stat`, start, inspect (polled), logs, attach, exec create/start/inspect, wait, stop,
  delete with `force` and `v`, networks with aliases, volumes, label filters in both forms.
- **Wait strategies.** `UntilInternalTcpPortIsAvailable` execs
  `/bin/sh -c "true && (grep -i ':0*HEX' /proc/net/tcp* || nc -vz -w 1 localhost PORT || /bin/bash -c '</dev/tcp/localhost/PORT')"`
  in the container: it sees its own listeners, since it shares the machine's network. The others are exec exit
  codes (the modules' `pg_isready`, `redis-cli ping`), log lines, HTTP or TCP from the host to the mapped port,
  `State.Health`, and archive reads.
- **Mapped ports.** For a Unix socket or named pipe the host is 127.0.0.1 and the port
  `NetworkSettings.Ports["P/tcp"][0].HostPort`, which must be filled within 15 s of the start: the daemon binds the
  listeners when it starts the container.
- **Ryuk** is emulated by the daemon (above); `TESTCONTAINERS_RYUK_DISABLED=true` also works, and then containers
  of a crashed test run are left behind.
- **Inside a container.** When the tests themselves run in a Docker container (`/.dockerenv`), Testcontainers
  reaches mapped ports at the container network's gateway, which for the daemon is the guest's `10.0.2.2`: set
  `TESTCONTAINERS_HOST_OVERRIDE=127.0.0.1` there (the daemon's published ports are on the host it runs on).
- **Networks** (`NetworkBuilder`, `WithNetwork`, `WithNetworkAliases`): verified in milestone 5; a container is
  created with `EndpointsConfig` naming the network and its aliases, reads its address from
  `NetworkSettings.Networks`, and the network carries the reaper's label.
- **Host ports for containers** (`ExposeHostPortsAsync`) run `testcontainers/sshd` and route containers to it by IP
  on a network named `bridge`: they need the inter-container routing above, and a `bridge` network that exists
  (both are there since milestone 5; not tried yet).
- **Not available:** images without linux/arm64 (Testcontainers.MsSql among the modules),
  `ImageFromDockerfileBuilder` (needs a build), Compose.

Set-up:

```bash
export DOCKER_HOST=unix://$HOME/.local/share/rulidot/containers/run/docker.sock   # Windows: npipe://./pipe/rulidot_engine
dotnet test
```

Verdict: feasible, and the better first target: its API surface is smaller than Aspire's, it needs no `docker` CLI,
and its own module tests (PostgreSQL, Redis, RabbitMQ, Kafka, ...) are a ready acceptance suite.

### In the test process (Rulidot.Testcontainers)

The `Rulidot.Testcontainers` package makes the daemon unnecessary: a test project references it, and the
Testcontainers code in it, unchanged, runs its containers on Rulidot in the test process.

```xml
<PackageReference Include="Rulidot.Testcontainers" Version="..." />
```

```csharp
// As it was: the container runs on Rulidot
await using var postgres = new PostgreSqlBuilder("postgres:17-alpine").Build();
await postgres.StartAsync();
```

How it works:

- **Before any test.** Testcontainers reads where Docker is once, the first time it is used: `EnvironmentConfiguration`
  takes a copy of the environment, and `TestcontainersSettings`' static constructor picks the first endpoint that
  applies (`tc.host` in `~/.testcontainers.properties`, then TLS, then `DOCKER_HOST`, then the usual sockets) and pings
  it. So the package's `buildTransitive` targets compile a module initializer into test projects
  (`RulidotTestcontainersStartup.g.cs`), which runs when the test assembly is loaded, under any test framework, and
  calls `RulidotTestcontainers.Start()`.
- **`Start`** opens a `ContainerEngine` on the store (the one `rulic` uses), removes what sessions whose processes
  ended left (below), starts a `DockerApiServer` on a socket of its own (`/tmp/rulidot-testcontainers-<pid>-<n>.sock`;
  a named pipe on Windows), sets `DOCKER_HOST` in the process (and clears `DOCKER_TLS`, `DOCKER_TLS_VERIFY` and
  `DOCKER_CERT_PATH`, which were the replaced host's), and checks that Testcontainers took it
  (`TestcontainersSettings.OS.DockerEndpointAuthConfig`): if Testcontainers was used before, or `tc.host` or TLS in
  `~/.testcontainers.properties` came first, it says so and puts the environment back. Once per process. A named
  pipe is two forms: Testcontainers is given `npipe://./pipe/NAME` while it reads the environment
  (`Docker.DotNet.Enhanced` before 4.5, Testcontainers 4.17's, takes no other), and `DOCKER_HOST` is then
  `npipe:////./pipe/NAME`, the only form `docker` takes, for the processes the tests start.
- **Containers run in the test process** (sandboxes in process), and Testcontainers' Ryuk is served by the Engine API
  itself, as with the daemon. Testcontainers labels what it creates with its session
  (`org.testcontainers.resource-reaper-session`); with no Ryuk to outlive the process, the package removes the
  session's containers, networks and volumes when the process ends, as Ryuk would.
- **A test process that was killed** leaves its containers exited, with its networks and volumes. Each session has a
  file in the store (`run/testcontainers/<session>.session`: the process ID and its start time), and the next process
  that starts removes the resources of the sessions whose processes have ended, and their files and sockets. Sessions
  without a file (Testcontainers on `rulic daemon`, whose Ryuk removes them) are never touched.

Settings:

| Setting | What |
|---|---|
| `RULIDOT_TESTCONTAINERS=false` (environment) | Leaves Testcontainers to Docker for that run (a CI machine with Docker, say): the same tests run on either |
| `RULIDOT_CONTAINERS_DIR` (environment) | The store (default `~/.local/share/rulidot/containers`, shared with `rulic` and the Aspire integration) |
| `RULIDOT_CONTAINERS_TEMPLATES=0` (environment) | Boots every container's machine instead of resuming it from a template of the store (The sandbox, Templates) |
| `RulidotTestcontainersAutoStart` (MSBuild) | `false` compiles no module initializer: call `RulidotTestcontainers.Start()` before Testcontainers is used. Default `true` in test projects (`IsTestProject`) and executables, `false` in libraries (a library of test helpers that references the package passes it on to the test projects that reference it) |
| `RulidotTestcontainersStartup.Configure` (C#) | `static partial void Configure(RulidotTestcontainersOptions options)` in `internal static partial class RulidotTestcontainersStartup` (namespace `Rulidot.Testcontainers`) changes the options of the module initializer: `Engine` (store, kernel, registries, credentials, HTTP client) and `Log` (the engine's and the Engine API's messages) |

**Verified** on Linux x64 from the package in a local feed, with images from `mirror.gcr.io`:

- xUnit v3 (Microsoft.Testing.Platform) with Testcontainers 4.17.0 and its PostgreSQL module (a table created,
  written and summed through Npgsql) and Redis module (`PING` over the mapped port); MSTest (VSTest) with
  Testcontainers 4.14.0, the lowest the package takes, and a generic Redis container (`redis-cli ping` by exec);
  NUnit (VSTest) with a generic nginx container (its page through the mapped port). All passed, also run at the same
  time on the same store (three processes, three engines; the PostgreSQL module ready in 11 to 22 s, most of it
  `initdb`; Redis and nginx in 2 to 3 s). Nothing was left in the store afterwards: no containers, networks, session
  files or sockets.
- A test process killed with `SIGKILL` while its Redis container ran left the container (exited), its session file
  and its socket; the next test run (another project) removed all three before its tests.
- `RULIDOT_TESTCONTAINERS=false`: nothing started (`IsStarted` false), Testcontainers looks for Docker.
- `RulidotTestcontainersAutoStart=false`: no module initializer; `Start()` called by hand runs a container; called
  after Testcontainers had been used, it fails with the message above and leaves the environment as it was.
- A library that references the package gets no module initializer; a test project that references the library
  does, through `buildTransitive`.
- `tests/Rulidot.Testcontainers.Test` runs on the package's own module initializer (given a store and the registry in
  memory through `Configure`): Testcontainers takes the endpoint, a container's port, exec, logs and removal, and the
  removal of what ended sessions left.

Limits:

- **Containers end with the test process.** `WithReuse(true)` finds nothing to reuse on the next run.
- **linux/arm64 images**, no `ImageFromDockerfileBuilder` and no Compose (they build), and Docker Hub's limit on
  anonymous pulls (`docker login`'s credentials are read). `ExposeHostPortsAsync` has not been tried;
  `host.docker.internal` reaches the host's loopback.
- **With Ryuk turned off** (`TESTCONTAINERS_RYUK_DISABLED=true`) or `WithCleanUp(false)`, resources carry no session
  and are left, exited, as Docker would leave them running.
- **The module initializer is C#'s.** F# and Visual Basic test projects call `RulidotTestcontainers.Start()` before
  Testcontainers is used.
- **Every test project starts its own engine** (a fraction of a second, and the kernel's precompilation once per machine,
  17 s); test projects run at the same time share the store, so an image is pulled once.
- **Only Linux x64 has been run from the package.** On Windows x64, `tests/Rulidot.Testcontainers.Test` passes over
  the named pipe, and a `docker` (29.10) that a test starts reaches the engine through `DOCKER_HOST`; macOS has not
  been run.

## Public API (sketch)

```csharp
using Rulidot.Containers;

await using var engine = await ContainerEngine.OpenAsync(new ContainerEngineOptions
{
    // StoreDirectory, KernelPath, Precompile = true,
    // SandboxHelper = SandboxHelperCommand.ForCurrentProcess("__sandbox")   (default: machines in this process)
});

await engine.Images.PullAsync("redis:7-alpine", progress: null);
await engine.Networks.CreateAsync("app");

await using var redis = await engine.Containers.CreateAsync(new ContainerSpec
{
    Image = "redis:7-alpine",
    Name = "cache",
    Environment = { ["REDIS_ARGS"] = "--save ''" },
    Ports = [new PortBinding(ContainerPort: 6379)],             // a free host port on 127.0.0.1
    Mounts = [ContainerMount.Volume("redis-data", "/data")],
    Networks = [new ContainerNetworkAttachment("app", Aliases: ["cache"])],
    MemoryMiB = 512,
});
await redis.StartAsync();
int port = redis.GetHostPort(6379);

ContainerExecResult ping = await redis.ExecAsync(["redis-cli", "ping"]);
await foreach (ContainerLogEntry line in redis.GetLogsAsync(follow: false)) Console.WriteLine(line.Text);
await redis.StopAsync(TimeSpan.FromSeconds(10));
await redis.RemoveAsync(removeVolumes: true);
```

Containers, networks and volumes are also reachable by ID and name (`engine.Containers.Get("cache")`), and the engine
raises events (`engine.Events`). The daemon is a thin translation of the Engine API onto these types, which keeps the
Docker shapes (inspect JSON, filters) in `Rulidot.Containers.DockerApi` rather than in the library.

## Projects

| Project | Contents | State |
|---|---|---|
| `src/Rulidot.Containers` | The engine: image references, registry client, store, layer conversion, sandboxes, networks, volumes | health checks and restart policies (7): `ContainerHealthCheck`, `ContainerHealth`, `ContainerRestartPolicy`, `ContainerStatus.Restarting`, `Container.WaitUntilHealthyAsync`/`UpdateRestartPolicyAsync`, `ContainerService.StartByRestartPolicyAsync`, `HealthMonitor`; images (milestone 1): `ContainerEngine`, `ImageService`, `RegistryClient`, `DockerConfigCredentials`; containers (milestone 2): `ContainerService`, `Container`, `ContainerSpec`, `ContainerProcess`, `Sandbox` and the shell agent; helper processes (2b): `ContainerSandboxHelper`, `SandboxHelperCommand`, and kept ready (7): `ContainerEngineOptions.WarmSandboxHelpers`, `HelperPool`, the helper's `--pool`; storage (3): `VolumeService`, `ContainerMount`, `Container.CopyToAsync`/`CopyFromAsync`/`StatPathAsync`, `DataDisk`; templates: `SandboxTemplates`, `ContainerEngineOptions.SandboxTemplates` and `PrelaunchSandboxHelper`, the agent's `data`; networks (5): `NetworkService`, `ContainerNetworkBackend`, `ContainerSpec.NetworkMode`/`Networks`, the helper's `connect`; terminals (7): `ContainerSpec.Tty`/`ConsoleSize`, `TerminalSize`, `ContainerExecOptions.Tty`/`ConsoleSize`, `Container.ResizeAsync`, `ContainerProcess.IsTerminal`/`ResizeAsync`, the helper's `resize` |
| `src/Rulidot.Containers.Cli` | `rulic`, the Docker-like CLI (System.CommandLine) | images: `pull`, `images`, `rmi`, `tag`, `image ...`; containers: `run [-d]`, `create`, `start [-a]`, `stop`, `kill`, `restart`, `rm`, `ps`, `logs`, `exec`, `attach`, `port`, `wait`, `inspect`, `container ...`, with each container in a helper process (`rulic __sandbox`); storage: `-v`, `--mount`, `--tmpfs`, `volume create`/`ls`/`inspect`/`rm`/`prune`, `cp`; `daemon` (`--warm-helpers`, 7), `context`, `system info`/`df`/`prune`; networks: `network create`/`ls`/`inspect`/`connect`/`disconnect`/`rm`/`prune`, `--network`, `--network-alias`, `--ip`; terminals (7): `-t`, `--detach-keys`, raw mode and window sizes (`ConsoleTerminal`, `TerminalAttachment`); `--restart`, `--health-*`, `--no-healthcheck`, `update --restart`, health in `ps` |
| `src/Rulidot.Containers.DockerApi` | The Engine API daemon (its own HTTP/1.1 server, no ASP.NET Core) | milestone 4: `DockerApiServer`, `DockerApiOptions`, `DockerShapes` (Docker's JSON for images, containers, volumes; the CLI's `inspect` uses it), `DockerSpecs` (create bodies and `-v` binds to specs), the endpoints, the Ryuk emulation; milestone 5: the network endpoints and events, API 1.48; milestone 7: terminals, the resize endpoints, `DetachKeys`; health and restart policies in create, inspect, `ps` and events, `update`, the start by restart policy (`DockerApiOptions.StartContainersByRestartPolicy`) |
| `src/Rulidot.Containers.DockerCli` | `docker`, a Docker CLI look-alike over the Engine API for Aspire's DCP (base class library only, Native AOT) | the commands and output DCP reads (`create`/`run`/`start [--attach]`/`stop`/`rm`/`ls`/`inspect`/`logs`/`exec`/`attach`/`cp`/`wait`, `network ...`, `volume ...`, `image pull`/`inspect`/`rm`, `images`, `version`, `info`, `events`), Go's JSON and template subset, `DOCKER_HOST`/`-H` |
| `tests/Rulidot.Containers.Test` | Unit tests, and tests that boot sandboxes (skipped without the kernel) | references, credentials, pulls against a registry in memory; containers of an image made from the guest's own BusyBox (layers, whiteouts, users, environment, ports, exec, stop, restart, tmpfs, bind mounts, volumes, copying files), in process and in helper processes reached by other engines, and helpers kept ready (taken, given back, ended with the pool); networks (names, aliases, addresses, the bridge, the gateway, `none`) in process and in helper processes; terminals (sizes, `TERM`, resizes, input, Ctrl-C) in process, in helper processes and over the Engine API; health checks and restart policies (Docker's rules without a machine, then in process, in helper processes, over the Engine API and with Testcontainers); the Engine API with raw requests and with Testcontainers |
| `samples/Rulidot.Containers.AspireCheck` | An Aspire AppHost that checks itself against the daemon (not in the solution: it needs the Aspire CLI and the `docker` CLI) | milestone 5 |
| `src/Rulidot.Aspire.Hosting` | The Aspire integration: `UseRulidotContainers()`, the engine and the Engine API in the AppHost's process, Rulidot's `docker` laid beside the AppHost | `RulidotContainersBuilderExtensions`, `RulidotContainersOptions`, `RulidotContainerRuntime`, `DockerCliCommand`, `AbandonedResources`, `buildTransitive/Rulidot.Aspire.Hosting.targets`; `eng/build-docker-cli.sh` and the Release workflow's native builds |
| `tests/Rulidot.Aspire.Hosting.Test` | Unit tests, and an AppHost run with Aspire's DCP (skipped without DCP or the kernel) | the builder's settings and options, the clean-up of a killed AppHost's containers and sockets, `docker` beside the application, the server's messages, an AppHost with a container end to end |
| `samples/Rulidot.Aspire.Sample` | An AppHost whose containers run on Rulidot in its own process (not in the solution: it needs the Aspire CLI or its DCP) | Redis and nginx, with `UseRulidotContainers()` and nothing else |
| `src/Rulidot.Testcontainers` | The Testcontainers integration: the engine and the Engine API in the test process, started by a module initializer compiled into test projects | `RulidotTestcontainers`, `RulidotTestcontainersOptions`, `TestcontainersSessions`, `buildTransitive/Rulidot.Testcontainers.targets` and `RulidotTestcontainersStartup.g.cs` |
| `tests/Rulidot.Testcontainers.Test` | Tests on the package's module initializer (a store and the registry in memory) | Testcontainers takes Rulidot's endpoint, a container end to end, sessions whose processes ended and their resources, stale sockets, the environment switch |

## Milestones

1. **Images** (done). The registry client (bearer and basic auth, credential helpers, indexes resolved to linux/arm64,
   digests checked), the store, `rulic pull`, `images`, `rmi`, `image inspect`. Test: pull the images of the table
   above; refuse SQL Server with a clear message.
2. **Run** (done). The sandbox (the shell agent, the writable ext4 disk, layers unpacked in the guest for now; see
   The sandbox, As built), `ContainerEngine.Containers` in process, `rulic run` in the foreground with `--rm`, `-e`,
   `--env-file`, `-w`, `-u`, `-h`, `--add-host`, `--entrypoint`, `-p`, `-P`, `-i`, `-m`, `--cpus`, exit codes,
   Docker's signal proxying (Ctrl+C sends SIGINT, a second one SIGKILL; SIGTERM stops), logs in json-file format;
   exec, stop, kill. Tested with alpine, redis (published port, `redis-cli` over it), postgres (initdb, a
   connection, a second start that keeps the database).
   - **2b. The sandbox helper process** (done; brought forward from milestone 6): a container's machine in a
     helper process of its own, reached over a Unix socket by any engine on the store (see Processes, As built):
     `rulic run -d`, `start`, `restart`, `attach`, and `stop`, `kill`, `exec`, `rm -f` from any process. The
     daemon will use the same helper.
3. **Volumes, bind mounts, tmpfs, archives** (done; see Volumes, bind mounts, files, As built): named and
   anonymous volumes as disks with copy-up, host directories and files over 9p (read-only too), tmpfs, `docker cp`
   both ways for created, running and stopped containers, `rulic volume`. The erofs layers planned here moved to
   Later.
4. **The daemon and Testcontainers** (done; see The Docker Engine API daemon, As built): an HTTP/1.1 server of its
   own on a socket, pipe and TCP; the endpoints above but networks; events; Ryuk; `rulic daemon`. Tested with the
   `docker` CLI, Testcontainers' generic container and its PostgreSQL and Redis modules. RabbitMQ and other modules
   are still to be run.
5. **Networks and Aspire** (done; see Networking, As built, and Aspire, Verified). Networks with names, aliases
   and routes between sandboxes; `host.docker.internal`; the `docker` CLI's commands as DCP runs them; API 1.48;
   persistent containers across restarts. Tested with `aspire run` on `samples/Rulidot.Containers.AspireCheck`
   (Redis, PostgreSQL, nginx, a process on the host, containers reaching each other by name), `aspire doctor`,
   Testcontainers' networks, the `docker` CLI's `network` commands.
6. **Processes** (done; see Processes and architecture.md, Exit, Tear-down). Machine tear-down and kernel reuse in
   `Rulidot.Host` (the helper process came with 2b): a disposed machine's threads are waited for (an idle CPU of
   an SMP kernel woken), its kernel's static state is cleared, its memory freed, and its loaded kernel goes to the
   next machine. Tested with machines in a row and at once, on one CPU and two, and the containers' suites.
7. **Terminals, health, restarts, warm helpers** (done).
   - **7a. Terminals** (done; see The guest agent, Terminals, the daemon's Added in milestone 7, and The CLI):
     kwtty's pseudo-terminals for containers and execs, sizes and resizes, `TERM`, detach keys, `rulic run -it`,
     `start -ai`, `attach` and `exec -it` in raw mode. Tested in process, through helpers, over the Engine API, and by
     hand with `rulic` and the `docker` CLI on a pseudo-terminal.
   - **7b. Health checks and restart policies** (done; see Logs, events, health, As built, and the daemon's Added in
     milestone 7): `HEALTHCHECK` (image or request) as execs in the process that runs the container,
     `State.Health`, `health_status` events, `ps`'s health; `RestartPolicy` `always`, `on-failure[:N]`,
     `unless-stopped` with Docker's delays, restarts in the helper, `docker update --restart`, the start of such
     containers when the daemon starts.
   - **7c. Warm helpers** (done; see Processes, Helpers kept ready): helper processes kept ready by the daemon,
     with the kernel loaded, that go back for the next container once theirs stops (taking the kernel as the
     in-process mode does): a container's start against the daemon from 1.3–1.8 s to 0.75–0.9 s.
8. **Shared layers** (done; see Images, As built in milestone 8): the erofs writer and reader, layers converted at
   pull (or at the first start) and named by chain ID, one disk of them per machine, the overlay in the guest,
   garbage collection, the unpacked root kept for containers made before. A container's first start with
   `postgres:17-alpine` from 5.2–5.7 s to 1.4–1.5 s, its disk from 342 MB to 15 MB.
9. **UDP** (done; see Networking, As built in milestone 9): inbound flows in `NetStack`, `UdpPortForward` and
   `--forward .../udp`, published UDP ports (`-p .../udp`, the Engine API, `PublishAllPorts`), UDP between
   containers on a network, in process and through helpers. Tested in process, through helpers, over the Engine
   API, and by hand with `rulic` and the `docker` CLI (the receiver sees the sender's network address and port).
10. **Later.** Stats, `NetStack` subnets, anonymous volumes for an image's `VOLUME`s, crun or a
   Native AOT agent, several containers in one machine, `docker build` (BuildKit in a sandbox, or a builder of our own for simple Dockerfiles), image save
   and push (load is built: Images, Loading an archive).

## Risks and open questions

- **Speed.** Guest code is emulated. PostgreSQL's 3 s is fine for a test suite that starts it once; a suite that
  starts many containers will feel it.
- **Memory.** About 95 MiB per sandbox besides the guest's own use, and guest memory sized for the image (1 GiB
  default). Ten containers are a few GiB.
- **Windows hosts.** Everything is managed code and runs there in principle (the named pipe for the daemon and for
  `Rulidot.Aspire.Hosting`, Docker's static `docker.exe` or Rulidot's own for Aspire), but none of it has been run on
  Windows; nor has macOS.
- **Docker's version number.** Decided: `/version` reports a Docker version with Rulidot's own in `Components`,
  as Podman does with its API: `27.5.1-rulidot` (API 1.47) in milestone 4, `28.0.4-rulidot` (API 1.48) since
  milestone 5, which `aspire doctor` accepts. A later API version is worth taking when a client needs it.
- **crun.** Not run yet (see What was checked). If it runs under kwemu it gives Docker's process semantics
  (groups, capabilities, rlimits, seccomp) for free, and the agent shrinks to setting up the root and the mounts.
- **Image coverage.** Anything amd64-only is out of reach; that includes SQL Server, which many .NET developers use
  with both Aspire and Testcontainers.

## Reproducing

The kernel features (as root on Alpine, or on the base shell with `--distro none`):

```bash
dotnet run --project src/Rulidot.Cli -c Release -- --precompile --user root --exec \
  'cat /proc/filesystems; ls -l /proc/self/ns; cat /sys/fs/cgroup/cgroup.controllers;
   unshare -m -u -i -n -p -f --mount-proc sh -c "echo pid=\$\$; hostname ctr; ip link; ps";
   ip link add v0 type veth peer name v1 && ip link add br0 type bridge && echo ok'
```

A container root on the base shell, given the image's layers (`layer0.tar.gz`, ...) in a host directory `img`
(any OCI client fetches them; the prototype used a 60-line Python script against `registry-1.docker.io`):

```bash
dotnet run --project src/Rulidot.Cli -c Release -- --precompile --distro none --mem 1024 --user root \
  --mount img:/img:ro --forward 16379:6379 --exec '
  R=/tmp/ctr/rootfs; mkdir -p /tmp/ctr && mount -t tmpfs -o size=512m tmpfs /tmp/ctr && mkdir -p $R
  for l in /img/layer*.tar.gz; do tar -xzf $l -C $R; done
  mkdir -p $R/proc $R/sys $R/dev $R/tmp; echo "nameserver 10.0.2.3" > $R/etc/resolv.conf
  exec unshare -m -u -i -p -f sh -c "
    mount --make-rprivate /; mount --rbind /dev $R/dev; mount -t proc proc $R/proc
    mount -t sysfs sysfs $R/sys; mount -t tmpfs tmpfs $R/tmp; hostname ctr1
    mount --rbind $R $R; cd $R && mount --move . / && exec chroot . sh -c \"cd /data && exec docker-entrypoint.sh redis-server --protected-mode no\""'
```

Machines in one process: a file-based app with `#:project src/Rulidot/Rulidot.csproj` that creates
`LinuxMachine`s with `ExtraCommandLine = "kw.root=base"` and `Precompile = true`, starts them, and runs
`ExecuteAsync` on each (`dotnet run app.cs -c Release`).

Networks and Aspire, with the daemon running and `DOCKER_HOST` set (it prints `[check]` lines and exits with 0):

```bash
docker network create app && docker run -d --name api --network app --network-alias backend nginx:alpine
docker run --rm --network app alpine wget -qO- http://backend/ | head -4
cd samples/Rulidot.Containers.AspireCheck
ASPIRE_CONTAINER_RUNTIME=docker ASPIRE_ENABLE_CONTAINER_TUNNEL=false aspire run
```

# eng/bench: the benchmark suite

One runner, in C#, for every workload of the repository, on Windows, macOS and Linux
([docs/benchmarks.md](../../docs/benchmarks.md) has the design and what was measured with it). It runs workloads
(`workloads/*.json`) on subjects (`subjects/*.json`: builds of Rulidot on its engines, go-linux, cs-linux) in turns,
and writes what it measured under `artifacts/bench/results`. The host needs the .NET SDK and git, nothing else. Not
part of the solution, as `eng/cpu-bench` is not.

```bash
dotnet run --project eng/bench -c Release -- check                    # the working tree against HEAD (tier check, 5 rounds)
dotnet run --project eng/bench -c Release -- check --base main --rounds 3 --engines jit,il
dotnet run --project eng/bench -c Release -- compare                  # docs/perf's nine configurations (tier standard)
dotnet run --project eng/bench -c Release -- publish artifacts/bench/results/DIR   # into docs/perf/benchmark.json
dotnet run --project eng/bench -c Release -- run --subjects eng/bench/subjects/engines.json --workloads postgres,http
dotnet run --project eng/bench -c Release -- run --workloads net.boot,net.ethernet,net.relay --cpus 1,2
dotnet run --project eng/bench -c Release -- run --tier full --workloads smp.postgres --cpus 1,4
dotnet run --project eng/bench -c Release -- list                     # the workloads, by tier
dotnet run --project eng/bench -c Release -- prepare                  # the inputs that are not images
dotnet run --project eng/bench -c Release -- report artifacts/bench/results/DIR --baseline ID
```

`-- --help` lists the options.

## The workloads

`list` prints them; each is a file of `workloads/`. Each tier has the workloads of the one before: `check` (about six
minutes for two subjects and five rounds on a 4-core x64 host), `standard` (tens of minutes for two subjects, hours
for docs/perf's nine with the interpreters), `full` (hours). Where a workload runs only on Rulidot, the others' values
are left empty with the reason.

**check**

| Workload | What it measures | Where | Values |
|---|---|---|---|
| `start.cli` | an alpine container from the CLI, its start to its exit on the host's clock, four times a round | alpine | `cli_alpine` (ms) |
| `start.base` | the base system from the CLI (`uname -r`), three times a round | the base system (not go-linux) | `cli_uname` (ms) |
| `kb` | seven integer kernels without a C library (`eng/a64x/bench/kb.c`), twice in one boot | alpine | mem, fib, sha, interp, sieve, sort, hash (ms) |
| `shell` | BusyBox's shell and tools (`docs/perf/workloads/shell.sh`, `os/shell-work.sh`), twice in one boot | alpine | loop, uptime, sort, sha256, md5, dd, true, awk, gzip (ms) |
| `kv` | AdvSIMD kernels (`eng/a64x/bench/kv.c`) | alpine | strlen, memchr, count, auto, sad, zip (ms) |
| `osb` | system calls, faults, fork, exec, threads, signals (`os/osb.c`), fewer modes than in standard | alpine | getppid, read, stat, mmap, fault, pipe, fork, forkexec, thread, signal (ns/op) |
| `redis` | Redis 7 and redis-benchmark (50 clients) in one container | redis:7-alpine | ready (ms); ping_mbulk, set, get, incr, lpush, lrange_100 (req/s); mem.peak |
| `node` | Node.js 22 (`eng/a64x/bench/node`): the version and bench.js; also npm, crypto, zlib, compile and workers out of the check tier | node:22-alpine | version, bench (ms) |
| `count` | host instructions for each guest instruction of kb in the base shell (`RULIDOT_CPU_COUNT=1`, `-v`): exact | Rulidot's jit | host-per-guest (instr), host-instructions (M instr) |
| `count-parts` | the same by kb's part, with the software TLB and at a fixed offset (`eng/a64x`, Linux): exact | Rulidot's jit | mem, fib, ... and mem.fixed, ... (instr) |
| `alloc` | what the host's runtime allocated and collected while the base shell ran loops (`RULIDOT_PROFILE=1`) | Rulidot | allocated (MiB), gc.collections |

**standard**

| Workload | What it measures | Where | Values |
|---|---|---|---|
| `start.inproc` | in one process (`docs/perf/startup`): the first machine, three more, a snapshot, three restores; the Native AOT build of the program for an `aot` subject | each implementation's program | first, warm, exec, snapshot, restore (ms) |
| `start.containers` | containers one after another in one process, from templates (`eng/start-bench.cs`) | Rulidot | start, run (ms) |
| `cold` | 40,000 different small functions, sixteen passes (`gen-cold.py`) | alpine | first, later (ms) |
| `dotnet.simd` | .NET in the guest (`guest/simd`): Vector128 loops, IndexOf, SequenceEqual, Base64, UTF-8, AES-GCM and SHA-256 (OpenSSL) | runtime-deps:10.0 | vector.sum, vector.dot, span.indexof, span.equal, base64, utf8, aes-gcm, sha256 (ms) |
| `vp9` | libvpx's VP9 encoder, 24 frames, one thread (`docs/perf`, VP9 video encoding) | alpine | encode (ms) |
| `proc` | loops of process starts by BusyBox's shell (`os/shell-loops.sh`) | alpine | true, subshell, cmdsubst, pipe (µs/op) |
| `proc.debian` | the same with Debian's dynamically linked programs from bash (`os/deb-loops.sh`) | debian:bookworm-slim | true, subshell, cmdsubst, ls, sh-c, bash-c, pipe, sed, perl (µs/op) |
| `9p` | a host directory over 9P2000.L: 256 MiB written and read, 2,000 small files made and listed, `/usr` copied, all removed | alpine | write, read, small, stat, tree, remove (ms) |
| `ext4` | an ext4 volume: 20,000 small files made, renamed, read again, removed; a tree copied (`os/ext4-work.sh`) | debian, a volume (Rulidot) | make, rename, tree, reread, remove (ms) |
| `postgres` | PostgreSQL 17 and pgbench in one container: the start to its answer (initdb included), `pgbench -i -s 10`, read-only (`-S`) and TPC-B-like transactions, four clients, 30 s each | postgres:17-alpine | ready, init (ms); select, tpcb (tps); mem.peak |
| `http` | tests/guest/Rulidot.GuestWeb (Kestrel) behind a published port, `GET /sum/1000` from eight clients of the runner | runtime-deps:10.0 | ready (ms), rps (req/s), p50, p99 (ms) |
| `net.boot` | machine creation through the first successful `true` with Ethernet | Rulidot JIT | boot (ms) |
| `net.ethernet` | guest TCP via Ethernet to a peer on host loopback | Rulidot JIT | rx, tx (MiB/s), process CPU (ms), allocations (MiB) |
| `net.relay` | 8 MiB echo via the kernel TCP relay to guest loopback, with no NIC | Rulidot JIT | echo (MiB/s), process CPU (ms), allocations (MiB) |
| `redis.net` | Redis's server in one container, redis-benchmark in another: over a network between them, and through the published port by way of the host | redis:7-alpine (Rulidot) | net.set, net.get, port.set, port.get (req/s) |
| `sdk` | the .NET SDK (`eng/a64x/bench/sdk-bench.sh`): csc three times, a program, new, restore (NuGet over the network), build, build --no-incremental, the app | sdk:10.0 | version, csc1–3, hello, new, restore, build, rebuild, app, total (ms) |
| `memory.idle` | what the host's processes hold for an idle container | alpine | mem.peak, mem.last (MiB) |
| `memory.reclaim` | 400 MB taken in the guest and given back, then 8 s for free page reporting to return it to the host | alpine | take (ms); mem.peak, mem.last (MiB) |

**full**

| Workload | What it measures | Where | Values |
|---|---|---|---|
| `pages` | six pages in Debian's headless Chromium, each in a browser started anew (`eng/a64x/bench/browser`) | the Debian image (Rulidot) | hello, js, dom, canvas, shot, js2, total (ms) |
| `speedometer` | Speedometer, one iteration (`eng/browser-bench`), three rounds at most | the Debian image and its data disk (Rulidot) | score, total (s) |
| `smp.postgres` | pgbench's read-only transactions with four clients on 1, 2 and 4 guest CPUs | postgres:17-alpine | 1cpu.select, 2cpu.select, 4cpu.select (tps) |
| `smp.node` | Node.js's workers and bench.js on 1, 2 and 4 guest CPUs | node:22-alpine | 1cpu.workers, 1cpu.bench, ... (ms) |
| `smp.sdk` | the .NET SDK's script on 1, 2 and 4 guest CPUs | sdk:10.0 | 1cpu.build, ... (ms) |
| `cpu-bench` | eng/cpu-bench (BenchmarkDotNet, `--job short`) of each subject's checkout: medians, and allocations as exact values | Rulidot | Type.Method(Parameters) (ns), .alloc (B) |

Every run also records `host.ms` (the host's wall time of the command) and its process tree's memory (`mem.peak`,
`mem.process`, `mem.last`; `mem.commit` on Windows); the report and the summary show them where a workload names them
in `metrics`. `first.*` values (a first run in one boot, with the engine's translation in it) are kept in `runs.jsonl`
and left out of the report.

## check: before a commit

`check` checks out the base (`--base`, default `HEAD`) in a worktree outside the checkout (`RULIDOT_BENCH_BUILDS`, else
`rulidot-bench/builds` in the user's local data: `~/.local/share`, `~/Library/Application Support`, `%LOCALAPPDATA%`;
under the checkout, BenchmarkDotNet would find `eng/cpu-bench`'s project twice) and builds it
in Release, once: a second check against the same commit builds nothing. It builds the working tree as it is, runs the
check tier's workloads on both in turns (each round in another order), and prints a table: each value's median and
spread (half the interquartile range) and the ratio of the working tree's median to the base's. A value is marked ▼
(worse) or ▲ (better) where

1. the ratio passes the workload's threshold (5% by default, 10% for Redis and PostgreSQL) and twice the spread of
   either side;
2. the runs of the two sides are apart by the Mann-Whitney U test at p < 0.05, each side without its worst run when
   it has five or more: the host's interruptions make a run slower, never faster, so with five rounds the other four
   runs of one side must all be beyond the other side's four;
3. the best runs of the two sides are apart beyond the threshold too, the same way.

Some seventy values are compared at once, and a host's times move by tenths from minute to minute. On two builds of
the same code this marked none of the 41 values with a time (the threshold and the spread alone marked two); between
the jit and il engines it marked 11 of 26 values of kb, shell and osb, from ×1.25 to ×2.6 slower; it left out fork
(×1.40) and sha256 (×1.44), where a run of one side was among the other's, and the changes below ×1.2. Three rounds
can mark nothing (the test needs four runs a side). Exact values (counts of host instructions) are marked at a change of 0.2%. A step whose digest of
what it printed differs is listed: a change of behavior, not of speed.

The exit status is 1 when something got worse that way (`--fail-on any`, the default), so `check` can be a git hook;
`--fail-on exact` counts only exact values and digests, which is what a shared CI runner can tell; `--fail-on none`.
It took 6 minutes with five rounds on a 4-core x64 virtual machine (Xeon at 2.1 GHz, no KVM): 5.3 measuring, the
rest the base's build and the warm-ups. The machine should do nothing else meanwhile: the runner warns when it runs
on battery or the load is high.

## Network measurements

The runner builds [eng/network](../network/README.md) against each Rulidot checkout and its saved kernels.
Use the default subject for CoreCLR or add `--subject id=aot,executable=aot` for Native AOT.
To include both in one report, pass `--subject id=clr --subject id=aot,executable=aot`.
For a comparison against a commit, select one CPU count per run so that both columns use the same CPU count.

```bash
dotnet run --project eng/bench -c Release -- check --base HEAD --workloads net.boot,net.ethernet,net.relay --cpus 2
```

Each workload starts a fresh process per round. The guest has 192 MiB and defaults to one CPU.
`net.boot` uses the default CoreCLR tiering settings. Both transfer workloads disable tiering on CoreCLR,
discard a full transfer for warm-up and take the median of three trials per direction or echo.
The report takes the median across rounds. Add `-v` to see individual trials.

`net.ethernet` needs the AArch64 client. The runner builds it on Linux with a cross compiler or in an Alpine
container. Once prepared, all three workloads run locally without external servers or distro images.
`net.relay` requires a kernel with `kw_tcp_relay_v1` and checks that the relay handled the connection.
The `network` set also includes application workloads such as `http` and `redis.net`.

## Subjects

A subject is a column of the results (`subjects/*.json`, or `--subject k=v,...`):

| Field | |
|---|---|
| `id`, `label`, `mode` | its name in the results, the chart's label, the mode beside the implementation |
| `implementation` | `rulidot` (default), `go-linux`, `cs-linux` |
| `build` | Rulidot: `worktree`, `git:REV`, `dir:CHECKOUT`, `exe:DIRECTORY` (released `rulidot` and `rulic`); others: the CLI's executable. `$VAR` and `${VAR}` are the environment's |
| `engine` | Rulidot: `default`, `jit`, `il`, `interpreter`, `hypervisor-latency`, `hypervisor-efficiency`; cs-linux: `none`, `region`, `block` |
| `executable` | Rulidot: `apphost` (the build's own executable, default), `single-file`, `aot` (published for the host's RID) |
| `precompile` | Rulidot: `--precompile` for the base system (default true; a Native AOT build has its kernel compiled ahead) |
| `cpus`, `memory`, `env` | for this subject alone |
| `version`, `checkout` | others: the commit recorded, and the checkout with the in-process start-up program |
| `optional` | left out with a warning where it cannot be made (an executable that is not there, no hypervisor) |

`--cpus 1,2,4` makes each subject once for each number of CPUs. Rulidot runs from its own checkout (it prefers a
`kernel/` above the current directory), its own executable (on macOS the `jit` engine needs it, and the hypervisor its
entitlement, which the runner checks), and a container store of its own (`artifacts/bench/stores`). go-linux and
cs-linux are built outside the suite, as docs/perf says; `compare.json` names them by `GOLINUX`, `CSLINUX`,
`CSLINUX_JIT`, `GOLINUX_DIR` and `CSLINUX_DIR`.

## A workload's manifest

| Field | |
|---|---|
| `id`, `revision`, `set`, `dataset`, `title` | results compare only within one revision; the summary's dataset (default the id) |
| `tier` | `check`, `standard` or `full`: each tier has the workloads of the one before |
| `kind` | `container` (an image), `base` (the CLI's base system or a distro image: Rulidot, cs-linux) or `host` (a `handler`) |
| `image`, `distro`, `memory`, `cpus`, `env`, `network` | where it runs; images by their name in `inputs.json` |
| `mounts` | guest path → `repo:PATH` (read-only), `input:NAME` (artifacts/bench/inputs), `env:VARIABLE`, `temp:` (a new writable host directory), `volume:`, `tmpfs:` |
| `command`, `timeout`, `repeat`, `rounds`, `cpusSweep` | what runs; runs in a round; at most so many rounds; once for each number of CPUs |
| `hostTime` | a value that is the host's wall time of the whole command (start-ups) |
| `requires` | inputs to prepare: `tools`, `net-client`, `guest-apps`, `vp9`, `chromium`, `speedometer` |
| `implementations`, `engines`, `hosts` | what it is for |
| `threshold`, `metrics`, `hidden` | check's threshold; labels, units, directions (`better`), `exact`; values left out of the summary (`first.*`) |

The guest prints `@@ NAME rc=R ms=T [DIGEST]` (from `guest/tools/bt`, which times a command by `CLOCK_MONOTONIC` and
hashes what it printed) or `@@ NAME value=V unit=U`; `guest/lib.sh` has the helpers, and `BENCH_TIER`, `BENCH_ROUND`
and `BENCH_ONLY` (the steps to run) come from the runner. Every run also records the host's wall time (`host.ms`)
and its process tree's memory (`mem.peak`, `mem.process`, `mem.last`; `mem.commit` on Windows), sampled every 100 ms:
resident memory from `/proc` on Linux, the runtime's working sets on macOS (the tree by `proc_listpids`) and of a job
object's processes on Windows. They are not the same measure on the three systems: compare memory on one host only.

| Handler (kind host) | |
|---|---|
| `inproc` | docs/perf/startup's program of the implementation: the first machine, the next ones, a snapshot, restores |
| `start-containers` | `eng/start-bench.cs containers` of the subject's checkout |
| `count` | the base shell with `RULIDOT_CPU_COUNT=1` and `-v`: host instructions for each guest instruction |
| `count-parts` | `eng/a64x` of the subject's checkout on kb, by part (Linux) |
| `alloc` | the base shell with `RULIDOT_PROFILE=1`: what the host's runtime allocated and collected |
| `cpu-bench` | `eng/cpu-bench` (BenchmarkDotNet) of the subject's checkout, from its JSON report |
| `http` | a container behind a published port, requests from the runner (`HttpClient`) |
| `network` | `eng/network` with the subject's host and saved kernels |
| `redis-net` | Redis's server in a container, redis-benchmark in another: over a network, and through a published port |

## Inputs

Images are pinned by digest in `inputs.json`. The rest is made by `prepare` (or by the first run that needs it):

| Input | What | Made with |
|---|---|---|
| `tools` | `bt`, `kb`, `kv`, `cold`, `true`, `osb` for aarch64 | `guest/tools/build.sh`: gcc-aarch64-linux-gnu (or clang and lld) on a Linux host, else in an Alpine container on Rulidot |
| `net-client` | `eng/network/client.c` for aarch64 | `guest/tools/build.sh` with the same compiler choices as `tools` |
| `guest-apps` | `tests/guest/Rulidot.GuestWeb`, `guest/simd` (linux-arm64, self-contained) | `dotnet publish` |
| `vp9` | libvpx's encoder, its libraries, the clip (artifacts/vp9) | `docs/perf/prepare-vp9.sh` on the host (bash, curl, dpkg-deb), else in a Debian container on Rulidot |
| `chromium` | Debian's headless Chromium beside the guest's Debian image | `eng/a64x/bench/browser/fetch.sh` (Linux or macOS: curl, xz, dpkg-deb, python3) |
| `speedometer` | the data disk with Chromium installed (artifacts/browser-bench/data.img); the tree is `SPEEDOMETER` | `eng/browser-bench/install.sh` (the guest's network for apt) |

The Speedometer tree is made once on a host that has a Chromium and reaches browserbench.org: `sp-run.py` keeps every
file a run loads (`SP_UPSTREAM=https://browserbench.org/Speedometer3.1/ SP_CHROMIUM=PATH python3 -I
eng/browser-bench/sp-run.py DIR iterationCount=1 600`), and `SPEEDOMETER=DIR` names it for the runs.

## Results

Worktrees of commits that are no longer wanted go with `git worktree remove`. `artifacts/bench/results/TIME-HOST-COMMAND/`: `runs.jsonl` (every value of every run), `meta.json` (the host, its power
and load, the subjects' commits and builds, the workloads' revisions, the inputs' digests and hashes), `report.md` (the
table above) and `summary.json` (the medians in the shape of `docs/perf/benchmark.json`, which `publish` writes there,
keeping its `charts`, for `docs/perf/make-chart.cs`).

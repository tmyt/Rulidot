# Direct host services for rulidot-net

Compare the Wasm relay at `cc0553d` with the [typed delegate prototype](../../docs/kernel-modules.md#prototype-for-direct-host-services)
in build `18eacb74880f`. Both use the same C# driver algorithms, batched RX,
scatter/gather TX, NetStack, socket peer and AArch64 client.

| Operation | Original | Prototype |
|---|---|---|
| Host call from a driver | Cached Linux export → compiled C wrapper → Wasm import → NetDevice | Cached delegate → NetDevice |
| Get the vector address | C wrapper reads `p->parts` | Linux supplies `p->parts` to Transmit and Drain |
| Linux calls from a driver | Typed exports | Same typed exports for NAPI, skb access and device management |
| Network relay imports per kernel | 6 | 0 |

The prototype changes the two TX callback signatures. Keep the host,
driver, Wasm bundle and saved assemblies together. Restore snapshots with
the build that created them. The comparison runs the original kernel
with its own host at `cc0553d`.

## Reproduce

Run in Bash from the repository root on Linux x64 with .NET 10, Clang, LLD
and Python 3. This uses the saved kernels in each tree. To regenerate the
prototype from source, follow [the kernel build instructions](../../kernel/SOURCE.md#building)
first. Pick two available logical CPUs for `taskset`.

```bash
set -eu
export DOTNET_PROCESSOR_COUNT=2
original=$(mktemp -d)
git archive cc0553d -- .config kernel src eng upstream Directory.Build.props \
    Directory.Build.targets Directory.Packages.props global.json | tar -x -C "$original"
output=artifacts/network/direct
mkdir -p "$output"
clang --target=aarch64-linux-gnu -fuse-ld=lld -nostdlib -static -O2 \
    -Wl,-z,max-page-size=4096 eng/network/client.c -o artifacts/network/client
for tree in "$original" "$PWD"; do
    (
        cd "$tree"
        dotnet build eng/network -c Release -m:1 -p:RulidotKernelFiles=false
        dotnet publish eng/network -c Release -m:1 -r linux-x64 -p:RulidotAot=true \
            -p:RulidotKernelCpuBeside=false -p:RulidotKernelFiles=false \
            -o artifacts/network/native
    )
done
taskset -c 1,2 dotnet run --file eng/network-relay.cs -c Release -- \
    "$original/kernel/unkernel.cil.dll" >"$output/relay-up.csv"
taskset -c 1,2 dotnet run --file eng/network-relay.cs -c Release -- \
    "$original/kernel/unkernel.smp.cil.dll" >"$output/relay-smp.csv"
measure() {
    taskset -c 1,2 python3 eng/network/compare.py --original "$original" "$@"
}
measure --runtime aot --pairs 16 --trials 5 >"$output/aot.csv"
measure --runtime clr --pairs 12 --trials 0 >"$output/boot.csv"
measure --runtime clr --pairs 8 --trials 5 >"$output/clr.csv"
measure --runtime aot --pairs 36 --trials 0 >"$output/aot-start.csv"
measure --runtime clr --pairs 8 --trials 5 >"$output/clr-repeat.csv"
python3 eng/network/compare.py --summary "$output"/{aot,aot-start}.csv
python3 eng/network/compare.py --summary "$output/boot.csv"
python3 eng/network/compare.py --summary "$output"/{clr,clr-repeat}.csv
```

## Measurement

The [loopback harness](README.md#run) starts fresh processes in alternating
order after one discarded pair per CPU count. Startup measures machine
creation through the first successful guest command, with networking and
192 MiB of guest memory. CoreCLR uses default tiering for startup and
disables it for transfer tests. Native AOT uses each build's own PGO
profile. Startup results combine both AOT runs and use only the separate
startup run for CoreCLR. The 36 extra AOT pairs check startup variability.
The second set of eight CoreCLR transfer pairs checks whether the lower
two-CPU RX throughput seen in the first set repeats.

Each measured boot with transfers checks the byte pattern in both directions
and warms up before five 32 MiB RX and five 96 MiB TX transfers. The guest
connects through its virtual Ethernet device to a TCP peer on host loopback.
Values are medians across boots of the median trial in each boot. Process CPU
time and managed allocations include the peer. A paired change is the median
percentage change within the alternating pairs.

[The call benchmark](../network-relay.cs) isolates dispatch on CoreCLR.
It loads the original saved assembly and binds its real compiled wrappers
to trivial managed methods that return the count or length. The same code
calls the same target delegates directly. It measures thread CPU time for
10 million calls per sample, with tiering disabled and 12 alternating pairs
after warm-up. It excludes binding, Linux execution, queue locks and copying.

## Results

These measurements predate the per-machine resolver registry and the
removal of the host's Wasm network imports.
The packet path is unchanged. The host ran .NET 10.0.16 on Linux x64.
Both processes in a pair used
logical CPUs 1 and 2 under a two-CPU quota, one process at a time. The
host file cache was warm. The measurements cover saved kernels.

### Call cost

Thread CPU time in ns per call. The saving is the median of the paired
differences. The direct call was faster in all 12 pairs for every row.

| Kernel | Operation | Relay | Direct | Saving |
|---|---|---:|---:|---:|
| UP | BeginBatch | 5.97 | 3.31 | 2.69 |
| UP | Send | 5.89 | 3.18 | 2.67 |
| UP | SendVector | 5.24 | 2.59 | 2.68 |
| SMP | BeginBatch | 5.19 | 3.38 | 1.90 |
| SMP | Send | 5.13 | 3.27 | 1.86 |
| SMP | SendVector | 5.48 | 3.31 | 2.38 |

The original wrappers are already compiled to CIL. The time saved on
`BeginBatch` is shared by up to 64 frames. A successful TX normally
saves one relay per frame. The remaining work includes handling skbs,
copying bytes, waking threads and running both TCP stacks.

For scale, a stream at 900 MiB/s with 1,460 bytes of payload per send
would make about 646,000 sends per second. Saving 2.7 ns per send in
that example would free 1.7 ms of CPU time per second, or 0.17% of one
core. Actual payload sizes and the number of calls per frame vary.

### Startup

Times in ms from machine creation through running `true`, relay → direct.
Change compares the two medians. The paired column gives the median
within-pair change and its interquartile range. Negative is faster.

| Runtime | CPUs | Median | Change | p90 | Paired change [Q1, Q3] | Direct faster |
|---|---:|---:|---:|---:|---:|---:|
| Native AOT | 1 | 113.68 → 106.82 | −6.04% | 195.60 → 136.32 | −5.63% [−14.7, +6.1] | 35/52 |
| Native AOT | 2 | 339.21 → 351.01 | +3.48% | 848.23 → 857.47 | −1.99% [−41.5, +59.7] | 27/52 |
| CoreCLR | 1 | 1919.96 → 1875.60 | −2.31% | 1991.61 → 1984.88 | −2.90% [−6.1, +1.1] | 8/12 |
| CoreCLR | 2 | 2721.91 → 2685.23 | −1.35% | 3061.02 → 3130.16 | +1.49% [−3.5, +5.9] | 4/12 |

One-CPU AOT startup improved in both runs. On two CPUs the AOT medians
differ by 12 ms, but the order reverses when comparing adjacent boots.
The two-CPU p90 rose on both runtimes. There is little evidence of a
consistent two-CPU startup change. The small CoreCLR sample also limits
what we can infer about slow starts. These timings include the effects
of the rebuilt kernels and, on AOT, their profiles.

### TCP loopback

Guest throughput in MiB/s, relay → direct. Positive is faster. Each row
uses 16 pairs of boots and five timed transfers per boot in each build.

| Runtime | CPUs | Direction | Median | Change | Paired change [Q1, Q3] | Direct faster |
|---|---:|---|---:|---:|---:|---:|
| Native AOT | 1 | RX | 479.99 → 481.20 | +0.25% | −0.47% [−5.7, +7.2] | 8/16 |
| Native AOT | 1 | TX | 858.52 → 864.95 | +0.75% | −0.07% [−1.8, +8.8] | 8/16 |
| Native AOT | 2 | RX | 417.76 → 416.57 | −0.29% | +0.87% [−10.3, +16.2] | 8/16 |
| Native AOT | 2 | TX | 845.03 → 809.44 | −4.21% | +0.55% [−8.3, +3.8] | 9/16 |
| CoreCLR | 1 | RX | 364.82 → 362.10 | −0.75% | −1.25% [−5.3, +4.5] | 7/16 |
| CoreCLR | 1 | TX | 626.11 → 627.95 | +0.29% | −1.22% [−7.8, +7.2] | 7/16 |
| CoreCLR | 2 | RX | 293.70 → 295.07 | +0.47% | +1.33% [−10.5, +14.7] | 10/16 |
| CoreCLR | 2 | TX | 594.15 → 586.88 | −1.22% | −3.24% [−5.9, +1.9] | 5/16 |

The two-CPU CoreCLR RX change was −4.43% in the first eight pairs and
+14.61% in the next eight. The initial drop did not repeat. Two-CPU
CoreCLR TX fell in both sets (−4.02% and −4.13%). The pooled medians
give a smaller drop because each set has a different distribution.
Two-CPU AOT TX also had a lower median, though it was faster in nine
of 16 pairs. The middle half of the paired differences spans zero for
every throughput measurement.

| Runtime | CPUs | RX process CPU ms | TX process CPU ms | RX allocated MiB | TX allocated MiB |
|---|---:|---:|---:|---:|---:|
| Native AOT | 1 | 107.39 → 109.30 | 184.88 → 180.84 | 66.20 → 66.20 | 96.78 → 96.79 |
| Native AOT | 2 | 122.16 → 120.45 | 192.23 → 193.89 | 66.25 → 66.23 | 96.75 → 96.74 |
| CoreCLR | 1 | 145.75 → 149.59 | 256.23 → 253.40 | 66.20 → 66.19 | 96.80 → 96.79 |
| CoreCLR | 2 | 179.18 → 176.11 | 281.17 → 275.32 | 66.25 → 66.23 | 96.71 → 96.73 |

## Assessment

The clearest benefit is removing six Wasm imports and their matching C
wrappers. A host operation that uses information already available in C#
now needs changes only to the host and driver. Binding checks the contract
once per machine. A shared declaration or generated checks could catch
contract drift earlier if this becomes a public API.

The call benchmark shows a small, repeatable reduction in dispatch cost.
The TCP benchmark shows no consistent speedup. Two-CPU TX remains a
possible regression, particularly under CoreCLR. Before relying on
throughput parity, measure TX queueing, CPU 0 work scheduling and time
spent in the socket peer separately on a dedicated host.

The [guest tests](../../tests/Rulidot.Test/ManagedNetTests.cs) restore
one snapshot into two live machines with separate network stacks, verify
both can exchange packets and repeat the check after shutting down one
machine. The [module tests](../../tests/Rulidot.Test/KernelModuleTests.cs)
also cover startup compilation, the saved assemblies and the Linux exports
retained by the driver.

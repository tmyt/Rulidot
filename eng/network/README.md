# Network benchmarks

Run the [benchmark suite](../bench/README.md#network-measurements) from the repository root for the current checkout.

```bash
dotnet run --project eng/bench -c Release -- run --workloads net.boot,net.ethernet,net.relay --cpus 1,2
```

The first two workloads use the Ethernet comparison below. The runner builds the same harness against each
checkout and uses the same guest client for all subjects. Each round contributes one startup measurement or
the median of three transfers per direction after warm-up. Throughput, process CPU time and managed allocations
include the host peer. The standalone CSV format used by `compare.py` remains available.

`net.relay` uses `NetworkBench CPUS TRIALS --relay`. The machine has no Ethernet device. After the first
successful command, BusyBox `nc` runs `cat` on guest port 7777. A probe checks the eight-byte kernel relay
request over vsock. Each trial opens a fresh `ConnectGuestAsync` connection, sends 8 MiB while reading the
echo, closes the sending side and checks every byte and EOF. Throughput counts the payload once for the
whole round trip. The Ethernet measurements time one direction at a time.

## Ethernet driver comparison

For the direct host service prototype and its comparison with `cc0553d`,
see [Direct host services](host-services.md). The earlier comparison below
uses the kernel and host at `cc0553d` against `d56f58e` with the same benchmark.
The guest connects to a test address.
The backend maps that connection to a TCP listener on 127.0.0.1. The stream goes
through guest TCP, the Ethernet driver, NetStack and SocketNetworkBackend.
No external server or distro image is needed.

### Reproduce the original comparison

From the repository root on Linux x64, with .NET 10, Clang, LLD and Python 3,
choose two available host CPUs for `taskset`. Each checkout needs its own
saved kernel, host and Native AOT profile.

```bash
set -e
export DOTNET_PROCESSOR_COUNT=2
original=$(mktemp -d)
git archive d56f58e -- .config kernel src eng upstream Directory.Build.props \
    Directory.Build.targets Directory.Packages.props global.json | tar -x -C "$original"
mkdir -p "$original/eng/network" artifacts/network
cp eng/network/*.{cs,csproj} "$original/eng/network/"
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
measure() {
    taskset -c 1,2 python3 eng/network/compare.py --original "$original" "$@"
}
measure --runtime aot --pairs 12 >artifacts/network/aot.csv
measure --runtime clr --trials 0 --pairs 24 >artifacts/network/boot-final.csv
measure --runtime clr --pairs 6 >artifacts/network/clr.csv
measure --runtime aot --trials 0 --pairs 40 >artifacts/network/aot-start.csv
measure --runtime clr --pairs 8 >artifacts/network/clr-repeat.csv
python3 eng/network/compare.py --summary artifacts/network/{aot,aot-start}.csv
python3 eng/network/compare.py --summary artifacts/network/boot-final.csv
python3 eng/network/compare.py --summary artifacts/network/{clr,clr-repeat}.csv
```

Each pair boots the two versions in alternating order, each in a fresh
process. There is one discarded pair per CPU count. The host's file cache
is warm. Startup covers `LinuxMachine.Create` through executing `true`
in a 192 MiB guest with networking. The CLR startup-only run uses default
tiering. The CLR throughput run disables tiering. Both AOT executables
use the profiles from their respective trees.

Before timing, the client and peer verify 262157 bytes in each direction
and warm up with a full transfer. Each timed trial receives 32 MiB and
sends 96 MiB in separate connections. Each transfer includes launching the
AArch64 client, connecting and observing EOF. Timed RX checks the byte count
and EOF. TX also checks every byte. The process CPU clock and managed
allocation estimates include the peer.

The summary reports the median of the per-boot medians. Change compares
those medians. Paired change computes the percentage within each pair and
reports the median and interquartile range. Wins count the pairs in which
the current build was faster. The p90 uses inclusive linear interpolation.

## Results on Linux x64

The comparison used .NET 10.0.16 with two available CPU cores, a two-CPU
quota and build `05c43213dcc8`. It measures the combined effect of changing
the driver and the host stack. The programming language alone cannot explain
the results.
In each cell the first number is the original version, the second the new one.

### TCP loopback

Throughput in MiB/s, three transfers per direction per boot.

| Runtime | Guest CPUs | Pairs | RX | Change | TX | Change |
|---|---:|---:|---:|---:|---:|---:|
| Native AOT | 1 | 12 | 333.0 → 457.5 | +37.4% | 744.9 → 891.7 | +19.7% |
| Native AOT | 2 | 12 | 272.2 → 387.6 | +42.4% | 664.7 → 822.7 | +23.8% |
| CoreCLR | 1 | 14 | 267.7 → 376.9 | +40.8% | 632.3 → 666.5 | +5.4% |
| CoreCLR | 2 | 14 | 186.1 → 316.2 | +69.9% | 527.1 → 650.4 | +23.4% |

CoreCLR RX improved in all 14 pairs for each CPU count. One-CPU TX was
the least consistent. Across the first six pairs the median fell 2.5%,
then rose 9.4% in the next eight. The new version won 10 of 14 pairs,
with a median paired change of +9.6% and an interquartile range of
−0.1% to +21.0%.

For a 96 MiB send, managed allocations fell from about 193 MiB to 97 MiB
in all four cases. The socket backend can keep the payload from the host's
copy of a frame. The guest memory can be reused as soon as the driver
returns. RX uses a vectorized checksum and copies the retransmission queue
directly into the outgoing frame. On Native AOT, process CPU time per
32 MiB receive fell from 147 to 113 ms on one CPU and 175 to 122 ms on two.

### Startup

Native AOT uses the same startup path in both runs, so the table includes
the 12 transfer pairs and the 40 startup-only pairs. CoreCLR uses only
the startup-only samples with default tiering.

| Runtime | Guest CPUs | Pairs | Median ms | Change | p90 ms |
|---|---:|---:|---:|---:|---:|
| Native AOT | 1 | 52 | 96.2 → 96.0 | −0.2% | 142.3 → 124.6 |
| Native AOT | 2 | 52 | 308.6 → 297.8 | −3.5% | 825.8 → 822.2 |
| CoreCLR | 1 | 24 | 1878.6 → 1894.3 | +0.8% | 2204.6 → 2276.4 |
| CoreCLR | 2 | 24 | 2798.5 → 2675.9 | −4.4% | 3145.0 → 3188.4 |

The two-CPU timings varied substantially. On Native AOT the median of
the paired changes was +2.9% (interquartile range −29.5% to +60.2%).
The current build was faster in 24 of 52 pairs. The separate medians
alone give little evidence for a repeatable startup gain.

On CoreCLR the first parse of the Wasm file overlaps reading the saved
assembly's metadata. Before that change, 24 pairs gave median startup
changes of +1.5% and +1.2% for one and two CPUs. The table uses a fresh
24 pairs after the change. Median paired changes were −0.9% and +0.6%.
The p90 increased by 3.3% and 1.4%. These results suggest comparable
typical startup times, with some uncertainty about the slower starts.

Throughput was measured before the last CoreCLR startup change. That
change runs once on a parse cache miss and finishes before starting the
guest. Native AOT uses the linked kernel and skips this path.

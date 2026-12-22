#!/bin/sh
# vp9.sh: libvpx's VP9 encoder on 24 frames, single-threaded (docs/perf/workloads/vp9-run.sh, which checks the output),
# twice in one boot: the first as first.encode, the second as encode.
. /bench/lib.sh
sh /vp9/vp9-run.sh | awk '/^vp9 round/ { sub(":", "", $3); printf "@@ %s rc=0 ms=%.0f\n", ($3 == 1 ? "first.encode" : "encode"), $4 * 1000 }'

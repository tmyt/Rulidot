#!/bin/sh
# kernels.sh PROGRAM: kb (seven integer kernels) or kv (AdvSIMD kernels) of eng/a64x/bench, twice in one boot: the
# first run, with the engine's translation in it, as first.NAME, the second as NAME. A kernel's checksum is its digest.
. /bench/lib.sh
prog=${1:-kb}
cp "/in/tools/$prog" "/tmp/$prog"
for pass in first ""; do
  "/tmp/$prog" | awk -v p="${pass:+$pass.}" '$2 ~ /^[0-9a-f]+$/ && $4 == "us" {
    sub(":", "", $1); printf "@@ %s%s rc=0 ms=%.3f %s\n", p, $1, $3 / 1000, substr($2, length($2) - 7) }'
done

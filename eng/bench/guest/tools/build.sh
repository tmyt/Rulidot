#!/bin/sh
# build.sh OUT [net-client]: the guest's tools of the benchmark suite (docs/benchmarks.md, The guest's side), static aarch64
# programs: bt (the timer), and kb, kv, cold, true and osb from eng/a64x/bench. Runs on a Linux host with
# gcc-aarch64-linux-gnu (and libc6-dev-arm64-cross for osb), or in an aarch64 guest with a C compiler (the runner's
# `prepare tools` does that in an Alpine container: apk add build-base), or with clang and lld alone (osb left out:
# it needs a C library). The eng/a64x/bench sources are found from where this script is, or at $A64X.
set -eu
out=${1:?usage: build.sh OUT}
here=$(cd "$(dirname "$0")" && pwd)
a64x=${A64X:-$here/../../../a64x/bench}
mkdir -p "$out"
free="-static -nostdlib -ffreestanding -fno-builtin -fno-stack-protector -no-pie -fno-pic -Wl,--build-id=none"
general="-mgeneral-regs-only -fno-tree-vectorize -fno-tree-loop-distribute-patterns"
if command -v aarch64-linux-gnu-gcc > /dev/null 2>&1; then
  cc=aarch64-linux-gnu-gcc libc=1
elif [ "$(uname -m)" = aarch64 ] && command -v gcc > /dev/null 2>&1; then
  cc=gcc libc=1
elif command -v clang > /dev/null 2>&1; then
  cc="clang --target=aarch64-linux-gnu -fuse-ld=lld" libc=0
  general="-mgeneral-regs-only"
else
  echo "build.sh: no compiler for aarch64 (gcc-aarch64-linux-gnu, gcc in an aarch64 guest, or clang with lld)" >&2
  exit 1
fi
echo "build.sh: $cc"
if [ "${2:-}" = net-client ]; then
  $cc -O2 $free -Wl,-z,max-page-size=4096 -o "$out/net-client" "$here/../../../network/client.c"
  exit 0
fi
$cc -O2 $free -o "$out/bt" "$here/bt.c"
$cc -O2 $free $general -o "$out/kb" "$a64x/kb.c"
$cc -O3 $free -o "$out/kv" "$a64x/kv.c"
$cc -O2 $free -o "$out/true" "$a64x/os/true.c"
python3 "$a64x/gen-cold.py" 40000 > "$out/cold.c" 2> /dev/null || {
  # (in a guest without Python the cold program is left out)
  rm -f "$out/cold.c"; echo "build.sh: no python3, cold left out" >&2; }
if [ -e "$out/cold.c" ]; then
  $cc -O1 -fno-inline $free $general -o "$out/cold" "$out/cold.c"
  rm -f "$out/cold.c"
fi
if [ "$libc" = 1 ]; then
  $cc -O2 -static -o "$out/osb" "$a64x/os/osb.c" -lpthread
else
  echo "build.sh: no C library for aarch64, osb left out" >&2
fi
ls -l "$out"

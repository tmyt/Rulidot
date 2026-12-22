#!/bin/sh
# proc.sh alpine|debian: loops of process starts by a shell (eng/a64x/bench/os/shell-loops.sh: BusyBox's; deb-loops.sh:
# Debian's dynamically linked programs from bash), in microseconds a process. The first loop of /bin/true is first.true.
. /bench/lib.sh
if [ "${1:-alpine}" = debian ]; then
  n=500; check && n=200
  bash /a64x/os/deb-loops.sh $n
else
  n=1500; check && n=500
  sh /a64x/os/shell-loops.sh $n | sed 's/^sh-//'
fi | awk '$NF == "us/op" {
  name = $1; v = $(NF-1)
  if (name ~ /^perl/) { name = "perl"; v = v * 5 }   # (perl runs N/5 times: its line is to be taken five times)
  if (name == "true" && !seen++) name = "first.true"
  printf "@@ %s value=%s unit=us/op\n", name, v }'

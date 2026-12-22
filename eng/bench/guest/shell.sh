#!/bin/sh
# shell.sh: BusyBox's shell and tools (docs/perf/workloads/shell.sh and eng/a64x/bench/os/shell-work.sh), two rounds in
# one boot: the first as first.NAME, the second as NAME.
. /bench/lib.sh
for r in 1 2; do
  p=; [ $r = 1 ] && p=first.
  wanted loop && $BT ${p}loop sh -c 'i=0; while [ $i -lt 100000 ]; do i=$((i+1)); done; echo $i'
  wanted uptime && $BT ${p}uptime sh -c 'i=0; while [ $i -lt 20000 ]; do read x < /proc/uptime; i=$((i+1)); done'
  wanted sort && $BT ${p}sort sh -c 'seq 100000 | sort -r'
  wanted sha256 && $BT ${p}sha256 sh -c 'dd if=/dev/zero bs=1M count=16 2>/dev/null | sha256sum'
  wanted md5 && $BT ${p}md5 sh -c 'dd if=/dev/zero bs=1M count=96 2>/dev/null | md5sum'
  wanted dd && $BT ${p}dd sh -c 'dd if=/dev/zero of=/tmp/f bs=1M count=32 2>/dev/null; cat /tmp/f > /dev/null; rm /tmp/f'
  wanted true && $BT ${p}true sh -c 'i=0; while [ $i -lt 300 ]; do /bin/true; i=$((i+1)); done'
  wanted awk && $BT ${p}awk sh -c 'seq 1 900000 | awk "{s+=\$1} END {print s}"'
  wanted gzip && $BT ${p}gzip sh -c 'seq 1 600000 | gzip -c | wc -c'
done
exit 0

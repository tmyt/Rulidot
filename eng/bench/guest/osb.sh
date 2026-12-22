#!/bin/sh
# osb.sh: what the system does for a program (eng/a64x/bench/os/osb.c; docs/process-start-performance.md), a mode
# at a time, in nanoseconds an operation. Fewer modes and fewer operations in the check tier.
. /bench/lib.sh
cp /in/tools/osb /tmp/osb
cp /in/tools/true /tmp/true
if check; then
  modes="getppid:300000 read:200000 stat:100000 mmap:30000 fault:20000 pipe:20000 fork:1000 forkexec:1000 thread:2000 signal:100000"
else
  modes="empty:10000000 getppid:1000000 clock:1000000 read:500000 write:500000 stat:300000 open:200000 mmap:100000 fault:50000 touch:50000 mprotect:100000 selfpipe:200000 pipe:50000 yield:500000 fork:2000 vfork:2000 forkexec:2000 vforkexec:2000 spawn:2000 thread:5000 signal:200000"
fi
one() { # NAME MODE N [ARG]
  name=$1; shift
  wanted "$name" || return 0
  out=$(/tmp/osb "$@" 2>&1)
  ns=$(printf '%s\n' "$out" | awk '$NF == "ns/op" { print $(NF-1) }')
  value "$name" "$ns" ns/op "$out"
}
for m in $modes; do one "${m%%:*}" "${m%%:*}" "${m#*:}"; done
check || one forkexec-least forkexec 2000 /tmp/true

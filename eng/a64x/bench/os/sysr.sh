#!/bin/sh
# sysr.sh SYSR ROUNDS [MODES]: the modes of sysr ("mode:iterations ..."), every one run first so that the kernel's
# code for all of them is compiled and optimized, then ROUNDS rounds of each in a process of its own (abr.py reads them).
S=$1; R=${2:-20}
MODES=${3:-"getppid:400000 read:300000 write:300000 stat:120000 open:60000 selfpipe:100000 yield:200000 mmap:25000 signal:40000 pipe:6000 fork:800 fault:20000"}
for m in $MODES; do $S ${m%:*} $((${m#*:} * 3)) 2 > /dev/null; done
for m in $MODES; do $S ${m%:*} ${m#*:} 2 > /dev/null; $S ${m%:*} ${m#*:} $R; done

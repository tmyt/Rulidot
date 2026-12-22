#!/bin/sh
# ninep.sh DIR: a host directory mounted in the guest (9P2000.L over vsock), written and read: a large file (256 MiB,
# 64 in the check tier), 2,000 small files made, listed, a tree of /usr copied onto it, all of it removed.
. /bench/lib.sh
W=${1:-/w}
mb=256; check && mb=64
$BT write sh -c "dd if=/dev/zero of=$W/big bs=1M count=$mb 2>/dev/null && sync"
$BT read sh -c "cat $W/big | wc -c"
$BT small sh -c "mkdir $W/s && i=0 && while [ \$i -lt 2000 ]; do echo \$i > $W/s/f\$i; i=\$((i+1)); done"
$BT stat sh -c "ls -lR $W/s | wc -l"
$BT tree sh -c "mkdir $W/tree && tar -C /usr -cf - . | tar -C $W/tree -xf - && find $W/tree | wc -l"
$BT remove sh -c "rm -rf $W/big $W/s $W/tree"
exit 0

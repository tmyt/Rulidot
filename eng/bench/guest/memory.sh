#!/bin/sh
# memory.sh idle|reclaim: what the host's process holds for a guest. idle: a container that waits 3 s. reclaim: 400 MB
# taken by a program in the guest and given back, then 8 s for free page reporting to return it to the host (the
# runner's mem.last is the memory at the end, mem.peak the most).
. /bench/lib.sh
if [ "${1:-idle}" = reclaim ]; then
  $BT take awk 'BEGIN { s = sprintf("%400000000s", ""); print length(s) }'
  sleep 8
else
  sleep 3
fi
echo "@@ done value=1 unit=count"

#!/bin/sh
# redis.sh: Redis's server and redis-benchmark (50 clients) in the same container: the start to the first PONG, and
# requests a second of each test. PING_INLINE is left out (docs/perf: cs-linux's first test always runs at ~400 req/s).
. /bench/lib.sh
n=20000; check && n=10000
redis-server --save '' --appendonly no > /tmp/redis.log 2>&1 &
$BT -n ready sh -c 'until redis-cli ping 2>/dev/null | grep -q PONG; do sleep 0.02; done'
redis-benchmark -q -n $n -t ping,set,get,incr,lpush,lrange_100 --csv 2>/dev/null | awk -F, '{ gsub(/"/, "") }
  $1 != "test" && $1 !~ /needed/ && NF > 1 { t = tolower($1); sub(/ .*/, "", t); if (t != "ping_inline") printf "@@ %s value=%s unit=req/s\n", t, $2 }'
redis-cli shutdown nosave > /dev/null 2>&1
exit 0

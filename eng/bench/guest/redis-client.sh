#!/bin/sh
# redis-client.sh HOST PORT VIA: redis-benchmark against a server in another container (the runner's redis-net), its
# values named VIA.NAME: net, on a network between the two; port, through the server's published port on the host.
. /bench/lib.sh
host=$1 port=$2 via=$3
n=20000; check && n=10000
$BT -n "$via.ready" sh -c "until redis-cli -h $host -p $port ping 2>/dev/null | grep -q PONG; do sleep 0.05; done"
redis-benchmark -h "$host" -p "$port" -q -n $n -t set,get --csv 2>/dev/null | awk -F, -v via="$via" '{ gsub(/"/, "") }
  $1 != "test" && $1 !~ /needed/ && NF > 1 { t = tolower($1); sub(/ .*/, "", t); printf "@@ %s.%s value=%s unit=req/s\n", via, t, $2 }'

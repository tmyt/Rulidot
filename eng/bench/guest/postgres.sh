#!/bin/sh
# postgres.sh: PostgreSQL in the container (the image's entrypoint: initdb, then the server) and pgbench beside it over
# the guest's loopback: the start to the server's TCP answer, pgbench's initialization (scale 10), then read-only
# (-S) and TPC-B-like (writes, fsync) transactions a second, four clients each. 10 s each in the check tier, 30 s else.
# BENCH_CLIENTS changes the clients (the smp workload), BENCH_ONLY the steps.
. /bench/lib.sh
secs=30; check && secs=10
clients=${BENCH_CLIENTS:-4}
export POSTGRES_HOST_AUTH_METHOD=trust
docker-entrypoint.sh postgres > /tmp/pg.log 2>&1 &
$BT -n ready sh -c 'until pg_isready -q -h 127.0.0.1 -U postgres; do sleep 0.05; done'
P="-h 127.0.0.1 -U postgres"
$BT -n init pgbench $P -i -s "${BENCH_SCALE:-10}" -q postgres
run() { # NAME ARGS...
  name=$1; shift
  wanted "$name" || return 0
  out=$(pgbench $P -T $secs "$@" postgres 2>&1)
  value "$name" "$(printf '%s\n' "$out" | awk '/^tps = / { print $3; exit }')" tps "$out"
}
run select -S -c "$clients" -j "$clients"
run tpcb -c "$clients" -j "$clients"
exit 0

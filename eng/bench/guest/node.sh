#!/bin/sh
# node.sh: Node.js (eng/a64x/bench/node): the version, a one-line script, bench.js twice (the first as first.bench),
# npm, crypto, zlib, much code compiled once, workers. In the check tier: the version and bench.js. Each step's digest
# is of what it printed but its elapsed lines.
. /bench/lib.sh
export HOME=/tmp/nh npm_config_update_notifier=false npm_config_fund=false npm_config_audit=false
mkdir -p /tmp/nh && cd /tmp/nh || exit 1
J=/a64x/node
step() { wanted "$1" || return 0; $BT "$1" sh -c "set -o pipefail; ($2) 2>&1 | { grep -v '^elapsed' || true; }"; }
step version 'node --version'
check || step hello 'node -e "console.log(\"hello\", [1,2,3].map(x => x * 2).join())"'
step first.bench "node $J/bench.js"
step bench "node $J/bench.js"
if ! check; then
  step npm 'npm --version'
  step crypto "node $J/crypto.js"
  step zlib "node $J/zlib.js"
  step compile "node $J/compile.js"
  step workers "node $J/workers.js"
fi

#!/bin/sh
# cold.sh: 40,000 different small functions (eng/a64x/bench/gen-cold.py), sixteen passes: the first (all of it made
# for the first time) and each later one.
. /bench/lib.sh
cp /in/tools/cold /tmp/cold
/tmp/cold 16 | awk '/^pass 1:/ { printf "@@ first rc=0 ms=%.3f\n", $3 / 1000 }
  /^checksum/ { printf "@@ later rc=0 ms=%.3f %s\n", $(NF-2) / 1000, substr($2, length($2) - 7) }'

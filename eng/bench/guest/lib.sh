# lib.sh: what the guest's scripts of eng/bench share (sourced). They print the lines the runner reads
# (docs/benchmarks.md, The guest's side): "@@ NAME rc=R ms=T [DIGEST]" from bt, or "@@ NAME value=V unit=U".
# BENCH_TIER (check, standard, full) and BENCH_ROUND come from the runner; BENCH_ONLY lists the steps to run (all when
# it is empty).
BT=${BT:-/in/tools/bt}
TIER=${BENCH_TIER:-standard}
ONLY=" ${BENCH_ONLY:-} "
wanted() { [ "$ONLY" = "  " ] && return 0; case "$ONLY" in *" $1 "*) return 0 ;; esac; return 1; }
check() { [ "$TIER" = check ]; }
# value NAME VALUE UNIT [OUTPUT]: a value that is not a time; with no VALUE, a failure with OUTPUT's last lines
value() {
  if [ -n "$2" ]; then echo "@@ $1 value=$2 unit=$3"
  else echo "@@ $1 rc=1 ms=0"; printf '%s\n' "${4:-}" | tail -5 | sed 's/^/## /'; fi
}

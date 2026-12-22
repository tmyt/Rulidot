#!/usr/bin/env python3
# Compares what system calls take on two builds of the CLI (or more) where the host's speed changes from second to
# second: by rounds, each timed beside a reference loop (sysr.c). docs/process-start-performance.md, The memory64
# kernel's system calls.
#   abr.py BOOTS ROUNDS ['MODES'] [-- CLI ARGS...]
#   abr.py FILE.json                   the table of a run that $DUMP kept
# The builds are named as for ab.py: directories that hold Rulidot.Cli.dll, $BASE and $NEW or those that $BUILDS
# lists, each run from its own checkout (the CLI finds its kernel there); $NAME_ENV is environment for the build
# NAME alone (RULIDOT_KERNEL=FILE runs another kernel on the same build). A directory without the .dll is one of a
# Native AOT executable (Rulidot.Cli as dotnet publish -r RID -p:RulidotAot=true leaves it, or rulidot), which has
# its kernel linked in: it is run in its own directory where no checkout is above it, so that it finds no other
# build's kernel file. $BENCH is the directory mounted at /b (default: out/ beside this, which build.sh fills).
# MODES: sysr.sh's ("stat:120000 open:60000"; default: all).
#
# The builds are booted in turns, BOOTS times each, in the base shell without the network and without free page
# reporting (what the guest frees is given back to the host every two seconds, and found again page by page: a
# stat took 250 to 550 ns with it and 314 to 318 without). Every boot runs sysr.sh: ROUNDS rounds of each mode in
# one process. Of all rounds of the run, the reference loop's usual time is where most of them are (the fullest
# three bins of 1% in a row); a round counts if its loop is within 2% of that, and is then its time as a multiple
# of its loop, in ns at that usual speed. A boot's value is the median of its rounds that count (four at least),
# a build's the median of its boots; the table has those, the ratios to the first build, and every boot's value.
import collections, json, math, os, re, statistics, subprocess, sys

def table(raw, names):
    loops = [c for n in names for k in raw[n] for boot in raw[n][k] for (_, c) in boot]
    bins = collections.Counter(round(math.log(c) / math.log(1.01)) for c in loops)
    usual = 1.01 ** max(bins, key=lambda b: bins[b - 1] + bins[b] + bins[b + 1])
    counts = lambda c: abs(c / usual - 1) <= 0.02
    order = []
    for n in names:
        for k in raw[n]:
            if k not in order: order.append(k)
    print(f'the reference loop at the host\'s usual speed: {usual:.2f} ns; rounds that count: {sum(1 for c in loops if counts(c))} of {len(loops)}')
    print(f'{"":9}' + ''.join(f'{n:>10}' for n in names) + ' |' + ''.join(f'{n + "/" + names[0]:>12}' for n in names[1:]) + ' | boots that count')
    boots = {}
    for k in order:
        row = f'{k:9}'; medians = []
        for n in names:
            values = []
            for boot in raw[n].get(k, []):
                kept = [t / c * usual for (t, c) in boot if counts(c)]
                if len(kept) >= 4: values.append(statistics.median(kept))
            boots[k, n] = values
            medians.append(statistics.median(values) if values else None)
            row += f'{medians[-1]:>10.1f}' if values else f'{"-":>10}'
        row += ' |'
        for m in medians[1:]: row += f'{m / medians[0]:>12.3f}' if m and medians[0] else f'{"-":>12}'
        print(row + ' | ' + ' '.join(str(len(boots[k, n])) for n in names))
    print('every boot:')
    for k in order:
        for n in names: print(f'  {k:9}{n:8}' + ' '.join(f'{v:9.1f}' for v in boots[k, n]))

if len(sys.argv) == 2:
    raw = json.load(open(sys.argv[1]))
    table(raw, list(raw))
    sys.exit(0)
split = sys.argv.index('--') if '--' in sys.argv else len(sys.argv)
boots = int(sys.argv[1]); rounds = int(sys.argv[2]); modes = sys.argv[3] if split > 3 else ''
extra = sys.argv[split + 1:]
bench = os.environ.get('BENCH', os.path.join(os.path.dirname(os.path.abspath(__file__)), 'out'))
builds = [(name, os.environ[name]) for name in os.environ.get('BUILDS', 'BASE NEW').split()]
envs = {name: dict(os.environ, **dict(pair.split('=', 1) for pair in os.environ.get(name + '_ENV', '').split())) for name, _ in builds}
def checkout(directory):
    d = os.path.abspath(directory)
    while d != os.path.dirname(d):
        if os.path.exists(os.path.join(d, 'kernel', 'unkernel.wasm')): return d
        d = os.path.dirname(d)
    return None
def program(directory):
    # (the CLI as an assembly that dotnet runs, or a Native AOT executable)
    if os.path.exists(os.path.join(directory, 'Rulidot.Cli.dll')): return ['dotnet', os.path.join(directory, 'Rulidot.Cli.dll')]
    for name in ('Rulidot.Cli', 'rulidot', 'Rulidot.Cli.exe', 'rulidot.exe'):
        if os.path.isfile(os.path.join(directory, name)): return [os.path.abspath(os.path.join(directory, name))]
    sys.exit(f'abr.py: neither Rulidot.Cli.dll nor an executable of the CLI in {directory}')
programs = {name: program(dll) for name, dll in builds}
checkouts = {name: checkout(dll) for name, dll in builds}
lost = [f'{name} ({dll})' for name, dll in builds if programs[name][0] == 'dotnet' and checkouts[name] is None and 'RULIDOT_KERNEL' not in envs[name]]
if lost and '--kernel' not in extra: sys.exit(f'abr.py: no checkout with kernel/unkernel.wasm above {", ".join(lost)}: name the kernel (-- --kernel FILE, or RULIDOT_KERNEL in $NAME_ENV)')
command = f'cp /b/sysr.a64 /tmp/sysr; sh /b/sysr.sh /tmp/sysr {rounds} "{modes}"'
raw = {name: {} for name, _ in builds}
for b in range(boots):
    # (the order of the builds turns with the boots)
    for name, dll in builds[b % len(builds):] + builds[:b % len(builds)]:
        args = programs[name] + (['--distro', 'none'] if '--distro' not in extra else []) + ['--no-net', '--no-free-page-reporting', '--mount', bench + ':/b:ro'] + extra + ['--exec', command]
        ran = subprocess.run(args, capture_output=True, text=True, env=envs[name], cwd=checkouts[name] or os.path.abspath(dll), timeout=3600)
        if ran.returncode != 0: print(f'{name}: the CLI ended with {ran.returncode} in boot {b + 1}: {ran.stderr[-300:]}', file=sys.stderr)
        for line in ran.stdout.replace('\r', '').split('\n'):
            m = re.match(r'^(\w+)((?: [\d.]+/[\d.]+){3,})\s*$', line.strip())
            if m: raw[name].setdefault(m.group(1), []).append([tuple(float(v) for v in pair.split('/')) for pair in m.group(2).split()])
    print(f'boot {b + 1} of {boots}', file=sys.stderr, flush=True)
    if os.environ.get('DUMP'): json.dump(raw, open(os.environ['DUMP'], 'w'))
table(raw, [name for name, _ in builds])

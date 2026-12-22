"""Run identical applications from two checkouts. Each boot uses a fresh process."""
import argparse
import csv
import os
from pathlib import Path
from statistics import median, quantiles
import subprocess
import sys


def compare(args):
    new = Path(__file__).resolve().parents[2]
    client = new / 'artifacts/network/client'
    variants = [('original', args.original.resolve()), ('current', new)]
    env = os.environ.copy()
    env.pop('RULIDOT_KERNEL', None)
    env.pop('DOTNET_TieredCompilation', None)
    if args.runtime == 'clr' and args.trials:
        env['DOTNET_TieredCompilation'] = '0'

    writer = csv.writer(sys.stdout)
    writer.writerow(['runtime', 'cpu', 'pair', 'build', 'operation', 'trial', 'ms',
                     'mib_s', 'cpu_ms', 'allocated'])
    for index in range(-1, args.pairs):
        for cpu in (1, 2):
            for name, root in variants if (index + cpu) % 2 else reversed(variants):
                command = ([root / 'artifacts/network/native/NetworkBench'] if args.runtime == 'aot' else
                           ['dotnet', root / 'eng/network/bin/Release/net10.0/NetworkBench.dll'])
                output = subprocess.check_output([*command, str(cpu), str(args.trials), client],
                                                 cwd=root, env=env, timeout=210, text=True)
                rows = list(csv.reader(output.splitlines()))
                if len(rows) != 1 + 2 * args.trials or rows[0][0] != 'boot':
                    raise RuntimeError(output)
                if index < 0:
                    continue
                for row in rows:
                    writer.writerow([args.runtime, cpu, index, name, *row])
                sys.stdout.flush()


def summary(files):
    rows = []
    for run, file in enumerate(files):
        with file.open() as src:
            for row in csv.DictReader(src):
                row['pair'] = (run, row['pair'])
                rows.append(row)
    if len({row['runtime'] for row in rows}) != 1:
        raise ValueError('summarize one runtime at a time')
    print('cpu op   pairs     original     current    change   paired change [Q1, Q3]  wins')
    for cpu in ('1', '2'):
        for op in ('boot', 'rx', 'tx'):
            field = 'ms' if op == 'boot' else 'mib_s'
            pairs = {}
            for row in rows:
                if row['cpu'] == cpu and row['operation'] == op:
                    pair = pairs.setdefault(row['pair'], {'original': [], 'current': []})
                    pair[row['build']].append(row)
            if not pairs:
                continue
            if len(pairs) < 2 or any(not p['original'] or len(p['original']) != len(p['current'])
                                     for p in pairs.values()):
                raise ValueError(f'need at least two complete pairs for {cpu} CPU(s), {op}')
            def per_boot(column):
                return [[median(float(r[column]) for r in p[build]) for p in pairs.values()]
                        for build in ('original', 'current')]

            before, after = per_boot(field)
            changes = [100 * (b / a - 1) for a, b in zip(before, after)]
            wins = sum(d < 0 if op == 'boot' else d > 0 for d in changes)
            q1, mid, q3 = quantiles(changes, method='inclusive')
            print(f'{cpu:>3} {op:4} {len(before):5} {median(before):12.2f} {median(after):11.2f}'
                  f' {100 * (median(after) / median(before) - 1):+8.2f}% {mid:+7.2f}%'
                  f' [{q1:+6.1f}, {q3:+6.1f}] {wins:4}')
            if op == 'boot':
                p90 = [quantiles(times, n=10, method='inclusive')[-1] for times in (before, after)]
                print(f'    p90  (ms)  {p90[0]:12.2f} {p90[1]:11.2f}')
            else:
                times = [median(values) for values in per_boot('cpu_ms')]
                sizes = [median(values) / 1048576 for values in per_boot('allocated')]
                print(f'    CPU  (ms)  {times[0]:12.2f} {times[1]:11.2f}')
                print(f'    alloc (MiB){sizes[0]:12.2f} {sizes[1]:11.2f}')


parser = argparse.ArgumentParser(description=__doc__)
parser.add_argument('--summary', type=Path, nargs='+', help='summarize runs made with the same settings')
parser.add_argument('--original', type=Path, help='checkout containing the previous driver')
parser.add_argument('--runtime', choices=('aot', 'clr'), default='aot')
parser.add_argument('--pairs', type=int, default=12)
parser.add_argument('--trials', type=int, default=3, help='zero for startup only')
args = parser.parse_args()
if args.summary:
    summary(args.summary)
elif args.original and args.pairs >= 2 and args.trials >= 0:
    compare(args)
else:
    parser.error('pass --original with at least two pairs and nonnegative trials, or --summary')

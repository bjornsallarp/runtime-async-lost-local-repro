#!/usr/bin/env python3
"""Runs the repro in N fresh processes and reports the ones where a method lost a local.

usage: run.py [runs=300] [parallel=3] [-- <args passed to Repro>]

Environment for each process: DOTNET_PROCESSOR_COUNT=2 and DOTNET_gcServer=1 (override by setting
them yourself). Output of failing runs is kept in out/fail-<n>.txt."""
import concurrent.futures as cf, os, subprocess, sys, time

args = sys.argv[1:]
extra = []
if '--' in args:
    i = args.index('--'); extra = args[i + 1:]; args = args[:i]
runs = int(args[0]) if len(args) > 0 else 300
parallel = int(args[1]) if len(args) > 1 else 3

here = os.path.dirname(os.path.abspath(__file__))
dll = os.path.join(here, 'src', 'bin', 'Release', 'net11.0', 'Repro.dll')
out = os.path.join(here, 'out'); os.makedirs(out, exist_ok=True)
dotnet = os.environ.get('REPRO_DOTNET', 'dotnet')
env = {'DOTNET_PROCESSOR_COUNT': '2', 'DOTNET_gcServer': '1', **os.environ}

def one(i):
    p = subprocess.run([dotnet, dll] + extra, env=env, capture_output=True, text=True)
    return i, p.returncode, p.stdout + p.stderr

t0 = time.time(); failed = 0; done = 0
with cf.ThreadPoolExecutor(parallel) as ex:
    for i, rc, text in ex.map(one, range(runs)):
        done += 1
        if 'RESULT' not in text or 'failing methods 0' not in text:
            failed += 1
            open(os.path.join(out, f'fail-{i}.txt'), 'w').write(text)
            windows = [l for l in text.splitlines() if l.startswith('WINDOW')]
            print(f'run {i}: FAILED rc={rc} ' + ' | '.join(windows)[:300], flush=True)
        if done % 10 == 0:
            print(f'{done}/{runs} runs, {failed} failed, {time.time() - t0:.0f}s', flush=True)
print(f'DONE: {failed} of {done} runs failed')

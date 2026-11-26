# Runtime-async: a live local is dropped from the continuation (uninitialized `compCurLifeTree`)

A JIT bug in .NET 11.0.0's runtime-async support (`<Features>runtime-async=on</Features>`). In
unoptimized code (Tier0 and Instrumented Tier0) the JIT occasionally leaves one local that is live
across an `await` out of the continuation. After the method resumes, that local is zero, so a
reference is null:

```csharp
var timer = Stopwatch.StartNew();
var cached = await GetFromCacheAsync(id);
if (!Changed(cached, visit)) return;
await SetInCacheAsync(id, visit);
var ms = timer.ElapsedMilliseconds;   // NullReferenceException on every call that suspended
```

Every suspending call of that code version fails until the method is rejitted at the next tier.

- Affected: .NET 11.0.0 (tag `v11.0.0`), and `main` as of 2026-11-26.
- Seen in production on linux-musl-x64, reproduced here on osx-arm64. The faulty code is
  target-independent.

## Root cause

All paths are under `src/coreclr/jit` at `v11.0.0`.

1. `compiler.h`: `GenTree* compCurLifeTree;` has no initializer. The `Compiler` object is
   placement-constructed in arena memory that is not zeroed (`compiler.cpp`,
   `allocateMemory(sizeof(Compiler))`), and nothing in `compiler.cpp` sets the field.
2. `treelifeupdater.cpp`, `TreeLifeUpdater::UpdateLife` returns early when
   `tree == m_compiler->compCurLifeTree`.
3. The field is only reset in copy propagation (`copyprop.cpp`, optimized code only) and in code
   generation (`codegenlinear.cpp`), which runs after the async transformation.
4. `asyncanalysis.cpp`: `AsyncAnalysis::Update` calls `UpdateLife` on every node of the block that
   contains the await, to know which locals are live at the suspension point.
   `AsyncAnalysis::StartBlock` does not reset `compCurLifeTree` first.

So in MinOpts the field is garbage when the async phase starts. The VM recycles JIT arena slabs between
compilations and hands a thread the slab it freed last (`vm/jithost.cpp`, `JitHost::allocateSlab`).
When the previous compilation on the thread fit in one arena page, the new `Compiler` object lies
exactly over the old one and the garbage is that compilation's last `compCurLifeTree`: the last local
node it generated code for. Node addresses are a fixed function of the method being compiled, so
whether a method is hit depends only on which method the thread compiled before it. When the stale
pointer equals the address of the first local node of the first await block the analysis processes,
that node is skipped. Later await blocks of the method start with a pointer set by the same
compilation. If it is a `STORE_LCL_VAR`, the local
is never added to `compCurLife`, `AsyncAnalysis::IsLive` returns false for it at the suspension, and
it is left out of the continuation layout.

Optimized code is not affected in practice because copy propagation resets the field earlier in the
same compilation. It then points at a node of the current compilation, so an await block whose only
local node is a store could in principle still hit the early-out.

### Suggested fix

Reset the field where the async analysis starts a block, as copy propagation does:

```cpp
void AsyncAnalysis::StartBlock(BasicBlock* block)
{
    m_compiler->compCurLifeTree = nullptr;
    VarSetOps::Assign(m_compiler, m_compiler->compCurLife, block->bbLiveIn);
    ...
```

or initialize `compCurLifeTree` when the `Compiler` is created.

## Reproducing

Requires the .NET 11.0.100 SDK and Python 3.

```sh
cd directed
python3 gen.py              # writes Gen.cs: 2,408 method pairs
dotnet build -c Release
dotnet bin/Release/net11.0/Directed.dll
```

Output on the stock 11.0.0 runtime after about 0.4 seconds. It was the same in every run on the two
builds tested: osx-arm64 (8 of 8 runs) and linux-musl-x64 (3 of 3 runs in
`mcr.microsoft.com/dotnet/runtime:11.0-alpine`, emulated on an arm64 host):

```
RESULT hits 5: pair474(P cases 31, N cases 8, fill 1),pair1076(P cases 31, N cases 8, fill 3),pair1375(P cases 29, N cases 8, fill 4),pair1664(P cases 17, N cases 8, fill 5),pair1973(P cases 25, N cases 8, fill 6)
```

Expected: `RESULT hits 0`, since `t` is assigned before the `await` and never written again. Actual:
each hit is a `NullReferenceException` at `t.ElapsedTicks` in

```csharp
public static async Task<int> N474(int n)
{
    var t = Stopwatch.StartNew();
    await Io.RoundTrip();
    if (t.ElapsedTicks < 0) return -1;
    ...
```

How it works: every pair is a small synchronous method `P` and a runtime-async method `N`, called for
the first time one after the other, so both are compiled at Tier0 back to back on the same thread. `P`
fits in one arena page, so `N`'s `Compiler` object is placed exactly over `P`'s and starts with `P`'s
last `compCurLifeTree`, the `LCL_VAR a` node of `return a`. `N` loses `t` when that address equals the
address of its `STORE_LCL_VAR t` node. The generator sweeps the two addresses against each other: an IL
`switch` makes the JIT allocate a jump table before it imports any IL, which moves every node of the
method by a fixed amount per case, and eight filler variants in `P` cover the alignment.

Nothing in this depends on timing, so on a given JIT build the same pairs hit in every run. It has not
been tried on other builds:

- Windows x64, linux-arm64, glibc Linux, servicing releases and `main` are untested. Node and struct
  sizes differ per build, so other pairs are expected to hit there. If none do, widen the sweep with
  `python3 gen.py 400`.
- It needs default settings and a Release build of the project. The bug is in Tier0 code, so there are
  no hits with `DOTNET_TieredCompilation=0`. A Debug build, or an attached debugger or profiler,
  changes the IL or the order of compilations and is untested.

`src/` and `run.py` are an earlier, statistical harness: 1,200 generated async methods of varied shape
called at different rates in fresh processes. It relies on the coincidence happening by chance between
whatever methods a thread compiles in sequence. A version of it that awaited a Redis server through
StackExchange.Redis failed in 2 of about 170 runs, the Redis-free version here in 0 of 280.

It does **not** reproduce with a stock Checked JIT, because DEBUG builds fill every arena allocation
with `0xDD`, and not under the SuperPMI collector, because its slabs do not come from the VM's slab
cache. Both hide the stale pointer.

### Deterministic demonstration

`jit-patch/debug-knobs.diff` adds two DEBUG-only knobs to the JIT at `v11.0.0`:

- `DOTNET_JitFillMode=1` leaves arena memory as the host hands it out (what Release does), `2` fills
  it with pseudo-random bytes.
- `DOTNET_JitAsyncLifeTreeMode=1` sets `compCurLifeTree` to the first local node of the await block in
  `AsyncAnalysis::StartBlock`, which is the coincidence that stale memory produces by chance. `2`
  resets it to `nullptr`, which is the fix.

With a Checked runtime built from the patched source:

| `JitAsyncLifeTreeMode`     | Result of one 8 second run                                       |
| -------------------------- | ---------------------------------------------------------------- |
| unset                      | 0 failing methods                                                |
| `1` (forced stale pointer) | 234 failing methods, first `NullReferenceException` after 218 ms |
| `2` (fix)                  | 0 failing methods                                                |

The table is for the statistical harness in `src/`. With `DOTNET_JitFillMode=1` alone the patched
Checked JIT also fails by chance there, like Release, and with
`DOTNET_JitFillMode=1 DOTNET_JitAsyncLifeTreeMode=2` it did not fail in 100 runs.

`directed/` on the patched Checked JIT: 0 hits by default (`0xDD` fill), 4 hits with
`DOTNET_JitFillMode=1` (other pairs than Release, as node sizes differ), 0 hits with
`DOTNET_JitFillMode=1 DOTNET_JitAsyncLifeTreeMode=2`.

## Evidence

In `evidence/`:

- `jitdump-tier0-normal.txt` and `jitdump-tier0-forced-stale-pointer.txt`: the async phase of the
  JitDump for `Synth.C21:M4` (a `Stopwatch` local, one `await`, then a use of the stopwatch), normal and
  with the forced stale pointer. In the forced dump the line `Live vars after [000007]: ... +{V06}` is
  missing and `V06` is absent from the live locals and the continuation layout.
- `real-hit-jitdump-first-compile-good.txt` and `real-hit-jitdump-second-compile-bad.txt`: the same
  section from a run that failed by chance (`DOTNET_JitFillMode=1`, no forcing). The Tier0 compilation
  of `Synth.C6:M17` reports 6 live locals including `V08`. The next compilation of the same method
  never reports the birth of `V08` at `[000002] STORE_LCL_VAR V08`, the first local node of the block,
  and reports 5 live locals.
- `real-hit-disasm-good.txt` and `real-hit-disasm-bad.txt`: arm64 code for `Synth.C21:M4`
  (Instrumented Tier0) from a normal run and from a core dump of a Release process taken at the first
  failure. The only differences are one missing save in the suspension block and one missing restore
  in the resumption block. The fault is at offset `0x16c`, the null check before
  `Stopwatch.get_ElapsedTicks`.

The `real-hit-*` files come from an earlier version of the statistical harness in which the awaits went to a
Redis server through StackExchange.Redis, hence the type names in them. The generated methods are the
same.

## How it showed up in production

An ASP.NET Core API moved to .NET 11.0.0 and turned on `runtime-async=on` for all its projects in the
same change. Over ten days, 3 of 676 freshly started API tasks threw a burst of
`NullReferenceException` within their first two minutes. Each burst stopped by itself and did not
come back on that task.

| Date       | Method shape                                                                                                                     | Failures | Window after process start |
| ---------- | -------------------------------------------------------------------------------------------------------------------------------- | -------- | -------------------------- |
| 2026-11-21 | Starts with `var timer = Stopwatch.StartNew();`, then several awaits. Thrown at the first use of `timer`, after the second await | 22       | 45 s – 64 s                |
| 2026-11-22 | `return new Dto { A = x.A, ..., P = await GetPAsync(x), ... };` Thrown in the object initializer                                 | 30       | 64 s – 107 s               |
| 2026-11-26 | Same method as on 2026-11-22, different build of the application                                                                 | 30       | 85 s – 111 s               |

What the logs showed:

- Every call of the affected method that reached the failing line failed for the length of the
  burst. Calls before and after the burst succeeded. Callers from three different controllers were
  affected alike.
- Two bursts were exactly 30 failures. The third was 22 failures plus calls that returned early before
  the failing line. 30 is the tiered compilation call count threshold.
- The null value in the first case is a local that the code assigns once and never writes again.
- Gen2 GCs happened inside the bursts without ending them.
- The methods are called once or twice per second on a new task, so one tier lasts 20 to 40 seconds.
- A background worker service and an internal tools service on the same runtime had no such bursts.

Both production cases match the mechanism: the lost value is the first local stored in the block
that contains the await (`timer`, and the temporary holding the new `Dto`).

### Production environment

- AWS ECS on Fargate, Linux/X86_64. Each API task has 2 vCPU (2048 CPU units) and 4 GB of memory, so
  `Environment.ProcessorCount` is 2.
- Between 8 and 32 tasks behind a load balancer, autoscaled on request count. Tasks are replaced on
  every deploy and on scale-out, about 70 task starts per day.
- Image: `mcr.microsoft.com/dotnet/aspnet:11.0-alpine` (linux-musl-x64) plus `icu-libs`,
  `icu-data-full`, `tzdata` and `libc6-compat`.
- Built with SDK 11.0.100:
  `dotnet publish -c Release --runtime linux-musl-x64 --self-contained false`. Framework-dependent, no
  ReadyToRun, so application methods go Tier0 → Instrumented Tier0 → Tier1.
- Runtime configuration is the Web SDK default: Server GC (`System.GC.Server: true`), tiered
  compilation and dynamic PGO on. No `DOTNET_*` runtime settings are overridden.
- `<Features>$(Features);runtime-async=on</Features>` in `Directory.Build.props`, applied to every
  project.

## License and credits

Everything in this repository is under the [MIT license](LICENSE), the license of
[dotnet/runtime](https://github.com/dotnet/runtime), and may be used, copied and changed freely,
including in dotnet/runtime itself. `jit-patch/debug-knobs.diff` is a change to dotnet/runtime source,
which is copyright (c) .NET Foundation and Contributors and MIT licensed.

The reproduction and the analysis were developed with Anthropic's Claude Opus and Claude Fable models.

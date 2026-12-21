# AGENTS.md

Decisions already made for this repository. The design is in [`docs/architecture.md`](docs/architecture.md);
the operator list is in [`docs/operators.md`](docs/operators.md); the theory each domain answers to is in
[`docs/theory-baseline.md`](docs/theory-baseline.md).

## Goal

A managed .NET **image computing infrastructure** over `Sdcb.SimdCodecs`. It does not decode or encode; it owns
everything a decoded raster passes through — the external pixel contract (packed / planar / semi-planar, depth,
valid bits, colour semantics, ownership and lifetime), representation conversion with explicit loss, the
operator core, the execution engine, and the resource accounting.

ImageSharp 4.1.x is the **parity baseline we measure against, not the goal**: parity is a floor for operators
that have a counterpart, and the reason to exist is the things a copy of ImageSharp cannot do — no codec
ownership, NativeAOT as a build gate, byte identity across SIMD tiers, and a bounded resident set.

Not in scope: codecs (SimdCodecs owns them), video codecs, text rendering, GPU backends.

## Clean-room rules (non-negotiable)

- Never read, decompile or paraphrase the source of ImageSharp, SkiaSharp, ImageMagick, OpenCV or any
  GPL/AGPL image library. They may be used as **black-box binaries** through documented APIs — to benchmark,
  compare output, generate test data.
- Algorithms come from specs, papers and CPU manuals (BT.601/709/2020, sRGB, ICC, PNG/T.81 where relevant),
  not from another library's code. This rule governs *provenance*; [`docs/theory-baseline.md`](docs/theory-baseline.md)
  governs *applicability* — which formula holds in which range, and what happens outside it. Citing a paper is not
  the same as using it inside its assumptions, and the second failure looks exactly like working code.
- Test images are Public Domain / CC0, downloaded by URL + SHA-256, never committed.
- **Licence keys never enter the repository, a report or a log.** The ImageSharp key sits at
  `docs/sixlabors.lic` and is git-ignored; benchmarks reference it by path. If it ever shows up in a diff,
  that is a leak, not a convenience.

## Repository decisions

- One package per layer: `SimdImaging.Abstractions`, `SimdImaging.Processing` and `SimdImaging`;
  `SimdImaging.Drawing` is still to come. `PackageId = AssemblyName = RootNamespace`. Packages ship in lockstep.
- `Image` and `ImageFrame` live in **`SimdImaging`** (the facade), not in Abstractions: `Load` needs the
  codecs, and Abstractions must stay dependency-light. Operators take `PixelView`, never `Image`, so
  Processing does not need the facade.
- Dependency direction: `Abstractions ← Processing ← SimdImaging`. Never the reverse.
- The codec layer is a **NuGet dependency**, never a source checkout: `Sdcb.SimdCodecs` 2.1.x, version pinned
  in `Directory.Packages.props` and kept equal to `Sdcb.SimdCodecs.Abstractions`. No `ProjectReference` into
  another repository.
- Our owned pixel buffer is **`WorkingBuffer`**, deliberately not `PixelBuffer`: `Sdcb.SimdCodecs.Abstractions`
  2.0 ships a `PixelBuffer` of its own (native layout, codec side) and every file that touches pixels imports
  both namespaces. The names differ, so no alias directives and no qualification noise.
- No shipped package uses another's internals; shared code is source-shared under `src/Shared`.
- File-level streaming is a **source/sink seam, not a second executor**: `IRowSource` / `IRowSink` live in
  Abstractions. `RowChainGroup` / `RowChain` serve frames, forward rows and regions; source adapters only supply
  rows. A plan that cannot stream is refused by `ProcessingPlan.CanStream` and reported, never approximated ?
  `Global`, `Composite`, whole-source kernels (Mirror / Wrap convolution), and per-call or source-order state
  remain semantic boundaries.
- **The same row state machine serves three sources**: whole image, forward rows (`IRowSource`), and rectangles
  (`IRegionSource`). Regions retain the original image height and source coordinates, so clamping happens at
  real image edges. A plan that cannot stream cannot run over a region either. A region target is refused,
  never materialised: the whole-file path is `Load`.
- **Operator methods have one declaration.** `ImageOpPipeline<TSelf>` holds every operator that compiles to a plan
  step, and both `ImagePipeline` and `ImageTranscode` inherit it; adding an operator means adding it there once. The
  geometry and composite operators stay on `ImagePipeline` because they are not same-size plan steps.
- **Row stages pull, they do not push.** `PlanRowSource` produces a band on demand, `ResizeRowSource` produces
  resized rows on demand, and `Pipeline.Copy` drives the last one into a sink. That is why "plan → resize → plan"
  needs no queue and no thread: composition is nesting one `IRowSource` inside the next.
- **The public surface is locked by a snapshot, not an analyzer.** `docs/public-api.txt` is the contract:
  `PublicApiTests` reflects the public types and members with their nullable annotations and fails on any
  difference. Regenerate with `SIMDIMAGING_UPDATE_PUBLIC_API=1 dotnet test --filter PublicApi` and read the
  diff; that diff is the review.

## Versioning

- **The version moves when a release is cut, not when a change lands.** `VersionPrefix` is `0.1.0` with the
  `-alpha` suffix. It was released as `v0.1.0-alpha` on 2026-11-29 (tag pushed, three packages on nuget.org,
  metadata as of that day: **0 downloads**), so the number now names a shipped shape rather than an unreleased
  one — but it is still pre-1.0 and unpublished in practice, which is why it does not move for a change that
  lands. Bumping it per dependency change or per milestone produces diffs that mean nothing and a changelog
  nobody can reconstruct. **Do not re-tag `v0.1.0-alpha`**: nuget.org has no delete, only unlist, so a version
  number can never be reused.
- A release is a tag `v<version>` plus a package push, both made together, and the numbers that go with it:
  `MAJOR.MINOR.PATCH`. While `0.x`, the minor may break anything — the **public API snapshot** (`docs/public-api.txt`)
  is the real contract, and its diff is what gets reviewed.
- **Pushing a `v*` tag publishes.** `.github/workflows/release.yml` runs the gates, packs the three packages,
  checks the `.nuspec` files against the tag, installs them into a scratch project, and pushes in dependency
  order. Authentication is OIDC (`NuGet/login@v1`), not a stored key: the nuget.org policy binds to the
  `release.yml` filename and the `release` environment, so renaming the file or the environment breaks the push
  with a 403 at the login step. `benchmarks/release.sh` does the same locally for a dry run.
- The workflow refuses to publish when the tag and `Directory.Build.props` disagree. A tag that says `v0.1.0`
  while the package says `0.1.1` cannot be undone — nuget.org has no delete, only unlist.
- What counts as a minor, not a patch: a breaking public-API change; a **codec-floor move** (`Sdcb.SimdCodecs`
  2.0.x → 2.1.x), because it changes what a consumer is forced to take even when our source is untouched; a change
  to the meaning of an existing option. Patches are fixes that do not move any of those.
- The prerelease suffix stays while the package has no users. `0.1.0-alpha` is published but has **zero
  downloads**, so there is no compatibility surface to protect and no reason to skip numbers: the next release
  is whatever `0.2.0-alpha` describes, and the public-API snapshot is still the only contract that matters.

## Language

- **English**: code, code comments, XML docs, this file, commit messages, and public READMEs
  (`README.md`, `src/*/README.md`, `samples/*/README.md`).
- **Chinese**: the matching `README.zh-CN.md` translations, `docs/*.md` except this file, the lab's UI.
- Public READMEs describe this project's own behaviour and measurements only; testing/comparison harnesses
  live under `benchmarks/` and their results belong in engineering records, not the README.
- Chinese prose keeps identifiers, API names and measured units in English (`RowParallel.Degree`,
  `Avx2.PermuteVar8x32`, `1.20×`) — that is quoting a term, not mixing languages.

## Build and test

Keep temporary verification files and logs inside the repository's ignored `obj/` or the existing test artifact
directories. Point `TMPDIR`, `TEMP` and `TMP` there when running gates; do not write task artifacts to the C: drive.

```bash
bash benchmarks/gates.sh                          # all gates: build + tests + public-API snapshot (~1 min)
bash benchmarks/gates.sh --aot                    # also the NativeAOT smoke (~1.5 min with the C++ workload)
bash benchmarks/gates.sh --aot --perf             # also the versioned performance-baseline check
bash benchmarks/simd-tiers.sh [--aot]             # SIMD tier matrix: full suite + operator-output SHA-256 diff
```

`--perf` judges only runs whose `machine`, `sourceSha` (the tree hash of `src/`) and `protocol` all match a
stored baseline. It does not compare raw milliseconds: each scenario is divided by how much slower the two
calibration probes say the machine is than when the baseline was taken (`max` of the memory and ALU ratios).
A different source tree only prints a warning and is compared anyway: the code changing is why a
performance gate exists, not a reason to skip it. Only a different machine or protocol makes a reading
meaningless.
`tests/Fixtures/` holds the CC0 corpus manifest (URL + measured SHA-256, cache never committed),
the independent reference vectors and the deterministic synthetic offline substitute.

Run the gate script, not the individual commands, unless you are debugging one of them: it checks the
**observed** numbers (0 warnings, 0 failed, passed ≥ 500, snapshot unchanged) rather than relying on an exit
code. That matters here — an incremental build does not re-emit warnings for projects it did not recompile, so
"0 Warning(s)" from an incremental `dotnet build` means "nothing was compiled", not "nothing is wrong". Four
warnings introduced on 2026-11-07 sat invisible for a whole session for exactly that reason and were caught by
the first full run of this script.

Underlying commands, for reference:

```bash
dotnet build SimdImaging.slnx -c Release          # must stay at zero warnings
dotnet test  SimdImaging.slnx -c Release
bash tests/SimdImaging.AotSmoke/run.sh            # needs the C++ workload (see below)
```

CI (`.github/workflows/ci.yml`) runs `bash benchmarks/gates.sh --aot` on every push to `main` and every pull
request, and `bash benchmarks/simd-tiers.sh` nightly and on manual dispatch. `--perf` stays local: the stored
baseline is only comparable on the machine that recorded it, so a hosted runner would skip every scenario.

- **No new warnings.** Fix what you introduce; never suppress without a comment saying why.
- Every vector kernel must have a scalar twin, and CI runs the suite with
  `DOTNET_EnableAVX512F=0`, `DOTNET_EnableAVX2=0`, `DOTNET_EnableHWIntrinsic=0`. Comparison is the SHA-256
  of the output bytes.
- NativeAOT is a build gate. `PublishAot=true` also flips the `IsDynamicCodeSupported` feature switch for
  **ordinary** builds, so a JIT baseline must be run with `-p:PublishAot=false`.
- `IlcInstructionSet=avx2` is required for the x64 AOT publish, or ILC folds `Avx2.IsSupported` to false and
  trims the AVX2 kernels — a green smoke that never ran them.

## Writing a per-pixel loop

- **Hoist anything row- or column-shaped out of the pixel loop.** Three separate operators lost 20–250× to the
  same mistake in one day: exposure fusion called `ReadRowRaw` inside the x loop (29.6 s → 186 ms), the general
  convolution read its ring per sample, and the median rebuilt `source.Row()` for every sample (136 ms → 45 ms).
  Before writing the inner loop, ask what it touches that is not a single pixel, and move that out.

## RowParallel

- `RowParallel.For(width, height, body)` — the **first** argument is the width, not a range start. Passing `0` there
  makes `0 × height` fall under the work threshold and silently runs the body on one thread. Two operators lost
  4–7× to this in one day (NLM, then the general convolution), and neither threw: the only symptom was a number
  that looked like a slow algorithm. When a parallel loop shows no speed-up, check this before profiling.

## Reusing an operator's machinery

- **Read the whole function, not its signature, before building on it.** Four features were written, tested and
  thrown away in one night because the semantics had been assumed from the name: `Median3x3` medians alpha as well
  as colour; `RowParallel.For` takes the width first; a crop offset was one row out; and `PointLut.ApplyRgba8`
  builds its table from `(v, v, v, v)`, which is only valid for per-channel transforms — feed it a channel-mixing
  one and it silently returns the diagonal.
- **The equivalence test comes first.** For anything that must match an existing path byte for byte, write the
  reference (a naive implementation, or the old path itself) and start red. The median passed on the first attempt
  once a naive sort was the specification; the three attempts that were written implementation-first all had to be
  withdrawn.

## Superseding a path

- **A change that replaces a path deletes the old one in the same commit.** The failure mode is not forgetting to
  delete; it is telling yourself the old path is still useful "just in case". This library used to have ninety-nine
  operator methods on `Image` and sixty-seven on `ImagePipeline` that did the same thing with the same names:
  `image.Contrast(x)` allocated once and ran one plan, `image.Pipe().Contrast(x).ToImage()` fused, and nothing at a
  call site said which was seven times faster. A generator was then written to keep three copies of every
  declaration in step — machinery invented to manage a duplication that should not have existed.
- **A `Force*` switch is legitimate only when both sides must keep existing** — the scalar twins, which CI runs with
  HW intrinsics disabled. A switch that exists so a benchmark can compare an old implementation against the one that
  replaced it is debt: the number it produces belongs in `docs/measurements.md` as one paragraph, and the branch
  belongs in the bin.
- **Before adding a surface, name the one it replaces.** If nothing is replaced, it is a second way to do something,
  and the second way will drift from the first within a month — every one of this session's defects was a drift, not
  a bug.

## Output contracts

- Integer pipelines are byte-exact across SIMD tiers and platforms. Float pipelines freeze the operation
  order and use single-rounding FMA; no reassociation, no `Vector.Sum` for pixel values.
- Never regenerate a golden to make a test pass.
- Resident memory is budgeted, never unbounded: execution-owned float scratch shares a global 64 MB idle
  budget across released worker leases (`SetExecutionScratchLimit`). Direct-call thread-local scratch keeps
  at most 64 MB per thread (32 MB per buffer); the weight-table cache keeps 8 MB. `MemoryBudget.Snapshot()`
  reports these scopes separately, and `Trim()` clears idle execution leases as well as caller-local scratch. Limits
  bound what is **kept**, never what is handed out — an 8K scratch is allocated and then dropped, not
  refused. Any operator that allocates more than a row buffer must say so through `PlanStep.Scratch`, or
  `MemoryEstimator` reports a working set that is short by exactly that much.
- A gain-map pair derives the gain map's geometry from the **base's** parameters — the same normalised
  rectangle, the conjugated transform, the scaled target size — never by re-running the operator's canvas
  or scale heuristic on the gain map's own dimensions. Two renditions that make their own decisions stop
  describing one scene, and the byte-equality tests are the only thing that notices.
- Untrusted input fails with `InvalidDataException`, caller mistakes with `ArgumentException` /
  `NotSupportedException`; no silent fallback to another format, depth or sampler.

## Execution model rules

Consecutive band-able steps are **fused** by default through the common row chain: every step keeps only
its own `2*HaloY` input tail, and the chain reuses two bulk windows. A single owner produces each intermediate
output row once; column boundaries still repeat horizontal support. `RowChainGroup.Plan` supplies the same
layout to execution and estimation. Whole-image owners dispatch once; forward and region inputs publish one
source block and synchronise once per block. A cumulative halo over 32 no longer splits the chain.
`ExecuteOptions.AllowFusion = false` restores stepwise execution, and `PlanObserver` forces it to see every
full-size intermediate. Consecutive `AddPointLut` steps fold into a single 4?256 table and run in one pass
(Rgba8 only). Band-safety is per operator: `Vignette` reads its view's centre and stays `Global`. A kernel
whose output depends on its supplied view's dimensions cannot be declared local without an explicit context.

**A step's declared halo must equal the operator's real support.** Fusion changes the failure mode of an
understated halo from "seam at the band edge" to "the neighbouring real rows are read instead of clamped
replicas", so a chain that looked acceptable step-by-step can change bytes once fused. The equivalence tests
compare fused against step-by-step on correctly declared halos only; they cannot make a wrong declaration
right.

**Resize runs in row bands**, bounded to a 16 MB float scratch; the band size is `(budgetRows - taps) * (dstH / srcH)` — the scale goes the other way round or every band reallocates.

**Measure before optimizing.** `benchmarks/SimdImaging.Benchmarks` is a stopwatch harness for the end-to-end
operation; a kernel that is faster in isolation does not count until that number moves. Record the machine
with every result.

**A single-cell number that moves 2× between runs is not a number.** On 2026-11-07 four conclusions in one
day were built on one reading and later overturned: dispatch overhead at small sizes, "4× behind per core",
"grayscale is 1.75× slower", and "resize-nearest loses 4.5× at 640×360" — the last one rested on an oracle
reading of 0.031 ms that the next run reported as 0.154 ms. So: run it twice before it enters a report, quote
ranges or a geometric mean rather than per-cell ratios, and prefer two independent protocols agreeing over one
protocol repeated.

- `--perf <size>` — throughput: each side runs 30 ms of continuous work per sample, median over rounds.
  This is the number to quote for "how fast is an operation".
- `--cores <size>` — isolation: wall-clock ratio from both sides interleaved inside one child process and
  reported as the **minimum** of 21 rounds (interference only ever inflates), plus core counts from one side
  per child. This is the number to quote for single-shot latency, and the only place core counts are honest —
  `TotalProcessorTime` is process-wide and reading it in-process produced 1.22 and 7.86 cores for the same
  operator.
- `--sizes` — the same table at five resolutions with the flipped cases listed. Never quote one resolution
  alone; seven of seventeen cases change sign between 640×360 and 4K.

**`RowParallel.For` versus `RowParallel.ForBands`.** `For` takes a whole image and refuses to parallelise below
64 K pixels; that floor is deliberate, but it degrades silently, so a caller that passes a *derived, smaller*
size loses parallelism with no error and no visible symptom. `ForBands` has no floor and expects the caller to
have already split the work. If an operator looks inexplicably slow on small images, check
`RowParallel.LastWorkerCount` first — that is how the `Resize` nearest path was found running on one core.

**Every operator whose implementation changes must be added to the `tests/SimdImaging.AotSmoke/Program.cs` hash
list.** That list is the only thing that actually exercises "AOT output == JIT output"; on 2026-11-12 the two
operators that had changed the most — `pixelate` and `rotate180` — were absent from it, so the gate was green and
had verified nothing about them. Adding one entry is three lines; missing one is a guarantee that silently stops
holding.

**Never band an operator whose rows depend on each other.** `Dither` (error diffusion), `FloodFill`,
`AdaptiveThreshold` (a mean window wider than the band), `GuidedFilter` and scanline `Rasterize` all read state
that crosses the band boundary, so splitting them changes bytes. They run whole, or they run with an explicit
halo plus recomputed overlap — and then only a byte-for-byte comparison proves it. The 2026-11-12 parallel audit
used exactly this filter: of 56 serial row loops it touched only the five pure geometry operators (Copy, Crop,
FlipH, FlipV, Rotate180) and left the rest on a list.

**A slow small image is a band-granularity problem, not an algorithm problem.** At 640×480 `box-blur` ran on
**3.77 cores** against the oracle's **8.95** (`cores 640x480`, CPU time ÷ wall time). Bands were pinned at 32 rows,
so 480 rows gave 15 bands and every band paid the halo again. Check the core count before reading the code: the
same operator is 1.20× at 1080p and 0.77× at 640×480 — that is not arithmetic.

**Two protocols can disagree about the same operator.** At 640×480 `grayscale` is 0.91× under `perf`
(same-process, interleaved) and **0.24×** under `cores` (subprocess-isolated, min of 21 rounds). Say which
protocol a number came from, or the number means nothing.

**NativeAOT is verified on both tiers** (`run.sh` checks required operator names before comparing hashes). `run.sh` publishes twice — `-p:IlcInstructionSet=avx2` and the default
SSE2 baseline — and both binaries produce byte-identical PNG/JPEG output **and** byte-identical geometry
output (crop, bicubic/Lanczos3 resize, 16-bit resize, rotate, flip, pad, composite) to the JIT run. The tier
line proves it: the AVX2 publish reports `avx2=True`, the default one `avx2=False`, both `dynamic-code=False`.

Environment notes for reproducing it: the Windows SDK may live on another drive (this machine: `D:\Windows Kits\10`) — the AOT targets find it through the registry, no extra properties needed. `reg.exe` must not be blocked, or SDK discovery silently loses the library path and the link fails on `advapi32.lib`.

## Declaring something done

A milestone or phase is done when its row carries numbers **and they meet the criterion**. A criterion that
turns out unreachable is redefined in the open — the reason recorded — not quietly satisfied by a weaker
measurement. M5 is the precedent: two of its seven criteria are recorded as not met.

**Status never lives in this file.** Milestones are `docs/architecture.md` §11, phases (P0–P6) are §13, and
what is missing or deliberately not done is `docs/known-gaps.md`. A progress table here would be a second copy
of the same facts, and the copy in the file nobody re-reads is the one that goes stale.

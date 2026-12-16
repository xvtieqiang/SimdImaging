# SimdImaging.Lab

English | [简体中文](README.zh-CN.md)

A local web workbench for inspecting `SimdImaging` operators and pipelines interactively: choose an image, choose an operator or a recipe, adjust parameters, and inspect elapsed time, allocation and working-set readings together with the resulting image. Everything runs locally in the process; nothing is uploaded.

The workbench has two views:

| View | Purpose |
|---|---|
| **Single operator** | Run one operator and inspect its timing, allocation and output |
| **Recipe chain** | Run a multi-step `ProcessingPlan` once and inspect total cost, per-step timing and intermediate images |

The recipe view makes two effects visible that single calls cannot: error accumulation across steps and memory use across a chain. Built-in recipes cover film-style grading, monochrome conversion and a watermarked composition.

## Run

```bash
dotnet run -c Release --project samples/SimdImaging.Lab
# then open http://localhost:5000 (or the address printed by the console)
```

The workbench includes three bundled sample photographs and several synthetic test images; you can also drag your own files into the page.

## Sample images

The bundled sample photographs are 720p JPEG files from [Lorem Picsum](https://picsum.photos) (Unsplash License), reproduced with fixed seeds:

| File | Subject | Suggested inspection |
|---|---|---|
| `photo-face.jpg` | Soft-light portrait | Bilateral filter, sharpen, glow |
| `photo-portrait.jpg` | Rainforest boardwalk, dense texture | Gaussian / box / median blur, oil paint |
| `photo-mist.jpg` | Misty landscape, low contrast | Histogram equalisation, CLAHE, tone mapping |

They are demo assets only, not test fixtures. Test fixtures under `tests/` are generated or downloaded by URL + SHA-256 and are not committed. The synthetic test pattern with alpha is computed on demand by `/api/sample`.

To regenerate the demo assets:

```bash
cd samples/SimdImaging.Lab/wwwroot/samples
curl -sL -o photo-face.jpg     "https://picsum.photos/seed/simd3-texture/1280/720"
curl -sL -o photo-portrait.jpg "https://picsum.photos/seed/simd2-portrait/1280/720"
curl -sL -o photo-mist.jpg     "https://picsum.photos/seed/simd3-contrast/1280/720"
```

## Parameters

Color and filter parameters use normalized ranges; defaults are identity values unless noted:

| Operator | Signature | Identity | Typical value |
|---|---|---|---|
| Contrast | `Contrast(gain = 1f)` | 1 | 1.15 |
| Saturation | `Saturation(gain = 1f)` | 1 | 1.2 |
| Vibrance | `Vibrance(lift = 0f)` | 0 | 0.4 |
| Temperature | `Temperature(shift = 0f)` | 0 | ±0.25 |
| Brightness | `Brightness(shift = 0f)` | 0 | ±0.05 |
| Gamma | `Gamma(gamma)` | 1 | 0.9 / 1.1 |
| Levels | `Levels(inputBlack, inputWhite, gamma, outputBlack, outputWhite)` | (0, 1, 1, 0, 1) | see recipes |
| Vignette | `Vignette(radius = 0.75f, darkening = 1f)` | darkening 0 | (0.75, 0.55) |
| Gaussian blur | `GaussianBlur(sigma)` | 0 | 0.6 / 1.5 |
| Sharpen | `GaussianSharpen(gain = 0.5f, sigma = 1f)` | 0 | (0.5, 1.0) |
| Noise | `Noise(amplitude = 0.05f, kind, seed)` | 0 | 0.05 |
| CLAHE | `Clahe(tilesX, tilesY, clipLimit)` | — | (8, 8, 3) |

Color parameters are normalized to 0..1, equivalent to 0..255 in 8-bit terms.

## HTTP API

| Method | Path | Description |
|---|---|---|
| GET | `/api/info` | Runtime, SIMD width, core count and supported capabilities |
| GET | `/api/memory` | Memory composition: working set, managed heap, live bytes after full GC, cache retention; `?compact=true` compacts first |
| GET | `/api/ops` | Operator catalogue with groups, parameter ranges and defaults |
| POST | `/api/open` | Upload an image (`multipart/form-data`); returns id and dimensions |
| POST | `/api/sample` | Generate a deterministic synthetic image for `{width, height}` |
| POST | `/api/run` | Run one operator for `{id, op, params, overlayId?, scale?}` |
| GET | `/api/chains` | Built-in recipes with step names, categories, halos and parameters |
| POST | `/api/chain` | Run a recipe: total time, allocation and per-step timing with intermediate image ids |
| POST | `/api/batch` | Run an operator or recipe over several images with configurable concurrency and optional encoding |
| GET | `/api/source/{id}` / `/api/output/{id}` | Source image / result PNG |

## Timing and memory conventions

The workbench is an inspection tool, not a precision benchmark:

- Timing covers the operator call; decoding and encoding are outside the timed span.
- Allocation is the process-wide delta of `GC.GetTotalAllocatedBytes` across the timed span.
- Working set is a snapshot after the run (`Environment.WorkingSet`), not a peak curve.
- Timings are sampled after warm-up and reported as the fastest sample to reduce thread-local scratch noise. For controlled measurements use the standalone harnesses under `benchmarks/`.

## Build note

The lab is not part of `SimdImaging.slnx`; build it directly with `dotnet run` as shown above.

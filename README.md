# SimdImaging

[![License: Apache-2.0](https://img.shields.io/badge/License-Apache%202.0-blue.svg)](LICENSE)

English | [简体中文](README.zh-CN.md)

High-performance, adaptive **image computing infrastructure** for .NET.

Codecs are provided by [`Sdcb.SimdCodecs`](https://github.com/sdcb/SimdCodecs). SimdImaging does not decode or encode; it owns everything a decoded raster passes through: the external pixel contract (packed, planar, semi-planar, depths, valid bits, colour semantics, ownership and lifetime), representation conversion, the operator core, the execution engine, and resource accounting.

## Design goals

| Area | What SimdImaging provides |
|---|---|
| **Image processing** | Geometry, point operations, filters, compositing, drawing, quantisation and histograms; three working formats (`Rgba8`, `Rgba16`, `Rgba32F`); 16 resampler members over 15 kernels (`Triangle` = `Bilinear`, `CatmullRom` = `Bicubic`) |
| **Computational photography** | Richardson-Lucy deconvolution (Gaussian and motion PSF), denoising (NLM, local Laplacian, bilateral, guided), dehazing, HDR tone mapping and gain maps, multi-frame exposure fusion |
| **Execution engine** | Managed SIMD with no native dependency; row-band execution and fused plans; memory budgeting and estimation; NativeAOT as a build gate |
| **Data fidelity** | End-to-end 16-bit working paths; unclamped HDR in `Rgba32F`; straight-alpha and premultiplied-alpha semantics kept separate; ICC matrix/TRC and RGB-LUT profiles; CIEDE2000 |

**Scope boundaries**: codecs, video codecs, text rendering and GPU backends are outside this library by design.

## Requirements

- .NET 10 (`net10.0`)
- `Sdcb.SimdCodecs` 2.1.x (declared as a NuGet dependency; no source checkout)

## Installation

```bash
dotnet add package SimdImaging --prerelease
```

The current version is `0.1.0-alpha`, so `--prerelease` is required. `SimdImaging.Abstractions` and `SimdImaging.Processing` are installed automatically as dependencies. For production use, pin the version explicitly:

```xml
<PackageReference Include="SimdImaging" Version="0.1.0-alpha" />
```

## Quick start

### Single operation

```csharp
using SimdImaging;
using SimdImaging.Abstractions;

using var photo = Image.Load("photo.jpg"); // 8-bit -> Rgba8, 16-bit -> Rgba16, float -> Rgba32F
using var small = photo.Pipe().Resize(800, 600).ToImage();
Image.Save(small, "out.png");
```

### Operator chains

```csharp
using var edited = photo.Pipe()
    .Crop(rect)
    .Resize(800, 600)
    .Saturation(1.2f)
    .GaussianBlur(1.5f)
    .ToImage();
```

A chain is lazy; `ToImage()` executes it. Consecutive same-size steps run in one row-band pass, so intermediates do not become full-size images. Always dispose results with `using`: the returned image owns pooled memory.

### In-place mutation

```csharp
photo.Mutate(p => p.Resize(800, 600).Saturation(1.2f));
```

### Decoding and encoding options

```csharp
using var quarter = Image.Load(path, new LoadOptions { ScaleDenominator = 4 });
using var upright = Image.Load(path, new LoadOptions { ApplyOrientation = true });
using var tile    = Image.Load(path, new LoadOptions { Region = new PixelRect(x, y, w, h) });
using var capped  = Image.Load(path, new LoadOptions { MaxPixels = 40_000_000 });
using var remote  = await Image.LoadAsync(stream);

Image.Save(img, path, new SaveOptions { JpegQuality = 85 });
Image.Save(img, path, new SaveOptions { WebpLossless = true });
byte[] png = Image.Encode(img, ContainerFormat.Png);
```

Invalid input fails with `InvalidDataException` (or `TryLoad` returns `false`); caller mistakes fail with `ArgumentException` / `NotSupportedException`. There are no silent fallbacks.

### File-to-file pipelines

`ImageTranscode` processes files without loading a whole decoded image:

```csharp
ImageTranscode.From("in.jpg").GaussianBlur(1f).Resize(1600, 900).Save("out.png");

ProcessReport report = ImageTranscode.From("in.jpg")
    .GaussianBlur(1f).Resize(1600, 900)
    .Run("out.png");

using var image = ImageTranscode.From("in.jpg")
    .GaussianBlur(1f).Resize(1600, 900)
    .ToImage();
```

- Without `Region`, the pipeline is row-streaming: decode rows, apply operators and optional resize, then encode rows. Resident memory depends on the window and ring buffers, not on image height.
- Output is byte-identical to `Load -> Pipe()...ToImage() -> Save` when metadata is not carried. Use `TranscodeOptions.PreserveMetadata` when the source metadata must follow the stream.
- Row-local geometry (`Crop`, `Pad`, `FlipHorizontal`, `Resize`) can appear in order in the stream. Operations that need whole rows or random access are handled by the whole-image path.
- Steps that require the whole image (histograms, quantisation, CLAHE, mirror/wrap convolution) are refused or materialised explicitly; `report.Refusal` states why.

### Regions and large TIFF files

```csharp
using var thumb = ImageTranscode.From("huge.tif").Region(rect).GaussianBlur(1f).Resize(480, 320).ToImage();
RegionCapabilities caps = Image.DescribeRegion("huge.tif");
```

Only intersecting strips/tiles are decoded. The result matches the whole-image crop (and optional resize) byte for byte, including halo boundaries. Unsupported layouts and plans that require whole-image operators are rejected with an explicit message.

## Working formats and operators

- **Working formats**: `Rgba8`, `Rgba16`, `Rgba32F`. Layout conversion happens once at the boundary through `Sdcb.SimdCodecs`.
- **Geometry**: Crop, Pad, Flip, Rotate, Transpose, Resize, Affine, Perspective, Seam Carving and related canvas operations.
- **Point operations**: Brightness, Contrast, Saturation, Vibrance, Grayscale, Invert, Gamma, Threshold, Posterize, Levels, ColorMatrix, HueRotate, Sepia, Temperature, Tint, ColorBalance, ChannelSwap, BlackWhite, Curves, Normalize, Opacity, Clamp.
- **Filters**: Gaussian, Box, Median, Sobel, Prewitt, Scharr, morphology, bilateral, convolution, emboss, sharpen, motion blur, bokeh, vignette, glow, dither, oil paint, guided filter, non-local means and deconvolution.
- **Compositing and drawing**: Porter-Duff modes, blend modes, fills, lines, rectangles, ellipses, polygons, paths, gradients, clipping, masks and watermarks.
- **Colour and HDR**: ICC profiles, colour-space conversion, CIEDE2000, tone mapping, gain maps and Ultra HDR read/write.
- **Quantisation and analysis**: median cut, Wu, WebSafe, palette mapping, dithering, histograms, equalisation, CLAHE, distance transform and channel statistics.
- **File and memory tools**: `ImageTranscode`, `Image.DescribeRegion`, `Image.ProcessTiles`, `MemoryBudget`, `MemoryEstimator` and `WorkspaceManager`.

The complete operator catalogue and semantics are in [docs/operators.md](docs/operators.md).

## Performance and memory

Measured on an AMD Ryzen 7 7735H (16 logical processors), Windows 10.0.19045, .NET 10.0.14, AVX2, with `Rgba8` input and warm steady-state calls. Numbers are machine- and load-dependent; they describe this implementation only.

| Operation (1920×1080 `Rgba8`) | Steady-state time |
|---|---:|
| Gaussian blur, σ = 3 | ≈7.5–7.9 ms |
| Box blur, radius 3 | ≈2.6–2.7 ms |
| Bicubic resize to 960×540 | ≈1.4–1.5 ms |
| Invert → Brightness chain | ≈1.2–1.4 ms |
| Gaussian → Box chain | ≈10.5–11.4 ms |
| Gaussian → Bicubic half → Box chain | ≈9.7–10.2 ms |

Memory characteristics:

- Working buffers are pooled (`ArrayPixelPool`), with an idle retention limit and exact-size buckets for large requests.
- Fused row bands avoid materialising intermediates. Across 36 random chains at 3840×2160, total managed allocation after warm-up was about **0.90 MiB** (about 26 KiB per chain), and per-thread scratch is bounded by a 64 MiB idle budget (32 MiB per buffer).
- Fresh-process peak working-set increments for 36 random chains, measured with the result still alive, were about **17 MiB** at 1920×1080 and **42 MiB** at 3840×2160, with a weight-table cache capped at 8 MiB.
- `MemoryEstimator.Estimate` predicts the working-set peak, and `WorkspaceManager` can reserve or cap it per call.

These numbers were collected from the repository's standalone benchmark harnesses; see [docs/measurements.md](docs/measurements.md) for protocols and the full engineering record.

## Verification

```bash
dotnet build SimdImaging.slnx -c Release
dotnet test  SimdImaging.slnx -c Release
bash tests/SimdImaging.AotSmoke/run.sh
```

The repository gates include:

- Release builds with zero warnings.
- Byte-identical output across AVX2, Vector128 and scalar SIMD tiers.
- Byte-identical output between JIT and NativeAOT builds (AVX2 and baseline x64).
- A locked public-API snapshot in [`docs/public-api.txt`](docs/public-api.txt), checked by `PublicApiTests`.
- Allocation, memory-budget and streaming equivalence tests.

CI runs `bash benchmarks/gates.sh --aot` on every push to `main` and every pull request, and `bash benchmarks/simd-tiers.sh` nightly and on manual dispatch.

## Status and versioning

The packages are pre-1.0 (`0.1.0-alpha`). While the major version is 0, minor releases may contain breaking changes; the public-API snapshot is the authoritative contract. The engine is under active development; every change must pass the repository gates: zero warnings, the full test suite, the public-API snapshot and NativeAOT byte identity.

## Repository layout

```text
docs/                        public contracts, operator catalogue and engineering records
src/
  SimdImaging.Abstractions/  working formats, pools, buffers, pixel views, contracts and options
  SimdImaging.Processing/    operators, plans, row chains and execution engine
  SimdImaging/               Image / ImageFrame / Load / Save / Encode / transcode entry points
tests/
  SimdImaging.Tests/         unit, property, contract, memory and cross-tier tests
  SimdImaging.AotSmoke/      NativeAOT and JIT byte identity (not in SimdImaging.slnx)
benchmarks/                  standalone benchmark and verification harnesses
```

`SimdImaging` is the processing layer that works with `Sdcb.SimdCodecs`; it is not part of the SimdCodecs project and is not authored by its maintainers.

## Documentation

- [docs/operators.md](docs/operators.md) — operator catalogue and semantics
- [docs/contracts.md](docs/contracts.md) — external contracts and their test anchors
- [docs/migration-from-imagesharp.md](docs/migration-from-imagesharp.md) — what changes when moving from ImageSharp
- [docs/public-api.txt](docs/public-api.txt) — public API snapshot
- Engineering records (design notes, measurements, known gaps and scheduling analyses) are maintained under `docs/` for contributors.

## License

Apache License 2.0. See [LICENSE](LICENSE) and [NOTICE](NOTICE).

Third-party dependencies retain their own licenses. `Sdcb.SimdCodecs` and `Sdcb.SimdCodecs.Abstractions` are distributed under the MIT license; this repository references them as NuGet packages and does not copy their source or license text.

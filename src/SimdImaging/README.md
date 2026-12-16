# SimdImaging

English | [简体中文](README.zh-CN.md)

Managed .NET image processing layer. Codecs are provided by [Sdcb.SimdCodecs](https://github.com/sdcb/SimdCodecs); this package handles everything between decoding and encoding.

Pure managed code, no native dependency, and NativeAOT is a first-class build target. Output is byte-identical across AVX2, Vector128 and scalar SIMD tiers.

## Installation

```bash
dotnet add package SimdImaging --prerelease
```

`--prerelease` is required because the current version (`0.1.0-alpha`) is prerelease. The target framework is `net10.0`. `SimdImaging.Abstractions` and `SimdImaging.Processing` are installed as dependencies.

For repeatable builds, pin the version in `PackageReference`:

```xml
<PackageReference Include="SimdImaging" Version="0.1.0-alpha" />
```

## Usage

```csharp
using SimdImaging;

using var photo = Image.Load("photo.jpg"); // 8-bit -> Rgba8, 16-bit -> Rgba16, float -> Rgba32F
using var small = photo.Pipe().Resize(800, 600).ToImage();
Image.Save(small, "out.png");
```

Operator chains are lazy and execute when materialised. Consecutive same-size steps run in a single row-band pass, keeping intermediates out of full-size buffers.

```csharp
using var edited = photo.Pipe()
    .Crop(rect)
    .Resize(800, 600)
    .Saturation(1.2f)
    .GaussianBlur(1.5f)
    .ToImage();
```

Results own pooled pixel buffers and must be disposed. For in-place mutation use `photo.Mutate(p => p.Resize(800, 600).Saturation(1.2f));`.

File-to-file pipelines avoid loading a whole decoded image:

```csharp
ImageTranscode.From("in.jpg").GaussianBlur(1f).Resize(1600, 900).Save("out.png");
```

## Features

- **Geometry**: Crop, Pad, Flip, Rotate, Transpose, Resize, Affine, Perspective, Seam Carving and canvas operations.
- **Point operations**: Brightness, Contrast, Saturation, Vibrance, Grayscale, Invert, Gamma, Threshold, Posterize, Levels, ColorMatrix, HueRotate, Sepia, Temperature, Tint, ColorBalance, ChannelSwap, BlackWhite, Curves, Normalize, Opacity, Clamp.
- **Filters**: Gaussian, Box, Median, Sobel, Prewitt, Scharr, morphology, bilateral, convolution, emboss, sharpen, motion blur, bokeh, vignette, glow, dither, oil paint, guided filter, non-local means and deconvolution.
- **Compositing and drawing**: Porter-Duff modes, blend modes, fills, lines, rectangles, ellipses, polygons, paths, gradients, clipping, masks and watermarks.
- **Colour and HDR**: ICC profiles, colour-space conversion, CIEDE2000, tone mapping, gain maps and Ultra HDR read/write.
- **Quantisation and analysis**: median cut, Wu, WebSafe, palette mapping, dithering, histograms, equalisation, CLAHE, distance transform and channel statistics.
- **File and memory tools**: `ImageTranscode`, `Image.DescribeRegion`, `Image.ProcessTiles`, `MemoryBudget`, `MemoryEstimator` and `WorkspaceManager`.

## Performance and memory

SimdImaging uses pooled buffers and row-band execution to keep steady-state allocation and resident memory bounded. On an AMD Ryzen 7 7735H (16 logical processors), Windows 10, .NET 10, AVX2, warm `Rgba8` 1920×1080 calls measured roughly:

- Gaussian blur (σ = 3): 7.5–7.9 ms
- Box blur (radius 3): 2.6–2.7 ms
- Bicubic resize to 960×540: 1.4–1.5 ms
- Invert → Brightness: 1.2–1.4 ms

Across 36 random chains at 3840×2160, total managed allocation after warm-up was about 0.90 MiB. Timings depend on the machine and system load.

## Version

`0.1.0-alpha`. No stable release yet; minor versions may contain breaking changes. The public contract is tracked in `docs/public-api.txt` in the repository.

## License

Apache-2.0.

# SimdImaging.Processing

English | [简体中文](README.zh-CN.md)

Operator layer for `SimdImaging`: geometry, point operations, filters, compositing, colour management, quantisation and analysis.

**Usually installed indirectly.** It is brought in automatically by `SimdImaging`. Reference it directly only when you need to call operators on `PixelView` / `WorkingBuffer` without going through the `Image` facade:

```bash
dotnet add package SimdImaging.Processing --prerelease
```

`--prerelease` is required because `0.1.0-alpha` is prerelease.

## Contents

Operators take a `PixelView` and return a `WorkingBuffer`. They do not depend on files or codecs.

| Group | Examples |
|---|---|
| Geometry | `Canvas.Resize`, `Transforms.Rotate`, `Mapping.Perspective`, `SeamCarving` |
| Point operations | `PointOps.Brightness` / `Contrast` / `Saturation` / `Gamma` / `Threshold` / `Levels` / `ColorMatrix` |
| Filters | `FilterOps.GaussianBlur` / `BoxBlur` / `Median` / `Sobel` / `Prewitt` / `Scharr` / `Bilateral` / `MotionBlur` / `BokehBlur` |
| Morphology | `FilterOps.Erode3x3` / `Dilate3x3` / `Open3x3` / `Close3x3` |
| Computational photography | `NonLocalMeansOps`, `LocalLaplacian`, `RichardsonLucyOps`, `DehazeOps`, `ExposureFusionOps` |
| Colour | `IccTransform`, `ColorDifference` (CIEDE2000), `ToneMap` |
| Quantisation | `WuQuantizer` / `OctreeQuantizer` / `PaletteQuantizer` |
| Histograms | `HistogramOps.Equalize` / `Clahe` / `ChannelStatistics`, `DistanceTransformOps` |

Execution model: `ProcessingPlan` merges consecutive same-size steps into a row-band pass and executes fused segments through the window-based row chain. Fused output is byte-identical to step-by-step execution.

## Dependencies

Depends on `SimdImaging.Abstractions` only. It does not reference the `SimdImaging` facade.

## Version

`0.1.0-alpha`, released in lockstep with `SimdImaging` and `SimdImaging.Abstractions`.

## License

Apache-2.0.

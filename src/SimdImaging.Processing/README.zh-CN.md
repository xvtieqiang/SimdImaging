# SimdImaging.Processing

[English](README.md) | 简体中文

`SimdImaging` 的算子层：几何、点算子、滤波、合成、色彩管理、量化与分析。

**通常无需单独安装**，引用 `SimdImaging` 时会自动带上。只有需要在 `PixelView` / `WorkingBuffer` 上直接调用算子、不经过 `Image` 门面时，才直接引用本包：

```bash
dotnet add package SimdImaging.Processing --prerelease
```

`--prerelease` 是必需的：`0.1.0-alpha` 为预发布版。

## 内容

算子接收 `PixelView`，返回 `WorkingBuffer`，不依赖文件与编解码。

| 分组 | 示例 |
|---|---|
| 几何 | `Canvas.Resize`、`Transforms.Rotate`、`Mapping.Perspective`、`SeamCarving` |
| 点算子 | `PointOps.Brightness` / `Contrast` / `Saturation` / `Gamma` / `Threshold` / `Levels` / `ColorMatrix` |
| 滤波 | `FilterOps.GaussianBlur` / `BoxBlur` / `Median` / `Sobel` / `Prewitt` / `Scharr` / `Bilateral` / `MotionBlur` / `BokehBlur` |
| 形态学 | `FilterOps.Erode3x3` / `Dilate3x3` / `Open3x3` / `Close3x3` |
| 计算摄影 | `NonLocalMeansOps`、`LocalLaplacian`、`RichardsonLucyOps`、`DehazeOps`、`ExposureFusionOps` |
| 色彩 | `IccTransform`、`ColorDifference`（CIEDE2000）、`ToneMap` |
| 量化 | `WuQuantizer` / `OctreeQuantizer` / `PaletteQuantizer` |
| 直方图 | `HistogramOps.Equalize` / `Clahe` / `ChannelStatistics`、`DistanceTransformOps` |

执行模型：`ProcessingPlan` 将连续的同尺寸步骤合并为一遍行带，融合段通过窗口行链执行；融合输出与逐步执行逐字节相同。

## 依赖

只依赖 `SimdImaging.Abstractions`，不引用 `SimdImaging` 门面。

## 版本

`0.1.0-alpha`，与 `SimdImaging` 及 `SimdImaging.Abstractions` 同步发布。

## 许可

Apache-2.0。

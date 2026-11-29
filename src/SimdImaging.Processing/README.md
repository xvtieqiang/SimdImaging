# SimdImaging.Processing

`SimdImaging` 的算子层：几何变换、点算子、滤波、合成、色彩管理与量化。

**通常不需要单独安装**——引用 `SimdImaging` 时会自动带上。只有在你需要直接调用算子、不经过 `Image` / `Pipe()` 门面时（例如自己管理缓冲、或在其他管线里复用算子），才直接引用本包：

```bash
dotnet add package SimdImaging.Processing --prerelease
```

`--prerelease` 必需：`0.1.0-alpha` 是预发布版，NuGet 默认不解析。

## 内容

算子接收 `PixelView`，返回 `WorkingBuffer`，不感知文件与编解码。

| 分组 | 示例 |
|---|---|
| 几何 | `FilterOps.GaussianBlur`、`Canvas.Resize`、`Transforms.Rotate`、`Mapping.Perspective`、`SeamCarving` |
| 点算子 | `PointOps.Brightness` / `Contrast` / `Saturation` / `Gamma` / `Threshold` / `Levels` / `ColorMatrix` |
| 滤波 | `FilterOps.BoxBlur` / `Median` / `Sobel` / `Prewitt` / `Scharr` / `Bilateral` / `MotionBlur` / `BokehBlur` |
| 形态学 | `FilterOps.Erode3x3` / `Dilate3x3` / `Open3x3` / `Close3x3` |
| 高级摄影 | `NonLocalMeansOps`、`LocalLaplacian`、`RichardsonLucyOps`、`DehazeOps`、`ExposureFusionOps` |
| 色彩 | `IccTransform`、`ColorDifference`（CIEDE2000）、`ToneMap` |
| 量化 | `WuQuantizer` / `OctreeQuantizer` / `PaletteQuantizer` |
| 直方图 | `HistogramOps.Equalize` / `Clahe` / `ChannelStatistics`、`DistanceTransformOps` |

执行模型：`ProcessingPlan` 把连续的同尺寸步骤压成一遍行带，`FusedExecutor` 按窗口递归执行，输出与逐步调用逐字节相同。

## 依赖

`SimdImaging.Abstractions`。不引用 `SimdImaging` 门面——依赖方向单向。

## 版本

`0.1.0-alpha`，与 `SimdImaging` 及 `SimdImaging.Abstractions` 同步发布。

## 许可

Apache-2.0。

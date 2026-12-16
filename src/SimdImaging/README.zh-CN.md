# SimdImaging

[English](README.md) | 简体中文

托管 .NET 图像处理层。底层编解码由 [Sdcb.SimdCodecs](https://github.com/sdcb/SimdCodecs) 承担，本包只处理**解码之后、编码之前**的像素工作。

纯托管、零原生依赖、NativeAOT 一等公民。AVX2、Vector128 与标量三档 SIMD 输出逐字节一致。

## 安装

```bash
dotnet add package SimdImaging --prerelease
```

`--prerelease` 是必需的：当前版本 `0.1.0-alpha` 为预发布版。目标框架为 `net10.0`，`SimdImaging.Abstractions` 与 `SimdImaging.Processing` 会作为依赖自动安装。

如需可重复构建，建议在 `PackageReference` 中显式锁定版本：

```xml
<PackageReference Include="SimdImaging" Version="0.1.0-alpha" />
```

## 用法

```csharp
using SimdImaging;

using var photo = Image.Load("photo.jpg"); // 8 位 -> Rgba8，16 位 -> Rgba16，float -> Rgba32F
using var small = photo.Pipe().Resize(800, 600).ToImage();
Image.Save(small, "out.png");
```

算子链是惰性的，在物化时执行。连续的同尺寸步骤在一遍行带内完成，避免把中间结果写成整图缓冲。

```csharp
using var edited = photo.Pipe()
    .Crop(rect)
    .Resize(800, 600)
    .Saturation(1.2f)
    .GaussianBlur(1.5f)
    .ToImage();
```

结果图持有池化像素缓冲，必须释放。需要原地修改时使用 `photo.Mutate(p => p.Resize(800, 600).Saturation(1.2f));`。

文件进、文件出且不整图载入：

```csharp
ImageTranscode.From("in.jpg").GaussianBlur(1f).Resize(1600, 900).Save("out.png");
```

## 功能

- **几何**：Crop、Pad、Flip、Rotate、Transpose、Resize、Affine、Perspective、Seam Carving 与画布操作。
- **点算子**：Brightness、Contrast、Saturation、Vibrance、Grayscale、Invert、Gamma、Threshold、Posterize、Levels、ColorMatrix、HueRotate、Sepia、Temperature、Tint、ColorBalance、ChannelSwap、BlackWhite、Curves、Normalize、Opacity、Clamp。
- **滤波**：Gaussian、Box、Median、Sobel、Prewitt、Scharr、形态学、双边、卷积、浮雕、锐化、运动模糊、散景、暗角、辉光、抖动、油画、导向滤波、非局部均值与反卷积。
- **合成与绘制**：Porter-Duff 模式、混合模式、填充、直线、矩形、椭圆、多边形、路径、渐变、裁剪、蒙版与水印。
- **色彩与 HDR**：ICC profile、色彩空间转换、CIEDE2000、色调映射、增益图与 Ultra HDR 读写。
- **量化与分析**：中位切分、Wu、WebSafe、调色板映射、抖动、直方图、均衡、CLAHE、距离变换与通道统计。
- **文件与内存工具**：`ImageTranscode`、`Image.DescribeRegion`、`Image.ProcessTiles`、`MemoryBudget`、`MemoryEstimator` 与 `WorkspaceManager`。

## 时间与内存

SimdImaging 使用池化缓冲与行带执行，使稳态分配与常驻内存保持有界。在 AMD Ryzen 7 7735H（16 逻辑处理器）、Windows 10、.NET 10、AVX2 环境下，热稳态 `Rgba8` 1920×1080 调用的大致读数：

- Gaussian 模糊（σ = 3）：7.5–7.9 ms
- Box 模糊（半径 3）：2.6–2.7 ms
- Bicubic 缩放到 960×540：1.4–1.5 ms
- Invert → Brightness：1.2–1.4 ms

在 3840×2160 的 36 条随机链上，预热后的累积托管分配约 0.90 MiB。耗时随机器与系统负载变化。

## 版本

`0.1.0-alpha`。尚无稳定版；minor 版本可能包含破坏性变更。公开契约以仓库中的 `docs/public-api.txt` 快照为准。

## 许可

Apache-2.0。

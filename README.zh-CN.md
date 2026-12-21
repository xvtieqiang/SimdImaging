# SimdImaging

[![License: Apache-2.0](https://img.shields.io/badge/License-Apache%202.0-blue.svg)](LICENSE)

[English](README.md) | 简体中文

面向 .NET 的高性能、自适应**图像计算基础设施**。

底层编解码由 [`Sdcb.SimdCodecs`](https://github.com/sdcb/SimdCodecs) 承担。SimdImaging 不解码、不编码，负责一个已解码栅格所经过的其余全部：外部像素契约（packed、planar、semi-planar、位深、有效位、色彩语义、所有权与生命周期）、表示转换、算子核心、执行引擎与资源核算。

## 设计目标

| 方向 | SimdImaging 的职责 |
|---|---|
| **图像处理** | 几何、点算子、滤波、合成、绘制、量化与直方图；三个工作格式（`Rgba8`、`Rgba16`、`Rgba32F`）；16 个重采样器成员、15 个核（`Triangle` = `Bilinear`，`CatmullRom` = `Bicubic`） |
| **计算摄影** | Richardson-Lucy 反卷积（高斯与运动 PSF）、去噪（NLM、局部拉普拉斯、双边、导向）、去雾、HDR 色调映射与增益图、多帧曝光融合 |
| **执行引擎** | 纯托管 SIMD，无原生依赖；行带执行与计划融合；内存预算与预估；NativeAOT 为构建门禁 |
| **数据保真** | 全链路 16 位工作路径；`Rgba32F` 的 HDR 值不钳位；直通 alpha 与预乘 alpha 语义分离；ICC matrix/TRC 与 RGB LUT profile；CIEDE2000 |

**范围边界**：编解码、视频编解码、文字排版与 GPU 后端按设计不属于本库。

## 环境要求

- .NET 10（`net10.0`）
- `Sdcb.SimdCodecs` 2.1.x（NuGet 依赖，不接受源码检出）

## 安装

```bash
dotnet add package SimdImaging --prerelease
```

当前版本 `0.1.0-alpha` 是预发布版，因此需要 `--prerelease`。`SimdImaging.Abstractions` 与 `SimdImaging.Processing` 会作为依赖自动安装。生产环境建议显式锁定版本：

```xml
<PackageReference Include="SimdImaging" Version="0.1.0-alpha" />
```

## 快速开始

### 单个算子

```csharp
using SimdImaging;
using SimdImaging.Abstractions;

using var photo = Image.Load("photo.jpg"); // 8 位 -> Rgba8，16 位 -> Rgba16，float -> Rgba32F
using var small = photo.Pipe().Resize(800, 600).ToImage();
Image.Save(small, "out.png");
```

### 算子链

```csharp
using var edited = photo.Pipe()
    .Crop(rect)
    .Resize(800, 600)
    .Saturation(1.2f)
    .GaussianBlur(1.5f)
    .ToImage();
```

链是惰性的；`ToImage()` 触发执行。连续的同尺寸步骤在一遍行带内完成，中间结果不会成为整图缓冲。结果图持有池化内存，始终使用 `using` 释放。

### 原地修改

```csharp
photo.Mutate(p => p.Resize(800, 600).Saturation(1.2f));
```

### 解码与编码选项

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

无效输入抛出 `InvalidDataException`（或 `TryLoad` 返回 `false`）；调用方参数错误抛出 `ArgumentException` / `NotSupportedException`。没有静默降级。

### 文件级流水线

`ImageTranscode` 处理文件时不要求整图驻留：

```csharp
ImageTranscode.From("in.jpg").GaussianBlur(1f).Resize(1600, 900).Save("out.png");

ProcessReport report = ImageTranscode.From("in.jpg")
    .GaussianBlur(1f).Resize(1600, 900)
    .Run("out.png");

using var image = ImageTranscode.From("in.jpg")
    .GaussianBlur(1f).Resize(1600, 900)
    .ToImage();
```

- 不带 `Region` 时全程行流式：读行、执行算子与可选缩放、再写行。常驻内存取决于窗口与环形缓冲，不随图片高度增长。
- 在源文件元数据未携带时，输出与 `Load -> Pipe()...ToImage() -> Save` 逐字节相同。需要元数据随流时使用 `TranscodeOptions.PreserveMetadata`。
- 行局部几何（`Crop`、`Pad`、`FlipHorizontal`、`Resize`）可按顺序出现在流式链中；需要整行重排或随机访问的步骤走整图路径。
- 需要整图的算子（直方图、量化、CLAHE、Mirror/Wrap 卷积）会被明确拒绝或物化执行，`report.Refusal` 给出原因。

### 区域与超大 TIFF

```csharp
using var thumb = ImageTranscode.From("huge.tif").Region(rect).GaussianBlur(1f).Resize(480, 320).ToImage();
RegionCapabilities caps = Image.DescribeRegion("huge.tif");
```

只解码与目标矩形相交的 strip/tile。结果与整图裁剪（及可选缩放）逐字节相同，包括 halo 边界。不支持的布局或需要整图算子的计划会被明确拒绝。

## 工作格式与算子

- **工作格式**：`Rgba8`、`Rgba16`、`Rgba32F`。布局转换只在边界发生一次，由 `Sdcb.SimdCodecs` 完成。
- **几何**：Crop、Pad、Flip、Rotate、Transpose、Resize、Affine、Perspective、Seam Carving 与画布操作。
- **点算子**：Brightness、Contrast、Saturation、Vibrance、Grayscale、Invert、Gamma、Threshold、Posterize、Levels、ColorMatrix、HueRotate、Sepia、Temperature、Tint、ColorBalance、ChannelSwap、BlackWhite、Curves、Normalize、Opacity、Clamp。
- **滤波**：Gaussian、Box、Median、Sobel、Prewitt、Scharr、形态学、双边、卷积、浮雕、锐化、运动模糊、散景、暗角、辉光、抖动、油画、导向滤波、非局部均值与反卷积。
- **合成与绘制**：Porter-Duff 模式、混合模式、填充、直线、矩形、椭圆、多边形、路径、渐变、裁剪、蒙版与水印。
- **色彩与 HDR**：ICC profile、色彩空间转换、CIEDE2000、色调映射、增益图与 Ultra HDR 读写。
- **量化与分析**：中位切分、Wu、WebSafe、调色板映射、抖动、直方图、均衡、CLAHE、距离变换与通道统计。
- **文件与内存工具**：`ImageTranscode`、`Image.DescribeRegion`、`Image.ProcessTiles`、`MemoryBudget`、`MemoryEstimator` 与 `WorkspaceManager`。

完整算子清单与语义见 [docs/operators.md](docs/operators.md)。

## 时间与内存

测量环境：AMD Ryzen 7 7735H（16 逻辑处理器）、Windows 10.0.19045、.NET 10.0.14、AVX2；输入为 `Rgba8`，调用处于热稳态。数字随机器与系统负载变化，仅描述本实现自身读数。

| 操作（1920×1080 `Rgba8`） | 热稳态耗时 |
|---|---:|
| Gaussian 模糊，σ = 3 | ≈7.5–7.9 ms |
| Box 模糊，半径 3 | ≈2.6–2.7 ms |
| Bicubic 缩放到 960×540 | ≈1.4–1.5 ms |
| Invert → Brightness 链 | ≈1.2–1.4 ms |
| Gaussian → Box 链 | ≈10.5–11.4 ms |
| Gaussian → Bicubic 缩半 → Box 链 | ≈9.7–10.2 ms |

内存特征：

- 像素缓冲使用池化分配（`ArrayPixelPool`），带空闲保留上限，并为大请求提供精确尺寸桶。
- 融合行带避免物化中间整图。在 3840×2160 的 36 条随机链上，预热后的累积托管分配约 **0.90 MiB**（平均每链约 26 KiB）；每线程 scratch 空闲预算上限 64 MiB（单块上限 32 MiB）。
- 在结果仍存活时测量 36 条随机链的全新进程峰值工作集增量，1920×1080 中位约 **17 MiB**，3840×2160 中位约 **42 MiB**；权重表缓存上限 8 MiB。
- `MemoryEstimator.Estimate` 预估峰值，`WorkspaceManager` 可按调用预留或限制工作集。

上述读数来自仓库中的独立基准工具；完整口径与工程记录见 [docs/measurements.md](docs/measurements.md)。

## 验证

```bash
dotnet build SimdImaging.slnx -c Release
dotnet test  SimdImaging.slnx -c Release
bash tests/SimdImaging.AotSmoke/run.sh
```

仓库门禁包括：

- Release 构建零警告。
- AVX2、Vector128 与标量 SIMD 三档输出逐字节一致。
- JIT 与 NativeAOT（AVX2 与默认 x64）输出逐字节一致。
- 公开 API 快照 [`docs/public-api.txt`](docs/public-api.txt) 锁定，由 `PublicApiTests` 校验。
- 分配、内存预算与流式等价性测试。

CI 在每次推送到 `main` 与每个拉取请求上运行 `bash benchmarks/gates.sh --aot`，并在每日定时与手动触发时运行 `bash benchmarks/simd-tiers.sh`。

## 状态与版本

当前包为 pre-1.0（`0.1.0-alpha`）。主版本为 0 期间，minor 版本可能包含破坏性变更；公开 API 快照是权威契约。引擎持续演进，所有改动都必须通过仓库门禁：零警告、全量测试、公开 API 快照与 NativeAOT 逐字节一致。

## 仓库结构

```text
docs/                        公开契约、算子清单与工程记录
src/
  SimdImaging.Abstractions/  工作格式、池、缓冲、像素视图、契约与选项
  SimdImaging.Processing/    算子、计划、行链与执行引擎
  SimdImaging/               Image / ImageFrame / Load / Save / Encode / 转码入口
tests/
  SimdImaging.Tests/         单元、属性、契约、内存与跨档位测试
  SimdImaging.AotSmoke/      NativeAOT 与 JIT 逐字节比对（不在 SimdImaging.slnx 内）
benchmarks/                  独立基准与验证工具
```

`SimdImaging` 是与 `Sdcb.SimdCodecs` 配合的处理层，不属于 SimdCodecs 项目，也不由其作者维护。

## 文档

- [docs/operators.md](docs/operators.md) — 算子清单与语义
- [docs/contracts.md](docs/contracts.md) — 对外契约及其测试锚点
- [docs/migration-from-imagesharp.md](docs/migration-from-imagesharp.md) — 从 ImageSharp 迁移要改什么
- [docs/public-api.txt](docs/public-api.txt) — 公开 API 快照
- 设计说明、测量记录、已知缺口与调度分析等工程记录保存在 `docs/` 下，供贡献者查阅。

## 许可

Apache License 2.0。见 [LICENSE](LICENSE) 与 [NOTICE](NOTICE)。

第三方依赖保留各自许可。`Sdcb.SimdCodecs` 与 `Sdcb.SimdCodecs.Abstractions` 按 MIT 许可分发；本仓库只以 NuGet 包形式引用，不复制其源码或许可文本。

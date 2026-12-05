# SimdImaging

[![License: Apache-2.0](https://img.shields.io/badge/License-Apache%202.0-blue.svg)](LICENSE)

面向 .NET 的高性能、自适应**图像计算基础设施**。底层编解码全部由 [`Sdcb.SimdCodecs`](https://github.com/sdcb/SimdCodecs) 承担：本库不解码、不编码，负责一个已解码栅格所经过的其余全部——外部像素契约（packed / planar / semi-planar、位深、有效位、色彩语义、所有权与生命周期）、表示转换、算子核心、执行引擎与资源核算。

依赖：`Sdcb.SimdCodecs`（解码 / 编码 / 容器 / 元数据 / 像素布局转换）。

目标：数据从任何来源进来都能被准确接入、在不需要转换时不被转换、处理完能被可预测地释放。**ImageSharp 4.1.3 是对照基线，不是目标**——对有对应实现的算子，对齐是底线；存在的理由是没有对应实现的那部分：不持有 codec、NativeAOT 是构建门禁、跨 SIMD 档逐字节一致、常驻内存有上界。

## 定位

**高性能 .NET 图像计算基础设施。** 四个方向建立竞争力：

| 方向 | 内容 |
|---|---|
| **基础图像处理** | 几何、点算子、滤波、合成、绘制、量化、直方图；三个工作格式、**16 个重采样器**（15 个独立核，`Triangle`≡`Bilinear`、`CatmullRom`≡`Bicubic`）；算子清单见 [`docs/operators.md`](docs/operators.md) |
| **高级计算摄影** | 去模糊（Richardson-Lucy 高斯/运动 PSF）、去噪（NLM / 局部拉普拉斯 / 双边 / 导向）、去雾（暗通道先验）、HDR（5 种色调映射 + 增益图 + Ultra HDR 读写）、多帧曝光融合（Laplacian 金字塔混合）；频域处理不做，理由见 [`docs/known-gaps.md`](docs/known-gaps.md) |
| **计算架构** | 纯托管 SIMD 零原生依赖；`ProcessingPlan` 分段融合；`MemoryBudget` + `MemoryEstimator`；NativeAOT 作为构建门禁 |
| **图像数据保真** | 全链路 Rgba16 不塌 8 位；Rgba32F 的 HDR>1 不钳位；直通 alpha 与预乘语义分离；ICC matrix/TRC 与 RGB LUT 型 profile + CIEDE2000 |

**职责边界**：不负责编解码、视频编解码、文字排版、GPU 后端——这些是划出去的部分，不是待办。逐条原因见
[`docs/architecture.md`](docs/architecture.md) §1.2。

## 性能

21 项算子端到端对拍 ImageSharp 4.1.3（同进程交错计时，取稳态中位）：

| 尺寸 | 总加速比 | 领先 / 持平 / 落后 |
|---|---|---|
| 640×360 | 1.78× | 15 / 2 / 4 |
| 1920×1080 | **2.42×** | 21 / 0 / 0 |
| 3840×2160 | 2.11× | 21 / 0 / 0 |
| 7680×4320 | 1.91× | 18 / 1 / 2 |

**中间尺寸没有落后项，21 项全领先。** 落后集中在两端：小图上 `crop` / `grayscale` / `saturation` 略慢
（固定开销占比高），8K 上 `box-blur` 略慢（带宽主导）。`sharpen` 两端都落后（0.87× / 0.63×），是已知待修项。
逐项数字与判定口径见 [`docs/measurements.md`](docs/measurements.md)（2026-12-04 读数）。

内存：Resize 走行带执行，4K→1080p 分配 16 MB 预算下 **17 MB**，输出与整图路径逐字节相同。

## 状态

**里程碑 M0–M18 全部收口**（M15 于 2026-11-29 关闭），逐行判定见 [`docs/architecture.md`](docs/architecture.md) §11——
其中 M2 的「点算子融合后分配 = 0」与 M5 的两条判据记录为**未达标**，不是悄悄改成达标。

**当前阶段：P0 / P1 / P2 / P3 / P5 已完成，引擎冻结；P4 进行中（入口保留原生表示，布局无关的几何在 surface 上完成，表示由编译器决定），P6 不做。** 阶段划分与逐项验收见
[`docs/architecture.md`](docs/architecture.md) §13 与 [`docs/known-gaps.md`](docs/known-gaps.md)。冻结的含义是
不新增算子、不新增执行策略、不重构规划器；修正确性问题、更新过期陈述、补测量覆盖不在冻结范围。

**已可用：**

- **入口**：`Image.Load / Save / Encode`、`Image.Mutate`（原地链式）、`Image.Pipe`（返回新图的链）、三个工作格式、池化缓冲
- **几何**：Crop / Pad / Flip / Rotate 90·180·任意角 / Resize（16 种采样器）/ Affine / Perspective / 接缝裁剪
- **点算子**：Brightness / Contrast / Saturation / Vibrance / Grayscale / Invert / Gamma / Threshold / Posterize / Levels / ColorMatrix / HueRotate / Sepia / Temperature / Tint / ColorBalance / ChannelSwap / BlackWhite / Curves / Normalize / Opacity / Clamp
- **滤波**：Gaussian / Box / Median / Sobel / Prewitt / Scharr / 形态学 3×3 / 开闭运算 / 双边 / 卷积 / 浮雕 / 锐化 / 运动模糊 / 散景 / 渐变 / 贴图 / 水印
- **合成与绘制**：Porter-Duff 12 式 + 18 种混合模式、填充 / 清空 / 矩形描边 / Bresenham 直线 / 椭圆与多边形填充、预乘与反预乘
- **高级摄影**：非局部均值、局部拉普拉斯、Richardson-Lucy 反卷积（高斯 / 运动 PSF）、去雾、多帧曝光融合
- **色彩与 HDR**：ICC matrix/TRC 与 RGB LUT 型 profile、CIEDE2000、五种色调映射、增益图（`GainMappedImage`）、Ultra HDR 读写
- **量化与分析**：中位切分 / Wu / WebSafe / 抖动、直方图与均衡、距离变换、通道统计
- **内存治理**：每线程 scratch 预算、权重表缓存 + LRU、`MemoryBudget` 统计与 Trim、`MemoryEstimator.Estimate` 预估峰值
- **文件级**：`ImageTranscode`（解码→计划→缩放→编码一条流水线，常驻内存不随高度增长；TIFF 可只处理一个矩形）、
  `Image.DescribeRegion`、`Image.ProcessTiles` / `ProcessTilesTo`
- **外部像素契约**：`PixelSurface` / `ImageDescriptor` / `PixelFormatDescriptor` / `MediaColorInfo` /
  `PixelLease` 描述 packed / planar / semi-planar 布局、位深、色彩语义和借用/拥有边界；`ImageImporter`
  与 `ImageExporter` 是唯一的进出通道；`ConversionPolicy` 逐项授权信息损失，`ConversionReport` 记录实际损失。
  packed 4:2:2（YUY2 / UYVY / Y210）进出都支持，布局能力由 `PackedFormats` 一张表回答；
  `ReadOnlyPixelView` 让借来的只读租约可以直接参与测量而不必先拷一份。
  当前 codec 构建未提供平面解码器与 AVIF 编码器，实际可用面见 [`docs/known-gaps.md`](docs/known-gaps.md)

### API 兼容

版本 `0.1.0-alpha` 已于 2026-11-29 发布到 NuGet（tag `v0.1.0-alpha`），[`docs/public-api.txt`](docs/public-api.txt) 是真实契约，
由 `PublicApiTests` 反射锁定：任何增删改都必须在快照里体现，`SIMDIMAGING_UPDATE_PUBLIC_API=1` 重新生成后审查 diff。

0.x 阶段 minor 号可以破坏任何东西。已发布之后的同类变更按 minor 处理，并在发布说明里给出迁移路径。

## 安装

```bash
dotnet add package SimdImaging --prerelease
```

当前版本是预发布版 `0.1.0-alpha`，**`--prerelease` 不能省**——NuGet 默认只解析稳定版，不加会报「没有可用的稳定版本」。
`SimdImaging.Abstractions` 与 `SimdImaging.Processing` 作为依赖自动带上，不需要单独引用。

生产环境请在自己的 `PackageReference` 里写死版本，`--prerelease` 的意思是「取最新的预发布版」，下一个 tag 会跟着变：

```xml
<PackageReference Include="SimdImaging" Version="0.1.0-alpha" />
```

## 构建

```bash
dotnet build SimdImaging.slnx -c Release
dotnet test  SimdImaging.slnx -c Release
bash tests/SimdImaging.AotSmoke/run.sh
```

## 用法

### 单个算子

```csharp
using SimdImaging;

using var photo = Image.Load("photo.jpg");   // 位深跟随源：8 → Rgba8，16 → Rgba16，float → Rgba32F
using var small = photo.Pipe().Resize(800, 600).ToImage();   // 默认 bicubic；返回新图，原图不动
Image.Save(small, "out.png");                // 格式由扩展名决定
```

算子只有一个入口：`image.Pipe()`。单步也要 `Pipe().ToImage()`——**只有一条路，没有第二条更慢的**。

### 一串算子

```csharp
using var edited = photo.Pipe()
    .Crop(rect)
    .Resize(800, 600)
    .Saturation(1.2f)
    .GaussianBlur(1.5f)
    .ToImage();
```

链的价值在**内存**，不在少打几个字。逐步调用每一步都要一张整图（8K 下 132 MiB 一张，五步就是五张）；
链把同尺寸的连续步骤压成**一遍行带**，中间图不存在。实测 8K 五步链：**逐次 381 MiB → 链 72 KiB**。

三点须知：

| 事情 | 说明 |
|---|---|
| **必须 `ToImage()`** | 链是惰性的，加到第几步由你决定，只有终结调用会执行 |
| **必须 `using`** | 结果图持有一块池化内存；不还回去，池下次只能重新分配（实测 4K 每轮 2.4 → 29.4 MB） |
| **尺寸变化不用管** | `Resize` / `Crop` / `Rotate90` 会自动切开，链照常写 |

个别算子需要整图（`Vignette`、`CLAHE`、`LocalLaplacian`、`Normalize`、`AdaptiveThreshold`、`Pixelate`），
链会把它们当独立一段整体执行——**写法不变**，代价是该步多一张中间图（和直接调用它一样）。
逐条判定与原因见 [`docs/operators.md`](docs/operators.md)。

### 需要控制解码 / 编码时

用两个选项类型（`SimdImaging.Abstractions`）：

**解码**

```csharp
using var quarter = Image.Load(path, new LoadOptions { ScaleDenominator = 4 });   // 精确 1/4 尺寸
using var fast    = Image.Load(path, new LoadOptions { ScaleDenominator = 16, PreferNativeScale = true });
using var upright = Image.Load(path, new LoadOptions { ApplyOrientation = true });   // 按 EXIF 转正
using var tile    = Image.Load(path, new LoadOptions { Region = new PixelRect(x, y, w, h) });
using var capped  = Image.Load(path, new LoadOptions { MaxPixels = 40_000_000 });     // 防解压炸弹
using var remote  = await Image.LoadAsync(stream);                                    // HTTP 响应体
```

**编码**

```csharp
Image.Save(img, path, new SaveOptions { JpegQuality = 85 });
Image.Save(img, path, new SaveOptions { WebpLossless = true });
byte[] png = Image.Encode(img, ImageFormat.Png);   // ImageFormat 来自 Sdcb.SimdCodecs.Abstractions
```

失败分两种，别混：输入不是图片 → `InvalidDataException`（或 `TryLoad` 返回 false）；调用方参数错了 →
`ArgumentException` / `NotSupportedException`。没有静默降级。

### 文件级流水线（不整图载入）

文件进、文件出没有 `Image` 可以 pipe，用 `ImageTranscode`——动词与 `Pipe()` 对齐，内部路由到行带流水线：

```csharp
// 一步到位：读 → 模糊 → 缩放 → 写
ImageTranscode.From("in.jpg").GaussianBlur(1f).Resize(1600, 900).Save("out.png");

// 要报告（流式与否、读了多少行、元数据带没带）
ProcessReport report = ImageTranscode.From("in.jpg").GaussianBlur(1f).Resize(1600, 900).Run("out.png");

// 不可 seek 的源（HTTP 请求体）也行，容器由目标格式给出
ProcessReport report = ImageTranscode.From(requestBody).GaussianBlur(1f).Run(responseBody, ImageFormat.Png);

// 只处理一块再缩小（crop 是最先的 stage，解码不多读）
ImageTranscode.From("huge.jpg").Crop(rect).GaussianBlur(1f).Resize(1600, 900).Save("out.png");

// 行局部几何可以自由组合：裁剪 → 加边 → 水平翻转 → 滤波 → 缩放
ImageTranscode.From("in.png").Crop(rect).Pad(8, RgbaColor.White).FlipHorizontal().Resize(800, 600).Save("out.png");

// 也要整图在手里
using var image2 = ImageTranscode.From("in.jpg").GaussianBlur(1f).Resize(1600, 900).ToImage();

// 异步：把同步管线放到线程池（codec 的行 IO 是同步的），可取消在带之间生效
await ImageTranscode.From("in.jpg").GaussianBlur(1f).Resize(1600, 900).SaveAsync("out.png");
```

- 算子面与 `Pipe()` 是**同一份声明**（`ImageOpPipeline<TSelf>`，40 个计划算子）；几何与合成算子只在 `Pipe()`，因为它们不是同尺寸步骤。**文件侧不出现 plan**——所有算子都是链上的一级，计划只存在于实现里。
- 不带 `Region` 时全程流式：读行 → 算子 → 缩放 → 写行，常驻内存是窗口 + 环形缓冲，**不随图片高度增长**。
- 结果与 `Load → Pipe()...ToImage() → Save` **逐字节相同**（源文件不带元数据时）。元数据默认**不**随行：读它要遍历整个文件；要就开 `TranscodeOptions.PreserveMetadata`（多读一趟），或直接用 `SaveOptions.Metadata` 附上，报告的 `MetadataCarried` 如实说明。
- 默认只扫一遍源：JPEG **1.01×**、PNG **1.07×**、TIFF **1.41×** 的文件字节（TIFF 行读器自身预读）。
- 8K→1080p：纯缩放 **0.92×**、`blur → 缩放 → sharpen` **1.06×**，工作集约 15 MiB。
- 链里有 `Global` 算子（直方图 / 量化 / CLAHE）或读整图的步骤（Mirror / Wrap 卷积）时不**做近似**：物化执行，`report.Refusal` 说明原因；float 样本没有行读投影，直接抛。
- 解码器 / 编码器是否真流式分开报（`ReaderIsStreaming` / `EncoderIsStreaming`），`FullyStreamed` 是三者都成的结论。
- 文件侧能流式的几何是**行局部**的那几个：`Crop`、`Pad`、`FlipHorizontal`、`Resize`，按调用顺序执行。`FlipVertical` / `Rotate90` / `Transpose` / `Affine` / `Perspective` / 接缝要么需要整行重排、要么需要随机访问，`Pipe()` 整图路径是唯一正确通道。`Region` 模式下这些几何阶段一律拒绝——矩形已经由 `Region` 选定。

#### 只处理一个矩形（超大 TIFF）

```csharp
// 只解相交的 strip/tile，再处理、再缩放
using var thumb = ImageTranscode.From("huge.tif").Region(rect).GaussianBlur(1f).Resize(480, 320).ToImage();

// 不读像素，先问能不能读、最大段多大
RegionCapabilities caps = Image.DescribeRegion("huge.tif");
```

- 输出与 `Load(整图) → 处理 → Crop(rect)`（带缩放时再加 `Resize`）**逐字节相同**，halo 边界也一样。
- 只读与矩形相交的 strip/tile：16×16 区域在 512² 上读 **3.1 KB**（文件 43.8 KB），图像高 4 倍后仍 **3.4 KB**。
- 不带缩放时那块按带读、按带处理，区域本身不整块存在；带缩放时先由编译区域执行器产出矩形（整块存在），再跑编译的缩放段，结果与 `Load → Crop → Resize` 逐字节相同。
- 读不了就抛，不物化：非 TIFF、4 通道（`ExtraSamples` 不可见）、Palette / CMYK / YCbCr、单段超预算、含 `Global` 的计划，各有明确消息。
- 结果不带 ICC/Exif（codec 读元数据要整个文件）；需要时用 `SaveOptions.Metadata` 附上。
- 本库 `Save` 出的 TIFF 是 4 通道单条带，会被区域读拒绝——这个入口是给「别处写的大图」用的。

> 内存里不需要 builder：`image.Pipe().GaussianBlur(1f).Resize(1600, 900).ToImage()` 就是惯用法。
> 计划是低阶：`Image.Apply(plan)` / `ApplyWithOptions` 标为 `EditorBrowsable(Advanced)`，只给「编译好的配方」与逐步
> 计时用；用户层只有 `Pipe()` / `Mutate()` / `ImageTranscode`。
> 旧的静态入口（`ProcessTo` / `ResizeTo` / `ResizeRegion`）已删除，文件侧只剩 `ImageTranscode` 与 `DescribeRegion`；
> `ProcessChain` / `ProcessRegion` 是 builder 的内部路由目标，不再是可单独调用的兼容层。

### 原地修改

不想换变量时用 `Mutate`，链一样，结果写回这张图：

```csharp
photo.Mutate(p => p.Resize(800, 600).Saturation(1.2f));
```

## 与 ImageSharp 4.1.x 的差异（基线对照）

| 维度 | ImageSharp 4.1.3 | SimdImaging |
|---|---|---|
| 许可 | Six Labors Split License 1.0（商用按条款购买） | Apache-2.0 |
| 目标框架 | net8.0 | net10.0 |
| NativeAOT | 4.1 起为部分格式补 AOT 种子 | 全库构建门禁，零 trim/AOT 警告 |
| 位深 | 由像素类型决定 | 全链路 `Rgba16`，16 位不被 8 位中间层吞掉 |
| 确定性 | 无跨 SIMD 档位承诺 | **三档**（AVX2 / V128 / 标量）全库逐字节一致，CI 强制 |
| 内存 | 整图 `MemoryAllocator` | 池化 + ping-pong + 行带；稳态 7–39 KiB/op，融合点链单 worker 256 B/op |
| 格式面 | 多 EXR / TGA / CgBI PNG / ANI | 多 JPEG 2000 / JBIG2 / PNM 全族 / Ultra HDR（读 + 写，含增益图与底图的同步几何）；HEIF/HEIC 需自行引用 `Sdcb.SimdCodecs.Heif` 并注册 |

格式面的差异由底层 `Sdcb.SimdCodecs` 决定，不是应用层的取舍。

> 命名与归属：`SimdImaging` 是配合 `Sdcb.SimdCodecs` 的处理层，**不是** SimdCodecs 项目的一部分，也不代表其作者。名字成对是为了表达分工：SimdCodecs 解码，SimdImaging 处理。

## 文档

| 文档 | 回答什么 |
|---|---|
| [`docs/architecture.md`](docs/architecture.md) | 设计是什么：分层、边界、SIMD 策略、AOT、里程碑与 P0–P6 阶段 |
| [`docs/operators.md`](docs/operators.md) | 有哪些算子、进不进流水线 |
| [`docs/theory-baseline.md`](docs/theory-baseline.md) | 为什么是这样：公式、适用范围、失效边界 |
| [`docs/measurements.md`](docs/measurements.md) | 实测是多少：数字、口径、机器 |
| [`docs/known-gaps.md`](docs/known-gaps.md) | 哪里不够、哪些不做 |
| [`docs/contracts.md`](docs/contracts.md) | 对外契约与各自锚点测试 |
| [`docs/engine-positioning-audit.md`](docs/engine-positioning-audit.md) | 上面那些声明站不站得住 |
| [`benchmarks/README.md`](benchmarks/README.md) | 基准怎么跑 |

> **文档只保留现状，过程进提交历史**——两份东西写同一件事，早晚对不齐。

## 一句话设计

- **三个工作格式**：`Rgba8` / `Rgba16` / `Rgba32F`。布局翻译只在边界发生一次，由 SimdCodecs 的 `PixelConverter` 完成。
- **两个缓冲，来回倒**：`WorkingBuffer`（实现 `IMemoryOwner<byte>`，可零拷贝交给编码器）+ 池；稳态 7–39 KiB/op，
  融合点链单 worker 256 B/op，`AllocationBoundTests` 守护。
- **计划先于执行**：点算子链可用 `AddPointLut` 折叠成一张 4×256 表单遍跑；连续可切带步骤由窗口递归融合执行（halo 沿链累积，输出与逐步骤逐字节相同）；`Region`/`ScaleDenominator` 下推给解码器。
- **确定性**：整数路径跨平台逐字节；浮点路径固定运算序 + 单次舍入 FMA，跨档位逐字节。

## 目录

```
docs/                        设计与算子清单
src/
  SimdImaging.Abstractions/  工作格式 / 池 / WorkingBuffer / PixelView / 算子契约 / 选项
  SimdImaging/               Image / ImageFrame / Load / Save / Encode
tests/
  SimdImaging.Tests/         全量单元测试（PNG 8/16 位逐字节往返、JPEG、区域解码、池、释放、档位一致性等）
  SimdImaging.AotSmoke/      NativeAOT vs JIT 逐字节比对；不在 slnx 里
```

编解码层是 **NuGet 依赖**：`Sdcb.SimdCodecs` **2.1.0**，版本锁在 `Directory.Packages.props`（与 `Sdcb.SimdCodecs.Abstractions` 同版本、同步升级）。仓库不包含、也不引用任何外部源码检出。

## 许可

本项目按 **Apache License 2.0** 发布：完整文本见 [`LICENSE`](LICENSE)，版权署名与第三方说明见 [`NOTICE`](NOTICE)；
NuGet 包的 `PackageLicenseExpression` 同为 `Apache-2.0`。

第三方依赖保留各自许可：`Sdcb.SimdCodecs` 与 `Sdcb.SimdCodecs.Abstractions` 仍按其 **MIT** 许可分发，
本仓库只引用其 NuGet 包，不复制其源码或许可声明；测试夹具的 CC0 / Public Domain 来源与校验值见
[`tests/Fixtures`](tests/Fixtures)。对比表里的 ImageSharp 4.1.3 仍为 Six Labors Split License 1.0，
与本项目的许可无关。

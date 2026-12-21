# SimdImaging 架构设计（v0.1）

> 状态：**设计契约 + 实施记录**。里程碑 M0–M18 已全部收口（M15 于 2026-11-29 关闭），逐行判定见 §11；
> M2–M4 的出口条件于 2026-11-26 关闭，其中「0 B/op」与 8K gaussian-blur 是**重新定义/接受偏差**而非达成，口径见 §11。
> **当前阶段：P0 / P1 / P2 / P3 / P5 已完成，P4 进行中，P6 不做（§13）。**
> §11 中带「已完成」与实测数字的行是记录，未标记的行仍是待兑现的设计。
> **本文档回答「设计是什么」，不是「为什么是这样」**——公式与适用边界的依据在 [`theory-baseline.md`](theory-baseline.md)，
> 声明是否站得住的逐条核对在 [`engine-positioning-audit.md`](engine-positioning-audit.md)。
> `RowChain` 工作区的调用路径、预算差异与后续调度提案见[从像素契约到执行调度](engine-scheduling.md)。该分析不更新阶段验收结论。
> 底层依赖：`Sdcb.SimdCodecs` 2.1.x，**NuGet 包**，版本锁在 `Directory.Packages.props`。仓库不持有、也不构建任何外部源码。
> 算子清单见 [`operators.md`](operators.md)。

---

## 1. 目标、非目标、判定口径

### 1.1 目标

**长期定位：面向 .NET 的高性能、自适应图像计算基础设施。** 它不负责图像或视频编解码；外部 codec 与视频
解码器产生和消费像素，本库负责这些数据进入处理核心之后的全部 —— 接入、表示转换、图像计算、pipeline
执行与资源管理。阶段划分见 §13。

在这个定位下，本库是在 `Sdcb.SimdCodecs` 之上做**图片应用层**：解码之后、编码之前的所有像素工作 ——
几何、色彩、滤波、合成、绘制、量化、分析。

三条硬约束：

1. **不重写任何 codec。** 容器解析、熵解码、色彩编码标记、布局转换全部归 SimdCodecs。
2. **NativeAOT 一等公民。** 零反射、零动态代码、零 P/Invoke，`IsAotCompatible` 从第一个提交起就是 true。
3. **确定性可审计。** 同一输入在同一台机器上，**实际运行的档位与标量档**输出**逐字节相同**；不同并行度输出相同。库里不允许存在"看运气"的算子。

**职责边界**：不负责编解码、视频编解码、文字排版、GPU 后端。这些是**划出去的部分，不是待办**，逐条原因见 §1.2。

> **实现状态（2026-11-29）**：AVX2 / V128 / 标量**三档全库覆盖**，逐字节一致由 CI 三档矩阵每次强制。
>
> **AVX-512 不是「第四档」，是一个内核的加速路径。** `Vector512` 只出现在 `Internal/RowConvolve.cs` 一个文件里
> （分离卷积的一维模板：高斯/盒式模糊、RL 反卷积、接缝裁剪共用同一份水平/垂直两遍），
> `Vector256` 覆盖 8 个文件；本机 `avx512=False`，**从未在有 AVX-512 的硬件上出过吞吐数字**。正确性用
> `Vector512<T>` 的软件实现验证过、与本机三档逐字节相同，所以对外只能说「已实现、已验正确性、未验性能」。
>
> 这个区别是实质的：**一条没在真硬件上跑过的路径，不能算进确定性承诺**。§1.3 第 5 条与 README 的对比表都按这个口径写。

### 1.2 非目标（明确不做）

| 不做 | 原因 |
|---|---|
| 任何格式的编解码 | SimdCodecs 已覆盖 12 个格式族，重复实现只会引入两套 bug |
| 字体解析与文字排版 | 需要一个完整的 TrueType/CFF 解析器 + shaper（ImageSharp 靠 SixLabors.Fonts），是独立产品，单列 P2 卫星包 |
| GPU / OpenCL / Vulkan 后端 | 与 NativeAOT + 纯托管 + 确定性三条约束冲突，且不是当前瓶颈 |
| 图像编辑器式的撤销/图层栈 | 应用层要的是流水线，不是画布 |
| EXIF/IPTC 的语义编辑 UI | 只做透传与少量字段读写，解析归 `Sdcb.SimdCodecs.Exif` |

### 1.3 基线对照：ImageSharp 4.1.3 的判定口径

**基线是尺子，不是目标。** 对有对应实现的算子，对齐 ImageSharp 是底线；本库存在的理由是没有对应实现的
那部分 —— 不持有 codec、NativeAOT 是构建门禁、跨 SIMD 档逐字节一致、常驻内存有上界（§13 与
`known-gaps.md` 结尾的技术主张）。

**基线锁定 ImageSharp 4.1.x**（2026-10 最新补丁 4.1.3，net8.0）。4.0 是一次大版本：ICC 色彩转换、色彩配置文件体系、`Convolution` 公开 API、AOT 种子（4.1 起，像素格式 + ICO/CUR/QOI）都补上了。**这些不再是差异点，只能算追赶项。**

不比 star、不比 API 数量，比七条可测的属性。每条都要在 M5 出报告：

| # | 维度 | 目标 | 测法 |
|---|---|---|---|
| 1 | 端到端吞吐 | 21 个固定场景 ≥ 4.1.3，其中 resize/模糊/合成 ≥ 1.5× | 同进程 A/B，MP/s |
| 2 | 稳态分配 | 融合点链单 worker **≤4 KiB/op**（实测 256 B/op）。**原目标「0 B/op」于 2026-11-26 判定不可达并撤销**，原因见 §6.1 | `GC.GetAllocatedBytesForCurrentThread` |
| 3 | 峰值内存 | 8K 图 ≤ 2.5× 单帧 | `GC.GetTotalMemory` + WorkingSet |
| 4 | 位深保真 | 10/16 bit 全链路不塌到 8 bit | 16-bit PNG / TIFF 往返端点误差 0。原本的 10-bit HEIF 端点**测不了**：HEIF 是独立包且需手动注册，本库不接入（`known-gaps.md`） |
| 5 | 确定性 | **三档**（AVX2 / V128 / 标量）逐字节一致，CI 强制；AVX-512 只在 `RowConvolve` 一条路径（四个算子共用），正确性经软件模拟验证、**无硬件吞吐数据**，不计入承诺 | CI 三档矩阵；AVX-512 见 `known-gaps.md` |
| 6 | 色彩 | ICC→ICC **有独立的数值验证**，不只比"有没有" | ΔE2000 ≤ 1（矩阵/TRC），≤ 2（CLUT）。**尺子已在 M13 落地**（`ColorDifference`，Sharma 34 组参考全过）；与 4.1.3 的同图对拍**不可行**（其 profile→profile 转换 API 不公开），改为自洽验证：恒等 ΔE 0.000、sRGB→P3→sRGB 往返最大 ΔE 0.654（见 `known-gaps.md` 评估记录） |
| 7 | AOT | 全库 NativeAOT + 零 trim 警告作为构建门禁；4.x 仍在补 AOT 种子 | publish + `warnaserror` |

读法：第 1 条是唯一"可能输"的，所以它进基准而不是承诺。第 4、5、7 条是结构性的——4.x 的处理管线建在 `Image<TPixel>` 上，位深由像素类型决定，跨档位一致与全库 AOT 都不是它的契约。第 6 条从"人无我有"降级为"人对人更准"：4.x 的 ICC 是 v4.0 的新特性，我们必须在 ΔE 上赢，不能只靠"支持 ICC"这句话。

**一条非技术事实**：ImageSharp 4.x 是 Six Labors Split License 1.0（商业使用按官方条款购买许可，有免费门槛）；本项目现按 Apache-2.0 发布（完整文本在 `LICENSE`，署名与第三方说明在 `NOTICE`）。这不是技术优势，但是选型时的真实差异，写进 README 的对比表里，别只放在文档里自嗨。

### 1.4 成功的标准

不是「支持多少种格式、有多少个算子」，也不是「比 ImageSharp 快多少」——前者是功能清单，后者是尺子。
长期竞争力是这六条，每条都能指到一个落点：

| 标准 | 落点 |
|---|---|
| 不同来源的数据能被准确接入，布局、位深、有效位、色彩语义都不靠猜 | P0 的数据契约与校验（§13） |
| 常见路径没有不必要的转换、复制与规划开销 | 同布局直搬、`Image.Load` 与 `Image.FromSurface` 共用一条导入路径 |
| 复杂 pipeline 减少中间结果、内存流量与峰值工作集 | 分段融合、行带执行、环形缓冲 |
| 外部内存与异步访问的所有权、生命周期、取消可验证 | `PixelLease`、`FrameSequence` 的逐帧释放与背压 |
| 新增一种格式或数据来源，不要求修改大量现有算子 | 算子能力声明与转换边界 |
| 端到端性能与资源使用能测量、解释、回归 | `gates.sh`、`benchmarks/`、`--perf` 基线 |

前三条已经在 `measurements.md` 出数；第四、五条由测试锚点钉住；第六条是每个里程碑结束都要跑的门禁。

---

## 2. 底层能力盘点（事实，非推断）

读的是已发布的 `Sdcb.SimdCodecs` **2.1.0** 包（源码提交 `8d62810`，2026-11-24；版本族 2.1）。下表"位置"列写包名与类型，**不再指向本地源码路径**——仓库里没有那份检出。

### 2.1 已有的

| 能力 | 位置 | 对我们的意义 |
|---|---|---|
| 12 个格式族（JPEG/PNG/TIFF/WebP/GIF/BMP/ICO/QOI/PNM/JP2/JBIG2/HEIF）+ EXIF / ICC / 增益图等辅助包 + 门面 | 包 `Sdcb.SimdCodecs*` | 全部编解码外包，我们一行都不写。门面引用 12 族里的 11 个；HEIF 是独立包、需手动注册，本库不接入 |
| `IDecodedImage`：原始通道数、8/16/float、真实位深、非预乘 | `Abstractions/IDecodedImage.cs` | 保真层的唯一入口 |
| `PixelConverter`：16 种 `PixelFormat` 任意互转，全部有 SIMD 内核 + 标量孪生 | `Abstractions/PixelConverter.cs` | **我们绝不复刻**，边界上一次转换到位 |
| `RasterImage.Wrap(..., IMemoryOwner<byte>)` | `Abstractions/RasterImage.cs` | 池化 buffer 可以**零拷贝**交给编码器 |
| `DecodeOptions`：`Region`、`ScaleDenominator`（任意 2 的幂）、`ApplyOrientation`、`Pool`、`CancellationToken` | `Abstractions/DecodeOptions.cs` | 区域/缩放/方向解码可**下推**到 codec |
| `TryGetClosestSize`、`TryDecodeThumbnail`、`IPlanarImageDecoder` | 同上 | 缩略图、YCbCr 直通 |
| `ImageDecoder` 会话 + 多帧 + 时长 | `Sdcb.SimdCodecs` / `ImageDecoder.cs` | 动图/多页的帧模型 |
| `ColorEncoding`（H.273 primaries/transfer/matrix） | `Abstractions/ColorEncoding.cs` | 只**标记**，从不重算像素 |
| `ImageMetadata`（Exif 原始块、XMP、ICC） | `Abstractions/ImageMetadata.cs` | 透传 |
| `IImageRowReader` / `StreamEncoderSession`：行级读写 + `IsStreaming` 能力位（2.1.0 起） | `Abstractions/IImageRowReader.cs`、`Sdcb.SimdCodecs/StreamEncoderSession.cs` | 文件级流式的**底层**已具备；不满足流式条件的变体（渐进式 JPEG、交错 PNG、缩放/带方向解码）内部仍整图缓冲，靠 `IsStreaming` 分辨 |
| `Sdcb.SimdCodecs.Exif`：解析 + 写回 | 包 `Sdcb.SimdCodecs.Exif` | 方向、GPS、拍摄参数 |
| `Sdcb.SimdCodecs.Color.Icc`：**只有 profile 字节**（sRGB v4） | 包 `Sdcb.SimdCodecs.Color.Icc` | ICC **变换**是空白，归我们 |

### 2.2 没有的（= SimdImaging 的存在理由）

1. 任何几何变换（resize / rotate / crop / warp）。
2. 任何滤波与卷积。
3. 任何逐像素色彩调整。
4. 任何合成、绘制、路径光栅化。
5. 色彩空间**变换**：`ColorEncoding` 只是标签，`IDecodedImage` 的文档明确写 "never rescales pixels"；`ToFloats()` 是容器加宽，不是线性化。
6. ICC 的 A2B/B2A 变换（包里只有 profile 数据）。
7. 处理期的内存管理（block 级池、分块、行带并行）—— `RasterImage` 只管一张整图。

### 2.3 性能现状（影响我们的基准口径）

AGENTS.md 写明：JPEG 编解码、WebP 解码、PNG 编解码**已调到世界级**；其余格式"correct and tested but not yet optimised"。
→ SimdImaging 的基准报告必须**按格式分别给结论**，不能用一个平均值掩盖 PNM/JPEG2000 的慢。

---

## 3. 分层与包结构

```
业务代码
  │
  ├─ SimdImaging                    门面：Load / Save / Mutate / Pipe
  │    ├─ SimdImaging.Drawing       P1 起：形状 / 路径 / 渐变 / 抗锯齿
  │    ├─ SimdImaging.Processing    全部算子与 SIMD 内核（清单见 operators.md）
  │    └─ SimdImaging.Abstractions  Image / WorkingBuffer / PixelView / IPixelPool
  │
  ├─ 边界：一次 PixelConverter + RasterImage
  │
  ├─ Sdcb.SimdCodecs 2.1.x          编解码 / 容器 / 元数据块 / 布局转换
  │
  └─ BCL：ZLibStream / Brotli / ArrayPool / Vector128 / 256 / 512
```

### 3.1 仓库结构（镜像 SimdCodecs 的决策）

```
SimdImaging.slnx
Directory.Build.props          # TFM net10.0, IsAotCompatible, PublicAPI 分析器, 统一版本
Directory.Packages.props       # 中央包版本；Sdcb.SimdCodecs 锁 2.1.x
global.json                    # SDK 10.0.100, rollForward latestFeature
docs/
  architecture.md     # 本文
  operators.md        # 算子清单
  known-gaps.md       # 有意不做 + 已知偏差（对标 SimdCodecs 同名文档）
src/
  Shared/                           # 源码共享，编译进各包自己的命名空间（不跨包引用 internal）
    Kernels/    # 向量内核 + 标量孪生
    Simd/       # 档位探测与分派
    Memory/     # 池、行带、块
  SimdImaging.Abstractions/         # 基础类型：WorkingBuffer / PixelView / IPixelPool / 选项
  SimdImaging.Processing/           # M1 起：算子（Geometry/Color/Filters/Composite/Quantize/Analysis）
  SimdImaging.Drawing/              # P1 起：形状/路径；描边与路径填充 P2
  SimdImaging/                      # Image / ImageFrame / Load / Save / Encode（M0 已实现）
tests/
  SimdImaging.Tests/                # 唯一的测试项目（xunit v3 + Shouldly）
    Oracle/     # 外部黑盒与语料（README 固定版本 + URL + SHA-256）
    Fixtures/   # *-golden.tsv
  SimdImaging.AotSmoke/             # 不在 slnx；NativeAOT 产物 vs JIT 产物逐字节比对
benchmarks/
  SimdImaging.Resize.Benchmarks/
  SimdImaging.Filters.Benchmarks/
  SimdImaging.Pipeline.Benchmarks/
```

### 3.2 SimdCodecs 的决策 → SimdImaging 的对应决策

| SimdCodecs 的决策 | SimdImaging 照搬的做法 |
|---|---|
| 一个领域一个包，`PackageId = Assembly = RootNamespace`，同步发版 | 同左；`SimdImaging.*` 同版本号发布 |
| 不跨包用 internal；两包都要的代码走 `src/Shared` **源码**编译 | 同左（`Directory.Build.props` 里一行 `<Compile Include>` 决定哪些内核进哪个包） |
| `PublicAPI.Shipped.txt` / `Unshipped.txt` + RS0016/RS0017 | **M1 接入**：M0 的 API 还会动，现在锁只会制造 churn；M0 期间靠 diff 评审 |
| 一个测试项目，xunit v3 + Shouldly，`REQUIRE_ORACLES=1` 让跳过变失败 | 同左 |
| 每个向量内核必须有标量孪生，CI 强制各档位 | 同左，比较的是**输出字节** |
| 基准在 slnx 里只编译不跑；结果是"同一进程 A/B + 记录机器" | 同左，另有 `--ablate` 阶段归因 |
| `NoInlining \| AggressiveOptimization` 标注内核 | 同左 |
| 错误约定：`Try*` / `InvalidDataException` / 不静默回退 | 同左（见 §5.6） |
| 不提交第三方素材，语料 URL + SHA-256 下载 | 同左（只用 PD / CC0 / 自己生成） |

---

## 4. 与 SimdCodecs 的边界

### 4.1 职责矩阵

| 事项 | SimdCodecs | SimdImaging |
|---|---|---|
| 魔数嗅探、容器、chunk/box | ✅ | ❌ |
| 熵解码、IDCT、预测器、反量化 | ✅ | ❌ |
| `PixelFormat`（16 种布局）互转 | ✅ `PixelConverter` | ❌ 不复制 |
| 解码到 8/16/float、真实位深 | ✅ | ❌ 只选工作格式 |
| 区域解码、1/2–1/8 缩放解码 | ✅ 能力协商 | ✅ 调用方（下推决策） |
| 缩略图、多帧、平面 YCbCr | ✅ | ✅ 帧级/平面级处理 |
| Exif/XMP/ICC **原始块** | ✅ | ✅ 语义使用与回填 |
| Exif 字段解析/写回 | ✅ `Exif` 包 | ❌ |
| `ColorEncoding` 标记 | ✅ 透传 | ✅ 消费（决定要不要线性化/色调映射） |
| 色彩空间**变换**、ICC A2B/B2A、色调映射 | ❌ | ✅ |
| 几何、滤波、合成、绘制、量化、分析 | ❌ | ✅ |
| 块级内存池、行带并行、分块执行 | ❌ | ✅ |

**一句话边界**：SimdCodecs 负责"这张图是什么"，SimdImaging 负责"这张图要变成什么"。字节层到像素层的翻译由 SimdCodecs 完成一次；像素层到像素层的所有事都归 SimdImaging。

### 4.2 三条零拷贝通道

**① 解码 → 处理（单次转换，不产生中间 RGBA8）**

```csharp
ImageCodecs.TryDecode(bytes, out IDecodedImage decoded, options, ct);
// 16-bit PNG / 16-bit TIFF 直接落到 Rgba16，精度不经过 8 位
Image image = Image.FromDecoded(decoded, WorkingFormat.Rgba16, pool);
// 内部：PixelConverter.ConvertRow(decoded.Pixels, decoded.Channels, decoded.SampleFormat,
//                                 dst, PixelFormat.Rgba64, w * h)
```

`PixelConverter` 已对 16×16 组格式做过逐字节对标，这里只调用，不重写。源是 `Rgba8` 且工作格式是 `Rgba8` 时，退化为整块 `CopyTo`。

**② 处理 → 编码（池化内存直接交给 codec）**

```csharp
// WorkingBuffer 实现 IMemoryOwner<byte>，且默认 tight（stride == w*4*bpp）
var owner = image[0].Pixels;                          // WorkingBuffer : IMemoryOwner<byte>
var raster = RasterImage.Wrap(w, h, 4, SampleFormat.UInt8, owner);
encoder.AddFrame(raster, ...);                        // 不再复制
// 注意：Wrap 接管所有权 —— 之后不要再 Dispose owner，否则双重归还池。
```

前提是 tight。`Slice()` 出来的视图 stride 可能大于行宽——此时 `ToRasterImage()` 会**显式**复制一次并记录一次分配，不做隐性降级。

**③ 元数据回流（不解析、只搬运）**

`IDecodedImage.Metadata` → `Image.Metadata` → `SaveOptions.Metadata` → 编码器写回。Exif 的字段级读写由 `Sdcb.SimdCodecs.Exif` 负责。

### 4.3 禁止事项（写进 AGENTS.md）

1. 不定义第二套 `PixelFormat`。工作格式只有三个值，边界翻译只用 `PixelConverter`。
2. 不在 SimdImaging 里解析任何容器字节。
3. 不把 `IDecodedImage` / `RasterImage` 泄漏进算子签名——它们只出现在 facade 边界。
4. 不改 SimdCodecs 的内部 API。确实需要的新能力（比如 ICC 变换）在自己这边实现；若属于 codec 层，向上游提 PR。
5. 不复制 SimdCodecs 的数值约定之外的任何代码；数值约定（`v×257`、`v>>8`、`(t+(t>>8))>>8`）**必须**一致，否则边界两侧的黄金测试会互相打架。

---

## 5. 核心抽象

### 5.1 工作格式：只有三个

```csharp
public enum WorkingFormat : byte
{
    Rgba8,    // 4 B/px，非线性编码（保持 ColorEncoding）
    Rgba16,   // 8 B/px
    Rgba32F,  // 16 B/px，容器语义：不隐式线性化
}
```

**为什么统一成 RGBA 四通道**：内核数量 = 工作格式数 × 算法数，而不是布局数（6）× 位深（2）× 预乘（2）× 算法数。一个 resize 写 3 份而不是 96 份。代价是 RGB24 输入内存 +33%、Gray8 +300%。

**为什么不让 float 隐式线性化**：与 SimdCodecs 的 `ToFloats()` 保持同一语义——容器加宽，不改含义。要线性光，显式调用 `Linearize()`。这条不妥协，否则 resize 的默认结果会和所有人的预期都不一样。

**Gray 特化：不做。** 文档/扫描场景不在范围内，灰度素材直接摊成 RGBA，代价是内存 ×4。用这个代价换掉一整族内核分支，值。

### 5.2 缓冲

```csharp
public interface IPixelPool
{
    IMemoryOwner<byte> Rent(int length);   // 释放 owner 即归还：一个 owner 一条释放路径
}

public sealed class WorkingBuffer : IDisposable, IMemoryOwner<byte>
{
    public static WorkingBuffer Rent(int width, int height, WorkingFormat format, IPixelPool? pool = null);
    public static WorkingBuffer Wrap(IMemoryOwner<byte> owner, int width, int height, int stride, WorkingFormat format);

    public int Width { get; }
    public int Height { get; }
    public int Stride { get; }          // 字节
    public WorkingFormat Format { get; }
    public bool IsTight { get; }        // Stride == Width * BytesPerPixel
    public PixelView View { get; }      // 读写视图，零拷贝
    public ReadOnlyPixelView ReadOnlyView { get; }  // 同一块字节，不能写
    public WorkingBuffer ToTight();      // 必要时才复制
    public bool TryCopyTo(Span<byte> destination, int stride, PixelFormat format); // 布局/位深转换，走 PixelConverter
    Memory<byte> IMemoryOwner<byte>.Memory { get; }  // 仅 tight 时可用；非 tight 抛
}
```

```csharp
public readonly struct PixelView   // 算子唯一认识的形态
{
    public Memory<byte> Memory { get; }
    public int Offset { get; }
    public int Width { get; }
    public int Height { get; }
    public int Stride { get; }
    public WorkingFormat Format { get; }
    public Span<byte> Span { get; }                 // 整块
    public Span<byte> Row(int y);                   // 单行，长度 Width*Bpp
    public PixelView Slice(ImageRect r);            // 零拷贝子视图
    public static implicit operator ReadOnlyPixelView(PixelView v);  // 单向加宽，共享字节
}

public readonly struct ReadOnlyPixelView   // 同一窗口，ReadOnlyMemory<byte> 背书
{
    public ReadOnlyMemory<byte> Memory { get; }
    public ReadOnlySpan<byte> Span { get; }
    public ReadOnlySpan<byte> Row(int y);
    public ReadOnlyPixelView Slice(ImageRect r);
}
```

设计要点：

- **按行给 stride，不按整块连续假设。** 所有内核签名都是 `(src, srcStride, dst, dstStride, widthPx)`，天然支持子视图与分块。
- **只读视图是一个方向。** `PixelLease` 只被授予读权限时（解码器借来的缓冲、调用方 pin 住的帧）只能给出
  `ReadOnlyMemory<byte>`，所以 `PixelView` 这种 `Memory<byte>` 背书的形态根本建不出来——这正是
  `ReadOnlyPixelView` 存在的理由。它和 `PixelView` 共用同一个几何校验（`PixelGeometry.Validate`），
  加宽是隐式的、共享字节的，反向没有转换：没有可写内存就没什么可交出去的。只读算子（`AnalysisOps`、
  `HistogramOps`、`ColorDifference`、三个量化器）收这个类型，所以「我有一帧借来的解码结果，想量一下」
  不再需要先拷一份。
- **算子内核不收只读视图，这是有意的。** `OpKernel` / `OpKernel2` 是**公开**委托，`ProcessingPlan.Add`
  也公开，改它的形参等于让每个自己写过内核的调用方重编；而它换来的只是「读的地方标了读」这一层文档，
  没有可测收益。真正需要零拷贝的是转封装那条路，它走 `PixelSurface.Bytes`（本来就是
  `ReadOnlySpan<byte>`），根本不经过 `PixelView`。所以 `ReadOnlyPixelView` 的边界停在测量面。
- **`WorkingBuffer` 直接实现 `IMemoryOwner<byte>`**，这是零拷贝交给 `RasterImage.Wrap` 的开关。
- **类型名叫 `WorkingBuffer`，不叫 `PixelBuffer`**：`Sdcb.SimdCodecs.Abstractions` 2.0 自带一个 `PixelBuffer`（codec 侧，native layout，按 `PixelFormat` 而非 `WorkingFormat`），而每个碰像素的文件都同时 `using` 两个命名空间。2026-11-11 从其 2.0.0 包切换时改名，而不是在每个文件写 `using` 别名——别名的代价是每个新文件都要记得加，改名只付一次。
- 池：目前只有 `ArrayPixelPool`（默认，`ArrayPool<byte>.Shared` 分桶；大于 4 MiB 的请求走 1 MiB 粒度、每档最多保留 2 块，
  全部大块合计默认保留上限为 **256 MiB**，按 bucket 的最近使用顺序淘汰）。`MemoryBudget.Snapshot()` 报告共享池的大块
  保留量与上限，`SetLimits(pixelPoolRetainedBytes: …)` 可立即调低。上限只约束闲置保留，超过上限的请求照常分配、归还时丢弃。
  `NativePixelPool` 与 `NullPixelPool` 未提供——没有调用方，接口 `IPixelPool` 已足够表达它们。测试里用一个计数池断言租/还各一次。
- **`Rent` 必须线程安全**（2026-11-28 写进契约）：逐步路径与算子 worker 仍可并发租缓冲。融合段自 2026-12-11 起
  由 `FusedWorkspace` 先集中租 slab，再分给窗口所有者互不重叠的视图；超过并发窗口预算时，多个行线程协作处理一对窗口。池接口的并发契约不变。`ArrayPixelPool` 的大块 bucket、LRU 与总量在同一把锁下更新，并发归还也不越过每档与总量上限。
- **三类缓存的预算归属明确**：`FloatScratch` 的保留量与配置都属于调用线程；权重表与共享像素池属于进程。
  `MemoryBudget.SetLimits` 先校验完整请求再修改配置，调低上限立即淘汰；权重表本身大于缓存上限时仍可使用，但不进入缓存。
  `MaxWorkingBytes` 按描述符要求的平面长度与工作缓冲请求长度核算，池多给的容量、对象头和小块 `ArrayPool` 的闲置量不在该数内。
- **租到的内容未定义，引擎不依赖它被清零**（2026-11-28）：`ArrayPool.Return` 不清零、`WorkingBuffer.Rent` 默认不清零，
  所以「核必须写满 `destinationRect`」这条约定一旦破了，输出里出现的是**上一张图的字节**——不是异常，是看起来合理的错图，
  长驻进程里还是跨调用数据残留。`PoolContentsTests` 用「每次租用填 0xA5 的池」与「填 0 的池」跑同一条链并比对字节，
  任何一步漏写就在那里失败（两个尺寸，覆盖融合窗口与逐步整帧两条路径）。

### 5.3 图像与帧

```csharp
public sealed partial class Image : IDisposable
{
    public int Width { get; }
    public int Height { get; }
    public WorkingFormat Format { get; }
    public int FrameCount { get; }
    public ImageFrame this[int index] { get; }
    public MediaColorInfo Color { get; }           // 假定 / 已声明可分
    public MediaMetadata Metadata { get; }
    public ImageProperties Info { get; }
    public PixelFormatDescriptor NativeFormat { get; }
    public ConversionReport Conversion { get; }
    public Image Clone(IPixelPool? pool = null);              // 复制一张，原图不动
    public Image Mutate(Action<ImagePipeline> steps, IPixelPool? pool = null);   // 原地跑一条链
    public Image Apply(ProcessingPlan plan, IPixelPool? pool = null, PlanObserver? observe = null);
    public void Dispose();
    // Pipe() 是扩展方法（ImagePipelineExtensions）：image.Pipe().A().B().ToImage()
    // 静态工厂 Load / TryLoad、静态 Save / Encode 见 §5.5
}

public sealed class ImageFrame : IDisposable
{
    public WorkingBuffer Pixels { get; }
    public TimeSpan? Duration { get; }
}
```

`WorkingFormat` 是**整图统一**的：多帧动图不允许帧间位深不一致（解码器会给一致的结果，不一致说明上游有 bug，直接抛）。

### 5.4 算子与计划

```csharp
public enum OpCategory : byte
{
    Point,          // 逐像素，无邻域
    Neighborhood,   // 有 (HaloX, HaloY)
    Separable,      // 可拆成水平+垂直两遍
    Geometric,      // 需要源坐标逆映射（不进同尺寸计划）
    Global,         // 需要全图统计（直方图、量化、CLAHE）
    Composite,      // 双输入
}

// ImageOp 是唯一算子定义；它的只读属性转发到内部 OperatorContract，
// 不再另设 IImageOp 接口（2026-11-26 移除：全仓无消费者）。
public sealed class ImageOp
{
    public string Name { get; }
    public OpCategory Category { get; }
    public int HaloX { get; }
    public int HaloY { get; }
}
```

`ImageOp` 是唯一算子定义：内部持有一个 `OperatorContract`（输入/输出端口、几何规则、InputFootprint、分区/状态/顺序/线程/确定性、Pass、Workspace、PixelSemantics）与 `KernelImplementations`（Plan / WholeImage / Into 三种执行体）。`PlanStep` 不再复制这些字段：它只持有定义引用与 kernel 闭包，`Name/HaloX/HaloY/Scratch/NeedsWholeSource` 全部转发到定义，`Kernel` 在构造时拷成字段以免每条 band 多一层解引用。

`MapSourceRect` 因此第一次是真的：footprint 有四种——identity（点算子）、halo（常数半径）、whole-source（整图统计与 Mirror/Wrap 边界）、block-aligned（块网格）。Pixelate 声明 `block-aligned + WholeImage 分区`，不再把块对齐伪装成常数 halo；通用卷积声明 whole-source，但仍带一个半径 halo——窗口里的邻居要读，边界语义又要整图。

`ExecuteOptions` 的当前形态见 §6.2（`MaxDegreeOfParallelism` / `MaxWorkingBytes` / `AllowFusion` / `ForceFusion` / `AllowUnestimatedScratch` / `Diagnostics` / `CancellationToken`）。

算子只有一套，就在 `ImagePipeline` 上——`Image` 上没有算子方法。区别只在结果去哪：

```csharp
// 结果是一张新图
using var result = image.Pipe()
    .Resize(1920, 1080, Resampler.Lanczos3)
    .Grayscale()
    .Contrast(1.1f)
    .ToImage();

// 结果写回这张图，省掉一次 Image 分配（同一条链、同一套算子）
image.Mutate(p => p.Resize(1920, 1080, Resampler.Lanczos3).Grayscale().Contrast(1.1f));
```

链的每一步是 `ProcessingPlan` 里的一个 `PlanStep`：算子自己带着「读多远」的支撑半径，`PlanOps` 的工厂从
算子参数推导它（高斯是 `ceil(3σ)`、盒式是半径、点算子是 0），所以调用方既不用写、也写不错。
`Add(ImageOp)` 是唯一的公共入口，`PlanSteps` 与字符串版 `Add` 都是 `internal`（后者只给测试与基准造临时步骤）。
逐算子的判定见 [`operators.md`](operators.md)。

**计划期做的四件事**（这是"超越"里最实的一块）：

1. **点算子融合**：连续的 `Brightness → Contrast → Gamma → Levels` 合成一张 256/4096 项 LUT，四遍内存往返变一遍。
2. **预乘合并**：滤波链入口 `Premultiply` 一次、出口 `Unpremultiply` 一次，不在每个算子内部反复乘除（8 位反复预乘会有可见漂移）。
3. **缓冲 ping-pong**：两张 scratch 交替，最后一张直接成为结果，避免收尾大拷贝。
4. **下推**：`Load + Crop + Resize(1/8)` 时把 region/scale 下推给 `DecodeOptions`；`Save` 时按 `GetClosestInputFormat` 选目标 `PixelFormat`，避免编码器内部再转一次。

`PlanReport` 是结构化对象（段、回退原因、worker 数、band 数、池租借、耗时），只在
`ExecuteOptions.Diagnostics = true` 时构造；诊断关闭时不建对象、不读 `Stopwatch`。

### 5.5 门面：静态成员挂在 `Image` 上

不另立门面类型。命名空间已经叫 `SimdImaging`，再来一个 `SimdImaging` 类会变成 `SimdImaging.SimdImaging.Load(...)`；而 `Image.Load(...)` 是 .NET 图像库的通用心智模型（ImageSharp 同形），学习成本为零。

```

**实现状态（2026-11-16）**：上面的写法就是当前实现。`PlanReport` / `PlanObserver` 存在，但**带观察者会强制退化为逐步执行**，所以它用于解释分段原因，不代表实际执行形状；需要观测真实执行时用 `benchmarks` 的 `fusion` 模式（按租用次数判定）。
- 行带循环已改为**并行**（`RowParallel.ForBands`）。因此**内核会被并发调用**，`OpKernel` 必须线程安全，
  且只能写 `destinationRect` 内的行。这是 2026-11-06 的契约变更。
- **跨步骤已融合（M10；当前模型见 §6.2.4）**：连续可切带步骤（Point / Neighborhood / Separable）按段经
  `FusedExecutor` 进入共同行链。每列 owner 两张大窗口与每步自己的尾行互不重叠，由 `FusedWorkspace` 打包到 slab。
  `Global` / `Composite` 是段边界；`PlanObserver` 强制逐步执行，以观察每一步的整幅结果，原因进 `PlanReport.FallbackReason`。
- 连续 `AddPointLut` 在 Rgba8 中折叠成一张 4×256 表、单遍执行；这是逐步字节量化的构造性恒等。
  普通 Rgba8 表核在调用准备时生成 LUT，分块直接写目标。
- 观察者路径仍每步一张整图；融合路径每段一张输出帧加全部列 owner 的结构窗口与并发 scratch。各自按真实生命周期计费。
- **改变尺寸的算子不是 plan step**：`Crop` / `Resize` / `SeamCarving` 都产生不同尺寸的结果，而 `Execute`
  按输入 `width×height` 租缓冲、按 `BandRows` 切带，没有「输出尺寸」这个概念。它们只能在 `Image` 层调用。
  反卷积（`RichardsonLucy`）是同尺寸的邻域算子，**可以**作为 `Neighborhood` 步进计划，但 halo 是 `iterations × PSF 半径` 而不是一个半径：k 次迭代的支撑是 k·r，声明成 r 会在每条 band 边界留 1 LSB 的差（`RunningAsAPlanStep_MatchesTheWholeImageCall` 抓到的就是这个）。

csharp
public sealed partial class Image : IDisposable
{
    public static Image Load(ReadOnlySpan<byte> data, LoadOptions? options = null, CancellationToken ct = default);
    public static Image Load(string path, LoadOptions? options = null, CancellationToken ct = default);
    public static Image Load(Stream stream, LoadOptions? options = null, CancellationToken ct = default);
    public static bool TryLoad(ReadOnlySpan<byte> data, out Image? image, LoadOptions? options = null, CancellationToken ct = default);
    public static bool TryLoad(Stream stream, out Image? image, LoadOptions? options = null, CancellationToken ct = default);
    public static Task<Image> LoadAsync(Stream stream, LoadOptions? options = null, CancellationToken ct = default);
    public static Task<Image> LoadAsync(string path, LoadOptions? options = null, CancellationToken ct = default);
    public static Task<Image?> TryLoadAsync(Stream stream, LoadOptions? options = null, CancellationToken ct = default);
    public static Task<Image?> TryLoadAsync(string path, LoadOptions? options = null, CancellationToken ct = default);
    public static void Save(Image image, string path, SaveOptions? options = null, CancellationToken ct = default);
    public static byte[] Encode(Image image, ContainerFormat format, SaveOptions? options = null, CancellationToken ct = default);
}

public sealed record LoadOptions
{
    public WorkingFormat? Format { get; init; }        // null：按源位深自动选 Rgba8 / Rgba16 / Rgba32F
    public bool ApplyOrientation { get; init; }         // 下推 DecodeOptions.ApplyOrientation；默认 false：报告标签、不动像素
    public ImageRect? Region { get; init; }             // 下推给 DecodeOptions
    public int? ScaleDenominator { get; init; }         // 2 的幂；输出恒为 ⌈w/d⌉，原生没有该档时解到原生档再 box 过滤
    public bool PreferNativeScale { get; init; }        // true：只取 codec 原生档，跳过 box 过滤（结果可能比请求的大）
    public IPixelPool? Pool { get; init; }
    public long MaxPixels { get; init; } = 1L << 28;    // 268 MPix 上限，防 OOM
}
```

`ScaleDenominator` 的语义照抄 SimdCodecs 2.0：**任何 2 的幂都接受**，输出恒为 `⌈w/d⌉ × ⌈h/d⌉`；codec 能原生缩的档位（JPEG ≤8、JPEG 2000 到其分解级数）就按那一档解，差值由 `BoxDownscaler` 做掉——精确，但多一趟整图过滤。`PreferNativeScale` 是这趟过滤的开关：打开就拿 `TryGetClosestSize` 协商出的原生档，输出可能比 `⌈w/d⌉` 大，但少一趟。原生只有 1 的 codec 不参与协商——拿了等于整幅解码，每个维度都更差。

### 5.6 错误与取消契约

与 SimdCodecs 对齐，逐条：

| 情形 | 行为 |
|---|---|
| 损坏的输入字节 | 由 codec 抛 `InvalidDataException` / 返回 false，SimdImaging 不吞 |
| 调用方参数非法（负数尺寸、半径 < 0、σ = NaN） | `ArgumentOutOfRangeException` / `ArgumentException` |
| 能力不支持（该 codec 没有 1/8 解码、该算子不支持 Rgba16） | `NotSupportedException`，**不降级** |
| 超过 `MaxPixels` / `MaxWorkingBytes` | `InvalidOperationException`，消息带实际值与上限 |
| 取消 | `OperationCanceledException`；检查点放在**行带边界**，不进内层循环 |
| 已释放对象 | `ObjectDisposedException` |

库内不出现 `try { } catch { }` 吞异常，不出现 `Debug.Assert` 当契约。

### 5.7 外部像素契约：Native 与 Working 分离

`WorkingFormat` 只有三个，且**不打算扩张**——它不是「所有外部格式」的并集。外部数据与工作核心之间现在有一套独立的契约：

| 层 | 类型 | 回答的问题 |
|---|---|---|
| Native 表示 | `PixelFormatDescriptor` / `PlaneDescriptor` / `ImageDescriptor` | 数据**实际**怎么存：packed / planar / semi-planar、分量顺序、有效位与对齐、多字节样本字节序（`SampleEndianness`）、平面子采样、可见区域（`VisibleRegion`）、方向（`Orientation` 与派生 `DisplayWidth`/`DisplayHeight`）、像素密度（`Resolution`） |
| 色彩语义 | `MediaColorInfo` / `MediaMetadata` | 数字**意味着**什么：Primaries / Transfer / Matrix / Range / Chroma siting / ICC / HDR 静态元数据 / EXIF / XMP |
| 资源 | `PixelLease` / `PixelSurface` / `PixelPlane` | 内存归谁、活多久、谁释放（同步 `Dispose` 或异步 `DisposeAsync`）；多平面共享一个 owner，不重复释放 |
| 转换 | `ConversionPolicy` / `ConversionReport` / `YuvConversion` | 从 Native 到 Working 允许损失什么、实际损失了什么 |
| 入口 | `Image.FromSurface` / `ImageImporter.ToBuffer(PixelSurface, …)` | 外部帧**怎么进来**：packed 逐行重排（含 packed 4:2:2 YCbCr）、planar / semi-planar YCbCr 走它声明的矩阵与 range；同一份策略与报告，不另开一套规则 |
| 出口 | `Image.CopyTo(PixelSurface, …)` / `PixelSurface.WritableBytes` | 外部帧**怎么出去**：packed 逐行写回调用方的 offset / row stride；只读租约在入口拒绝，不做半帧写入 |

三条规矩：

1. **契约不依赖 codec 类型，也不依赖 codec 包。** 公开面已全部换成本库自己的类型：`PixelRect` → `ImageRect`、`ImageFormat` → `ContainerFormat`、`ImageOrientation` → `PixelOrientation`、`ImageMetadata` → `MediaMetadata`、`IDecodedImage` → `DecodedImage`，`PixelFormat` / `SampleFormat` 只在内部编码边界出现。转换集中在门面的 `MediaContractAdapter`，`docs/public-api.txt` 中 `Sdcb.` 计数为 0。`SimdImaging.Abstractions` 与 `SimdImaging.Processing` 都不再引用 `Sdcb.SimdCodecs.Abstractions`；`WorkingBuffer.TryCopyTo` 的行转换由本库自己实现，以 codec 转换器为黑盒基准逐字节核对。codec 包只出现在 `SimdImaging` 外观层。
2. **信息损失必须显式。** 默认 `ConversionPolicy.Strict`：降位深、色度重采样、Alpha 重解释、色彩变换、假定未声明的色彩，逐项授权。允许某损失不代表它没发生——`ConversionReport` 照记，且能回答「这次转换损失了什么」。YCbCr 遇到未实现的矩阵直接拒绝，不套一个「差不多的」矩阵——那会产出看起来正常的错色图。
3. **信息不能丢。** `LoadOptions.Conversion` 默认 `Strict`：降位、色度重采样、Alpha 重解释、色彩变换、假定未声明色彩，逐项授权。10/12-bit 源降成 Rgba8 走按有效位的重缩放，不走 codec 的取高字节（那会毁掉图像）。损失记在 `Image.Conversion`，源布局记在 `Image.NativeFormat`。转码默认保留 EXIF/XMP/ICC；显式退出时流式与物化路径在同一处剥离，含义一致。
4. **有界内存和逐字节一致仍是执行器的规矩。** 新契约只负责把数据**接进来**；进入 `WorkingBuffer` 之后，行带、融合、拒绝与报告规则一个字没改。

**原生执行窗口（2026-12-05）**：规则 4 管的是「进入 `WorkingBuffer` 之后」。一个 `Native` 源在进入之前还有一段窗口：布局无关的几何（裁剪 / 翻转 / 旋转 / 缩放）直接在 `PixelSurface` 的平面上完成，读的是 `Offset` / `RowStride` / `PixelStride`，产出另一个 `PixelSurface`，全程不经过 `WorkingBuffer`。所以它没有带、没有 halo、没有融合——一次整帧拷贝，能不能做由 `SurfaceCapability.Plan(descriptor, step)` 在租约之前判定，判定结果同时给出产出描述符，检查与执行不各算一套尺寸。窗口在第一次读取像素时关闭：`ImageImporter.ToBuffer` 把 surface 变成 `WorkingBuffer`，从那一刻起规则 4 一字不改。窗口内只允许「样本搬家」；任何依赖样本含义的操作（色彩、滤波、合成）都在窗口之外，只能读 `WorkingBuffer`。两条规则不冲突，因为它们约束的是不同的数据：surface 的平面是解码器给的，`WorkingBuffer` 的是本库的。

2026-12-02 补齐四个描述字段：`PixelFormatDescriptor.Endianness`（`SampleEndianness`，8 位样本强制 `LittleEndian`，多字节样本可声明大端）和 `MediaColorInfo.Hdr`（`HdrMetadata`：ST 2086 主控显示 + CTA-861.3 内容光级）。`TryCopyTo` 的目标字节序由描述符决定，不再假设宿主字节序；`HdrMetadata` 是值相等的引用类型，避免把 `MediaColorInfo` 这个高频拷贝的值撑大。`ImageDescriptor.VisibleRegion` 区分存储尺寸与可见尺寸（planes 仍覆盖整幅存储图），`ImageDescriptor.Orientation` 记录把存储像素转正所需的方向，`SwapsDimensions` / `DisplayWidth` / `DisplayHeight` 给出方向应用后的显示尺寸（EXIF 5..8 交换长宽），`Resolution` 带上声明的像素密度与单位；`PixelLease` 与 `PixelSurface` 都实现 `IDisposable` / `IAsyncDisposable`，异步调用方可以用 `await using` 表达同一份单一 owner 生命周期；取消路径与长时循环的释放次数由 `PixelLeaseTests` 固定（`CancelledAsyncWork_StillReleasesTheLease`、`RepeatedSurfaceLifecycle_ReleasesEachOwnerExactlyOnce`）。

2026-12-02 契约有了第一个消费方：`Image.FromSurface`（`SurfaceImportOptions`）把外部 `PixelSurface` 直接变成 `Image`，此前 `PixelSurface` 只能到 `WorkingBuffer` 为止，任何算子都碰不到外部帧。packed 布局按 plane 的 `Offset`/`RowStride`/`PixelStride` 逐行读，深度只有一条规则（16→8 取高字节，有效位不足的按有效位重缩放，MSB 对齐先右移），与 `TryCopyTo` 对称；8 位 planar 展宽成 16 位样本时从 `IPixelPool` 租用，4K 一帧的分配从 24.3 MiB 降到 1 KiB（见 `measurements.md`）。方向与密度随描述符进入 `Image.Info`，转换后只剩 primaries / transfer / ICC / HDR，矩阵与 range 标记为 `Identity` / 全范围——那是像素现在的事实，不是对它们的假设。明确拒绝而不是猜的三种输入：预乘 alpha（工作核心是 straight）、planar 平面声明了加宽 pixel stride（转换按样本逐个索引）、以及 float 目标格式（这一层没有 tone 策略）。`AotSmoke` 的 `import.surface` / `import.planar` 哈希把它钉在 ILC 下。

2026-12-02 同一天补上出口：`Image.CopyTo(PixelSurface, …)` 写指定帧（默认第 0 帧），`PixelSurface.WritableBytes` 只给可写租约。packed 目标复用 `WorkingBuffer.TryCopyTo` 的唯一一套行映射（Bgra / Rgb / Gray 的布局规则、16→8 取高字节），因此导入—导出—导入是逐字节闭环；16 位工作图写进 8 位表面仍需 `AllowBitDepthReduction`，并把损失记进返回的 `ConversionReport`。**窄有效位（10/12-in-16）不再是拒绝**：LSB 对齐按有效位重标定、MSB 对齐保留高位，两条规则与导入对称且双射（`NarrowDepthTests`、`TenBitDestination_MapsTheFullRangeValueIntoItsValidBits`）。**planar / semi-planar YCbCr 也是写目标**：`Image.CopyYuv` 把每个平面的 offset / stride 直接交给 `YuvConversion.FromRgba`，矩阵、range 与色度几何与导入是同一份声明，色度在子采样块内先平均再量化（`YuvExportTests`）。明确拒绝预乘 alpha、加宽 pixel stride、带 alpha 平面的 YUV 目标；只读租约在任何像素被写之前抛 `InvalidOperationException`。`AotSmoke` 的 `export.surface` / `export.yuv` 哈希把它钉在 ILC 下，4K packed 实测 28.4–36.1 ms、0 KiB 分配（见 `measurements.md`）。

2026-12-05 入口开始按表示决策，而不是按类型。此前 `Image.Load` 一定产出 `WorkingBuffer`：解码器给出什么布局，到了门口都变成 RGBA，`PixelSurface` 只活在 `FromSurface` 这一条旁路上。现在 `LoadOptions.Representation` 可以选择 `Native`：解码止于 surface（有平面解码器时是 Y/Cb/Cr 三平面，否则把 codec 的交错光栅拷进自有租约），`Image.Representation` / `Image.Surface` 说出真相，`Image.Format` 是「第一次读取会转成什么」。首次读 `Pixels` 时才走 `ImageImporter.ToBuffer(PixelSurface, …)` —— 与 `FromSurface` 同一条边界、同一份策略和报告 —— 转换完释放原生租约，并把描述符改写成产出的缓冲区（`NativeFormat`）。计划侧由 `CompileOptions.SourceSurface` 记录这次导入：`PlanExplanation.Representation` 里是一段 `Surface`、一段 `Import`、再一段 `Working`，所以转换从「入口的常量」变成「计划里说得出口的一步」。默认仍是 `Working`：普通 RGB/JPEG/PNG 路径的字节、报告、分配都不变（`NativeRepresentationTests` 把 8/16-bit 的 Working 与 Native 两条路逐字节比对）。三条边界明确拒绝而不是近似：多帧源（逐帧只有 codec 合成的 RGBA）、float 源（surface 边界没有 tone 策略）、以及 `ImageTranscode` 的 `LoadOptions`（它从 codec 拉行，没有 surface 可交）。窄有效位（10/12-in-16）在两条路上不是同一种容器约定：`Load(Working)` 保留解码器的 0..1023，surface 边界把它归一化成满量程 16 位 —— 这是 `FromSurface` 早已固定的规则，`NativeFormat` 在转换后跟着改写，因此导出降位仍按产出的位深重缩放。

2026-12-05 补上 packed 4:2:2 YCbCr 的导入。此前 `NativeSurfaceImport` 与 `ImageDescriptor` 各自写着「YCbCr 永远不 packed」，
于是 YUY2 / UYVY / Y210 —— 视频管线里最常见的三种形状 —— 在入口被拒且说不出理由。现在 `ImageDescriptor` 认这一个
packed YCbCr 形状：宽度按 2 像素一组、偶数、平面按组计（`RequirePackedYuv422`），`YuvLayout` 多了一组
`lumaComponentStride` / `lumaOffset`，于是同一份 `ToRgba` 既能读 planar 的连续 luma，也能读组内隔一个的 luma，
色度落在组内的 `cbOffset` / `crOffset` 上。**布局表只有一份**：`PackedFormats`（`SimdImaging.Abstractions`）同时回答
「能不能读」「分量在组内第几位」「能不能写」，读侧（`NativeSurfaceImport`）、写侧（`WorkingBuffer.TryCopyTo`）和出口
白名单（`Image.CopyTo`）都问它，而不是各自列一张。它不覆盖 depth / 对齐 / 字节序——那是 `PixelFormatDescriptor`
的规则，对每种布局一样。出口是对称的：`Image.CopyTo` 把 packed 4:2:2 目标交给 `CopyYuv` 的同一条分支，`FromRgba` 用同样的
`lumaComponentStride` / `lumaOffset` / `chromaComponentStride` 写回组内位置，所以「packed 导出」与「等价平面导出」逐样本
相同（`PackedExport_MatchesTheEquivalentPlanarExport`），而带 padding 的行不会读错组（`PaddedPackedRow_ReadsTheSameGroups`）。

2026-12-03 两个打包边界的行写入器重写。原来的 `NativeSurfaceImport.Copy` 与 `WorkingBuffer.ConvertRow` 都是逐像素循环，
每个分量一次带分支的 `Read` / `Write`，导出侧还把 `format.Order` 的 `switch` 放在像素循环内部、每像素再调四次 `Narrow`
和四次 `WriteSample`。吞吐因此恒定在 400–750 MiB/s、不随尺寸变化——逐像素的签名，不是内存带宽的签名。现在格式属性
（分量宽度、目标宽度、顺序、深度规则）每次转换只算一次，然后按 `(分量宽度, 目标宽度)` 与顺序走专用循环；同布局同深度的
行直接 `Span.CopyTo`（循环写的就是本来在那里的字节，`CopyTo` 不是近似而是它本身）；`bgra8 → rgba8` 把四个字节当一个
32 位字做红蓝交换；导入的行再分给 `RowParallel`。1080p 导入 12.4–27.6 → 0.50–3.26 ms、导出 12.6–25.1 → 0.81–6.69 ms，
4K packed 导入 48.0 → 4.14 ms、导出 → 6.08 ms（见 `measurements.md` 的 `boundary` 一节）。**导出仍是单线程**：`RowParallel`
在 `Processing`，`WorkingBuffer` 在 `Abstractions`，依赖方向不允许反向引用，而另写一份行带策略会与执行器的那套漂移——
这是决定不是欠账，理由记在 `known-gaps.md`。这一轮没有换 SIMD，也没有换定点：`import.surface` 的 AOT 哈希与三档
`smoke-body-sha256` 在改动前后完全相同。

2026-12-05 契约第一次被算子层消费：布局无关的几何在 surface 上完成，不转 RGBA。`GeometryDescriptor` 带一个
`SurfaceStep`（只有裁剪、翻转、旋转、缩放四类步骤填它，参数随步骤走而不是从名字猜），`SurfaceGeometry` 逐平面按
`Offset` / `RowStride` / `PixelStride` 搬样本，产出一个紧凑的新 surface，`Image.ReplaceSurface` 把它的租约交给
图像，`ImageFrame.Rebind` 保留「首次读取会转成什么」和那份转换策略。

**决定权在编译器，不在入口。** `CompileOptions.SourceSurface` 把解码器的描述符交给 `PipelineCompiler`，它用
`SurfaceCapability.Plan` 逐步骤规划前导的布局无关段：能做的进 `SurfaceRun.Steps`（计划里是 `CompiledSectionKind.Surface`
一段，每步带着自己的产出描述符与字节数），第一个需要像素的步骤停在那里，`PlanExplanation.Representation` 的
`Import` 段就落在它前面；一段覆盖整条链的计划没有 `Import` 段，因为它一次都不转换。`ImagePipeline` 只执行计划给出的
那段（`Image.RunSurfacePrefix`），不再自己扫步骤、不再自己判断——加第 7 个布局无关算子只填一行 `SurfaceStep`，边界由
编译器落。`SurfaceCapability.Plan` 同时返回产出描述符，检查与执行不各算一套平面尺寸。

**布局表达不了，是退一步而不是整条链失败。** 一个步骤在某个布局上做不了（半块宽度、交错组、非方形子采样、float
平面），规划到它时前导段结束、链条转换一次，该步骤在工作缓冲上执行——结果仍然精确，代价是多一次转换，而这次转换
在时间线里是 `Import` 段的 `Reason`（`SurfaceCapability` 给出的拒绝理由）。只有**调用方的错误**（矩形越界、目标尺寸
非正）才抛 `ArgumentOutOfRangeException`，因为转换一次并不能让一个不可能的请求变成可能。

**每条规则按布局写，因为"翻转"不是一次字节反转**：planar 平面反转组序；semi-planar 的色度平面反转 Cb/Cr 对
的顺序而**不动**对内的顺序；packed 4:2:2 反转组序**并**交换组内两个 luma 样本（`SwapLuma`，位置由
`ComponentOrder` 决定，不是猜的）。四分之一转只在每个平面都是一个样本一组时成立：semi-planar 的色度对和
packed 4:2:2 的组是横向构造的，转 90° 会让组变成竖向，布局表达不了。

**判据不是"看起来对"**：`NativeGeometryTests` 要求裁剪、水平/垂直翻转、180° 与 90° 旋转在原生路径与工作路径
下逐字节相同（4:2:0 对齐到 2×2 块时，先变换后转与先转后变换是同一幅图），并断言这条路只租一次、没有整帧 RGBA
缓冲。缩放的判据不同：它不能与工作路径逐字节比较（工作路径的 luma 是 RGB 重建出来的），所以参考实现是**同一份
`WeightTable` 上的直接二维卷积**——没有 band、没有 scratch、不跨目标行复用水平结果，差的正是实现结构；1:1 缩放
另外要求逐平面字节不变。拒绝面由 `SurfaceCapability.Plan` 给出（直接调用 `SurfaceGeometry` 时是
`NotSupportedException`）：不对齐子采样网格的矩形、不是整块数的水平翻转、声明了可见区域的 surface、把交错组当单
通道重采样、float 平面。AOT 名单加了 `crop.native` / `flip.native` / `rotate.native` / `resize.native` 及各自的
`.surface` 哈希。混入任何非布局无关步骤时，前导段之后的链条回到原来的路径（转换一次，时间线里是一段 `Import`），
不新增第二条执行器。

2026-12-02 P0 的最后一种布局落地：`YuvLayout` 多出 `ChromaComponentStride` / `CbOffset` / `CrOffset`，同一个色度行循环既读三平面也读 NV12/NV21 的交错对（planar 是 stride=1、两个 offset 都是 0，原有逐字节结果不变）。`ImageImporter.ToBuffer` 对 `ImageLayout.SemiPlanar` 给出独立入口，16-bit P010 直接读租约里的交错样本，8-bit NV12 展宽到池化 scratch；交错 plane 的 `PixelStride` 必须是两个样本，奇字节 stride 被拒绝。`AotSmoke` 的 `import.semiplanar` 与 `import.planar` 哈希相同，就是 ILC 下的逐字节等价证明。

导入边界：`ImageImporter.ToBuffer(DecodedImage, …)` 是四个解码入口共用的唯一转换实现（`DecodedImage` 对外只讲本库类型，内部借用 codec 像素）；`TryImportPlanar` 保留 codec 的 Y/Cb/Cr 三平面与它声明的矩阵、Range、siting。**带 alpha 的文件不走这条路**：平面契约只有三个平面，codec 的 `PlanarInfo` 也没有 alpha 平面，所以 `TryImportPlanar` 在头部报出 2 / 4 个通道时直接返回 `false`，由调用方退回 RGBA 解码——悄悄丢掉 alpha 会让透明帧变成不透明，这是拒绝而不是近似。导出边界：`ImageExporter.Encode` 是唯一的编码实现，`Image.Save` / `Image.Encode` / 行式与 tile 写入都走它，编码器选项只在那里构造一次。

2026-12-02 P4：原生平面数据按自己的 offset / stride 就地转换。`YuvLayout` 新增 `LumaRowStride` / `ChromaRowStride`（以样本计，0 表示紧凑），`YuvConversion.ToRgba` 用它们定位每一行；`PixelSurface.Bytes` 暴露整块租约（含行间 padding），`ImageImporter.ToBuffer(PixelSurface, …)` 因此可以直接读解码器带对齐 padding 的 16-bit 平面，不再先复制成紧凑布局（8-bit 平面仍要加宽到 16-bit 样本，那一次拷贝是格式要求，不是 stride 造成的）。证据：`YuvConversionTests` 用 4 组（4:4:4 / 4:2:0 × 8-bit / 10-bit，含 limited range）把 padding 填满哨兵值后要求与紧凑布局**逐字节相同**、损失报告相同；4K 10-bit 4:2:0 实测就地 265–278 ms，复制后再转换 276–299 ms，少 23 MiB 临时内存。padding 永不被当作像素读，`SpanShorterThanTheStridedRows_IsRejected` 与两条 stride 下界校验固定这一点。

2026-12-02 实测记在 [`known-gaps.md`](known-gaps.md)：默认依赖的 `Sdcb.SimdCodecs` 2.1.0 没有注册平面解码器、也没有注册 AVIF 编码器，所以 `PlanarImportTests` 按事实跳过，不伪造通过。真实文件验证走**可切换的 codec 源**：`-p:CodecSource=local-main` 直接引用本地 codec main 构建出的 DLL（`Directory.Build.props` 里的条件 `Reference`，不进仓库、不改默认依赖），`SIMDIMAGING_AVIF_CORPUS` 指向语料目录后 `RealAvifPlanarTests` 逐张校验 SHA-256 并比对字节。2026-12-03 用这条路查出并修掉了 BT.2020 NCL 被当成 BT.709 的系数错误；它现在是 `gates.sh` 的第 7 步，本地 codec main 与语料都在时真实执行，缺任一项打印 SKIP。

---

## 6. 内存与执行模型

### 6.1 一张图的稳态

```
Load:
  decoded (codec 池)  ──PixelConverter 一次──►  WorkingBuffer (SimdImaging 池, tight)
处理:
  A ──op──► B ──op──► A ──op──► B     (ping-pong，2 张 scratch)
输出:
  B 直接成为 Image 的帧 buffer（不复制）
Save:
  WorkingBuffer(=IMemoryOwner) ──► RasterImage.Wrap ──► encoder.WriteRows
```

设计目标：稳态分配 = 0，唯一允许的分配是权重表首次构建、`PlanReport` 文本、以及用户显式调用的 `Clone/ToArray`。**2026-11-11 实测未达成**：流水线 7–39 KiB/op、Rgba16 单算子 0–15 KiB/op（见 `known-gaps.md` §「M2–M4 出口条件核验」）。**2026-11-15 在 M10 融合路径上重测仍未达成**：`AddPointLut` LUT 折叠稳态 ≈4.3 KiB/op（§1.3 字面尺）/ ≈6.0 KiB/op（进程级），`degree=1` 下限 2144 B/op；残余为 per-call 执行计划重建（详见 `known-gaps.md` §「M2『点算子融合后分配』重测与判定」）。**2026-11-26**：0 B/op 经复核确认不可达（残余是包装与调度），出口条件改为「融合点链单 worker ≤4 KiB/op」，实测 256 B/op，由 `AllocationBoundTests` 守护。

### 6.2 并行

- **行带切分，不用 work-stealing**：`band = ceil(height / workers)`，第 i 个线程处理固定行区间。每像素只依赖输入 → 并行度不影响结果。
- 每个算子声明 `IsRowParallelSafe`（默认 true）；误差扩散抖动、串行 K-means 标注 false，单线程跑，且扫描序写死。
- `MaxDegreeOfParallelism` 之外不读 `Environment.ProcessorCount`（否则同一台机器换容器结果就变）。

### 6.2.1 什么时候融合

> 本节阈值、RunWindow 调度与跨段快照是 2026-12-12 共同行引擎接入前的历史设计和测量。
> 现行规则见 §6.2.4 和 §6.3.8。连续局部步骤由物理计划比较单组和分组代价，旧数字不外推为当前表现。

融合省的是**中间图**，花的是一遍里多出来的窗口和按带调度。它不是免费的，所以由计划自己判断，不是一律打开。
判定在 `FusionDecision.ShouldFuse`，`ExecuteOptions.ForceFusion` 可以覆盖（等价性测试用它把两条路径压在
同一批输入上）。

`fusion` 模式实测的「计划 ÷ 逐次」（< 1 表示计划更快），四档尺寸 640×360 / 1920×1080 / 3840×2160 / 7680×4320：

| 链 | 640×360 | 1920×1080 | 3840×2160 | 7680×4320 | 说明 |
|---|---|---|---|---|---|
| 3×3 ×2 | 0.42× | 0.41× | 0.38× | 0.34× | 小核：带内保留 halo 行，省掉两次整图往返 |
| 3×3 ×3 | 0.41× | 0.35× | 0.37× | 0.50× | 同上 |
| 模糊 σ=3 + 2 点 | 1.10× | 0.99× | 0.94× | 1.32× | 算术是主成本；8K 慢 32%，但省下 127 MiB |

规则：**没有 halo 的链直接融合**（没有窗口要重算，只省一张整图）；有 halo 的链只在「同一执行段内被融合省下的整图中转、
按源格式每像素字节计，超过 60 MiB」时融合（2026-12-11 从 64 MiB 调低；4K Rgba8 的三步 blur→point→point
累计避免约 63.3 MiB 的整图中转流量，进入单一融合段；下方旧测量仍保留原协议）。两个乘数都曾经写错：字节数固定按 4 算（`Rgba16` 少算一半、`Rgba32F` 少算
四分之三），中间图数按 `步数 − 1` 算（`Global` 步会把链切开、每段各自融合，只有段内步数才算数）。2026-11-25 起按
连续可带步骤段（与 `FusionPlanner` 同一规则，但不分配分段表）和 `source.Format.BytesPerPixel()` 计算。
不融合时按**核数**而非融合窗口切带（`StepwiseBandCount`），否则 360 行的图只切出 3 带、只用 3 个核。

**默认并行窗口总量（2026-12-11）**：`FusedExecutor.Schedule` 同时服务执行与结构窗口估算。对有 halo 且至少
1024×1024 pixels 的图，窗口请求总预算为 `clamp(frameBytes, 16 MiB, 32 MiB)`；如果一对窗口本身已超过该数，
仍允许这一对，预算约束并发数量而不拒绝合法窗口。超预算时减少同时持有窗口的所有者，增加同一窗口内的行协作度，
保持总并行度不超过原来解析出的 degree。每一步的行任务完成后再执行下一步，仍调用原来的 `RunWindow` 与 halo 递推。
小工作集沿用原来的带并行；无 halo 的默认点链仍使用 cache 带策略。
几何估算与具体计划现共用 `ProcessingPlan.ResolveBandRows`，再调用 `ExecBandRows`，避免共享预算对带高敏感时，
固定 128 行估算与运行时像素 / halo 带策略产生低报。窗口请求预算不包括输出、算子 scratch、池额外容量与闲置保留，
不是 RSS 上限；算子 scratch 继续另计，估算保留保守余量。
4K 三条代表滤波链的两轮活动峰值、冷峰值和预热驻留均低于 ImageSharp；32 步跨段链与 1080p 仍有空间缺口，
数字与吞吐验收见 [默认并行窗口复测](measurements.md#默认并行窗口总量修复与复测2026-12-11)。

**融合分段与整图所有权分开（2026-12-12，历史方案，已由 §6.2.4 替代）**。当时 halo 预算决定计算段，段边界本身不再要求另一张整图。
`CompiledExecutionPlan` 为能够复用结果的连续同尺寸段缓存一份 `FramePlan`，保留原来的 `Sections` 诊断与流式 stage；
`CompiledPlanExecutor` 把这段所有权交给同一个 `ProcessingPlan`。第一段从调用方的不可变输入生成一张 owned 结果，
后续满足局部读取契约的多步融合段通过 `FusedExecutor.ExecuteOwned` 更新它。几何、格式变化与不满足条件的步骤继续建立独立输出。

内核依然读写不同的视图：每个所有者持有输入窗口与 scratch 窗口，多个步骤继续交给 `RunWindow`。
读取窗口后先保留下一带需要的原始重叠行，输入窗口在第一步消费后就可以成为后续步骤的 scratch；
启动并行任务前保存所有所有者交界处的原始 halo，避免相邻线程读取已更新的整图行。
保留量是两块窗口、必要的 `2 × Σhalo` 原始重叠行与交界快照，全部通过调用方的 pool 租还。
`ScheduleOwned` 把窗口、重叠行与交界快照一起计入并发预算；执行与 `MemoryEstimator` 读取同一份调度。
其并发预算取一张 frame 与 32 MiB 中较小者，单个合法窗口组仍允许超过预算，算子 scratch 继续另计。
`WorkspacePlanner` 按相同的 frame 所有权估算，避免编译入口仍按两张整图收费。

单步算子保留原有的并行切分；`PlanObserver`、`AllowFusion=false`、整图读取、全局或有状态契约继续使用原有路径。
`ForceFusion` 会跳过通常的 halo 分段，不能用它证明跨段复用已经覆盖。
回归测试同时覆盖显式跨段窗口和默认策略实际切出的两段，AOT 哈希清单包含三种格式的默认跨段链。
[两轮跨段复用复测](measurements.md#跨融合段整图复用复测2026-12-12)确认了活动缓冲的下降，但冷进程 RSS 的改善较小，1080p 短链与无 halo 链仍有缺口；请求内存预算仍然不是进程 RSS 上限。

峰值与总分配量实测（`peakmem` 模式，独立子进程，`ForceFusion=true` vs `AllowFusion=false`，三次取中位）。
**两个数列说的是两件事**：峰值是进程某一瞬间真正占着的内存（要多大机器），总分配量是这次调用累计向 GC
要过多少（GC 要做多少活，和耗时同向）。

| 链 | 1080p 峰值 | 1080p 总分配 | 4K 峰值 | 4K 总分配 | 8K 峰值 | 8K 总分配 |
|---|---|---|---|---|---|---|
| 点 ×5 | 22.2 / **18.3** | 21.2 / **16.1** | **56.2** / 65.6 | **56.1** / 64.1 | **157.1** / 255.4 | **157.1** / 254.1 |
| 3×3 ×3 | **37.2** / 44.1 | 43.9 / 44.5 | **101.1** / 131.0 | **136.0** / 153.9 | **370.4** / 439.6 | **413.4** / 447.8 |
| 模糊 σ=3 + 3 点 | **30.9** / 42.7 | **41.7** / 45.7 | **93.2** / 130.8 | **123.6** / 155.3 | **234.1** / 447.5 | **268.3** / 452.6 |

（MiB，融合 / 逐步；**粗体**是该列更小的一侧。）

**8K 下融合把三条链的峰值都压到逐步的 52–62%。** 逐步执行不会同时驻留 N 张——池子把上一张还回去再租下一张，
峰值是**两张**；融合省下的是其中一张的大部分，自己付「输出 + 每 worker 窗口 + 每步 scratch」。

- **1080p：分链而定。** 点链仍更费（0.82×），3×3 与模糊链已转为更省（1.18× / 1.38×）。
- **4K：三条都省**（1.17–1.40×）。
- **8K：省 19–91%**，两个指标同向。

`ShouldFuse` 的流量门槛仍然成立，但今天的实测把它变成了保守的一侧：真正花钱的是点链在 1080p 以下的融合，
而那条支路正是**不**融合它们的地方。内存优化之前，1080p 三条链全部更费；现在只剩点链。

### 6.2.2 带高按像素定，不按行

> 本节融合带高与累计 halo 限制属于旧窗口重跑路径。独立条带会重启水平滤波，连续行链则跨块保留 ring。
> 两种路径的作用范围和计算公式见[理论基线 §2](theory-baseline.md#2-从算子语义推导调度区间)。

分带的窗口是给 cache 用的，所以它的尺寸该用**像素**表达。`DefaultBandRows = 128` 是 1080p 下的直觉：
1920 宽是 245 K 像素，7680 宽就是 983 K —— 早期可分离滤波每个 worker 要三块浮点平面，8K 下每块 **15.7 MiB**。
当前滤波已使用下述行环与 512 列条带；这个历史成本解释带策略的起点，不是当前 scratch 公式。

`DefaultBandPixels = 128 × 1920`，带高取**两个上界中更紧的那个**：

```csharp
byPixels  = DefaultBandPixels / width;      // 宽图：让一条带留在 cache 里
byThreads = height / RowParallel.Degree;    // 矮图：保证带够分给每个核
bandRows  = clamp(min(byPixels, byThreads), 8, 1024);
```

只有像素预算时，640×360 会算出 384 行——整张图一个带，融合退化成单线程。两个上界一起才同时满足
「8K 下 32 行」和「640 下 22 行」。调用方显式设 `BandRows` 时按调用方的值。

**`BandRows = 0` 才是「自动」**（2026-11-27）：0 是唯一的哨兵，任意正值——128 也包括——都是调用方的字面几何，
一路透传到编译层与区域/行泵；`DefaultBandRows = 128` 只是策略在 1920 宽上的落点，不再是「默认值」。这条约定同时
覆盖 `ProcessingPlan.BandRows`、`CompileOptions.BandRows` 与 `ExecutionRequest.BandRows`，否则同一个 128 在不同层
会有两种含义。

策略之上还有两个按实测加的修正，都只作用于融合段：

- **halo 预算**：单段 `Σhalo > 32` 行不融合。窗口是 `band + 2×Σhalo`，每个带都要把整条链在重叠上重跑；
  20 步链（Σhalo = 52）实测融合 252 ms、逐步 151 ms（1080p），4K 986 / 605 ms。
  **超预算的 run 不再整条退回逐步**：按预算贪心切子段，每段再用同一张决策表判一次，所以长链的廉价前缀照样融合。
  `[h=5 ×5, h=20 ×3]` 变成「5 步融合 + 3 步逐步」，而不是 8 步全部逐步；子段边界是一整帧，字节结果不变。
- **带高**：仍融合的段取 `max(策略带, 4×Σhalo)`，把重叠压到 1.5 个带以内；**全部零 halo** 的融合段改为
  `192 KiB ÷ 每行字节`（夹 8–16 行），1080p 16 行、4K 12 行。零 halo 时带循环是纯流式，决定快慢的是两块缓冲
  能否留在 cache：四步点链 67 行 8.14 ms → 16 行 5.81 ms（对手 5.73 ms）。
- **带高同时受带数约束**（2026-11-28）：`4×Σhalo` 只保证重叠小，不保证还有 worker。融合段的并行度就是带数
  （`ForBands` 起 `min(degree, bands)` 个 worker），所以带高上界取 `min(4×Σhalo, max(策略带, height/4))`——
  至少留 4 条带。强制融合带扫描：1080p 20 步链（Σhalo 52）208 行 = 5 带 180 ms，180 行 = 6 带 170 ms，规则不影响
  1080p 的落点；1920×400 同一条链 208 行只有 2 带、~135 ms，96 行（5 带）只要 100 ms。矮图上 64 MiB 流量规则通常
  已经拒绝融合，所以这条只对 `ForceFusion` 或极长链生效。

`chainpeak`（8K，16 worker，三条链，总分配量，确定性）：

| 链 | 改前 | 改后 |
|---|---|---|
| 3×3 ×3 | 736 MiB | **413 MiB（-44%）** |
| 点 ×5 | 223 MiB | **157 MiB（-30%）** |
| 模糊 σ=3 + 3 点 | 522 MiB | **268 MiB（-49%）** |

（一张 7680×4320 的 `Rgba8` 是 126.6 MiB。）

时间是**白拿的**：8K 下带高 128 / 64 / 33 分别是 836 / 794 / 833 ms，差别在噪声内。

**但这条规则只属于「带数就是并行度」的执行器。** 带泵与区域执行器是**顺序出带**、带内按行并行，带高必须大到
让带自己的行循环填满机器，否则每个算子都在调用线程上串行跑，而且不报错。实测 512 宽的 3 步链：64 行带
14.8–36.8 ms，192/256 行带 **3.0 ms**（同一批像素）。因此它们用另一条规则（`SequentialBands`）：

```csharp
byWorkers = degree × RowParallel.RowsPerWorker;          // 32 行/worker
byPixels  = ceil(MinWorkPixels / width);                 // 64 K 像素，否则 RowParallel.For 不进并行
byBudget  = 4 MiB / (width × bpp);                       // 一个窗口的上限
bandRows  = min(max(byWorkers, byPixels), byBudget, height);
```

1080p 下两者都算出 128–256 行，差别在噪声内；512 宽的区域从 3–5× 慢变成与整图同价（见 §6.6.5）。

配套的两步：

- `ImageOp.Into`：分带适配器原本让算子自己租一块窗口缓冲、算完再把属于自己那几行拷出来。接了这条路的算子
  直接写进执行器给的目标，每带每步省掉一次中等分配加一次整带拷贝。8K 单步实测（张 = 126.6 MiB）：

  | 算子 | 接之前 | 接之后 |
  |---|---|---|
  | Sobel | 2.07 张 | **1.06 张** |
  | Emboss | 2.07 张 | **1.06 张** |
  | Median3x3 | 2.07 张 | **1.00 张** |
  | Erode3x3 / Dilate3x3 | 2.07 张 | **1.08 张** |

- `Separable` 的行环：整条带（`bandRows + 2·radius` 行）压成 `2·radius + tileRows` 行的环形缓冲，tile 的竖排
  优化因此保留。8K 单步模糊 446 → **326 MiB（-27%）**，Sharpen 427 → **307 MiB（-28%）**。
  2026-12-11 又把环的宽度限制为带左右 halo 的 512 列条带，跨列条带复用同一组 float scratch，
  `SeparablePlanWorkerScratchBytes` 同步按条带宽度申报；tap 累加次序不变。融合窗口则由 `FusedWorkspace`
  打包到目标上限 64 MiB 的 slab，避免每块 worker 窗口分别承担池容量取整；单个窗口超过上限仍照常分配。
  两轮冷峰值、预热驻留与吞吐的验收边界见 [实测结果](measurements.md#融合窗口与滤波列条带复测2026-12-11)。

对手对照（`peakmem`，8K，独立子进程，一张图 126.6 MiB）：

| 算子 | 我方 | ImageSharp | |
|---|---|---|---|
| invert | 127.8 | 130.8 | 1.0× |
| grayscale | 127.9 | 130.8 | 1.0× |
| **gaussian-blur** | **185.5** | 265.9 | **1.4×（我们更省）** |
| resize-bicubic | 46.9 | 39.8 | 0.8×（差 18%，速度快 2.2×） |

`Resize` 的 scratch 也从「每个 worker 一整条源带」改成 `taps + 2` 行的环：8K→960×540 的峰值从
94.3 MiB 降到 **46.8 MiB**，耗时 260 → 269 ms（噪声内）。之前那 94 MiB 是**带重叠重算**的代价——
带宽小就要在每带边界重做 `2·taps` 行，所以「内存小」和「时间快」被绑成了二选一；环让每个源行只被水平
缩放一次，两个指标同时改善。

  等价性由 `DestinationKernelTests` 守住：两跳链 vs 逐步调用逐字节比较，覆盖 bandRows 1/4/5 × degree 1/3/4。
  故意把目标行偏移写错一行会让其中 4 个测试变红——这条路确实被测到了。
- `Sharpen` 的合成写回模糊图本身（逐元素，读写同一行），不再多租一张整图：单步 569 → 427 MiB（4.50 →
  3.37 张，-25%），并把它原本丢掉的 `pool` 参数接上。

### 6.2.3 一次执行会走哪条路：全条件表

代码里有四条开关——**要不要保留原生表示**、**要不要融合**、**要不要分带**、**要不要走算子的整图形式**。
前三条互相独立，整图形式只在单步链上生效，表示这一条只在源是 `Native` 时生效。
任何一次「为什么这条路慢」的问题，先在这张表里定位，不要拿两个不同路径的读数直接比。

| 条件 | 走向 | 并行度来自 | 代价 |
|---|---|---|---|
| 源是 `Native` + 前导段都是布局无关几何 | surface 路径：逐平面搬样本，不转 RGBA | 无（整帧拷贝，单线程） | 一次新 surface，没有 RGBA 帧 |
| 源是 `Native` + 之后还有需要像素的步骤 | 前导段之后转换一次，再走下面任一条 | 同所选路径 | 一次 RGBA 帧，只覆盖前导段之后的部分 |
| 链为空 | 直接复制 | 拷贝本身 | 一次全图拷贝 |
| 单步 + 算子有整图形式（`Kernels.WholeImage`） | 整图直调 | **算子自己**（`RowParallel.For`） | 无计划、无分带、无核派发 |
| 单步 + 无整图形式 | 计划，逐步 | 带数或列 owner 数 | 按绑定布局执行 |
| 编译段内只有一个可分离滤波步骤 | 自动比较行带与列分区 | 按工作集、支撑重算和调度成本选择 | 列布局直接借用输入和目标 |
| 多步 + `ForceFusion` | 合法局部段走共同行链 | 列 owner 数 | 尾行、至多两块窗口、列边界支撑与算子 scratch |
| 多步 + `AllowFusion=false` 或存在 observer | 逐步 | 带数 | 每步一张中间帧 |
| 多步 + 类别边界（Global/几何步骤） | 按语义边界切段 | 各段自己的调度 | 边界可能落帧 |
| 连续多步 + 可带、无状态、有限支撑 | 比较共同行链与多组执行 | 各组单独绑定行带或列 owner | 见 6.2.4 |
| `MaxWorkingBytes > 0` 且步骤未声明 scratch | 抛异常 | — | 估计值只是下界，拒绝放行 |

**表示是每帧的，判断却只有一处（编译器）。** `ImageFrame.Representation` 是每帧的事实；`Image.Representation` 报告第 0 帧，因为一份编译好的计划只按一个描述符规划、只跑一帧。多帧源在入口就拒绝 `Native`（逐帧只有 codec 合成的 RGBA），所以今天不存在混合表示的序列；一旦允许，判断就沿 `ImageFrame.Representation` 下沉，表示进入计划重编译的 key——`FrameSequence` 已经按形状重编译，表示是同一个 key 的一部分，`ImageBatch` 现在也把表示和平面几何一起算进「一份计划服务哪些源」的边界。

**一帧是计划的边界，所以入口要么选帧，要么拒绝。** `Apply` / `Mutate` / `ImageBatch` / `Save` 早已对 `FrameCount > 1` 抛 `NotSupportedException` 并提示 `KeepFrames`，`Pipe()` 现在也一样：带步骤的链不再悄悄只返回第 0 帧。identity 链（`Pipe().ToImage()` 没有任何步骤）仍然复制整段，因为它没有计划，也就没有「一帧」的问题。

**表示的代价模型是一张能力表，不是一次搜索。** 规划只问一个问题：当前布局能不能表达下一步。能，就在 surface 上做（零转换）；不能，就在那里转换一次（工作路径对每个算子都精确，退回它不会产错图）。今天没有第二种策略可供比较——「先转再裁」永远比「先裁再转」多转换像素，所以不存在需要全局搜索的权衡；写一个代价模型只会是在和一个不存在的对手比较。将来若出现一个能直接读平面 YUV 的算子，第二个策略才存在，而接口已经固定：`SurfaceCapability.Plan` 是唯一的判定函数，`SurfaceRun` 是唯一的产物，增加策略不改计划模型，也不改 `PlanExplanation` 的形状。

**共同行链按组分区，各级内核不再启动行协作。** 整图每组调度一次，前向和区域源各组每块同步一次。
旧 `RunWindow` 的「外层 owner + 每步 RowDegree」已删除。owner 数受列宽、累计水平支撑与结构窗口预算共同约束，
无支撑的整图组可按行分区。owner 数是计划任务数，不能直接充当 CPU 核数。

以下 `Emboss → Sobel` 数字是采用带内串行调度时的历史测量，说明该调度下单带会丢失并行度，
不能外推成当前所有单带执行的行为：

| 尺寸 | 默认带高 | 16 带 | 单带 | `Pipe()` 直写 |
|---|---|---|---|---|
| 640×360 | 3.78 ms | 4.73 ms | **13.50 ms** | 5.32 ms |
| 1920×1080 | 39.2 ms | 35.2 ms | **130.7 ms** | 34.8 ms |

`StepwiseBandCount` 因此按 `min(Degree, height / 32)` 切带，而不是沿用融合窗口的带高——融合窗口是「一带装下所有
halo」用的，拿它切逐步路径会切出几带、只用几个核。

> **一个仍然存在的缺口**：单步计划（`new ProcessingPlan().Add(op).Execute(...)`）不走 `Direct`，它按带执行。
> 实测 1920×1080 的 Median3x3，同进程三条路径：算子直调 **0.75 ms**、`Pipe()` **0.95 ms**、单步计划 **1.06 ms**。
> 但计划路径**不该为此加一条 `Direct` 捷径**：点算子在计划里走 LUT 表核，比 `Direct` 的浮点路径快 24%
> （同尺寸 brightness：直调 1.69 ms、`Pipe()` 1.79、计划 1.29）。加捷径会让最常见的点算子退 30%。
> 数字与重跑命令见 `docs/measurements.md`。

### 6.2.4 共同行推进核心（2026-12-12）

整图、前向行源与区域源共用 `RowChainGroup` / `RowChain`。它替代窗口重跑、`FusedInputCache` 与跨段原地覆盖快照；
旧实现已删除。连续、无状态、有限支撑的步骤构成可融合区间，按成本选一个或多个组。累计 halo 超过 32 不触发固定切分。`Global`、`Composite`、
整图读取与调用/源顺序状态仍是语义边界。`AllowFusion=false` 与 `PlanObserver` 保留逐步执行，作为独立参考。

普通邻域步骤各保留 `min(height, 2*HaloY)` 输入尾行，可分离滤波步骤保留水平 ring；首级借用源窗时不再分配输入尾行。按列分区的行链复用至多两个批量窗口。下游请求一块输出时，先逆向计算各级
截至哪一行，再从源到目标顺序推进；每级每块至多调用一次，已经产完的级跳过。首次启动整批预填累计支撑，
不再递归拆出短 tail 请求。单 owner 内每个中间输出行只产生一次。设块高 B、每级 halo h_i，保守窗口行数为：


```text
bulkRows      = min(height, B + 2*sum_i(h_i))
windows       = min(2, steps + 1 - borrowFirst - directLast)
tailRows      = sum_nonseparable_except_borrowed_first(min(height, 2*h_i))
columnPaddingRows = windows > 0 && any(HaloX > 0) ? 1 : 0
workspaceRows = windows*bulkRows + tailRows + columnPaddingRows
```

列切片保留完整末行 stride，额外一行保证紧凑池返回精确长度时最后一个 owner 也能合法切片。
这是结构窗口，不含输出帧、算子 scratch 与池容量取整。前向/区域源还持有一块
`min(height, B + 2*sum_i(h_i))` 的源行缓存；`PlanRowSource` 另持有一个 B 行输出块。
单 owner、零竖直 halo、首级需要输入副本且源行能放进已绑定窗口时复用该窗口，右缘不足一块的 tile 保留原 stride。

`RowChainGroup.Plan` 一次决定列分区、读取列数、块高与窗口/scratch 预算，执行和三种入口的估算共用它。
整图每个 owner 只调度一次，按行顺序推进；前向与区域源每次发布一块源行后同步一次，各级内部不再开行并行循环。
横向支撑区在列分区边界仍有重复计算，所以多 owner 不能宣称全图每个像素只算一次。

块高在布局阶段钳到真实图高；高度为 1/2 的源和调用方指定 `BandRows=64` 均不得创建超高输出切片。
Rgba8 LUT 在调用准备阶段生成，分块内直接写目标，不再因窗口小而走结果缓冲适配器。

worker 的 float scratch 由执行租约持有，不随 ThreadPool 线程迁移而散留。全部已归还租约共享默认 64 MiB 闲置上限，
由 `MemoryBudget.SetExecutionScratchLimit` 配置，`Snapshot` 报保留量、上限与活动租约数；`Trim` 清理全局闲置租约。
原有直接算子的 thread-local scratch 仍是每线程 64 MiB、单块 32 MiB；这两项不是同一个预算。
大像素池另有 256 MiB 闲置预算，小块仍归 ArrayPool。活动块照常提供，超出闲置预算的块在归还时丢弃。

每级列范围按最终 core 与该级及下游的累计 HaloX 规划；上游输出留在同一窗口坐标系中，下游逐级收窄读取和计算范围。
末级 Point 只处理最终 core 列。相邻 owner 的支撑仍然重叠，不能宣称所有水平输入只滤一次。

Gaussian / Box 的水平 float ring 由各级持有，以原图行号索引；跨块保留已经完成的水平行。
该状态属于 RowChain，不存入 ImageOp 或共享计划，失败/取消也随执行租约释放。估算把各级 ring 请求相加，
再加单次临时 scratch 的最大值和共享表。每级 ring 只按有效输出宽度及实际行距计费，输入转换行按完整支撑宽度计费。
保留 ring 会增加活动 scratch，不能沿用修正前的完整活动量和 RSS 数字。

前向和区域的 Point 自动块高由 2 MiB 行数据、256 行和四分之一图高共同限制。整图独立行的临时窗以 192 KiB 为目标。
整图帧链的连续组按 4 MiB 发布目标与四分之一图高选择块高；前向源和区域源的连续组仍按 `DefaultBandPixels` 限定发布载荷。`MinBandRows` 和需要重算整窗的适配器可抬高下限，连续的可分离 ring 没有独立行带的 `8r` 下限。
显式 `BandRows` 维持调用方给定的带高，末带按剩余行数裁短。列分区的窗口与全部并发 scratch 共同决定 owner 数，
布局软目标和工作集硬上限见 §6.3.8。

2026-12-12 的路径及测量见[共同行推进复测](measurements.md#共同行推进正式接入复测2026-12-12)。
2026-12-15 的分区、存储、跨段交接与 OpenCV 小集见[执行调度分析](engine-scheduling.md)。

### 6.3 分块

| 阶段 | 能力 |
|---|---|
| v1（M1–M3） | 整图执行。`MapSourceRect` 曾只在已删除的 `IImageOp` 上声明、全仓零实现；2026-11-26 起由 `IInputFootprint.MapSourceRegions` 真正提供（identity / halo / whole-source / block-aligned），编译器据此推导区域；`RegionExecutor` 也按 footprint 反推窗口，带泵执行器仍只读 `HaloX/HaloY` |
| P1（M4） | 行带流式：只对 `Neighborhood` / `Separable` 打开，halo = 核半径；内存从 O(H) 降到 O(band + halo) |
| P2 · 已交付（M17 + Tile） | **矩形执行**：任意源矩形 → 源窗口 → `RowChain` → 内圈（§6.6）；**tile 走查**按矩形多次调用同一执行器并写 `IRegionSink`（§6.3.2）。源只有 TIFF 段级实现 |
| P2 · 部分 | `Geometric` 已进入编译段（行局部几何可流式，其余物化）；`Global` 两遍（先统计后处理）未做，仍受 `MaxWorkingBytes` 约束 |

分块的验收不是"能跑"，是**输出与整图执行逐字节相同**。这一条会让不少 op 在 P1 阶段被判定为"不能分块"，那是正确结果，不是失败。

### 6.3.1 编译产物（P1 骨架）

`PipelineRecipe` 是不可变的步骤表：`OperatorStep` 与 `GeometryStep` 并列，几何步带两种执行形式（`Reshape` 与可选的 `Wrap`）。`PipelineCompiler.Compile(recipe, CompileOptions)` 只做判定、不执行，输出 `CompiledExecutionPlan`：

- **格式**：任一步的 `Formats` 不覆盖源格式 → `NotSupportedException`，消息带步骤名（`OperatorContract.Formats` 的消费者）。
- **分段**：算子连续段与几何步各自成 `CompiledSection`；算子段喂给现有 `ProcessingPlan`，几何段喂给现有几何调用。
- **融合**：与 `ProcessingPlan` 共用 `SchedulePlanner`。语义段内允许折表、单组或多个物理组。
- **几何契约**：`GeometryDescriptor` 与算子共享同一套要求词表（`PassModel` / `StateScope` / `ExecutionOrder` /
  `Determinism` / `PixelSemantics` / `WorkspaceModel`）；`GeometryStep.CanWrap` 由 `Requirements.Partition` 推出，
  `PerImage` 状态或 `SourceOrder` 会否决 `Wrap`；未声明 workspace 的几何步计入计划下界。
- **后端**：Tile 请求 → `TileRefused`（首个真实阻塞：无区域写 Sink / 块对齐 / Global / 无 Tile 内核）；Region 请求且源有 `RandomRegion`、无几何 → Region；全部算子段可流、几何步的 `Requirements.Partition == RowBands`、Sink 可写行 → Stream；否则 Frame。拒绝原因复用 `StreamRefusal` / `RegionRefusal`，不新增平行词汇。
- **解释**：每个决定一行 `Explanation`，测试直接断言这些行；表示时间线例外——它是 `PlanExplanation.Representation` 里的
  结构字段（§6.3.12），不再在 `Notes` 里写第二份。
- **Workspace**：`WorkspacePlan` 汇总 `Source` / `Destination` / `Window` / `PerWorker` / `WholeImage` / `Resize*`
  各项，并列出未纳管项（权重表、FloatScratch 常驻、像素池保留、编解码器缓冲）。Frame 项来自 `MemoryEstimator`，
  Stream 的窗口来自 `PhysicalRows`，缩放使用绑定好的 `ResizeWorkspace`。预算预检、解释和执行使用同一布局。`IsLowerBound` 表示有算子
  未声明 scratch。

`ImagePipeline` 已接入：`_pending` 换成 `PipelineRecipeBuilder`，几何方法只追加步骤，`ToImage()`/barrier 时才
编译并顺序执行 section；几何不再在调用点物化。

`ImageTranscode` 也已接入：`_before` / `_after` / `_hasResize` / `_preStages` 全部删除，链是一条 recipe，顺序就是
调用顺序。这修掉一个真实的顺序错误——此前 `Resize(...).Crop(...)` 的 crop 会作为 preStage 在 resize **之前**执行，
现在按书写顺序在 resize 之后执行（`CropAfterResize_CropsTheResizedImage` 钉住）。`BuildChain` 由编译出的 section
组装拉链；`ToImageCore` 走同一份 section 列表的物化路径；region 只接受「算子步 + 末尾一个 resize」，其余组合显式
拒绝而不是静默丢弃。

### 6.3.2 Tile 后端：点与邻域可执行，其余拒绝

`IRegionSink`（随机矩形写入）定义了目标端契约；`TileExecutor.Execute` 按 `tileWidth × tileHeight` 走遍目标，每个
tile 交给 `RegionExecutor` 读取含 halo 的源区域、执行步骤、再把 tile 写进 Sink。tile 大小是唯一的内存旋钮：同一时刻
只有一块 tile 加它的 halo 窗口常驻。

编译器在 `TileRequested`、Sink 有 `RandomRegionWrite`、且所有步骤都可按矩形执行时选择 `Backend=Tile`；否则返回
`TileRefused` 和第一个真实原因：

| 原因 | 条件 |
|---|---|
| `NoRegionSink` | 目标没有 `RandomRegionWrite` |
| `BlockAlignedOperator` | 步骤的 footprint 是块网格（Pixelate），块会跨 Tile 边界 |
| `GlobalStep` | 步骤需要全图统计才能写第一个像素 |
| `CompositeStep` | 步骤需要第二路输入 |
| `FormatChange` | 步骤改变工作格式 |
| `WholeSourceStep` | 步骤需要整图（Mirror/Wrap 边界），halo 不够 |
| `NotTileable` | 其余不可矩形执行的情况（几何步等） |

Tile 的验收是逐字节：`TileExecutionTests` 在 3 种格式、3 组 tile 尺寸下与 Frame 结果比较，并断言 tile 恰好覆盖每个
像素一次。公开入口是 `Image.ProcessTiles(source, plan, tileW, tileH)`（返回缓冲）、
`Image.ProcessTiles(source, sink, plan, …)`（写自定义 Sink），以及 `Image.ProcessTilesTo(...)`（直接编码，见下）。可 tile
性由契约的 `Requirements.SupportsTiles` 显式声明：Point / 局部 Neighborhood 为 true，Global / Composite / 整图 / 块对齐
为 false，编译器按声明拒绝。内存侧有 `TileExecution_HoldsWellUnderOneFrame` 钉住「一块 tile + halo」的峰值；
`ATileWalk_CountsTheTargetTileOnce` 用恰好「一块 tile + 已发布的源块 + 表准备预算」的限额钉住目标 tile 只记一次（由走查预留，
`RegionExecutor` 不再重复计入）。

公开的文件级区域源是 `Image.OpenRegionSource(path, RegionOptions)`（返回可释放的 `ImageRegionSource`，目前只有
TIFF 布局可读），可以直接喂给 `ProcessTiles` / `ProcessTilesTo`。

`ProcessTilesTo` 是编码器端的 `IRegionSink`：sink 持有一条 `tileHeight` 行的编码带，按「每行已填列数」判断何时可写
——一块 tile 接一块 tile 地到达，行必须自上而下提交，band 内允许任意顺序；所有行写满后调用
`StreamFrameEncoder.WriteRows`，最后 `Complete()` 断言没有截断。它不解码整图，只多一条宽的带（`width × tileHeight`
× bpp，计入 Workspace 与 `MaxWorkingBytes`），报告 `ProcessMode.Tiled`、`PeakWorkingBytes` 与
`PredictedWorkingBytes`。路径重载 `ProcessTilesTo(path, path, …)` 用 `TiffRegionSource` 打开可区域读取的 TIFF；计划里
的几何步（含尾部 resize）会进入 recipe 并被编译器以 `NotTileable` 拒绝，而不是被静默忽略。tile 吞吐有两个基准条目（`tile invert 512x512` / `tile gaussian 512x512`，4K 源），已录入
`benchmarks/baselines/windows-10.0.19045-x64-16-m16-tile.json`（阈值 30% / 35%，见 `measurements.md`）。

### 6.3.3 代表算子闭环（P2）

`CompiledBackendsTests` 用「同一 recipe、编译一次、各后端各跑一遍」钉住代表算子：

| 步骤 | Frame | Stream | Region | 验证点 |
|---|---|---|---|---|
| Invert + Contrast | ✓ | ✓ | ✓ | 点运算；band 3/17/128；三种格式 |
| GaussianBlur + Invert | ✓ | ✓ | ✓ | halo 边界；band 1/3/7 |
| Crop → Blur → Resize → Invert | ✓ | ✓ | 拒绝（几何） | 两个几何边界；40×30 出 96×72 |
| Pad → Flip → Contrast | ✓ | ✓ | 拒绝（几何） | Pad 的行包装 |
| Equalize | ✓ | 拒绝 `GlobalStep` | 拒绝 `GlobalStep` | 全图统计 |
| Pixelate | ✓ | 拒绝 `GlobalStep` | 拒绝 `GlobalStep` | 块对齐 footprint |
| Warp | ✓ | 拒绝 `GeometricStep` | 拒绝 `GeometricStep` | 几何反向映射 |
| Convolve(Mirror) | ✓ | 拒绝 `StepNeedsWholeSource` | 拒绝 | band 1/7/128 逐字节相同 |
| Noise(seed) | ✓ | 拒绝 `GlobalStep` | 拒绝 | 同种子两次相同 |
| SeamCarve | ✓ | 拒绝 `GeometricStep` | 拒绝 | 目标尺寸 40×34 |
| Composite / Blend | ✓ | 拒绝 `CompositeStep` | 拒绝 `CompositeStep` | 两端口；Frame 捕获 overlay；Stream/Region 无第二输入 |
| Observer | ✓ | 拒绝（观察需求） | 拒绝 | 融合关闭；回调索引跨段全局；每一步都可见 |

`CompiledFusion_MatchesCompiledStepwise` 对同一 recipe 分别强制融合与强制逐步，逐字节相同；
`ACompiledFrame_InvokesTheObserverForEveryStep_WithGlobalIndices` 证明 `ObserveSteps` 不只是报告字段——执行器按
section 的全局起点重映射回调索引，每个算子步都真的被看到。

`Composite` / `Blend` 是 Frame-only 的两输入步骤：`PlanOps` 工厂携带 overlay 视图并声明两个端口，`PlanStep` 仍是
单源，所以 Stream / Region 以 `CompositeStep` 拒绝。overlay 在链执行时读取，必须活到 `ToImage`（xmldoc 已写明）；
通用第二输入模型（每端口 footprint、所有权、生命周期）仍记在 `known-gaps.md`。

流式侧走的是 `CompiledPlanExecutor.CreateStreamChain`，与 `ImageTranscode.BuildChain` 实际构建的链是同一段代码；
`Region` 列指 `RegionExecutor` 对纯算子链，带几何的 recipe 由编译器拒绝。Workspace 对每条 Frame 链断言
`BoundedBytes >= CountingPool.PeakBytes`。

### 6.3.4 P3 批次 1：点与 3×3 邻域

`ImagePipeline` 的 20 个方法从 `Reshape` barrier 迁到 `PlanOps` 步骤：

- 点：`Premultiply` / `Unpremultiply` / `ColorMatrix` / `HueRotate` / `AlphaThreshold` / `Tint` /
  `ColorBalance` / `ChannelSwap` / `BlackWhite` / `Clamp` / `Opacity` / `Lightness` / `Threshold` / `Linearize` /
  `Delinearize` / `ColorBlindness`；
- 3×3 邻域：`Prewitt` / `Scharr` / `Laplacian` / `Convolve3x3`。

`Linearize` 声明 `Domain = Linear`，`AlphaThreshold` 声明 `Alpha = Recomputes`；其余沿用默认语义。`ContractConformanceTests`
从 43 行扩到 63 行，并新增 `EveryOperatorWithAWholeImageForm_MatchesThroughAPlan`：对每个有整图形式的算子，在同一输入上
比较计划路径与直调，覆盖三种格式。

仍是 barrier 的算子：`ConvertColorSpace` / `IccTransform` / `ChromaResample`（工作格式变化或非逐像素）、
`DistanceTransform` / `Glow` / `RichardsonLucy` / `ToneMap`（整图或迭代）、`Quantize` / `ReduceColors` /
`DitherToPalette` / `MapToPalette`（调色板构建或顺序抖动）、`ApplyGainMap` / `DrawImage` / `Watermark`（第二输入）。
它们逐个进入下一批，不需要新的执行模型。

### 6.3.5 P3 批次 2：全局统计与量化

`ToneMap` / `Quantize` / `ReduceColors` / `Dither` / `DitherToPalette` 进入计划，全部是 Global（Frame only；Stream /
Region 以 `GlobalStep` 拒绝）；`MapToPalette` / `QuantizeWebSafe` 是 Point，可融合、可流式。

声明来自实现：ToneMap 一行 float（自动曝光两行）、抖动 `64 × width`（(MaxDy+1) 个误差行 + 当前行）、调色板构建按
`2 MiB + 32/80 × width` 的保守上界，`PaletteQuantizer.BuildWith` 把三种量化器的 switch 收到一处。`Dither` /
`DitherToPalette` 声明 `Order = SourceOrder`、`State = PerCall`：它们的结果依赖逐行推进的误差扩散，不能并行分带。

`DistanceTransform` 与 `ConvertColorSpace` 迁移到格式段；`IccTransform` / `ChromaResample` 作为 Global 步骤进入计划
（见 §6.3.6–6.3.7），不再是 barrier。

### 6.3.6 格式变化步骤

`OperatorContract.Output.Format` 非空时，这个步骤改变工作格式。`ImageOp` 要求它必须有整图内核（计划内核写不进另一种格式的
目标），`ProcessingPlan.Add` 直接拒绝这种步骤；只有编译器能把它放对位置。

编译器把它切成 `CompiledSectionKind.Format`：执行器调用整图内核得到新格式的缓冲，下一段在这个格式上重新验证和分配。三条
不支持的后端各有明确原因：`StreamRefusal.FormatChange`、`RegionRefusal.FormatChange`、`TileRefusal.FormatChange`。
Workspace 为每个格式步记一帧 `FormatStep`，并用链中最宽的格式估计计划 scratch（保守方向）。

已迁移：`DistanceTransform`（输出 `Rgba32F`）、`ConvertColorSpace`（输出 `Rgba32F`）。`ImagePipeline.CurrentFormat`
会把 recipe 里尚未执行的格式步骤算进去，所以 `ConvertColorSpace(...).Composite(Rgba32F overlay, ...)` 的格式校验仍
在调用点通过。

至此没有算子只存在于 barrier 里：连 `ApplyGainMap` 的 gain map 也走注入式第二输入（§6.3.13），以整图格式段执行。

### 6.3.7 P3 收尾：反卷积、绘制与增益图

- `RichardsonLucy` / `RichardsonLucyMotion`：Neighborhood 步骤，halo = `2 × PSF 半径 × iterations`。旧的 `1 ×` 少了
  一半——一次迭代是正向卷积 + 反向卷积，输出依赖两个半径；融合与逐步使用同一窗口，看不见这条缝，Frame vs Stream 的
  逐字节测试暴露了它。
- `DrawImage`：Composite 步骤，overlay 在内核里缩放到目标矩形并按 opacity 淡化；overlay 必须活到 `ToImage`。
- `ApplyGainMap`：Composite + 输出 `Rgba32F`，走格式段；Stream / Region / Tile 以 `FormatChange` 拒绝。
- `Watermark`：位置依赖当前尺寸，先 `Flush` 再追加 `DrawImage`；opacity 现在真的生效（旧实现忽略了这个参数）。
- `Glow`：Global 步骤。它先做一张整图高光缓冲，再模糊并合成，所以不能用 band；scratch 按两张整帧 + 每像素
  16 字节声明，Stream / Region 以 `GlobalStep` 拒绝。
- `Perspective`：补成 GeometryStep，之前是唯一还在 `Reshape` 的几何重载。

`IccTransform` 与 `ChromaResample` 作为 Global 步骤进入计划：前者整图解析一次 profile，scratch 按 8 MiB + 一行声明；
后者自行内部分带、需要下一行色度，所以整图执行、不交给 band 适配器。`Bilateral`（含 `sigmaSpace` 重载）、
`LocalLaplacian`（完整参数）、`EqualizeHistogram`、`ReplaceBackground` 与带 guide 的 `GuidedFilter`（Composite 步骤）也
已迁移。`AutoOrient` 也已离开 `Geometry` barrier：按当前方向追加一个 GeometryStep，pipeline 包装结果时把
orientation 复位（§6.3.10）。

### 6.3.8 物理执行计划与资源预算

`PipelineCompiler` 根据源、目标能力及算子契约定出语义边界。`CompiledExecutionPlan.Physical` 保存实际尺寸与格式下的执行布局。
`CompiledSection` 的逻辑范围供观察器和解释追溯，`PhysicalStepCount` 统计折叠后的实际步骤，`DispatchCount` 统计物理组数。组内的多次发布另计。
[`SchedulePlanner`](../src/SimdImaging.Processing/Compilation/SchedulePlanner.cs) 在合法段内用有界动态规划比较连续子段。
[`ScheduleCost`](../src/SimdImaging.Processing/Fusion/ScheduleCost.cs) 按每步有效面积、重复支撑、转交和调度次数打分。
整图切段计中间帧写回和重读，拉取组直接把所需行写入下一级的源窗口，各组常驻内存相加。区域按真实边界反推每一级矩形。
并行度、预算和显式融合开关参与绑定。已编译计划单独收紧执行预算时按原布局预检。
合组评分分开记录工作量与逻辑转交字数；无机器配置时整帧转交按缓存/内存分段的并行复制曲线计价，列布局按块数计 dispatch。`Explanation` 给出固定候选之间的访存价格区间，端点由候选得分相等处求出。
`OperatorWork` 将实际访问数、迭代和上界与空间支撑分开。`ScheduleMachine` 在首次绑定时固定机器参数，默认用可移植估计。
独立探针生成的 `SIMDIMAGING_SCHEDULE_PROFILE` 记录各 worker 数下的计算、复制和启动耗时。公式和适用条件见[理论基线 §2](theory-baseline.md#24-代价比较和参数区间)。
候选同时保留低分和低活动字节的布局。整图在必须物化的几何边界两侧分别选择，峰值计入借用源图。
[`StreamPlanner`](../src/SimdImaging.Processing/Compilation/StreamPlanner.cs) 保留到达 Resize 的不同生产块高，以实际借用尺寸绑定 ring、横纵 worker 和 scratch，按所有常驻段的合计选择。
自动跨 Resize 可在各段间重新分配以原生输出批次为基准的空间。完整参考方案单独保留，最终比较不再抽样。显式 `BandRows` 优先。候选裁剪、资源边界和实测见[调度分析 §10](engine-scheduling.md#10-独立标定与整链选择)。
`Rgba8` 可逐通道复合显式 LUT 和已声明支持字节表的 Invert、Brightness、Contrast、Gamma、Posterize。
各步保留字节量化。混通道算子切断复合。预算通过后才构建表，同一份表只计一次。
整图段使用 `PhysicalRun`，顺序源、区域和瓦片使用 `PhysicalRows`。二者共享 `RowChainGroup.Layout` 的 owner、读区、
窗口及 scratch 计算。关掉融合或要求观察中间帧时保留原始步骤。`ProcessingPlan` 的直接执行与估算复用同一份绑定。
有效并行度改变时重绑，内容决定的尺寸在边界后按实际尺寸重绑。执行用的租约与游标不能进入计划缓存。

每个局部段单独绑定块高。按列分区的段用 `floor(i×W/P)` 切责任区，按下游所需的支撑反推每级有效列。
分区选择同时考虑共享输入、结构窗口、全部常驻 ring 和最大的短期 scratch，32 MiB 是选布局的软目标。
可分离核、字节表和声明了列偏移写入的通用适配器（Sharpen、Median3x3、Emboss、Sobel、形态学、矩阵点、点适配器）支持列偏移，首级可借用输入，末级可直接写自己的目标列。按存活边数租用 0 至 2 个批量窗口。
顺序源和区域源在所有 owner 消费完本批后才发布新行，真实图像边界和原始坐标保持不变。

`WorkspacePlanner` 读取这些布局，`WorkspacePlan.BoundedBytes` 同时用于预检、共享账户预留和报告。
`MaxWorkingBytes` 约束单次执行，`WorkspaceManager` 还要容纳其他在途工作。未知的 scratch 使估计成为下界，
设置上限时须显式接受 `AllowUnestimatedScratch` 才能继续。预留只覆盖活动工作集，池容量取整、闲置租约、
权重缓存与编解码器的分配另计。调用方可换账户和取消令牌，执行结束或失败后归还本次租约。

- Frame 按每段输入、目标、结构窗口及同时存活的 scratch 求峰值。后续段仍计原始输入。原生前缀、导入和工作帧
  在同一条时间线上计算，原生前缀生成新面时，调用方持有的原面在导入之后仍然存活。各项诊断最大值可能出自不同段，不能相加。
- 固定尺寸 Stretch 的 `ResizeLayout` 根据实际采样路径绑定 `FrameResizeLayout` 或 `ResizeWorkspace`。
  Frame 按非空 worker 上限计 ring、源行、输出行、tap 暂存。Stream 按实际路径计 ring、输出批次、worker 暂存和输入缓冲。
  非 Nearest 可同步借用前一 `PlanRowSource` 的输出块，其余外部行源分批读入 staging。Nearest 单独保留一行。
- Stream 在构造阶段之前一次预留全部拉取阶段，累加可同时存活的窗口和 ring。末级为 `PlanRowSource` 时
  `Pipeline.Copy` 直接把已就绪的块交给 sink，其他末级按需计入转交缓冲。
- Region 和 Tile 由租用目标的一方把目标计入一次。`TryExecuteRegion` 借用调用方的目标，只收窗口与 scratch。
  `Image.ProcessRegion` 预留矩形加行链。缓冲式瓦片入口还要计最终整帧，编码式入口要计编码带。回退 Frame 时整帧源图已在计划内。

参见[执行调度分析](engine-scheduling.md)与 [PhysicalPlanTests](../tests/SimdImaging.Tests/PhysicalPlanTests.cs)。

### 6.3.9 区域推导（P1 缺口补齐）

编译器现在从请求的输出矩形 **反向** 推导每一步的源区域：

- `SourceRegionSet` 表示一组源矩形，带 `Area`、`BoundingBox`、`Count`；`Normalize` 合并相接/重叠矩形，超过上限
  （默认 32）时收敛为总包围盒；`Clamp` 裁到图像内。
- `IInputFootprint.MapSourceRegions` 取代单一 `MapSourceRect` 作为推导入口；Identity / Halo / WholeSource /
  BlockAligned 四种（Fixed 已随闭包式第二输入一起删除）。
- 几何步带 `MapRegions`：Resize（按缩放比例 + 重采样核支持半径）、Crop（偏移）、Pad（负偏移）、
  FlipHorizontal / FlipVertical（镜像）、Rotate90 / Rotate180（换轴 + 镜像）、Transpose / RotateFlip（8 种
  四分之一转组合，逐组合反推）、Affine 与任意角 Rotate（反变换四个角 + 核支持半径，实测保守 1–2 像素）。
  `SampleOptions.AaMode = Elliptical` 的足迹随 Jacobian 变化，仍返回整图；Warp / Perspective / 内容派生尺寸
  也仍保守返回整图。
- 每个 `OperatorStep` 的端口分别推导：主输入用算子 footprint；注入式第二输入用 `PlanStep.SecondaryRegion`
  （算子声明如何从视图得到端口矩形：Composite/Blend 是 `(x, y, w, h)`，DrawImage/ApplyGainMap/GuidedFilter 是
  整个 overlay）。闭包式第二输入及其重载已于 2026-11-26 删除，`InputPort.Footprint` 只作为契约模型保留。
- 编译器把每步的 `CompiledStepInfo`（输出尺寸/格式、各端口源矩形、读取面积、放大比）放进
  `CompiledExecutionPlan`，并写进 `Explanation`。
- `RegionCost` 汇总整条链的源读取面积 / 输出面积；`CompileOptions.MaxRegionReadAmplification` 超限时把 Region
  后端拒绝为 `RegionRefusal.RegionCost`。

仍保守的地方：Warp / Perspective / 内容派生尺寸按整图；区域集合目前实际只产生单矩形（模型支持多矩形）；成本只用于拒绝 Region，
没有拿它和 Frame/Stream/Tile 做成本比较。解释有两条出口：内部 `Explanation` 字符串，以及公开的
`Image.Explain(plan, region)`，后者把同一份 `CompiledExecutionPlan` 投影成结构化的 `PlanExplanation`（§6.3.12）。

### 6.3.10 编译入口、AutoOrient 与 WorkspaceManager

- `Image.Apply` / `ApplyWithOptions` 现在把 `ProcessingPlan` 转成 Recipe（保留 `AddPointLut` 的表，尾部 resize 成为
  GeometryStep），由 Compiler 生成段后交给 `CompiledPlanExecutor`。旧的 `ProcessingPlan.Execute` 仍作为公共 API 保留，
  但两个 Apply 入口已统一。
- `AutoOrient` 不再是 `Geometry` barrier：它按当前方向追加一个 GeometryStep，pipeline 在包装结果时把 orientation
  置为 Normal。至此所有 view 算子都在计划/几何/格式步里。
- `WorkspaceManager`（公开）是执行期预留账户：`Reserve(bytes, name)` 返回租约，记录并发峰值并在超过 limit 时拒绝。
  `ExecuteOptions.Workspace` 传入；计划、流窗口+Scratch、resize ring、tile 与 Region 窗口、编码带、几何/格式过渡帧，
  以及各入口自己租的目标缓冲区（`TargetBuffer`）各自预留；
  `ImageTranscode` 使用调用方给的账户，没有就为本次运行自建一个，`ProcessReport` 带 `PeakWorkingBytes` 与
  `PredictedWorkingBytes`（编译期上界）。`WorkspaceScope.WholeImage` 会改变乘法，不再只由 Category 推断。
  三条路径读同一套口径：`MemoryEstimator`（Frame）、`WorkingSetBudget`（Stream/Region 运行时）与
  `WorkspacePlanner`（编译期报告）都把 `WholeImage` 算一份、`PerWorker` 才乘 worker；Stream 的多个算子段按段
  累加，因为拉式链里各段的窗口与预留同时存活。内容派生几何（Trim / EntropyCrop）声明自己的 scratch，并用输入
  尺寸作为输出上界，执行器在 reshape 之前按上界 CheckBudget + Reserve。

区域入口现在也统一了：`Image.ProcessRegion` 先把计划编译一次（`Region` 后端 + 区域成本），再走
`CompiledPlanExecutor.ExecuteRegion`，所以拒绝原因、每步源区域和解释与其它入口同源。`ProcessTo` / `ResizeTo` /
`ResizeRegion` 已删除：文件侧只剩 `ProcessChain`（`ImageTranscode` 的流式路由）和 `ProcessRegion`；区域 + 尾部
resize 由「编译区域执行产出矩形 + 编译缩放段」组成，与 `Load → Apply → Crop → Resize` 逐字节相同，代价是矩形
整块存在。WorkspaceManager 不做 spool，FloatScratch 空闲保留与编解码器缓冲仍作为 `Unmanaged` 声明。M2–M4 的
出口条件已按 2026-11-26 口径关闭。

### 6.3.11 区域执行也走编译入口

`Image.ProcessRegion` 现在先 `PipelineCompiler.Compile`（`Region = rect`，源能力含 `RandomRegion`），要求
`Backend = Region`，再交给 `CompiledPlanExecutor.ExecuteRegion`。区域成本上限（`MaxRegionReadAmplification`，内部旋钮）、
格式/几何/全局步骤的拒绝原因都来自同一份编译结果；`RegionExecutor` 仍是实际的逐矩形执行器。它的读取窗口也改为
`Footprint.MapSourceRegions` 逐 band 反向推导，不再单独累加 `HaloX/HaloY`——对当前允许的 Identity / Halo footprint
结果与旧公式相同，但 footprint 成为唯一来源。

### 6.3.12 计划解释（Plan Explanation）

`Image.Explain(plan, region)` 返回 `PlanExplanation`——编译但不执行、不持有缓冲，是设计文档 §5.4 的结构化形式：

- `Backend`：`PlanBackend.Frame / Stream / Region / Tile / TileRefused`，与编译器内部选路一一对应。
- `Refusals`：三种后端的首个拒绝原因（`StreamRefusal` / `RegionRefusal` / `PlanTileRefusal`）；没有尝试的后端由
  `Notes` 说明原因（sink 不接受行、source 无随机区域能力等）。
- `Output`：最终尺寸是否已知、区域成本（读取面积、输出面积、区域数、放大比）。
- `Workspace`：`PredictedBytes`、`IsLowerBound`（有算子未声明 scratch 时为 true）、逐项 `PlanWorkspaceTerm`，以及引擎
  看不到的 `PlanUnmanagedTerm`（权重表、FloatScratch、编解码器缓冲等）。
- `Sections`：编译段（`Surface` / 算子段 / 几何段 / 格式段）、映射回 recipe 的起始索引、算子步数与是否融合。
  `Surface` 段占住 recipe 的前缀，所以它后面各段的 `RecipeIndex` 是从前缀之后算起的，不会出现「第 0 步去哪了」；
  这一段由入口执行，执行器跳过它。
- `Steps`：每步尺寸/格式、每端口源矩形、读取面积/放大比，以及契约声明的 `PlanStepRequirements`
  （`Partitioning` / `PassModel` / `StateScope` / `ExecutionOrder` / `Determinism`）。
- `Representation`：表示时间线，按执行顺序。`Surface` 段带它产出的 `ImageDescriptor`（逐平面几何），`Import` 段带
  目标工作格式与「surface 为什么在这里结束」（布局表达不了时的拒绝理由；下一步本来就要像素时为 null），`Working`
  段覆盖剩余步骤。整条链都在 surface 上时没有 `Import` 段；工作源只有一段 `Working`。这些字段由编译器记录、`From`
  只做投影，不在解释阶段重新问一次能力函数。
- `Notes`：编译器写入的逐行文字解释（流/区域不可用、tile 拒绝、逐段推导等）。表示时间线不在其中——它已经有结构化
  字段，再写一遍就会漂移。

`Partitioning` / `PassModel` / `StateScope` / `ExecutionOrder` / `Determinism` 因此从 `Processing.Contracts` 的内部词表
变为公开类型：解释与契约共用一套术语，而不是另造一份字符串。几何步的 requirements 取 `RowBands`（可包装的
resize/crop/pad/flip）或 `WholeImage`（必须物化的 reshape），格式段固定 `WholeImage` + `Single`。

边界：`Image.Explain` 的源是内存图像、目标是调用方缓冲，所以 `Backend` 通常是 `Frame`，它解释的是步骤、区域、
requirements 与工作空间；文件侧的选路由 `ImageTranscode.Explain()` 走同一投影——只读头部、恢复可 seek 流的位置、
不消耗一次运行，因此 `Backend.Stream` 与 `Refusals.Stream` 在编码器打开前就能看到。带 `Region` 的转码仍走
`RegionExecutor`，没有编译计划可解释，入口显式拒绝而不是给出一份错的计划。

### 6.3.13 多输入：第二视图记录在步骤上

- `PlanStep.Secondary` 记录第二输入视图；`ProcessingPlan.Add(op, PixelView)` 注入并校验端口格式，`Add(op)` 对需要注入
  的算子直接拒绝（不会等到执行时才用一个抛异常的内核）。
- `OpKernel2` + `KernelImplementations.SecondKernel` 让执行器把记录的视图交给内核；Frame 的三条分派（融合窗口、整图
  步骤、未融合的单步带）统一走 `PlanStep.Invoke`，所以没有哪条路径会漏掉第二输入。Recipe 与编译段携带同一个
  `PixelView`，`Image.Apply`/`ImageTranscode` 的编译路径因此与 `ProcessingPlan` 一致。
- 契约仍是唯一来源：`InputPort` 声明端口与 footprint，编译器按端口推导区域。注入式算子在 `Add` 时把视图交给
  `PlanStep.SecondaryRegion`，端口区域因此是精确的，不再保守记整图。
- `ImagePipeline.Composite/Blend/DrawImage/Watermark` 全部走注入式；旧的 `PlanOps.Composite(PixelView, …)` /
  `Blend(PixelView, …)` / `DrawImage(PixelView, …)` / `GuidedFilter(guide, …)` / `ApplyGainMap(gainMap, …)` 闭包重载
  已删除（2026-11-26，不保留兼容层）。所有内置第二输入只有一条路径：`Add(op, view)` 记录，执行器注入。
- 所有权仍是调用方的：视图必须活到 `ToImage` 或计划执行结束，库不做所有权转移。
- **能查的才查**（2026-11-28）：`Add(op, PixelView)` 只有视图，视图里没有所有者，执行器无法区分「还租着的缓冲」和
  「已归还池、正被别的带写入的缓冲」，所以这条重载的契约只能靠文档。新增 `Add(op, WorkingBuffer)` 记录缓冲引用
  （不接管所有权，也不释放它），`Execute` 入口检查一次，已释放就抛 `ObjectDisposedException`——把「错图」变成
  「响亮失败」。门面路径（`ImagePipeline.Composite/DrawImage`）仍走视图重载，它自己保证覆盖层活到 `Flush`。
- `GuidedFilter(guide)` 与 `ApplyGainMap`（格式边界，整图内核）也已切到注入式；所有内置第二输入都记录在步骤上。
  Stream / Region / Tile 继续以 `CompositeStep` / `FormatChange` 拒绝。

### 6.4 超限行为

- `MaxWorkingBytes` 不够 → 先尝试降档（Rgba32F → Rgba16，若算子是精确整数语义）→ 仍不够则抛，**不静默改精度**。
- `MaxPixels` 在 Load 的头信息阶段就检查，避免先分配再失败。

### 6.5 文件级流式（M16，S1+S2 已落地）

现状：`Load` 把整个文件读成 `byte[]`（`ImageIo.cs:22`），`Save` 把整图编成 `byte[]` 再落盘（`ImageIo.cs:341`）。
执行器本身早已是「只持有一带 + halo」的窗口递归（§6.2）——**缺的从来不是算法，是输入从哪来、输出往哪去**。

`Sdcb.SimdCodecs` 2.1.0 正好提供了这道缝：`ImageCodecs.OpenRowReader(stream, format, options, leaveOpen, ct)`
返回 forward-only 的 `IImageRowReader`（`ReadRows(span, stride, maxRows, ct)`，行 i 写在 `i × stride`）；
`ImageCodecs.CreateEncoder(format, stream, options, leaveOpen)` 返回 `StreamEncoderSession`
（`AddFrame → StreamFrameEncoder.WriteRows → Commit`）。两者都有诚实的 `IsStreaming`：为 false 时编解码器
自己在内部缓冲整图（渐进式 JPEG、交错 PNG、带 `ScaleDenominator`/`Region` 的解码、WebP 无损编码、
非 seekable 流上的 TIFF 补丁字节），**字节仍然正确，只是不省内存**。

#### 6.5.1 三种模式由「源能力 × 汇能力」决定，不由 API 决定

| 模式 | 源 | 汇 | 何时 |
|---|---|---|---|
| Materialized（现状） | 整图 `PixelView` | 整图 buffer | 计划含 `Global` / `Geometric`、多段、Rgba32F 链 |
| ForwardRows（M16 新增） | `IRowSource`，只能向下 | `IRowSink`，只能追加 | 单段可带化计划（`Point` / `Neighborhood` / `Separable`） |
| RandomRegion（M17，§6.6） | `IRegionSource`，任意矩形 | 调用方给的 `PixelView` | 计划必须能带化；源目前只有 TIFF 段级实现 |

#### 6.5.2 契约放 Abstractions，适配器放门面

`IRowSource` / `IRowSink` 只谈行和 `WorkingFormat`，不 import codec（依赖方向：`Abstractions ← Processing ← SimdImaging`）。
`IImageRowReader` / `StreamFrameEncoder` 的适配器在 `SimdImaging`，因为那里才允许 `using Sdcb.SimdCodecs`。

```csharp
public interface IRowSource              // Abstractions
{
    int Width { get; }
    int Height { get; }                  // header 已知 → 边界钳制与整图路径同一套，不需要"未知高度"分支
    WorkingFormat Format { get; }
    int ReadRows(Span<byte> destination, int stride, int maxRows);   // 返回行数，0 = 结束
}

public interface IRowSink
{
    void WriteRows(ReadOnlySpan<byte> rows, int stride, int rowCount);
}
```

对外是 `ImageTranscode` 的链（与 `Load` / `Save` 对称；`ProcessChain` 是它的内部路由目标）：

```csharp
ProcessReport report = ImageTranscode.From(sourcePath).GaussianBlur(1f).Run(destinationPath);
// Stream 源/目标：ImageTranscode.From(requestBody).GaussianBlur(1f).Run(responseBody, ContainerFormat.Png, ct)
```

`ProcessReport` 把两层分开报：`Mode`（带泵还是物化）与 `ReaderIsStreaming` / `EncoderIsStreaming`
（IO 层是不是真流式），`FullyStreamed` 是三者都成的派生结论。合成一个 bool 就是在撒谎——
「执行流式、解码器内部整图缓冲」是真实且常见的一档（渐进式 JPEG、交错 PNG、带缩放的解码）。

**报告里每个数字的口径**（2026-11-28 补齐，基线 §13「先可信、后丰富」）：

| 字段 | 口径 | 谁来填 |
|---|---|---|
| `Passes` / `SourceReads` | 对源的**逻辑完整遍历**次数。两遍 Equalize 是 2（一次建直方图、一次套表），其余是 1 | `ImageTranscode` 按 `_twoPassTable is not null` 如实填 |
| `ReplayRequired` | 源必须可重开（即 `SourceReads > 1`） | 同上 |
| `PlanningTicks` | 规划耗时；`0` 表示**未测量**（计划是外部给的，没有规划成本可归属），不是「免费」 | `ExecutionPlanner.Plan` 计时 |
| `PeakWorkingBytes` | 执行期 `WorkspaceManager` 的**实测**峰值 | 执行器 |
| `PredictedWorkingBytes` | 编译期估算，与 `PeakWorkingBytes` 同源同参 | 规划器 |

`Passes` 计的是遍历次数而非字节：带泵与瓦片会**重复读 halo 行**，那份放大属于区域成本（`RegionCost`），
不在这里冒充「读了一整遍」。Codec 内部整图缓冲由 `ReaderIsStreaming` 报，不在计划账上。
`PeakWorkingBytes` 是引擎托管的工作集，**不是**进程峰值——后者含 GC 垃圾与 codec 缓冲，`WorkspacePlan.Unmanaged`
已逐项列出无法保证的部分。

**`PlanReport.Execution` 与 `StreamResult.Execution` 同义**（2026-11-28 修）：`ProcessingPlan.Execute` 的
诊断分支此前声明了该字段却从不赋值，于是 `Execute(Diagnostics=true)` 返回 null 而 `TryExecuteTo` 返回有值——
同一条链、两个入口、两个答案。现在两者都填，且都用同一组 `EstimateForExecution` 参数算预测。

#### 6.5.3 带泵：拉取共同的行推进核心

`PlanRowSource` 包装 `IRowSource`，`ResizeRowSource` 包装上一级源，`Pipeline.Copy` 驱动最外层源写入 sink。
每个算子 section 对应一个 `PlanRowSource`，每条链用 §6.2.4 的 `RowChainGroup.Plan` 规划并执行。
段与段及几何阶段同时驻留，所以编译器按阶段相加；段内依次运行的 scratch 按实际并发峰值计，不能叠加不同步骤的峰值。

每块先准备 `[top−ΣHaloY, bottom+ΣHaloY)` 的源行，钳到真实图像边界；重叠行从缓存移动，新增行由源继续提供。
短读在源适配器内补齐，提前结束或非法读数抛 `InvalidDataException`。所有列 owner 共享本次发布的只读源窗口，
推进共同状态机后写入独立列，最后由拉式驱动写 sink。源读取顺序固定，不需要线程或排队协议。

每个 owner 的 float scratch 随执行租约保存，跨块可换 ThreadPool 线程；列 owner 运行时禁止再次打开内层行并行。
一个语义 section 对应一个拉取阶段。阶段内部可以有多个不同分区的组，报告分别列出组的工作量、块高与 owner 数。
`StreamingTests.ReportedSections_AreTheStagesThatRun` 同时比较独立的逐步整图参考。

`PhysicalRows` 在绑定时调用 `SchedulePlanner.Pump` 和 `RowChainGroup.Plan`，估算方和执行方直接读取绑定结果。
流式/区域的预算只覆盖自己持有的窗口与 scratch，sink、codec 缓冲和最终图像由各自的所有者计费。
历史带泵的 2/3/4 窗口规则及逐步骤行协作已被共同行链替代；旧实测仅用于说明当时的取舍。

#### 6.5.4 不能流式时，物化并说明原因

| 条件 | 处理 |
|---|---|
| 计划含 `Global`（直方图 / 量化 / CLAHE） | `ImageTranscode` 物化（`StreamRefusal.GlobalStep`）；plan 级调用方拿到 `TryExecuteTo` 的 false 自行决定 |
| 计划含 `Composite`（两个输入） | 同上（`CompositeStep`）——行源只供一路 |
| 某步读整图（Mirror / Wrap 卷积） | `StepNeedsWholeSource`；给带泵一个带会让它在带边反射，接缝 |
| 计划含 `Geometric` | 不可能发生：`ProcessingPlan.Add` 对 `Geometric` 直接抛（尺寸会变） |
| 源无行读投影（float 样本、HDR 传输） | `ImageTranscode` 抛 `NotSupportedException`；这里没有"物化"这条路，因为行源本身不存在 |
| `LoadOptions.PreferNativeScale` 且缩档 > 1 | `DecodeNeedsWholeInput`：输出尺寸要先从整个头部协商出来，行读器必须以确定的尺寸/格式打开 |
| `ReaderIsStreaming=false` / `EncoderIsStreaming=false` | 仍走带泵，报告如实记 IO 层非流式 |
| 目标流不可 seek（TIFF） | 编码器自己退化为整图编码，`EncoderIsStreaming=false` |

#### 6.5.5 验收（与 §6.3 同一把尺子）

1. **逐字节**：`StreamingTests` 的 `Streamed_MatchesWholeImage_ByteForByte`（5 条链 × 2 种深度）、
   `BandHeight_DoesNotChangeTheBytes`（带高 1/2/7/64）、`Transcode_Png_*`（8/16-bit，与
   `Load → Apply → Save` 比文件字节）。
2. **内存**：`RowsHeld_DoNotGrowWithTheImageHeight` —— 高度 64 vs 512，单次读取行数不变。
3. **回退**：`Global`（Equalize）、`StepNeedsWholeSource`（Mirror 卷积）、Rgba32F 各一例，断言原因。
4. **取消**：`Cancellation_StopsMidStream` 抛 `OperationCanceledException`（不是"截断的流"）。
5. **AOT**：`stream.plan` 已进 `AotSmoke` 的 `REQUIRED`——ILC 产物与 JIT 逐字节一致，并且条目内部就断言了
   「流式输出 == 整图路径输出」。

S2 已做：`MaxDegreeOfParallelism` 进带泵、AOT 条目、头部元数据随流写出（见下）。
仍未做：`Global` 的两遍执行（需要可重开的 path 源）。有序带队列按上面的测量取消。
**区域源已由 M17 交付，见 §6.6**——带泵与区域执行是同一段 `RunWindow` 的两种喂法。

**元数据（2026-11-25 修正）**：早先的实现用 `ImageDecoder.Open` 同时取深度与元数据，实测它会**遍历整个文件**
（202 KB 的 JPEG 读 206 KB、71.7 KB 的 TIFF 读 147 KB），整条 `ImageTranscode` 的 I/O 因此是文件的 2.0–3.4×。
现在默认**只读头部**：TIFF 用 `TiffReader.ReadLayout`（几百字节），其它格式用 ≤4 KiB 前缀（不够再增长到 1 MiB）。
代价是元数据默认不随行——`ProcessOptions.PreserveMetadata = true` 才走整文件那一趟，`ProcessReport.MetadataCarried`
如实报告。实测：默认 JPEG 1.01× / PNG 1.07× / TIFF 1.41×（TIFF 行读器自身预读），保留元数据 2.01× / 2.14× / 3.40×。

不做：多帧（`Encode` 已按单帧拒绝，与 §6.5 一致）、任意角度旋转、`Global` 自动两遍、Float32 流式编码。
`Region` / `ScaleDenominator` 可直接透给 `OpenRowReader`——区域解码 + 流式是同一趟，不需要额外设计。

### 6.6 区域执行（M17）

**一句话**：把「窗口」当作一张独立的小图，喂给同一个 `FusedExecutor.RunWindow`；X 方向的 halo 靠窗口更宽表达，
Y 方向靠 `haloTotal`；只把窗口内圈（= 请求矩形 R）拷进目标。内核、halo 递归、矩形算术一行不改——这是逐字节
等价最有力的结构证据，与 §6.5 的带泵同一手法。

```
R ──expand(ΣHaloX, ΣHaloY)──► W ──clamp(图像)──► W'
        │                                          │
        │  每带：IRegionSource.ReadRegion(W')  ─────┤
        ▼                                          ▼
   RunWindow(winW, winH, srcWin, outWin, winTop:0, band:0, bandRows:winH, haloTotal:ΣHaloY)
        │  每步写满整个窗口
        ▼
   拷 outWin[(R.X−W'.X), (R.Y+bandTop−W'.Y)] ──► destination
```

#### 6.6.1 契约

`IRegionSource`（`SimdImaging.Abstractions`，不 import codec）：`Width/Height/Format` 描述**整图**，
`ReadRegion(ImageRect region, PixelView destination)` 写一个绝对坐标的矩形，调用方保证它已在图内。
`ImageTranscode.From(path|stream).Region(rect)` 是门面入口（`ProcessRegion` 是内部路由目标），`DescribeRegion` 只读头部报能力。
`ProcessingPlan.CanExecuteRegion` / `TryExecuteRegion` 是计划层入口，分类复用 `StreamingExecutor.Classify`
（唯一分类器），`RegionRefusal` 是它的 1:1 映射。

#### 6.6.2 等价性

`SourceWindow` 沿 footprint 反向映射得到区域所需的源矩形；当前区域后端只接受 identity 与 constant-halo。
`RegionInput` 保留原图高度与源坐标，`RowChainGroup` 按目标区域的真实起点推进同一个 `RowChain`，
源缓存只发布实际所需行。边缘钳制发生在真实图像边界；内部边缘由完整支撑区遮住，不能把区域边界当作图像边界。

整图、流式、区域长链测试及非均匀 halo 矩阵逐字节比较独立的 `AllowFusion=false` 参考；
底行、单行、小图与块高超过图高均覆盖。正确的 halo 声明仍是等价性的前提。

#### 6.6.3 内存

区域与 tile 使用 §6.2.4 的窗口公式，`WorkspacePlanner` 与 `RegionExecutor` 读取同一个 `PhysicalRows` 布局。
结构项为 owner 窗口、私有尾行与共享源缓存；scratch 是同一次调用的并发峰值，按 `WorkspaceScope` 分开计费。
目标矩形由租用方经 `TargetBuffer` 在 Rent 前预留，`ProcessingPlan.TryExecuteRegion` 的目标由调用方持有。
占用峰值为目标 + 窗口 + scratch，每项只计一次；无算子时直接复制，不租窗口。

窗口尺寸取真实源高与块高的上界，不使用首带在顶部被裁短的观测值。它只随目标区域、局部支撑与工作块增长，
不会物化整幅源图。`MaxWorkingBytes` 在执行前拒绝；`RegionOptions.MaxSegmentBytes` 约束 codec 的单段。
`WorkingSet_DoesNotGrowWithTheSource` 用 512² 与 100000² 源的同一 64² 区域检查这一边界。

#### 6.6.4 拒绝表

| 条件 | 结果 |
|---|---|
| 计划含 `Global` / `Composite` / 读整图步（Mirror·Wrap 卷积）/ 声明 per-call 或 source-order 状态 | `RegionRefusal.{GlobalStep, CompositeStep, StepNeedsWholeSource, StatefulStep}`，目标一个字节都不写 |
| 非 TIFF | `NotSupportedException` |
| TIFF 4/2 样本（`ExtraSamples` 不可见） | `NotSupportedException`，消息点名 `ExtraSamples` |
| Palette / CMYK / YCbCr / CIE Lab / 透明掩码 | `NotSupportedException`（`TiffColor` internal，颜色转换是 codec 的私有定义） |
| `Int` / `IeeeFloat` / 非 8·16 位 | `NotSupportedException` |
| 单段 > `MaxSegmentBytes` | `NotSupportedException`，消息教调用方改 `RowsPerStrip` / tile |
| 区域为空 / 越界 / 目标尺寸不符 | `ArgumentException`；区域像素 > `MaxPixels` → `InvalidOperationException`（与 `Load` 同口径） |
| 流不可 seek、TIFF 头不在 0 | `NotSupportedException`（TIFF 偏移是绝对的） |

#### 6.6.5 实测与验收

- 等价：`RegionExecutorTests` 25 例（4 链 × 2 深度 × 6 矩形、带高 1/7/64、degree 1/4、非对称 halo 5×3、
  1×1 区 + halo 18），全部与 `Execute(整图).Slice(R)` 逐字节相同；`RegionEndToEndTests` 4 例，
  `ProcessRegion == Load → Apply → Crop`（含 `BitDepth` / `Orientation` / `Format`）。
- 读量（16×16 区域，512 宽，RGB8，`RowsPerStrip=32`）：512 高读 **3.06 KB**（文件 43.8 KB），
  2048 高读 **3.44 KB**（文件 174.5 KB）——目录随段数增长，与高度无关。
- 内存：100 000² 的合成源读 64×64，`CountingPool.PeakBytes` 与 4096² 源同级（测试断言 ≤1.25×）。
- 速度（带高规则修正后，同像素量对比 `Execute(整图)`）：512² 区域 **9.7 ms vs 8.1 ms**（1.20×；修正前 36.8 ms，
  3.65×）；2048² 区域 **59.6 ms vs 73.1 ms**（0.81×，窗口没有整图中间缓冲）。带高见 §6.2.2。
- AOT：`region.plan` / `region.tiff` 进 `AotSmoke` 的 `REQUIRED`，条目内部断言「区域 == 整图裁剪」。

#### 6.6.6 本切片不做

`Image.Load(path, Region)` 的 TIFF 快路径（`Load` 没有「原生/物化」报告位，且它的元数据来自整文件解码）；
4 通道 / Palette / CMYK（等 `TiffPageLayout` 暴露 `ExtraSamples`）；`Geometric` 分块；`Global` 两遍；多输入；
把 Region 的结果直接写回文件（`IRegionSink` 目前只由 tile 走查驱动，Region 入口返回内存图）。**区域结果不带 ICC/Exif**：codec 文档写明元数据需要读整个文件，
读它等于放弃这条路的全部意义；需要时用 `SaveOptions.Metadata` 附上。

### 6.7 几何进入执行模型（M18，已落地）

现状：`ProcessingPlan.Add` 对 `Geometric` 直接抛；几何算子走 `ImagePipeline.Reshape`（整图）或编译器切出的
`GeometryStep`——行局部几何（Crop / Pad / FlipHorizontal / Resize）已有 `Wrap` 形式，能进拉式链，其余只能整图。
当时要让计划本身携带尺寸变换，缺的是三件事，缺一不可：

1. **尺寸变换**：`PlanStep` 要能声明「这一步把 w×h 变成 w'×h'」，`Execute` 的输出尺寸由链累积；带泵与区域的
   sink 必须**在解码前**知道输出尺寸（编码器 `AddFrame` 要 w/h）。这会改动 `ProcessingPlan` 的对外形状，
   是本里程碑最贵的一处。
2. **原点感知的重采样**：`Resample` 现在用传入 view 的 `Width/Height` 建权重、按 view 坐标 clamp（见 §6.7.1）。
   分块需要「全图尺寸 + 窗口原点」，而权重、边界钳制、累加序一个字都不能变——`known-gaps.md` 里那条
   FMA/1-ULP 记录就是这条路的雷。
3. **并行喂料**：行泵顺序读源。水平遍是 `O(srcH × destW × taps)`，4× 降采样时约为垂直遍的 4 倍，
   单线程实现会比 `Resize` 慢 5–6 倍。可行方案：每带把源行读进字节暂存（`span × srcRowBytes`），
   水平遍按行并行、垂直遍按行并行；32 MiB 暂存在 8K（30 KB/行）下约 1000 行。

#### 6.7.1 事实依据（2026-11-25 核查）

- `ProcessingPlan.Add` 第 191 行拒绝 `Geometric`；`PlanOps` 没有任何几何工厂。
- `Resize.cs:219` 用 `source.Width/Height` 建 `WeightTable`；`Resize.cs:402/412` 以 view 坐标索引与钳制；
  行号是绝对目标行（`:353`、`:362`），没有原点参数。
- 已删除的 `IImageOp.MapSourceRect` 在移除前全仓零实现；现在由 `IInputFootprint.MapSourceRegions` 提供（见 §5.4），
  但带泵与区域执行器仍只用 `HaloX/HaloY`——footprint 的消费者是 P1 编译器。
- `Resize` 的并行度来自目标行带（`RowParallel.ForBands`），不是行内并行——这决定了「顺序喂料」不能直接复用它的并行结构。

#### 6.7.2 第一切片（已落地）

`ImageTranscode.From(sourcePath).Resize(width, height, resampler)`：**只有一步 resize**，不碰 plan。

- 输出与 `Load → Resize` 逐字节相同（同一权重表、同一 clamp、同一累加序）。
- 内存：ring（`taps + chunk + 2` 行目标宽浮点）+ staging（`chunk` 行源字节）+ 输出批 + 一行源 + 每 worker 一行浮点，
  与源高度无关；预算是一个账本，超出时先缩 chunk 再拒绝（见 §6.7.3）。
- 判据：8K→1080p 峰值 ≤ 64 MiB，吞吐 ≥ `Resize` 的 0.8×；达不到就说明并行喂料没做对，先修它再谈 plan。
- 尺寸变换与 plan 接线随后落地：`ProcessingPlan.Resize` 让计划以缩放结尾，`Apply` 把它编译成几何段；
  链上任意位置的缩放走「计划 → 缩放 → 计划」的拉式串联（见 §6.7.3）。

#### 6.7.3 实测（2026-11-25，第一切片）

`ImageTranscode` 的缩放已落地：单步（或链上任意位置）缩放、行流式，与 `Load → Resize` 逐字节相同。

| 项 | 结果 |
|---|---|
| 逐字节 | 4 尺寸 × 2 深度 × 5 滤波器共 **40 组**，全部与 `Resample.Resize` 相同；8K→1080p 的 PNG 文件也逐字节相同 |
| 8K→1080p bicubic | 流式 **390 ms** vs 整图 **426 ms**（**0.92×**，门槛 1.25×） |
| 工作集 | ring `264×1920×16B ≈ 7.7 MiB` + 暂存 `256×30 KB ≈ 7.5 MiB` + 输出批 64 行 `1.9 MiB` + 16 个 worker 行 `1.9 MiB` ≈ **19 MiB**，与源高度无关；账本超限时先缩小 chunk |
| 拒绝 | 4000² → 4000×4 的极端降采样：`taps+2` 行目标宽的 ring 底数就超过剩余预算，直接抛并逐项说明（ring / staging / 输出批 / worker 行） |
| AOT | `resize.stream` 进 `REQUIRED`，三档 sha 相同，条目内部断言与整图一致 |

源是 `Stream` 时，`Run(path)` 与 `Run(stream, format)` 走同一条行链（2026-11-25 修）：此前只有路径源会进
`ProcessChain`，`Stream` 源的目标即使是路径也会被 `ToImageCore` 物化，而报告只能写 `Refusal=None`——字节相同，
所以只有报告能看出差别。现在两个入口都打开目标文件流后交给同一个 `ProcessChain`，`Mode` 如实报告 `Streamed`。

缩放按调用顺序出现在链里（`GaussianBlur(1f).Resize(...)`）：带泵产出的行直接交给 `ResizeRowSource`，链中间
不出现整图。实测 8K→1080p：纯缩放 **390 vs 426 ms（0.92×）**、`blur → 缩放 → sharpen` **835 vs 791 ms（1.06×）**，
逐字节相同。链上不流式的算子（`Global`）会物化执行，报告里 `Mode=Materialized`。

多段链的工作集按段累加：每个 `PlanRowSource` 的窗口和账户预留同时存活，编译期预测与 `WorkspaceManager` 的峰值
因此一致（`AMultiStageStream_StaysWithinItsPrediction`）；`WorkspaceScope` 在三条执行路径上同口径。

并行喂料：每带把源行按预算切块（8K 下 256 行）读进字节暂存，水平遍按行并行、垂直遍按 `ForBands` 并行；带之间顺序。
`ForBands` 而不是 `For`：4× 降采样时一次只完成十几行目的行，低于 `For` 的 64 K 像素门限，会被静默串行。

区域 + 几何：`ImageTranscode.From(path).Region(rect).Resize(w, h)` 只解码相交的 strip/tile；矩形由编译的
Region 执行器产出（与 `Load → 处理 → Crop` 逐字节相同），随后交给编译的 Resize 段，结果与
`Load → 处理 → Crop → Resize` 逐字节相同（AOT 条目 `region.resizeplan` 内部这样断言）。矩形在缩放期间整块存在，
不再有「halo 扩窗 + 单带缩放」的行泵组合；要恢复单带，需要把 Region 计划扩展到「算子 + 尾部 Resize」。

**分层说明**：内存里的惯用法始终是 `image.Pipe()...ToImage()`，文件侧是 `ImageTranscode.From(...).GaussianBlur(...).Resize(...).Save(...)`
（`ProcessTo` / `ResizeTo` / `ResizeRegion` 已删除，`ProcessChain` / `ProcessRegion` 只是 `ImageTranscode` 的内部路由目标；
计划是链的编译产物，文件侧不暴露 `Apply(plan)`，内存侧 `Image.Apply(plan)` 标为高级 API（IntelliSense 隐藏，
只给编译好的配方与 `PlanObserver` 用）；算子方法由 `ImageOpPipeline<TSelf>` 单一声明，
`ImagePipeline` 与 `ImageTranscode` 共用，几何/合成分支留在 `ImagePipeline`）；`ProcessingPlan` 是链编译前的描述，
`Apply(plan)` 是低阶入口。文件侧的行链与区域两半都由 Compiler 出段，字节相同（`ApiLayerTests` 与
`TranscodeRecipeTests` 钉住）。

**计划本身可以以缩放结尾**：`ProcessingPlan.Resize(w, h, resampler)`，之前的步骤在同尺寸上跑、之后按新尺寸输出；
`Apply` 把它编译成几何段，`Execute` 与 `TryExecuteTo` 都认它（流式仍是一趟，`PlanRowSource → ResizeRowSource`），
区域执行拒绝（`RegionRefusal.GeometricStep`，区域 + 缩放由 `ImageTranscode` 在矩形产出后跑编译缩放段）。
`Add` 在 `Resize` 之后会抛——缩放只能是最后一级。

**缩放夹在两个计划之间**也已打通：`ImageTranscode.From(...).GaussianBlur(1f).Resize(w, h).Sharpen(0.5f)`。实现上把带泵
改成了**拉式源**（`PlanRowSource`：按需产出一带），于是整条链就是 `PlanRowSource → ResizeRowSource → PlanRowSource`
的串联，`Pipeline.Copy` 只负责把最后一级写进 sink。每一级仍然只认识"上游给我行"。

区域 + 几何之外，文件侧还能流式**行局部几何**：`Crop`、`Pad`、`FlipHorizontal`（连同 `Resize`），按调用顺序
串成拉式链；输出尺寸由阶段折叠得到（`ProcessChain` 用 `SizeOf` 在编码器打开前算好）。`FlipVertical` /
`Rotate90` / `Transpose` / `Affine` / `Perspective` 需要整行重排或随机访问，前向流不可做。异步入口（`RunAsync` / `SaveAsync` / `ToImageAsync`）是把同步
管线放到线程池，不是重叠 IO。

仍未做：Affine/Perspective 的行流式形式。

**多级缩放（2026-11-28）**：一条文件链可以有任意多个 `Resize`。每个缩放是拉式链上的独立一段
（`ResizeRowSource` 拉取上一段的行、按需产出），所以 `decode → 缩到 ½ → 算子 → 缩到 ¼ → encode` 是一趟过文件，
中间尺寸不落整帧——与 `Load → Pipe → Resize → … → Save` 逐字节相同（`TwoResizes_RunInTheSamePass`，4 种格式/滤镜
组合；把垂直遍的目标行偏移一行会让它变红）。实测（`transcode` 模式，PNG→PNG）：

| 链 `Lanczos3 ½ → Invert → Lanczos3 ¼` | 流式 | 整图 | 流式÷整图 | 耗时 |
|---|---|---|---|---|
| 1080p 峰值 | 22.1 MiB | 35.0 MiB | **0.63×** | 43.4 / 36.9 ms（1.18×） |
| 4K 峰值 | 38.6 MiB | 100.9 MiB | **0.38×** | 111.7 / 103.8 ms（1.08×） |
| 8K 峰值 | 58.6 MiB | 326.0 MiB | **0.18×** | 388.2 / 367.0 ms（1.06×） |

省下的比例随尺寸增大（整图那一侧要同时持有两个中间尺寸），代价是一趟额外的行搬运且比例的倒数在变小：
8K 上多 5.8% 的耗时换掉 82% 的峰值。`ProcessingPlan`（内存侧）仍只表达尾部缩放；多级由
`ImageTranscode` 的行段承载。

**报告里的 worker 数是本次的，不是上次的**（2026-11-28 修）：`RowParallel.LastWorkerCount` 是 ThreadStatic 且
不自动复位，空计划（纯行拷贝）与 `Resampler.Nearest`（点采样在调用线程上跑）都不进入行循环，因此曾报告上一趟
留在该线程上的 16。两个流式入口现在都在开工前复位为 1（`ReportedWorkerCount_IsThisRunNotTheLast`）。

**缩放段不再向短图收高图的底数**（2026-11-28 修）：`ResizeWorkspace` 的 chunk 上限是常量 256 行，与图像无关。
640×360 下那是图高的 71%，于是阶段常驻 = ring + 256 行暂存 + 64 行输出批 + 每 worker 一行浮点 ≈ **4 帧**，
比它存在的理由（不落一张整帧）更费，而且更慢：实测 `resize-two` 640×360 流式 12.6 MiB / 8.5 ms 对整图
11.7 MiB / 5.5 ms，**两个指标同时亏损**。现在预算按「不超过一张源帧」收紧——与 `SequentialBands` 对行泵用的是
同一条比较——并且**只在收紧后仍留下可用 chunk（≥8 行）时**才收紧：Rgba16 的 ring 是 float 行（16 B/px），
一张 8 B/px 的帧在 160×100 上只买得到 4 行，那里跳过收紧、交回 `MaxWorkingBytes` 判定。

修复后 `resize-two` 的峰值（流式 ÷ 整图）：640×360 **0.90×**（原 1.08×）、1280×720 **0.76×**、
1920×1080 **0.59×**；预测值与实测峰值逐字节相等（640×360 均为 1,553,920 B）。

**一条被数据否定的设计**：曾考虑让 `ExecutionPlanner` 在 `Auto` 下比较各候选的 `RequiredBytes` 并取最小。
`ExecutionPlanner.Plan` 现在确实是**按候选顺序取第一个可行**（`Auto` 下探针实测只评估了 Stream 一项），所以
「比较代价」看起来是明显的缺口——但预测比与实测比在中间尺寸上**方向相反**：

| `resize-two` | Stream/Frame 预测比 | Stream/Frame 实测峰值比 |
|---|---|---|
| 640×360 | 2.24 | 1.08 → 0.90（修复后） |
| 1280×720 | 1.46 | 0.85 |
| 1920×1080 | 1.04 | **0.63** |
| 3840×2160 | 0.59 | 0.38 |

预测衡量的是引擎托管的活动内存，实测是进程 RSS（含未及时回收的 GC 垃圾与编解码器缓冲，后者是
`WorkspacePlan` 明列在 `Unmanaged` 里的）。按预测值选后端会在 720p/1080p 把实测省 37% 的一侧翻成亏损，所以
这条规则没有落地：选择仍按候选顺序，**内存问题在估算器和执行器里修，而不是在选路里猜**。

### 6.8 批量与帧序列（P5，2026-12-02）

两个编排层入口，都不新增算子、不新增执行策略，也都不进 `PlanStep`：

| 类型 | 输入 | 复用方式 |
|---|---|---|
| `ImageBatch` | 一组同尺寸同格式的 `Image` | 一次 `PipelineCompiler.Compile`，`Parallel.For` 里逐图 `ExecuteFrame` |
| `FrameSequence` | `IAsyncEnumerable<MediaFrame>` | 首帧编译一份 plan；几何或格式变化时重编译并记账，逐帧 `ExecuteFrame` |

**为什么不是循环。** `foreach (img) img.Pipe()...` 每张图都重编译一次 plan，各自新建 workspace，互不知道对方
占了多少内存。两者都继承 `ImageOpPipeline<TSelf>`——算子集合与单图路径是**同一份声明**（AGENTS.md 的单一
声明规矩），然后只编译一次。批量的 workspace 是整批共享的一个 `WorkspaceManager`，所以 `PeakWorkingBytes`
按并发度增长，不按图片数增长（`WorkingMemory_IsBoundedByDegree_NotByImageCount`：8 张与 48 张峰值相同）。

**帧序列的三条边界。**

1. **几何绑定在第一帧，变了就重编译**。首帧的几何与格式决定第一份 plan；中途出现不同尺寸或格式时，按新形状
   编译一份、丢掉旧的，重建的帧号记在 `FrameSequenceReport.RecompiledAt`（输入顺序、0 基）。拒绝整条流
   解决不了真实问题——HLS/DASH 自适应码率换分辨率是常态——而「不静默」仍然成立：报告里查得到是哪几帧引起的。
   首帧编译失败才让整条流失败，因为那时还没有可服务的形状。
2. **背压来自有界 `Channel`**（`FullMode = Wait`）。生产者在满时等待，`MaxInFlightFrames` 是排队深度；
   `FrameSequenceReport.PeakInFlightFrames` 是实测高水位，口径是「泵持有的帧」——等待入队 + 在队列 + 在 sink，
   因此上界是 `MaxInFlightFrames + 2`。把等待入队的那一帧排除在外，背压发生时的数字就会少一。
3. **`FromSurface` 先拷贝**。帧的 `PixelSurface` 借的是解码器内存，处理前必须拷进自有 buffer，之后输入租约
   即可释放；因此 sink 里拿到的 `ProcessedFrame` 与原帧的解码器缓冲无别名，解码器下一帧可以直接复用
   （`Import_CopiesPixelsBeforeTheFrameIsReleased`）。

**单消费者是刻意的。** 每帧内部仍然行并行，帧之间串行。帧级并行需要重排序缓冲来维持输出顺序，那是另一种
取舍（多一份在途内存、多一个乱序窗口），在没有真实吞吐需求前不加。

**真实解码数据（2026-12-03）。** 合成缓冲能证明调度，证明不了「解码器的输出喂进来还对」。`tests/Fixtures/make-video.sh`
用 ffmpeg 把一张 CC0 照片的横移和一段移动渐变编成 H.264 / HEVC / AV1，再解回 raw yuv420p；
`make-video.sh --real <dir>` 则从本地实拍素材抽帧（只收已经是 8-bit 4:2:0 limited BT.709 的源，不转码）。
`RealVideoFrameTests` 把每帧包成平面 4:2:0 `PixelSurface` 喂给 `FrameSequence`，逐帧断言帧路径与
`Image.FromSurface(...).Pipe()...ToImage()` **逐字节相同**，并断言 8 帧与整段的工作区峰值相等。包装与
测速共用 `src/Shared/VideoClipSet.cs`，所以 `benchmarks ... -- video` 量到的就是测试比对过的那条路径
（640×360 约 1.6–2.3 ms/帧、1080p 约 15–17 ms/帧，见 `measurements.md`）。这一步是 `gates.sh` 第 7 步
的一部分，缺语料时 SKIP 并打印生成命令。

**YUV 转换的算术（2026-12-03）。** `YuvConversion.ToRgba` 四像素一组走 `Vector256<double>`，配一个逐字节
相同的标量孪生（无 AVX2 的机器、AOT 的 SSE2 基线与 `ForceScalar` 测试钩子走的那条），行再按 `RowParallel`
切开。表达式树与运算顺序两条路径完全相同：除法不换倒数、不做 FMA 合并、不跨 lane 求和——四个像素只是
同一条式子的宽度。**没有换定点**：定点快一个数量级，但它是另一套算术，最低位会动，而这个输出被
`import.planar` 哈希、被 `RealAvifPlanarTests` 与编解码器自己的 RGBA 解码对比、被 `YuvConversionTests`
钉死。1080p 单帧导入因此从 36.2 ms（标量、单线程）降到 20.7 ms（向量、单线程）、再到 4.4 ms（向量 +
行并行），整帧从 53.7 ms 降到 15–17 ms。

---

## 7. SIMD 策略

### 7.1 四个档位

```csharp
internal static class SimdTier
{
    public static readonly bool Avx512 = Vector512.IsHardwareAccelerated && Avx512F.IsSupported && Avx512BW.IsSupported;
    public static readonly bool Avx2   = Vector256.IsHardwareAccelerated && Avx2.IsSupported;
    public static readonly bool V128   = Vector128.IsHardwareAccelerated;
    public static readonly bool Shuffle = BitConverter.IsLittleEndian && (Ssse3.IsSupported || AdvSimd.Arm64.IsSupported);
}
```

| 工作格式 | 1 px | Vector128 | Vector256 | Vector512 |
|---|---|---|---|---|
| Rgba8 | 4 B | 4 px | 8 px | 16 px |
| Rgba16 | 8 B | 2 px | 4 px | 8 px |
| Rgba32F | 16 B | 1 px | 2 px | 4 px |

四通道对齐到 128 位边界是这套 lane 模型成立的前提——这也是选 RGBA 而非 RGB 的第二个理由。

### 7.2 内核契约

```csharp
internal delegate void RowKernel(ReadOnlySpan<byte> src, int srcStride, Span<byte> dst, int dstStride, int widthPx);

internal static class BlurRowKernels
{
    public static readonly RowKernel Rgba8 = SimdTier.Select(
        Avx512: Rgba8Avx512,
        Avx2:   Rgba8Avx2,
        V128:    Rgba8V128,
        Scalar: Rgba8Scalar);   // 具体方法组，不经过泛型静态抽象成员（Mono AOT 会 trap）
}
```

规则（全部来自 SimdCodecs 的实践教训）：

1. **一个内核 = 一行**。边界、halo、并行、分块由上层负责，内核不持有状态。
2. **每个向量内核必须有同文件、同算法的标量孪生**，输出逐字节一致。
3. `[MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]`。防止动态 PGO 把热调用链 inline 爆预算，反而让向量变成走内存传参。
4. **尾部读整像素、写整像素**。SimdCodecs 有过教训：按 3 字节像素写 4 字节，下一个像素的 4 字节读踩进上一次 store，store-to-load forwarding 失败，RGB 反滤波比标量还慢。
5. 不用 `Vector256.Sum` 之类的水平归约产出像素值（结果依赖 lane 分组，跨宽度不一致）。
6. `Min/Max` 用 `MinNative/MaxNative`（输入保证非 NaN 时），否则 .NET 9+ 的 IEEE 754-2019 语义会生成 compare/blend 序列。

### 7.3 三种算术路径

| 路径 | 用于 | 精度 | 确定性 |
|---|---|---|---|
| **整数定点** | Rgba8 / Rgba16 的几何、卷积、合成 | Q14 权重，u32/u64 累加 | D0：逐字节、跨平台 |
| **浮点 + 单次舍入 FMA** | Rgba32F、ICC、色调映射、双三次 | IEEE-754 binary32 | D1：固定运算序 → 跨档位逐字节；FMA 单次舍入 → 跨 ISA 一致 |
| **查表** | 任意逐像素曲线（γ、levels、curves、posterize） | 256 / 4096 项 | D0 |

**定点约定（冻结，改动即输出变化）**：

- 权重 Q14，归一化和恒等于 `1 << 14`，余数补给中心 tap → DC 增益精确为 1，常量图缩放后仍是常量。
- 8 → 16：`v * 257`；16 → 8：`v >> 8`（与 `PixelConverter` 一致，边界两侧的黄金可复用）。
- N 位真位深 → 16 位容器：满量程映射（1023 → 65535），位深记在 `ImageInfo.BitDepth`。
- 预乘：`(t + (t >> 8)) >> 8`，其中 `t = c * a`（等价 `round(c·a/255)`，0..65025 全域精确）。
- 反预乘：`a == 0` 时颜色 0；否则 `min(max, round(c·max/a))`。
- 浮点 → 整数的舍入统一为 `(int)(x + 0.5f)`，只对非负域定义；单测覆盖 0.5 / 1.5 / 2.5。

**浮点确定性**：禁止重组（`a+b+c` 的结合顺序写死）、禁止用 `Vector.Sum` 做归约、tap 顺序固定。融合乘加用 `Math.FusedMultiplyAdd` / `Fma.MultiplyAdd` / `AdvSimd.FusedMultiplyAdd`——IEEE 定义为单次舍入，x86 与 ARM 结果一致。

### 7.4 逐类算子的策略

| 算子类 | 主力手段 | 备注 |
|---|---|---|
| 点算子 | 8 位走 u16 加/乘后 clamp；或合并成 LUT | 3 个点算子融合后内存往返 ÷3 |
| 3×3 卷积 | u16 中间量 + 移位代替除法；`MultiplyAddAdjacent` | Sobel/Scharr/Emboss 同一内核族 |
| 可分离卷积 | 水平 4–8 px/iter，垂直按列累加；f32 用 FMA | 垂直遍是 cache 敏感的，按行带处理 |
| 重采样 | 权重表复用 + 水平/垂直两遍；u8/u16 定点 | 权重表按 (srcLen, dstLen, filter) 缓存，动图只算一次 |
| 90° 旋转 | 8×8 字节块转置 / 4×4 u16 块 | `Ssse3.Shuffle` + `Unpack`，或 `AdvSimd` 表查 |
| 中值 | 排序网络（min/max 交换），`Vector128<byte>` 16 lane 并行 | 3×3 = 19 次 compare-exchange |
| 形态学 | van Herk / Gil-Werman 1D min-max，O(1)/px | 先横后纵，与核大小无关 |
| 盒模糊 | 积分图（u32/u64 前缀和）或滑动窗口 | 与半径无关 |
| 直方图 | 多累加器打破依赖链（4–8 份） | SIMD 无冲突检测时，标量多累加器更快 |
| 误差扩散抖动 | 串行，固定扫描序 | 显式标注不可并行 |
| 合成 | 预乘空间整数；`ConditionalSelect` 做 alpha 比较 | Porter-Duff 12 式同一族 |

### 7.5 档位验证

CI 跑四遍同一测试矩阵：

```bash
dotnet test tests/SimdImaging.Tests -c Release
DOTNET_EnableAVX512F=0   dotnet test tests/SimdImaging.Tests -c Release --filter "FullyQualifiedName~Kernel"
DOTNET_EnableAVX2=0      dotnet test tests/SimdImaging.Tests -c Release --filter "FullyQualifiedName~Kernel"
DOTNET_EnableHWIntrinsic=0 dotnet test tests/SimdImaging.Tests -c Release --filter "FullyQualifiedName~Kernel"
```

比较的是**输出字节的 SHA-256**，不是"看起来一样"。

---

## 8. NativeAOT 与裁剪

### 8.1 硬性配置

```xml
<TargetFramework>net10.0</TargetFramework>
<IsAotCompatible>true</IsAotCompatible>     <!-- 同时打开 AOT / Trim / SingleFile 分析器 -->
<AllowUnsafeBlocks>true</AllowUnsafeBlocks>
<Nullable>enable</Nullable>
<InvariantGlobalization>true</InvariantGlobalization>
```

### 8.2 禁用清单

| 禁用 | 原因 / 替代 |
|---|---|
| `System.Drawing.Common` | Windows-only、非托管、不 AOT |
| `Type.GetType` / `Activator.CreateInstance` | 格式注册改成静态表（照抄 SimdCodecs 的 `ImageDecoderRegistration`） |
| `Expression.Compile` / `Reflection.Emit` | 同上；需要动态行为时用显式 `switch` |
| `dynamic` | 同上 |
| P/Invoke | 纯托管是产品定位；性能靠 SIMD 不靠 native |
| `JsonSerializer` 默认反射 | `PlanReport` 用文本；确有 JSON 需求走 source generator |
| 泛型静态抽象成员上建委托 | Mono AOT（wasm/iOS/Android）会 trap；用具体方法组 |

### 8.3 验证

`tests/SimdImaging.AotSmoke/run.sh`（不进 slnx，CI 单独跑）。**必须 publish 两次**：

```bash
# A. AVX2 基线：让 ILC 保留 AVX2 内核
dotnet publish -c Release -r win-x64 -p:PublishAot=true -p:IlcInstructionSet=avx2
# B. 默认基线（SSE2）：验证 Vector128 / 标量降级路径
dotnet publish -c Release -r win-x64 -p:PublishAot=true
```

三个已经踩到的前提：

1. **先装 C++ 工作负载。** 缺链接器时 publish 直接报 `Platform linker not found`；JIT 侧不受影响，所以很容易误以为 AOT 已经通过。
2. **JIT 基线要显式 `-p:PublishAot=false`。** 工程里写 `PublishAot=true` 会让**普通构建**也把 `RuntimeFeature.IsDynamicCodeSupported` 置为 false（实测 .NET 10.0.12）。拿它当 JIT 基线，`IsDynamicCodeSupported == false` 这条断言就永远成立、永远没意义。
3. **Git Bash 下用 `-p:`，不要用 `/p:`。** MSYS 会把 `/p:IlcInstructionSet=avx2` 改写成路径，MSBuild 于是报 “Only one project can be specified”。

两次都跑同一份语料（load → resize → blur → composite → quantize → save），每步输出算 SHA-256，分别与 JIT 的 **AVX2 档**、**V128/标量档**比对。

**为什么必须两次**：ILC 在编译期把 `Avx2.IsSupported` 常量折叠成 `false`（x64 默认基线是 SSE2），AVX2 内核会被整段裁掉。只跑一次默认 publish 的 AOT smoke 会"绿"得毫无意义——它压根没执行 AVX2 路径。所以还要断言实际档位：

```csharp
// 冒烟程序启动时打印并校验，不允许静默降级
Console.WriteLine($"Tier: Avx512={SimdTier.Avx512} Avx2={SimdTier.Avx2} V128={SimdTier.V128}");
```

另外两个断言：`RuntimeFeature.IsDynamicCodeSupported == false` 时全路径可跑；publish 输出零 trim/AOT 警告（`-warnaserror`）。

> x64 AOT 的默认基线是 SSE2：ILC 会把 `Avx2.IsSupported` 折叠为 false 并裁掉 AVX2 内核，运行时变慢且不报错。在我们这里表现为"测试通过但没测到东西"，比性能损失更难发现。

---

## 9. 测试策略（对标 SimdCodecs）

### 9.1 三层

| 层 | 内容 | 判定 |
|---|---|---|
| 内核级 | 每个内核 × 每个档位 × 边缘宽度（0, 1, 3, 4, 7, 8, 15, 16, 17, 31, 32, 33, 63, 64, 65） | 与标量孪生**逐字节**相等 |
| 算子级 | 每种算子 × 工作格式 × 参数矩阵（σ=0/0.1/1/8/64，半径 0/1/3/9，矩形退化/越界） | 黄金 TSV 的 SHA-256 |
| 计划级 | 融合结果、`PlanReport` 文本、ping-pong 次数、分配统计 | 黄金文本 + `TrackingPixelPool` 计数 |

### 9.2 不变量（比黄金更值钱）

- 常量图 resize/blur 后仍是同一常量（DC 增益 = 1）。
- `Rotate90` 四次 = 原图逐字节。
- `Premultiply → Unpremultiply` 误差 ≤ 1 LSB。
- `alpha == 0` 的像素颜色不参与任何滤波输出（无颜色渗漏）——这条抓的是"没预乘就去卷积"这个最常见 bug。
- `Crop(a) + Crop(b)` 与一次 `Crop(a∪b)` 相同。
- 加噪/量化的固定种子重跑结果相同。

### 9.3 黄金与 oracle

- 黄金 `Fixtures/<op>-golden.tsv`：**永远不为让测试通过而重生成**。变更必须在评审 diff 里可见。
- 外部 oracle 只用黑盒二进制 + 公开 API，版本锁在 `tests/SimdImaging.Tests/Oracle/README.md`：
  - ImageSharp **4.1.3**（锁定补丁版）：功能对标、PSNR/SSIM 参考（不要求逐字节，因为重采样核不同）；
    4.0 起自带 ICC，色彩必须按 ΔE2000 对拍，不能只比"支持/不支持"
  - SkiaSharp / Magick.NET：重采样与模糊的视觉参考（benchmark + test only）
  - 算法类（box、bilinear、nearest）：要求 ≤ 1 LSB，偏差写进 `known-gaps.md`
- 语料只用 PD / CC0，URL + SHA-256 下载，不提交仓库。

### 9.4 鲁棒性

- 恶意尺寸：`0`、`int.MaxValue`、`w*h` 溢出、stride 小于行宽、halo 大于图。
- 浮点脏值：NaN / ±Inf / 负数进 `sigma`、`gamma`、矩阵。
- 全部要求：抛明确异常，5 秒内返回，不挂起，不无界分配。
- 随机模糊：`SIMDIMAGING_FUZZ_ITERATIONS=300000` 跑算子参数组合。

---

## 10. 基准与对比

完全照 SimdCodecs 的规矩：

- **同进程 A/B**：参照实现与本库在同一个进程里交替计时（`SimdImaging.Comparison`）。跨会话的绝对值不算基线（机器状态能差 10%+）；需要多轮时用 `repeat.sh` 取中位。
- **端到端才算数**：单独内核快 5× 不代表算子快——SimdCodecs 记录过一个"向量化色彩转换在真实管线里慢 42%"的案例。
- **按消融归因**：关掉某一阶段看差额，不用采样 profiler。
- **先正确后计时**：输出不对的基准拒绝计时。
- **记录机器**：CPU / OS / .NET 版本 / `Vector256/512.IsHardwareAccelerated` 随每次结果记录；版本化基线存 `benchmarks/baselines/*.json`，由 `gates.sh --perf` 判定。

工作区里的四个基准工程：

| 项目 | 场景 |
|---|---|
| `SimdImaging.Comparison` | 对 ImageSharp 4.1.3 的算子对拍：`surface` / `parity` / `perf` / `perf16` / `perf32` / `matrix` / `perfpipe` / `icc` / `realworld` / `cores`，以及场景类 `boundary` / `transcode` / `randomchain` / `fusionab` / `crossover` / `video` |
| `SimdImaging.Benchmarks` | 本库自测：`mem` / `peakmem` / `fusion` / `chainab` / `seamprofile` / `disposecheck` / `nlm-ablate` / `batch`，以及默认轮次里的 tile 吞吐（`tile invert` / `tile gaussian`）；模式列表见 `benchmarks/README.md` |
| `SimdImaging.ColdStart` | 冷启动与首调用成本 |
| `SimdImaging.Comparison.AotOracle` | AOT 产物作为黑盒参照 |

原始输出不保留（过程进提交历史）；结论与数字写在 `docs/measurements.md`，门禁规则见 `benchmarks/README.md`。

**许可证前提**：ImageSharp 4.x 在构建期校验 Six Labors 许可密钥，本仓库的密钥放在 git-ignored 的 `docs/sixlabors.lic`，对比工程按路径引用（`SixLaborsLicenseFile`），所以 4.1.3 的同进程 A/B 可跑。若换到没有密钥的环境：退到 3.1.12 并在报告里写明基线版本，或用官方二进制做黑盒参考、只出趋势不出同比——不冒充 4.x。

---

## 11. 里程碑

| 里程碑 | 内容 | 出口条件 |
|---|---|---|
| **M0 骨架（已完成）** | slnx、props、`Abstractions`（格式 / 池 / 缓冲 / 算子契约 / 选项）、`Image` + Load/Save/Encode、AOT 冒烟工程与脚本 | ✅ `Release` 构建 0 警告；两种基线的 AOT 产物与 JIT 逐字节一致，`dynamic-code=False` 已断言 |
| **M1 几何（已完成）** | Crop / Pad / Flip / Rotate 90·180·任意角 / Affine / Perspective / Resize（首发 5 种采样器；2026-11-15 补齐 16 个成员 / 15 个核）/ Premultiply / Unpremultiply / Composite；SIMD 内核与档位一致性、`ProcessingPlan`、PublicAPI 快照 | ✅ 黄金测试通过、三档逐字节一致（AVX-512 后来只在 `PlanarConvolve` 落地，见 §1.1 的 2026-11-29 说明）；对 ImageSharp 的倍数见 `docs/measurements.md` |
| **M2 色彩 + 滤波（功能完成）** | 35 个点算子 + LUT 字节域融合、Gaussian/Box/Median/Sobel/Unsharp、直方图与均衡、自适应二值化 | 模糊 ≥ 1.5×：**1080p 实测 1.61–1.86×，达标**（11-07）；「点算子融合后分配 = 0」：**❌ 已判定未达标（2026-11-15，M5 出数）**——M10 的 `AddPointLut` 折叠与窗口递归落地后重测，稳态 ≈4.3 KiB/op（§1.3 字面尺 `GC.GetAllocatedBytesForCurrentThread`）/ ≈6.0 KiB/op（进程级），两尺子、两次独立运行、两尺寸可复现；残余是 per-call 计划重建而非像素缓冲。**2026-11-26 该验收条件被撤销**（`WorkingBuffer` 包装与调度无法消除），改为「融合点链单 worker ≤4 KiB/op」，实测 256 B/op、`AllocationBoundTests` 守护；11-11 的 7 / 39 / 8 KiB/op 是融合前的旧读数，不作结论。见 `known-gaps.md` §「M2『点算子融合后分配』重测与判定」 |
| **M3 量化 + 绘制（功能完成）** | Octree/Wu/Palette/WebSafe、抖动、路径与形状、18 blend + 12 Porter-Duff、渐变、水印 | 量化 PSNR：**16.61 dB**（Wu / 64 色 / 无抖动，同参数对拍，11-11）；本行未给阈值，只能记数、不能判达标。抗锯齿覆盖率：**判据未定义**（无测法、无阈值，现有测试只有 `partial > 0` 存在性断言）→ 仍不可判定 |
| **M4 HDR/ICC/高级（功能完成）** | 传递函数、色调映射、gain map、ICC 矩阵/TRC（LUT 顺延 M13）、CLAHE、双边、行带流式 | 8K 峰值内存：**4 场景 0.74 / 2.68 / 1.01 / 1.01× 单帧**（单帧 126.56 MiB，2.5× = 316.4 MiB），gaussian-blur 339.0 MiB **超 7.1%**；10-bit HEIF → 16-bit PNG 端点：**测不了**——HEIF 未接入、也无可编解码语料，未出数（`Png_Rgba16_RoundTripsByteExact` 只证 16-bit PNG 往返，不等于 HEIF 端点） |
| **M5 验收（已完成）** | 19 场景基准报告、分配报告、AOT 报告、`known-gaps.md` 定稿 | ✅ 2026-11-15：§1.3 七条**全部出数或写明不可测原因**——吞吐 1080p 19/19 领先（2.1632×）达标；稳态分配 4.3–6.0 KiB/op **未达标**；8K 峰值 3/4 达标（`gaussian-blur` 2.68× **未达标**）；位深 16-bit PNG 逐字节达标、HEIF 端点架构下不可测；三档逐字节一致（963×3、body SHA `9bd6c8df…`）；AVX-512 **当时未实现**，后于 `PlanarConvolve` 单点落地、至今无硬件吞吐数据；ICC ΔE 尺子对 Sharma 34/34 达标、与 4.1.3 对拍缺；AOT 双档逐字节达标。**总账 2 达标 / 3 部分 / 2 未达标** |
| **M6 治理与验收基建前置（已完成）** | 参考向量包 / 像素差异工具 / CC0 语料清单 + SHA-256 下载脚本 / SIMD 档位矩阵 / 版本化性能基线格式与 `gates.sh --perf` 框架 / AotSmoke 必需 hash 检查与 `warp` 条目 | ✅ 2026-11-14：`gates.sh` observed `warnings=0 errors=0`、`failed=0 passed=619`、PublicApi 快照 unchanged；`simd-tiers.sh` 三档 JIT 各 619/619，算子输出 body SHA-256 均为 `44390203…6763`；`run.sh` 的 JIT/AVX2/SSE2 三路 `diff` 无差且必需 hash 含 `warp` / `samplepixel`；语料 2/2 条 SHA-256 通过；`--perf` 如实输出 `enforced=0`（框架入库、阈值待 M15）。AOT 档无法跑 xUnit，以 smoke 的三路字节比对代替第四次全量测试，这是口径说明不是宣称跑了四套测试 |

| **M7 P0 正确性止血（已完成）** | `Execute` / `Transforms.Copy` 异常所有权；`SamplingCore` 格式原生采样 + `SampleOptions` 契约 + `SampleRaw`；Warp 精度回归；AotSmoke `warp` / `samplepixel` 条目 | ✅ 2026-11-14：计数池 5 例（Global kernel / band kernel / observer / 正常三步 / 空 plan）验证 `Rent == Dispose`、重复释放 0；`WarpPrecisionTests` 12 例覆盖三格式恒等逐字节、Rgba16 低字节、Rgba32F 的 HDR>1 / 负值 / 超范围、边界背景、非整数坐标、8-bit 兼容重载、不支持契约显式抛、map 抛异常不泄漏；`gates.sh --aot --perf` observed `warnings=0 errors=0`、`failed=0 passed=636`、快照 review 后 unchanged、AOT 三路 `diff` 无差；`simd-tiers.sh` 三档各 636/636，body SHA-256 `44390203…6763` 与 M6 相同（Rgba8 输出字节未变，旧内联断言全部未改）。`docs/public-api.txt` 只有新增条目、无现有签名改写 |

| **M8 采样三链统一与色彩域（已完成）** | `SampleTransferCurve` 镜像 enum / `SampleOptions.Curve` / `TapPlan` 唯一权重生成器 / `SampleTransfer` / 统一重建核心（含 tap-plan 注入重载）/ `WarpWithOptions` + 第二波 `Mapping.TransformWithOptions` / `PerspectiveWithOptions` / `Resample.ResizeWithOptions` / `Image.{Resize,Rotate,Affine,Perspective}WithOptions` | ✅ 2026-11-14：`gates.sh --aot --perf` observed `warnings=0 errors=0`、`failed=0 passed=668`、快照 review「只有新增、0 删除 0 改写」；**剥离 AotSmoke 全部 5 条新增行后，既有算子 body SHA-256 仍为 `44390203…6763`**（既有输出字节零变化）；三档新 body SHA `7a7e74fe…` 一致；AOT 三路 `diff` 无差；`SampleOptionsContractTests` 12 例 + `GeometryOptionsContractTests` 13 例（含 2 条新向量执行断言）+ Mapping 等价扫描 9 例；语料 2/2。**Mapping 接入 TapPlan 按等价扫描判分支 B**：legacy 逐字冻结（Rgba32F 在 2/33 矩阵差 1 ULP，根因 = JIT 对 legacy 一次性 Σw·c 表达式做 FMA 融合而循环累加不融合，见 `Diagnose_DumpsBothWeightPathsForTheShearCase`），仅新 WithOptions 走 `MappingTapSampler`；零值张力（全零 record = 历史契约）已在入口 xmldoc 与 known-gaps 登记。EWA 与融合属 M9/M10 |

| **M9 几何采样突破（EWA / 自适应 AA）（已完成）** | `SampleAaMode{None,Elliptical}` + `SampleOptions.AaMode` / `SourceJacobian` / `EwaKernel`（椭圆高斯足迹 `w=exp(-0.5·dᵀ(JJᵀ)⁻¹d)` + 退化判定）/ `AdaptiveAa`（\|det J\| 分档；轴比只判退化）/ `SamplingCore` Jacobian 重载 / `Mapping.TransformWithOptions`・`PerspectiveWithOptions` 的解析 Jacobian（affine 常量、perspective 逐像素解析）/ `WarpWithOptions` 传 Elliptical 显式抛 | ✅ 2026-11-14：**足迹公式勘误后重测**（原 `Q=MᵀM`+`k²` 把缩小做成了锐化，2× 缩小 σ≈0.35 px；已改为 Heckbert 定义 `R=(JJᵀ)⁻¹`、2σ 窗口、`(maxTaps+1)²` 缓冲）。`EwaPrecisionTests` 18 例（对称中心保真 128、独立双精度高斯逐字节 3 相位、单像素白线 0.25× 缩小四行都必须保留能量且 legacy 双线性丢失该线、`(maxTaps+1)²` 预算边界不越界、`AdaptiveAa` 5 档、退化 status 可观察 + 各向同性回退逐字节、Nearest/Warp+Elliptical 显式抛、强透视远端无 NaN、HDR LinearLight 往返、2 条 ewa 向量执行断言）+ `TapPlanTests` 7 例；`gates` observed `failed=0 passed=698`；三档 body SHA `42c595fe…` 一致，**剥离 6 条新增 smoke 行后精确回到 `44390203…6763`**（legacy 字节零变化）；AOT 三路 diff 无差；快照新增 `SampleAaMode` 4 行、0 删除 0 改写；`ewa.identity`=96 / `ewa.minify`=128 独立推导逐字节一致（两者都是对称足迹，对公式修正不变）。**设计决定**：EWA 累加保持纯标量（无 SIMD 层），SIMD twin 顺延 M15——规避 M8 等价扫描暴露的「legacy 表达式 FMA 融合 vs 循环累加不融合」形状不对称在参考/加速双路径间复现；`ewa.aa.tier.*` 阈值待摩尔纹语料扫描回填（P4） |

| **M10 执行架构：真正融合（已完成）** | `ExecuteOptions`（degree / `MaxWorkingBytes` / `AllowFusion` / `Diagnostics` / 取消）/ `ProcessingPlan.ExecuteWithOptions` + `Image.ApplyWithOptions` / `PlanReport` + `PlanSegment` + `FusionFallbackReason` / `FusionPlanner` 分段 / `FusedExecutor` 窗口递归（halo 累积、同原点视图、按 worker 的两张窗口 ping-pong）/ `ProcessingPlan.AddPointLut` + 连续字节表折叠 / `CountingPool` | ✅ 2026-11-14：`gates.sh --aot --perf` observed `warnings=0 errors=0`、`failed=0 passed=722`、快照两次 review「只有新增、0 删除 0 改写」；三档 JIT 各 721/721，body SHA `d6781e6e…` 一致，**剥离 7 条 smoke 行（M8 5 条 + `ewa.rotate` + `plan.fused`）后精确回到 `44390203…6763`**；AOT 三路 `diff` 无差且 `REQUIRED` 含 `plan.fused`；`FusedExecutorEquivalenceTests` 18 例（P³ × bandRows{1,2,7,64} × degree{1,2,4}、P+N(3)、N(2)+N(3)、N(3)+P+N(1)、P+N(6)（halo>band）、N+Global+N、Separable+P、Rgba16/Rgba32F、结构化 rect 断言、预算/取消/诊断）+ `PointLutCompositionTests` 4 例（折叠表 == 逐步应用，用真实点算子的 4×256 表验证）；`ProcessingPlanLeakTests` 按新内存模型重写（1 张输出 + 2×worker 窗口，异常路径全归还）；`--perf` 如实 `enforced=0`。**口径**：融合只改内存曲线与池租借，不改字节；halo 声明小于算子真实支撑时融合与原路径本来就会不同（已写入 `AGENTS.md`） |
| **M11 高级照片算法 I（已完成）** | `NonLocalMeans`（精确无剪枝、Rgba8 整数 / Rgba16 long / Rgba32F double 距离、AVX2 SSD 标量孪生、可切带 halo=`S+P`）/ `Pyramid`（Burt–Adcock 5-tap，层原生尺寸，分析/合成同核）/ `LocalLaplacian`（按层选样、code-value LUT、原始基带残差、层原生存储、2 GiB 硬上限） | ✅ 2026-11-14：`gates.sh --aot --perf` observed `warnings=0 errors=0`、`failed=0 passed=768`、快照两次 review「只有新增、0 删除 0 改写」；三档 body SHA `3d51c3a6…` 一致，**剥离 9 条 smoke 行（M8 5 条 + `ewa.rotate` + `plan.fused` + `nlm` + `ll`）后精确回到 `44390203…6763`**（既有算子字节零变化）；AOT 三路 `diff` 无差且 `REQUIRED` 含 `nlm` / `ll` / `bilateral`（补上 bilateral 只 hash 不 gate 的欠账）；`NonLocalMeansTests` 19 例（双精度朴素参考逐字节：六组尺寸×S×P、3×3 图 S=5/P=2 专抓行环播种、degree 1/2/16、AVX2 vs 标量孪生、PSNR +3 dB、Rgba32F NaN 有界）+ `LocalLaplacianTests` 11 例（α=β=1 恒等 ≤1 LSB、LUT==直算逐字节、小图 levels 钳制、对比度 1.5×、常数图不变）+ `PyramidTests` 10 例（双精度参考）；NLM 1080p 实测 **S=3/P=1 5.8 s、S=5/P=2 16.1 s**（默认按实测下调为 S=3/P=1）；LL 1080p 实测 **1.81 s / 分配 139.7 MB**（4K 按面积外推约 560 MB，未实测）。**口径**：exp 是 NLM SIMD 之后的地板（不剪枝、不近似）；LL 的细节增益由采样间距/σr 决定（实测 1.5×），插值变体未做 |
| **M12 反卷积与内容感知缩放（已完成）** | `RichardsonLucy`（高斯 PSF，可分离）/ `RichardsonLucyMotion`（PSF 取 `MotionBlur` 同一套整数偏移 ⇒ 真逆对，稀疏 tap）/ `PlanarConvolve`（float 平面，向量轴为像素、tap 升序）/ `SeamCarving`（整数 luma 能量 + DP backpointer，删/插/`CarveTo`，水平走转置）/ FFT（评估不落地，见 `docs/known-gaps.md`） | ✅ 2026-11-14：`gates.sh --aot --perf` observed `warnings=0 errors=0`、`failed=0 passed=799`、snapshot 新增 15 行 0 删除 0 改写；三档 body SHA `cf7dc7f8…9838` 一致，**剥离 13 条 smoke 行（M8 5 条 + `ewa.rotate` + `plan.fused` + `nlm` + `ll` + `rl` + `rl.motion` + `seam`）后精确回到 `44390203…6763`**；AOT 三路 `diff` 无差且 `REQUIRED` 含 `rl` / `rl.motion` / `seam`；`RichardsonLucyTests` 14 例（0 迭代逐字节拷贝、高斯去模糊 PSNR 10.55→13.58 dB、运动去模糊 7.23→11.52 dB、alpha 逐字节不变、Rgba32F 4.0 不钳、标量/向量孪生、degree 1/2/16 一致、非法参数抛）+ `SeamCarvingTests` 14 例（平局恒删第 0 列、强边方块保宽、横向==转置竖向、插入后删除回原尺寸、三格式保留字节、确定性）+ 融合等价 +3（RL/运动 RL 作为 `Neighborhood` 步）+ halo 对拍（计划步 == 整图调用，halo = `iterations×半径`）。**实测**：1080p σ=1.5 十次迭代 254 ms / 分配 95 MiB；运动 len=15 347 ms；接缝裁剪 1080p 删 50 列 502 ms（≈10 ms/缝）、分配 4 MiB。**口径**：FFT 未落地（σ ≳ 18 px 才有算术优势，且破坏 D1，见 `docs/known-gaps.md` 的评估记录）；接缝的「增量能量更新」实测否决（影响锥每行扩散一列，整高缝到底行覆盖全宽），文档写明而不是静默省略 |
| **M13 HDR GainMap 与 ICC LUT（已完成）** | `IccProfile`（header/tag 表校验 + `mft1`/`mft2`/`mAB`/`mBA` 解析 + 方向选择）/ `IccClut3D`（u16 网格、Q15 权重、int64 累加、四面体六分支）/ `IccTransformOps` 行带并行 + PCS 缝合 / ICC 边界（见 `docs/known-gaps.md` 的评估记录） / `GainMapParameters` + `HdrOps.ReconstructGainMap`（hdrgm：min/max/gamma/offsetSdr/offsetHdr/capacity，1/4 尺寸双线性上采样，行带并行）/ `GainMappedImage`（Crop·Flip·Rotate90/180·Rotate·Resize·Affine·Perspective·WarpNormalized 的同步几何 + Load/Save/FromHdr/ToHdr）/ `ColorDifference`（ΔE2000） | ✅ 2026-11-14：`failed=0 passed=864`（+65 例：ICC 28、ΔE 7、配对几何 22、Ultra HDR 8）；ΔE2000 对 Sharma 34 组参考全部 ≤1e-4；ICC 1080p 实测 `grid=33` **40.0 ms** / `grid=2` **36.5 ms** / 同图 matrix-TRC **34.8 ms** ⇒ CLUT 只占约 9%，**per-pixel SIMD 实测否决**（AVX2 无 64 位整数乘、8 角点 gather）；gainmap 重建 1080p **28.4 ms**（加行带并行前 138.6 ms）、配对 resize 1080p→720p **5.2 ms**；快照 58 行**只有新增、0 删除 0 改写**；`run.sh` 的 `REQUIRED` 含新增 `icc.lut` / `gainmap.hdr` |
| **M14 内存预算与预估 API（已完成）** | `FloatScratch` per-thread 字节预算（64 MB 保留 / 32 MB 单块上限、最久未用淘汰、命中/分配/淘汰计数、`Trim`）/ 权重表缓存从「24 条 + 全清」改为 8 MB + 64 条 + LRU + 命中率 / `MemoryBudget.Snapshot()·Trim()·SetLimits(...)` / `MemoryEstimator.Estimate(...)`（源、目标、计划 scratch、每 worker 声明、峰值；`checked` 溢出安全）/ `PlanStep.Scratch` + `Add(..., scratch)` 6 参重载 / `RichardsonLucyOps.ScratchBytes` / `CountingPool` 增加到字节峰值统计 | ✅ 2026-11-14：`gates.sh --aot` → `warnings=0 errors=0`、`failed=0 passed=884`（+20 例）、快照**只新增不改写**（5 参 `Add` 原样保留，新增 6 参重载）；三档 body SHA 仍为 `846c1c62…20c6`（**既有算子零字节变化**，与 M13 相同）；预估对拍 `CountingPool.PeakBytes` 三个尺寸全过（`PeakBytes ≥ 实测 + 源`）；融合算术锁常量：两个 point 步 / 64 行 band / degree 4 → `2×4×491520 = 3 932 160` 字节；预算压到 0 后 resize 输出与基线逐字节相同 |
| **M15 SIMD / 门禁 / 契约收口（已完成）** | 已完成：**性能回退门禁**（版本化基线 + 同机器同源码可比性 + 机器校正判定 + `--self-test`）与 `docs/contracts.md` 30 条逐条关联测试。AVX-512 已出评估（`docs/known-gaps.md` 的评估记录，本机 `avx512=False`，只出评估不出数）；AotSmoke 已全量核对（77 条 hash / 50 条设闸 / 0 悬空） | ✅ 2026-11-15：判定口径重做为**机器校正**——绝对毫秒在同一台机器上 4 小时内漂 1.2–1.8×，黑盒参照 ImageSharp 同幅漂移（resize-bicubic 12.5 → 19.3 ms），故每跑自带两个不调用本库的探针（256 MB 并行求和 / 32M xorshift），判定用 `got / max(mem, alu)` 相对基线校正；阈值由**五次**运行归一化后的偏差推出 `max(20, ceil(3×S))`，设闸条数随机器噪声浮动（m16 主基线 15/29，阈值 25–53%；tile 2/2），规则见 `known-gaps.md` 的 M15 节。实测 `--perf` 正常跑 `enforced=17`（两份基线合计）、最差 **+1.4%**；`--self-test` **exit=1**（29 条全部纳入）；负载验证：4 核抢占下 `alu` 探针报 **x1.59**、校正后全部设闸场景**最差 −1.2%**，而未校正的原始读数均值 **+40%**。2026-11-14 的旧口径（两次一对照、15 个 15% 闸、`enforced=15`）已被替换，原因见 `known-gaps.md` 的 M15 节。**2026-11-29 收口**：契约面补上 `DerivedHaloTests`（32 个邻域算子的 halo 由行为推导，不再由手写表断言），并修出 `GuidedFilter` 声明少一半的真实缺陷；`contracts.md` 30 条与 `theory-baseline.md` 的逐领域结论一并落定 |

| **M16 文件级流式（完成；静态入口 2026-11-25 内部化，2026-11-26 删除，公开面为 `ImageTranscode`）** | S1：`IRowSource` / `IRowSink`（Abstractions）+ `ProcessingPlan.CanStream` / `TryExecuteTo` + `ProcessChain`（`ImageTranscode` 的流式路由）+ `StreamRefusal` / `StreamResult` / `ProcessReport` + `FusedExecutor.RunWindow`（整图与流式共用同一段递归）+ `PlanStep.NeedsWholeSource`。S2：`RowParallel.EnterTopLevel(degree)` 把 `MaxDegreeOfParallelism` 接进带泵、`PreserveMetadata` 显式保留元数据（默认只读头部：I/O 从 2.0–3.4× 降到 1.01–1.41×）、`stream.plan` 进 AotSmoke `REQUIRED`；**有序带队列测量后取消**（见 §6.5.3） | ✅ 2026-11-25：`gates.sh --aot` observed `warnings=0 errors=0`、`failed=0 passed=1169`、快照只有新增、`stream.plan` 三档（jit / avx2 / base）sha 相同且条目内部断言「流式 == 整图」。`StreamingTests` 26 例：逐字节等价（5 链 × 2 深度、带高 1/2/7/64、PNG 8/16-bit、带 Exif 的 JPEG 走 `PreserveMetadata`）、默认丢元数据且如实报告、读量 ≤1.5×、行缓存不随高度增长、四种回退、串行度一致、取消。实拍 JPEG→PNG 实测流式/整图 **1.00–1.02×**（1280×720）、**1.06–1.09×**（3069×2653），输出逐字节相同（含 9.4 KB Exif）。**未做**：`Global` 两遍（TIFF 区域源由 M17 补上） |
| **M17 区域执行（完成；静态入口 2026-11-25 起内部化）** | `IRegionSource`（Abstractions）+ `RegionExecutor` / `RegionRefusal` / `RegionResult` + `ProcessingPlan.CanExecuteRegion` / `TryExecuteRegion` + `Image.DescribeRegion` / `ProcessRegion` + `TiffRegionSource`（`TiffReader.ReadLayout` / `ReadSegment`，显式引用 `Sdcb.SimdCodecs.Tiff`）+ 运行期 TIFF 夹具（codec 写条带、手写 tile / MinIsWhite / float / 4 通道） | ✅ 2026-11-25：`gates.sh --aot` observed `warnings=0 errors=0`、`failed=0 passed=1211`（1 skip）、快照 128 行**只有新增、0 删除 0 改写**、AOT 三路 `region.plan` / `region.tiff` sha 相同且条目内部断言「区域 == 整图裁剪」。`RegionExecutorTests` 25 + `TiffRegionTests` 13 + `RegionEndToEndTests` 4；等价（4 链 × 2 深度 × 6 矩形、带高 1/7/64、非对称 5×3 halo、1×1 区 + halo 18）、读量（16² 区域：512 高 3.06 KB / 2048 高 3.44 KB）、内存（100 000² 源读 64² 与 4096² 同级）、拒绝表逐项、取消。**不做**：`Load(path, Region)` 快路径、4 通道 / Palette / CMYK、Geometric / Global 两遍；区域/tile sink 于 P5 由 `IRegionSink` + `Image.ProcessTilesTo` 补上 |
| **M18 几何进入执行模型（完成）** | 拉式流水线：`PlanRowSource`（按需出一带）/ `ResizeRowSource`（按需出缩放行）/ `CropRowSource` / `Pipeline` 驱动；`ImageTranscode.Resize`（算子可夹在缩放前后）；`ImageTranscode.Region(...).Resize(...)`（区域 + 尾部缩放，2026-11-26 改为编译区域 + 编译缩放段）；`Resample.TryNearestTap` 共享；AOT `resize.stream` / `resize.plan` / `resize.after` / `plan.resize` / `region.resize` / `region.resizeplan` / `file.builder` / `file.geometry`。未做（行流式）：Affine/Perspective（多级缩放已于 2026-11-28 落地，见 §6.5） | ✅ 2026-11-25：40 组（4 尺寸 × 2 深度 × 5 滤波器）与 `Resample.Resize` 逐字节；8K→1080p 纯缩放 **390 vs 426 ms（0.92×）**、blur+contrast→缩放→sharpen **835 vs 791 ms（1.06×）**；区域链与 `Load → Apply/Crop → Resize` 逐字节；AOT 六条三档一致；`plan.resize` 与 `resize.plan` 的 sha 相同（两条路径、同一份字节） |

> **状态口径**：M2–M4 的功能（算子、测试、公开 API）都已落地；上表「出口条件」是当初写进设计的验收标准。
> 2026-11-11 补测的实数：M2 模糊达标；M4 的 8K 峰值 3/4 达标，`gaussian-blur` 超 7.1%（见
> `known-gaps.md` §「M2–M4 出口条件核验」）；M2 的「融合后分配 = 0」于 2026-11-15 在 M10 融合路径上重测，
> **判定为未达标**（≈4.3–6.0 KiB/op，见 `known-gaps.md` §「M2『点算子融合后分配』重测与判定」）。
> 要宣称某个里程碑「完成」，先把它那一行的出口条件全部跑出数来。
>
> **2026-11-26 出口条件关闭（P4）**：M2 的「0 B/op」经两次复核确认不可达（残余是 `WorkingBuffer` 包装与调度，不是像素
> 缓冲），出口条件改为「融合点链在单 worker 下 ≤ 4 KiB/op」，实测 256 B/op，由 `AllocationBoundTests` 守护；M3 抗锯齿
> 覆盖率定义为「45° 直角三角形覆盖率与解析面积相差 ≤ 2%，且每边行部分像素 ≤ 2」，由
> `PathOpsTests.FillPath_Triangle_CoverageMatchesTheAreaWithinTwoPercent` 守护；M4 的 HEIF 10-bit 端点判为超出本库
> 边界（`Sdcb.SimdCodecs.Heif` 是独立包，本库不注册，也不拿 PNG 往返冒充）；M4 8K `gaussian-blur` 的 2.68×（超 7.1%）
> 保留为已记录偏差，默认带高未改。M3 量化 PSNR 仍作为参考值保留，不设达标阈值。

每个里程碑结束跑一次 `bash tests/SimdImaging.AotSmoke/run.sh`，不只是 M5。

---

## 12. 风险与待决

### 12.1 风险

| 风险 | 影响 | 缓解 |
|---|---|---|
| RGBA-only 让灰度素材内存 ×4 | 灰度大图多占 3 倍内存 | 文档场景已排除，接受；大图靠行带流式把峰值压回去 |
| ILC 把 `Avx2.IsSupported` 折叠为 false | AOT 产物只走 SSE2 档，性能掉档且**测试全绿** | publish 必须 `IlcInstructionSet=avx2`；AOT smoke 断言实际档位（§8.3） |
| 浮点跨档位逐字节很难 | 可能导致大量算子被迫走整数 | 已定：点/几何/卷积全走整数；float 只用于 HDR/ICC，且用固定序 + 单次舍入 FMA |
| ICC LUT（mAB/mBA）实现量大 | M4 可能延期 | 先做 matrix/TRC（覆盖 95% 的 sRGB/Display P3/AdobeRGB），LUT 单列 P2 |
| 文字渲染缺失 | 与 ImageSharp 功能对比时是明显空白 | 明确写进非目标；需要时单列 `SimdImaging.Fonts` 卫星包 |
| AVX-512 降频 | 某些 SKU 反而更慢 | 档位可配置（`SIMDIMAGING_DISABLE_AVX512=1`，2026-11-16 实现，读一次进程级）；以实测决定默认 |
| 分块后输出不一致 | 隐性正确性 bug | 分块验收 = 与整图执行逐字节相同，不一致就判定该算子不可分块 |
| 4.x 功能清单凭公开文档整理 | 对标表可能不准（4.0 新增的 ICC / 色彩配置文件 / Convolution API 面很大） | 锁 4.1.3；`Oracle/README.md` 记录版本与文档快照日期，M5 前逐项复核 |
| 框架基线 net10.0（与 SimdCodecs 一致） | 无法被 net8.0 应用引用，而 ImageSharp 4.x 是 net8.0 | 接受：本项目的定位是 net10 + AOT；若必须支持 net8，需要多目标并放弃部分 `Vector512` 优化 |
| 格式面缺口：EXR / TGA / CgBI PNG / ANI | 对标表上不是完全覆盖，而这四项在 SimdCodecs 侧没有 | 写进 `known-gaps.md`；要补属 codec 层，不在 SimdImaging 范围，也不假装"后续支持" |
| ImageSharp 4.x 构建期校验许可密钥 | 4.1.3 的同进程 A/B 需要密钥；本仓库的密钥在 git-ignored 的 `docs/sixlabors.lic`，按路径引用 | 密钥在位，A/B 可跑；无密钥环境退 3.1.12 并写明基线版本，不冒充 4.x |

### 12.2 已定与待定

已定：

- 包族与根命名空间 `SimdImaging`（NuGet 上 `simdimaging` 未占用，2026-11-05 核实）；门面不另立类型，静态工厂挂在 `Image` 上。
- **工作格式 RGBA-only**。Gray 特化不立项（见 §5.1）。
- 对标基线 ImageSharp 4.1.3。

待定：

- **文字渲染**：推荐 v1 不做。若业务必须要，它会是比整个 `SimdImaging.Processing` 还大的独立工程。

---

## 13. 演进阶段（P0–P6）

§11 的里程碑记的是「已建成什么」，按能力切；这里记的是「数据契约成熟到哪一步」，按**外部数据的接入深度**
切。两套编号不重叠，也不互相推导。

> **注意编号冲突**：`known-gaps.md` 另有一节「执行引擎 P0 可信基线」，那是**引擎自己的** P0（规划器、预算、
> 回退），与本节路线图的 P0（数据模型）不是同一件事。引用时写明是哪一个。

| 阶段 | 目标 | 状态 | 落点与证据 |
|---|---|---|---|
| **P0 数据模型与资源契约** | 外部像素的描述与生命周期：布局、位深、有效位、所有权 | **已完成** | `PixelSurface` / `PixelFormatDescriptor` / `ImageDescriptor` / `MediaColorInfo` / `PixelLease`；packed / planar / semi-planar 三种布局都有校验与拒绝路径（`SurfaceImportTests`、`PixelLeaseTests`） |
| **P1 转换与色彩契约** | 从原生表示进入工作核心的规则：导入导出、策略、损失可报告 | **已完成** | `ImageImporter` / `ImageExporter` / `ConversionPolicy` / `ConversionReport`；`import.surface` / `export.surface` 在 AOT 与三档矩阵内；边界吞吐见 `measurements.md` |
| **P2 现有核心适配** | 在不破坏 `Image` / `Pipeline` 的前提下接入新契约 | **已完成（2026-12-03）** | `Image.Load` 与 `Image.FromSurface` 走同一个 `ImageImporter.ToBuffer`；`ImageIo.CopyDecoded` 已删除，不留第二条转换规则 |
| **P3 AVIF 真实验证** | 用复杂真实数据验证架构，而不是围绕 AVIF 设计架构 | **已完成（2026-12-05）** | 本机带语料跑通 planar 门禁：`[planar] observed: failed=0 passed=2 skipped=0`，样本覆盖 4:2:0 / 4:4:4、8/10/12-bit、full/limited、未声明 / BT.709 / BT.2020 NCL。语料与本地 codec main 都不入库，所以干净克隆仍打印 SKIP——证据是「有料时真的跑」，不是「默认绿」。范围与逐样本拒绝表见 `known-gaps.md` §planar |
| **P4 数据表示与算子能力扩展** | 只在真实需求与测量收益支持时扩展 | **进行中（2026-12-05）** | 第一步是入口：`ImageRepresentation` / `LoadOptions.Representation` / `Image.Surface`，见 §5 与契约 42。第二步是原生几何：`SurfaceGeometry` 在 surface 上完成裁剪 / 翻转 / 旋转 / 缩放，不转 RGBA，见 §5 与契约 43–44。第三步是表示进计划：`CompileOptions.SourceSurface` 让编译器规划前导 `Surface` 段，把 `Import` 段放在第一个需要像素的步骤之前，并在 `PlanExplanation.Representation` 里作为结构字段报出，入口只执行计划给的那段，见 §5 与契约 45。第四步是帧边界：`ImageFrame.Representation` 是每帧的事实，跑计划的入口对多帧显式拒绝，`ImageBatch` 把表示与平面几何算进一份计划的 key，见契约 46。仍未做：semi-planar 与 packed 4:2:2 的组级重采样、YUV 原生算子、线性光、`LumaOnly`（计划已撤回，未写一行代码）；**不建立「格式 × 算子」全面支持承诺** |
| **P5 Media Frame Processing** | 复用图像核心处理外部解码帧 | **已完成（2026-12-03）** | `MediaFrame` / `FrameSequence` / `ImageBatch` / `TimeBase`；有界在途 + 背压、逐帧释放、真实解码帧与单图路径逐字节相同。验收对照见 `known-gaps.md` §P5 |
| **P6 异构计算评估** | 真实需求与测量支持时再评估 GPU | **不做（当前阶段）** | 与 NativeAOT + 纯托管 + 确定性三条约束冲突，见 §1.2 |

**推进条件不是「功能做完了」。** 在第一个真实使用者出现之前，再做一个功能缺少依据 —— 这条判定在
`known-gaps.md` 结尾；引擎冻结已于 2026-12-21 解除（作者自己完成了一版优化），但「先有需求再扩展」仍适用于
P4 的算子扩展。所以 P4 停在「进行中」而不是「已完成」：入口、原生几何、表示进计划与帧边界已有定位依据
（§4.1 的「是否转换由任务要求决定」），但 YUV 原生算子仍然没有需求证据。P6 停在「不做」是决策；
两者与「暂时没轮到」不是一回事。P3 的结项方式不同：它要的证据本来就是「有真实数据时门禁真的跑」，
2026-12-05 在本机补齐了这份数据，没有新增任何功能。

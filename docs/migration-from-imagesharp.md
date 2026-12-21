# 从 ImageSharp 迁移

> 面向准备把 ImageSharp 换成 SimdImaging 的 .NET 项目。本文只写能验证的事实：哪些代码要改、哪些同名 API 结果不同、哪些功能没有。逐项证据与日期在 [known-gaps.md](known-gaps.md) 的「ImageSharp 替换：迁移阻塞清单」与 [measurements.md](measurements.md)；本文是入口，不是第二份账本。

## 先判断是否适合

**适合迁移：**

- 被 ImageSharp 的许可限制卡住（Split License 商用门槛 / 4.x 构建期校验许可密钥），需要一个 Apache-2.0 的替代品。
- 需要 NativeAOT、纯托管、零 P/Invoke。
- 需要 16-bit / 浮点全链路，或跨 SIMD 档位、JIT/AOT 逐字节一致。
- 需要文件级流式处理来控制常驻内存（大图、容器内存上限、Serverless 冷启动）。

**不适合，或需要另找方案：**

- 需要文字渲染与排版（水印文字、验证码、图上标注）。
- 需要多帧 / 动画导出（GIF、WebP 动图）。
- 依赖 ImageSharp 的泛型 `Image<TPixel>` 像素类型体系。
- 需要 EXR / TGA / CgBI PNG / ANI（归 `Sdcb.SimdCodecs`，本库不补）。
- 需要 IPTC 语义编辑、图层 / 撤销栈、GPU 后端。
- 项目还不能升到 `net10.0`。

## 迁移前必须接受的一条

SimdImaging 不是 drop-in 替代：API 形状与语义按自己的设计，不提供兼容模式、兼容参数或同名语义对齐。迁移 = 改调用点 + 逐项核对同名 API 的行为差异。如果要求零代码改动，本项目不适合。

## 编译不过的地方（必须改代码）

| ImageSharp 写法 | SimdImaging | 说明 |
|---|---|---|
| `image.Mutate(x => ...)` | `image.Mutate(x => ...)` 可保留，但 lambda 参数是 `ImagePipeline`，不是 `IImageProcessingContext` | 原地生效并返回 `this`；`Resize` / `Crop` 等同名方法可用，翻转与旋转是 `FlipHorizontal` / `FlipVertical` / `Rotate90(clockwise)` / `Rotate180`（ImageSharp 的 `Flip(FlipMode)` / `Rotate(RotateMode)` 调用点要改），链上没有的操作要改写 |
| `Image<TPixel>` | `Image` + `WorkingFormat`（`Rgba8` / `Rgba16` / `Rgba32F`） | 没有泛型像素类型；依赖 `TPixel` 的泛型代码要重写 |
| `image.Save(path)` / `image.SaveAsPng(path)` | `Image.Save(image, path)` / `Image.Encode(image, ContainerFormat.Png)` | 静态方法，参数顺序不同；`ContainerFormat` 在 `SimdImaging.Abstractions` |
| `KnownResamplers.Bicubic` / `KnownResamplers.Triangle` | `Resampler.Bicubic` / `Resampler.Bilinear`（`CatmullRom` = `Bicubic`，`Triangle` = `Bilinear`） | 16 个成员 / 15 个核，覆盖 ImageSharp 4.1.3 全部 15 个 `KnownResamplers` 名称；数值各自实现，不逐位对齐 |
| 目标框架 `net8.0` | 只提供 `net10.0` | 先升级目标框架 |

## 能编译但结果不同（最危险）

2026-11-11 的 `parity` 实测（256×192 合成 `Rgba8`，两侧从同一份字节构造，PSNR 只算 RGB）：

| 同名 API | 差异 | 实测 |
|---|---|---|
| `Brightness` | 本库是加性偏移（0.2 = +0.2× 满量程）；ImageSharp 是另一套语义 | PSNR **4.23 dB** |
| `Resize` nearest | 采样规则不同 | PSNR **12.34 dB** |
| `HistogramEqualization`（本库 `EqualizeHistogram`） | 直方图与映射实现不同 | PSNR **10.29 dB** |
| `Sobel` / `Vignette` / `BokehBlur` / `AdaptiveThreshold` | 语义或参数不同 | 无对等倍数 |

同一轮 17 个 parity 场景：5 项逐字节一致、6 项 ≤1 LSB、3 项视觉等价、3 项算法/语义不同。这些差异是事实，不调黄金、不改语义；迁移时对业务关键算子做像素对拍（PSNR / 逐字节），不要只看肉眼。仓库的 `benchmarks/SimdImaging.Comparison` 有 `parity` 模式可以复现（需要 git-ignored 的 ImageSharp 许可文件，干净克隆没有）。

## 功能缺口

| 缺口 | 现状 |
|---|---|
| 文字渲染 / 排版 | 不做（独立产品规模） |
| 多帧 / 动画导出 | `Save` / `Encode` 对 `FrameCount > 1` 抛 `NotSupportedException`；读取支持多帧（`LoadFrames` / `FrameCount`） |
| EXR / TGA / CgBI PNG / ANI | 归 `Sdcb.SimdCodecs`，本库不补 |
| HEIF / HEIC | `Sdcb.SimdCodecs.Heif` 是独立包，本库不注册；要用需自行引用并注册 |
| ICC | 只支持 RGB 设备空间（matrix/TRC 与 LUT 型）；CMYK / 灰度 / Lab 拒绝 |
| IPTC 语义编辑 / 图层 / 撤销栈 / GPU | 有意不做 |
| JPEG XMP | 往返会丢 XMP（Exif / ICC 正常）；WebP 与 PNG 保住 Exif + XMP |
| WebP 默认 | 默认有损（跟上游 2.x）；需要无损用 `SaveOptions.WebpLossless = true` |

## 迁移后得到什么

- Apache-2.0，无许可密钥。
- 纯托管、零 P/Invoke、NativeAOT 一等公民；JIT 与 NativeAOT（AVX2 / SSE2 基线）输出逐字节一致。
- 16-bit 全链路、`Rgba32F` 无钳位 HDR、straight / premultiplied alpha 语义分开。
- 跨 SIMD 档位（AVX2 / Vector128 / 标量）逐字节一致。
- 流式转码内存（2026-11-29 实测，8K PNG→PNG，冷进程峰值）：流式 **21.6–59.3 MiB**；本库整图路径同场景 337.6–524.7 MiB（8K copy：21.6 vs 401.4，18.6×）；ImageSharp 4.1.3 同场景 **149.3–295.0 MiB**（3–14×）。两条倍数是不同对比，引用时说清谁对谁。该组读数录制时 `PreserveMetadata` 默认关闭；现在默认保留元数据，会多读一遍压缩文件（8K 合成输入冷峰值 +24.0 MiB，见 `measurements.md`）。
- 性能（2026-12-17 同机 1080p）：`perf16` 几何平均 **4.00×**（7/7）、`perf32` **2.26×**（8/8）；4K 随机链时间 **3.32×**、分配 36/36 更少。数字随机器与负载变化，口径见 `measurements.md`。
- 格式面多 JPEG2000 / JBIG2 / PNM 全族（经 `Sdcb.SimdCodecs`）。

## 迁移步骤

1. 目标框架升到 `net10.0`，把包引用换成 `SimdImaging`（pre-release 需 `--prerelease` 或显式版本）。
2. 改编译错误：`Mutate` lambda 类型、`Save` / `Encode` 静态调用、泛型像素类型。
3. 对业务关键算子做像素对拍，确认「能编译但结果不同」表里的语义差异。
4. 大图 / 内存敏感路径改用 `ImageTranscode` 流式入口；需要预算控制时用 `MemoryEstimator` / `WorkspaceManager`。
5. 跑一遍仓库门禁确认环境正常：`bash benchmarks/gates.sh`。

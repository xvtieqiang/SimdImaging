# SimdImaging.Lab

[English](README.md) | 简体中文

本地 Web 实验台，用于交互式检查 `SimdImaging` 的算子与流水线：选图、选算子或配方、调参数，并同时查看耗时、分配、工作集读数与输出图。全部在本机进程内完成，不上传任何内容。

实验台有两个视图：

| 视图 | 用途 |
|---|---|
| **单算子** | 运行一个算子，查看耗时、分配与输出 |
| **配方链** | 一次运行多步 `ProcessingPlan`，查看总成本、每步耗时与中间图 |

配方视图能暴露单次调用看不到的两个问题：跨步骤的误差累积与链路的峰值内存。内置配方覆盖胶片风格调色、黑白转换与带水印的合成。

## 运行

```bash
dotnet run -c Release --project samples/SimdImaging.Lab
# 然后打开 http://localhost:5000（或控制台打印的地址）
```

实验台内置三张示例照片与若干合成测试图，也可以把自己的文件拖入页面。

## 示例图片

内置示例照片来自 [Lorem Picsum](https://picsum.photos)（Unsplash License），以固定 seed 获取：

| 文件 | 内容 | 适合观察 |
|---|---|---|
| `photo-face.jpg` | 柔光人像 | 双边滤波、锐化、辉光 |
| `photo-portrait.jpg` | 雨林栈桥，纹理密集 | Gaussian / Box / Median 模糊、油画 |
| `photo-mist.jpg` | 雾景，低反差 | 直方图均衡、CLAHE、色调映射 |

它们只是演示素材，不是测试夹具。`tests/` 下的测试夹具由程序生成或按 URL + SHA-256 下载，不入库。带 alpha 的合成测试图由 `/api/sample` 按需计算。

重新生成示例素材：

```bash
cd samples/SimdImaging.Lab/wwwroot/samples
curl -sL -o photo-face.jpg     "https://picsum.photos/seed/simd3-texture/1280/720"
curl -sL -o photo-portrait.jpg "https://picsum.photos/seed/simd2-portrait/1280/720"
curl -sL -o photo-mist.jpg     "https://picsum.photos/seed/simd3-contrast/1280/720"
```

## 参数

颜色与滤波参数使用归一化范围；未注明时默认值即恒等值：

| 算子 | 签名 | 恒等值 | 常用值 |
|---|---|---|---|
| 对比度 | `Contrast(gain = 1f)` | 1 | 1.15 |
| 饱和度 | `Saturation(gain = 1f)` | 1 | 1.2 |
| 自然饱和度 | `Vibrance(lift = 0f)` | 0 | 0.4 |
| 色温 | `Temperature(shift = 0f)` | 0 | ±0.25 |
| 亮度 | `Brightness(shift = 0f)` | 0 | ±0.05 |
| 伽马 | `Gamma(gamma)` | 1 | 0.9 / 1.1 |
| 色阶 | `Levels(inputBlack, inputWhite, gamma, outputBlack, outputWhite)` | (0, 1, 1, 0, 1) | 见配方 |
| 暗角 | `Vignette(radius = 0.75f, darkening = 1f)` | darkening 0 | (0.75, 0.55) |
| Gaussian 模糊 | `GaussianBlur(sigma)` | 0 | 0.6 / 1.5 |
| 锐化 | `GaussianSharpen(gain = 0.5f, sigma = 1f)` | 0 | (0.5, 1.0) |
| 噪点 | `Noise(amplitude = 0.05f, kind, seed)` | 0 | 0.05 |
| CLAHE | `Clahe(tilesX, tilesY, clipLimit)` | — | (8, 8, 3) |

颜色参数统一归一化到 0..1，等价于 8 位下的 0..255。

## HTTP 接口

| 方法 | 路径 | 说明 |
|---|---|---|
| GET | `/api/info` | 运行时、SIMD 宽度、核心数与支持能力 |
| GET | `/api/memory` | 内存构成：工作集、托管堆、完整 GC 后的存活量、缓存保留量；`?compact=true` 先压缩 |
| GET | `/api/ops` | 算子目录：分组、参数范围与默认值 |
| POST | `/api/open` | 上传图像（`multipart/form-data`），返回 id 与尺寸 |
| POST | `/api/sample` | 为 `{width, height}` 生成确定性合成图 |
| POST | `/api/run` | 为 `{id, op, params, overlayId?, scale?}` 运行单个算子 |
| GET | `/api/chains` | 内置配方：步骤名、类别、halo 与参数 |
| POST | `/api/chain` | 运行配方：总耗时、分配、每步耗时及中间图 id |
| POST | `/api/batch` | 在若干图像上运行算子或配方，可配置并发与可选编码 |
| GET | `/api/source/{id}` / `/api/output/{id}` | 原图 / 结果 PNG |

## 计时与内存口径

实验台用于检查和调试，不是精密基准工具：

- 计时只覆盖算子调用，解码与编码在计时区间之外。
- 分配量是计时区间内进程级 `GC.GetTotalAllocatedBytes` 差值。
- 工作集是运行后的快照（`Environment.WorkingSet`），不是峰值曲线。
- 计时在预热后采样并报告最快样本，以减少线程本地 scratch 带来的噪声。需要受控测量时请使用 `benchmarks/` 下的独立工具。

## 构建说明

实验台不在 `SimdImaging.slnx` 中，按上面的命令直接构建运行。

# SimdImaging.Abstractions

[English](README.md) | 简体中文

`SimdImaging` 的公共契约层：工作格式、池化像素缓冲、算子契约与选项类型。

**通常无需单独安装**，引用 `SimdImaging` 时会自动带上。只有编写自定义算子，或需要在不依赖 `SimdImaging` 门面的情况下操作像素缓冲时，才直接引用本包：

```bash
dotnet add package SimdImaging.Abstractions --prerelease
```

`--prerelease` 是必需的：`0.1.0-alpha` 为预发布版。

## 内容

| 类型 | 用途 |
|---|---|
| `WorkingFormat` / `WorkingFormatMask` | 三个工作格式：`Rgba8` / `Rgba16` / `Rgba32F` |
| `WorkingBuffer` | 池化像素缓冲，实现 `IMemoryOwner<byte>`，带 stride，可零拷贝交给编码器 |
| `IPixelPool` / `ArrayPixelPool` | 缓冲池契约与默认实现 |
| `PixelView` | 非拥有权像素视图（`Span<byte>` + stride + 尺寸） |
| `LoadOptions` / `SaveOptions` | 解码与编码选项：`ScaleDenominator`、`ApplyOrientation`、`Region`、`MaxPixels`、`JpegQuality` 等 |
| `BorderMode` / `EdgeMode` / `Morphology` / `SampleDomain` / `SampleAaMode` | 算子参数枚举 |
| `IRowSource` / `IRowSink` / `IRegionSource` / `IRegionSink` | 行带与区域流式接缝 |
| `ExecuteOptions` / `ExecutionPolicy` / `ExecutionReport` | 执行控制与诊断报告 |
| `WorkspaceManager` | 工作集预算与预留账户 |
| `ColorPalette` / `AlphaMode` / `OutOfGamutPolicy` | 调色板与色彩策略类型 |

## 依赖

不依赖任何编解码包，也不引用 `SimdImaging.Processing`。公共契约使用本库自己的类型（`PixelFormatDescriptor`、`SampleType`、`ContainerFormat`、`ImageRect` 等），不暴露编解码类型。

## 版本

`0.1.0-alpha`，与 `SimdImaging` 及 `SimdImaging.Processing` 同步发布。

## 许可

Apache-2.0。

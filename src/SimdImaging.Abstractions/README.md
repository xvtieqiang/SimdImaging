# SimdImaging.Abstractions

English | [简体中文](README.zh-CN.md)

Public contract layer for `SimdImaging`: working formats, pooled pixel buffers, operator contracts and option types.

**Usually installed indirectly.** It is brought in automatically by `SimdImaging`. Reference it directly only for custom operators or when working with pixel buffers without the `SimdImaging` facade:

```bash
dotnet add package SimdImaging.Abstractions --prerelease
```

`--prerelease` is required because `0.1.0-alpha` is prerelease.

## Contents

| Type | Purpose |
|---|---|
| `WorkingFormat` / `WorkingFormatMask` | Working formats: `Rgba8` / `Rgba16` / `Rgba32F` |
| `WorkingBuffer` | Pooled pixel buffer implementing `IMemoryOwner<byte>`, with stride and zero-copy handoff to encoders |
| `IPixelPool` / `ArrayPixelPool` | Buffer-pool contract and default implementation |
| `PixelView` | Non-owning pixel view (`Span<byte>` + stride + dimensions) |
| `LoadOptions` / `SaveOptions` | Decode and encode options: `ScaleDenominator`, `ApplyOrientation`, `Region`, `MaxPixels`, `JpegQuality` and others |
| `BorderMode` / `EdgeMode` / `Morphology` / `SampleDomain` / `SampleAaMode` | Operator option enums |
| `IRowSource` / `IRowSink` / `IRegionSource` / `IRegionSink` | Row-band and region streaming seams |
| `ExecuteOptions` / `ExecutionPolicy` / `ExecutionReport` | Execution controls and diagnostic reports |
| `WorkspaceManager` | Working-set budget and reservation accounting |
| `ColorPalette` / `AlphaMode` / `OutOfGamutPolicy` | Palette and colour-policy types |

## Dependencies

No codec dependency and no reference to `SimdImaging.Processing`. Public contracts use this library's own types (`PixelFormatDescriptor`, `SampleType`, `ContainerFormat`, `ImageRect` and others) rather than codec types.

## Version

`0.1.0-alpha`, released in lockstep with `SimdImaging` and `SimdImaging.Processing`.

## License

Apache-2.0.

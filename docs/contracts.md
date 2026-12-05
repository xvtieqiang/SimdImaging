# 对外契约（41 条）

每条契约都要有一个**存在于测试程序集里的**测试类作锚点；`ContractsTests` 反射校验这张表与程序集一致
（数量、类名、无遗漏），所以"文档里写了"和"真的测了"不能各说各话。

等级沿用仓库口径：**D0** 整数逐字节精确；**D1** 浮点冻结运算序、单次舍入、跨档逐字节一致；**D2** 近似。

| # | 契约 | 等级 | 锚点测试类 |
|---|---|---|---|
| 1 | 整数管线跨 SIMD 档逐字节一致 | D0 | `RowMathTests` |
| 2 | 浮点管线冻结运算序，不用 `Vector.Sum` 归约 | D1 | `FiniteContractTests` |
| 3 | 缓冲所有权：`Rent` 与 `Dispose` 一一对应，异常路径不泄漏 | D0 | `ProcessingPlanLeakTests` |
| 4 | 融合执行器与逐步执行逐字节相同 | D1 | `FusedExecutorEquivalenceTests` |
| 5 | 连续点 LUT 折叠等价于逐步应用 | D0 | `PointLutCompositionTests` |
| 6 | 采样契约：`SampleOptions` 的域/曲线/alpha/边界语义 | D1 | `SampleOptionsContractTests` |
| 7 | 几何选项契约：`WithOptions` 与 legacy 的等价与差异边界 | D1 | `GeometryOptionsContractTests` |
| 8 | EWA 椭圆足迹：2σ 窗口、退化回退、预算不越界 | D1 | `EwaPrecisionTests` |
| 9 | `TapPlan` 是唯一的权重生成器（三链统一） | D1 | `MappingTapPlanEquivalenceTests` |
| 10 | Rgba8 / Rgba16 / Rgba32F 三格式语义一致，16 位不塌 8 位 | D0/D1 | `FilterRgba16Tests` |
| 11 | HDR：Rgba32F 的 >1、负值、超范围不钳位（除物理非负） | D1 | `HdrTests` |
| 12 | 色调映射曲线端点正确（含 BT.2390 的 PQ 天花板不除零） | D1 | `HdrTests` |
| 13 | 增益图重建：headroom 1 退回线性底图，满容量施加作者增益 | D1 | `HdrTests` |
| 14 | 增益图成对几何：配对结果 == 独立变换 + 派生参数 | D0 | `GainMappedImageTests` |
| 15 | Ultra HDR 往返：Compute→Assemble→读→重建 保持峰值 | D1 | `GainMapTests` |
| 16 | ICC matrix/TRC：sRGB 往返 ΔE 有界 | D1 | `IccTests` |
| 17 | ICC LUT：PCS 三套编码按 tag 类型解码，端点常量正确 | D0 | `IccTests` |
| 18 | ICC CLUT 求值：四面体、Q15 权重、u16 网格、int64 累加 | D0 | `IccClutTests` |
| 19 | ΔE2000 与 Sharma 34 组参考一致（含 180° 色相不连续） | D1 | `ColorDifferenceTests` |
| 20 | 非 RGB 设备空间 / lut8+XYZ / Intent 1-2 / 无方向 tag 显式拒绝 | — | `IccTests` |
| 21 | 伪输入抛 `InvalidDataException`，调用方错误抛 `ArgumentException`，禁静默回退 | — | `IccTests` |
| 22 | NLM 精确无剪枝，双精度朴素参考逐字节一致 | D1 | `NonLocalMeansTests` |
| 23 | Local Laplacian：α=β=1 恒等、LUT == 直算 | D1 | `LocalLaplacianTests` |
| 24 | Richardson-Lucy：PSNR 单调改善，alpha 逐字节不变 | D1 | `RichardsonLucyTests` |
| 25 | Seam Carving：平局规则确定、横向 == 转置竖向 | D0 | `SeamCarvingTests` |
| 26 | 内存预算：改动预算不改变任何输出字节 | D0 | `MemoryBudgetTests` |
| 27 | 内存预估：不得少报执行器实际租借的峰值 | D0 | `MemoryEstimateTests` |
| 28 | 公开面由快照锁定：任何差异都在 `docs/public-api.txt` 的 diff 里审查（0.x 允许删除，1.0 之后只增） | — | `PublicApiTests` |
| 29 | 元数据透传与替换：Exif / XMP / ICC 往返 | — | `MetadataOpsTests` |
| 30 | 距离变换：平方欧氏距离场与 O(n²) 定义逐位一致，2²⁴ 内为精确整数 | D0 | `DistanceTransformTests` |
| 31 | 导入边界：描述与解码结果一致，工作缓冲等于 codec 的加宽 | D0 | `ImportContractTests` |
| 32 | 转换策略：未经授权的损失被拒绝，允许的损失仍被记账 | — | `ConversionPolicyTests` |
| 33 | 租约：借出不释放、拥有只释放一次、失效后访问抛异常 | D0 | `PixelLeaseTests` |
| 34 | 导出边界唯一：`Image.Encode` 与边界产出的字节相同 | D0 | `ExportBoundaryTests` |
| 35 | 降位必须显式授权；授权后按有效位重缩放而不是取高字节 | D0 | `NarrowDepthTests` |
| 36 | 转码默认保留元数据，退出与覆盖在两条后端上一致 | D0 | `TranscodeMetadataTests` |
| 37 | 编码降位显式授权，按有效位重缩放并记账 | D0 | `EncodeLossTests` |
| 38 | Image 公开的是契约色彩与文件头：无 codec 类型，Unknown 与 Assumed 可分 | D0 | `ImageColourContractTests` |
| 39 | 图像头属性经 Load / Clone / 算子保持，方向与容器不丢 | D0 | `ImageColourContractTests` |
| 40 | packed 4:2:2 与等价平面产出逐字节相同的 RGBA（同一份 H.273 矩阵与色度位置） | D0 | `PackedYuvImportTests` |
| 41 | 核内异常穿过 band 拆分后保持原类型（`InvalidDataException` / `ArgumentException`），不变成 `AggregateException` | D0 | `ExecutionExceptionContractTests` |
| 42 | 入口按请求保留原生表示（`LoadOptions.Representation = Native`）：解码止于 surface，首次读取像素时才转换，损失记在那一次转换上，计划的时间线里出现一段 `Import` | D0 | `NativeRepresentationTests` |
| 43 | 原生几何：对齐子采样网格的裁剪 / 翻转 / 旋转在 surface 上完成、不转 RGBA，与工作路径逐字节相同；计划按产出描述符逐步判定，布局表达不了的步骤结束前导段并退回工作路径，不租任何整帧缓冲 | D0 | `NativeGeometryTests` |
| 44 | 原生缩放：逐平面用同一份 `WeightTable` 重采样，与直接二维卷积参考逐字节相同，1:1 逐平面字节不变；交错组与 float 平面结束前导段并退回工作路径 | D0 | `NativeGeometryTests` |
| 45 | 表示时间线：原生源的前导布局无关段成为计划的 `Surface` 段，`Import` 段落在其后；覆盖整条链的计划没有 `Import` 段；混合链的转换只覆盖前导段之后的部分 | D0 | `NativeGeometryTests` |
| 46 | 帧是表示与执行的主体：`ImageFrame.Representation` 是每帧的事实，`Image.Representation` 读第 0 帧；跑计划的入口（`Pipe` / `Apply` / `Mutate` / `ImageBatch` / `Save`）对多帧显式拒绝而不是截断，identity 管道仍复制整段 | D0 | `FrameScopeTests` |

## 为什么是这 46 条

它们覆盖四类风险：**跨档一致性**（1、2、10、11）、**资源与所有权**（3、26、27、33）、**边界与拒绝面**
（20、21、28、32、35、36、37、38、39、46）、**外部数据接入**（31、34、40、42、43、44、45）、**失败可判别**（41）。算法正确性由各自里程碑的测试承担，这里只收"对外承诺且能机械判定"的部分。

新增契约时：先加测试，再在上表加一行，`ContractsTests` 的数量断言会提醒你改。

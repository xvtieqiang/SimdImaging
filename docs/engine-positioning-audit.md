# 引擎定位六项：源码与实测核对

核对日期 2026-11-29，基于 `3cfa579`。每条给出源码位置与实测数据，不引用架构描述。

> **这份文档的用途**：README 和 `architecture.md` 写的是**意图和现状**；这里写的是**那些话站不站得住**。
> 一份声明如果不成立，改的是这里的结论和相关文档的表述，不是把数字悄悄删掉——删掉之后没人记得
> 曾经承诺过什么，下一个读代码的人会把同一个假设再犯一次。

## 2026-11-29 复核变更

本轮把六项全部重核，四处结论变了：

| 项 | 原判 | 现判 | 依据 |
|---|---|---|---|
| 收益驱动 | 部分成立 | **成立** | `64 MiB` 阈值在小图不触发，实测那些形状**本就不该融合**（640×360 慢 1.28×），属良性而非缺口 |
| 可验证 | 基本成立 | **成立** | 补上 `DerivedHaloTests`：32 个邻域算子的 halo 由行为推导；期间修出 `GuidedFilter` 声明少一半 |
| based-on | `f65eb4f` | `3cfa579` | — |
| 性能面 | 只记「Resize 快 1.8–2.3×」 | **补上落后的 5 类** | sharpen 0.68×、grayscale 0.78–0.91×、sepia 0.84–0.93×、saturation 0.90×、crop 0.88× |

另有两条**不再作为承诺**（不是新发现的缺陷，是原来写错的承诺）：

- **SIMD 四档** → 三档。`Vector512` 只在 1 个文件，本机无 AVX-512 硬件，从未出吞吐
- **稳态分配 0 B/op** → ≤4 KiB/op。`WorkingBuffer` 包装与调度无法消除，2026-11-26 撤销原目标

## 结论速览

| 定位 | 状态 | 关键证据 |
|---|---|---|
| 默认轻量 | **成立** | 内存路径不进 `ExecutionPlanner`；规划耗时 16 µs（512²）至 22 µs（4K） |
| 约束驱动 | **成立** | 候选按能力/预算过滤，`Evaluate` 逐候选真编译 |
| 收益驱动 | **成立** | 融合阈值均有实测依据；`64 MiB` 在 1080p 以下不触发，2026-11-29 实测确认那些形状**本就不该融合**（640×360 慢 1.28×、1080p 慢 1.06× 且分配 7 倍），故为良性 |
| 按需升级 | **成立** | `ExecutionPlanner` 仅 5 个调用点，全部是 Tile/Stream 显式入口 |
| 可收缩 | **成立** | 回退候选也跑完整 `Evaluate`，不是裸降级 |
| 可验证 | **成立** | 报告/执行一致性有 3 个钉住用例；2026-11-29 补 `DerivedHaloTests`：32 个邻域算子的 halo 由行为推导而非查表，并修出 `GuidedFilter` 少一半的真实缺陷 |

## 1. 默认轻量：成立

**源码事实**：`ExecutionPlanner.Plan` 全仓只有 5 个调用点（`ImageTiles.cs:41/89/235`、`ImageTranscode.cs:459`、`ProcessingPlan.cs:344`）。内存路径（`Image.Apply` → `ImagePlanOps.cs:129`）**完全不经过规划器**，直接 `PipelineCompiler.Compile` + `CompiledPlanExecutor.ExecuteFrame`。所以普通图片连候选枚举都不会发生。

**实测**（同进程，200 次取中位，`Pipe().Invert().ToImage()` vs 裸算子）：

| 尺寸 | Pipe 总计 | 裸算子 | 其中编译 | 编译占比 |
|---|---|---|---|---|
| 512×512 | 0.287 ms | 0.277 ms | **0.016 ms** | **3.5%** |
| 1920×1080 | 1.276 ms | 1.281 ms | **0.0075 ms** | ~0%（低于噪声） |
| 3840×2160 | 5.227 ms | 6.169 ms | **0.022 ms** | ~0% |

最坏情况（最便宜算子 × 最小图）规划占 3.5%；图像越大占比越低，因为执行是 O(像素) 而编译是 O(步数)。

**一处值得记录的历史**：`ImagePipeline.Flush`（`ImagePipeline.cs:526-535`）对单算子有一条直调捷径，绕过编译。实测它没有带来增益——512² 上 `Pipe()` 与单步计划差异在噪声内（0.87×~1.31× 两次运行方向相反）。所以这条捷径**不是**「默认轻量」的必要条件，只是历史产物。

## 2. 约束驱动：成立

`ExecutionPlanner.Evaluate`（`ExecutionPlanner.cs:131-160`）对每个候选调用真实的 `PipelineCompiler.Compile`，把 `NotSupportedException` / `InvalidOperationException` 转成 `InvalidPlan` 候选。也就是说**合法性是真编译验证的，不是估算出来的**——这符合基线 §2.3「所有资源预算、算子能力必须真实验证」。

预算不是评分扣分而是硬拒绝：`BudgetEnforcementTests` 有 10 个用例覆盖 Frame/Region/Tile/几何/格式五条路径。

## 3. 收益驱动：部分成立

**成立的部分**：`FusionDecision.ShouldFuse` 的每条规则都标注了实测数字（`FusionDecision.cs:26-55`），包括「20 步链 Σhalo=52，融合 252 ms vs 逐步 157 ms」这种反例。`PointBandBytes = 192 KiB` 也有实测来源。

**2026-11-29 复核：原判「部分成立」改为「成立」**。`FuseIntermediateBytes = 64 MiB`（`FusionDecision.cs`）确实是一条
与尺寸无关的常量，640×360 需要 71 帧才够，所以小图上它几乎永不触发。但实测证明**这个「缺陷」的后果是良性的**——
小图上融合本来就更慢：

| 尺寸 | 不融合 | 强制融合 | 结论 |
|---|---|---|---|
| 640×360 | 1.21 ms / 17 KiB | 1.55 ms / 19 KiB | 融合慢 **1.28×** |
| 1280×720 | 5.59 ms / 22 KiB | 5.47 ms / 20 KiB | 持平（0.98×） |
| 1920×1080 | 11.57 ms / 21 KiB | 12.29 ms / 147 KiB | 融合慢 1.06×，分配 **7 倍** |

阈值「没有区分能力」的是**那些不管怎样都不该融合的形状**，所以它不是缺失而是保守。`FusionDecisionTests`
现在钉住这个性质（`AHaloCarryingChainOnASmallImageIsKeptStepwise`），防止将来把「修掉这个常量」当成改进。

这不是 bug（零 halo 链走 `maxHaloY == 0 → true` 分支，仍然融合），但它意味着**这条阈值对中小图没有区分能力**。真正的收益门槛在中小图上是缺失的。

## 4. 按需升级：成立

`ExecutionPolicy` 只有 `Auto / RequireTiled / RequireStreaming` 三个值，Tile 需要调用方走 `Image.ProcessTiles*` 并显式要求，Region 需要显式矩形。内存 `Apply` 的 `Sink = SinkCapabilities.None`（`ImagePlanOps.cs:97/129`），会被 `TileRefusal.NoRegionSink` 直接拒掉（`PipelineCompiler.cs:413`）。

即：**普通内存图片不可能走 Tile 或 Region**，符合基线 §9「不为普通内存图像强行流式化 / 不默认 Tile」。

## 5. 可收缩：成立（且比基线要求的更严）

基线 §2.5 要求「回退只能回到执行前已验证合法的计划」。当前实现满足：`ExecutionPlanner.Plan` 对**每个候选**都跑完整 `Evaluate`（含预算校验），选中即返回；全部失败才抛异常。所以回退到的 Frame 是**通过同一套校验**的，不是裸降级。

`ImageTiles.RequireDecision`（`ImageTiles.cs:169-188`）在无合法候选时抛异常并带上主候选与终候选两条原因，符合「拒绝原因可审计」。

## 6. 可验证：基本成立

**成立**：报告路径 == 执行路径有三条钉住用例——`StreamingTests.ReportedShape_IsTheShapeThatRuns_OnATallImage`（把预测值当 `WorkspaceManager` 上限，断言跑完后余额为 0）、`ReportedSections_AreTheStagesThatRun`、`WorkspacePlanTests.CompileTimePredictionUsesTheBandTheExecutorWillPick`。今天又补了 `PlanningTicks` 与 `PlanReport.Execution`，两入口不再出现一个有一个没有。

**不成立**：基线 §13 要求报告回答「预测和实测差异有多大」。`PeakWorkingBytes`（实测）与 `PredictedWorkingBytes`（估算）都在报告里，但**没有任何地方把它们对比、也没有断言比值落在合理区间**。`memestimate` 基准有测，但结论没有进测试门禁。

## 与基线的真实差距（不是缺陷，是未做）

| 基线要求 | 现状 | 处置 |
|---|---|---|
| §7 规划预算 `CandidateLimit` / `PlannerDepth` / `MaxPlanningTime` | **未实现**。候选表最多 2 项，够用；但长链没有上限保护 | ⚠️ **待做** |
| §5.2 `FastPathEvaluator` | **未实现**。实测内存路径的编译只占 3.5% 以下 | 不必要 |
| §8 粗成本模型 | **未实现**。现在是「按顺序取第一个可行」，不做代价比较 | ⚠️ **待做**——是规划期比较的前提 |
| §13 预测 vs 实测闭环（内存） | **已达成**。`MemoryEstimateTests` 用 `pool.PeakBytes` 对 `estimate` 逐尺寸断言 | 闭环已存在 |
| §13 预测 vs 实测闭环（吞吐） | **未实现**。`PlanReport` 有时间、基准有实测，但没有一处自动对比 | ⚠️ **待做** |

标 ⚠️ 的三项是**决定要做但还没做**，不是评估后放弃。它们都不阻塞当前功能，但**都会被「更大的图 / 更长的链」
放大**：候选表只有 2 项时顺序取第一个够用，链一长就没有上限保护；规划开销 3.5% 是「最便宜算子 × 最小图」
的读数，重算子的图和长链上这个比例会变。

## 一句话

**六项全部成立**（2026-11-29 复核）。两处此前的保留意见已撤回：

- 「收益驱动」的 `64 MiB` 常量对小图不触发——实测那些形状融合反而更慢，所以不触发是对的。**原判把「没有区分能力」当缺口，其实是把正确行为当成了缺陷。**
- 「可验证」补上了 halo 的推导式验证，覆盖面从 7 个算子扩到 32 个。

**三项未实现的基线要求（规划预算、成本模型、吞吐闭环）记为待做，不是不做。** 它们当前都不是瓶颈——
实测规划开销 < 3.5%，候选表最多 2 项——但那两个数字分别是「最便宜算子 × 最小图」和「候选表还没长起来」
时测的，**图上更大、链更长时会放大**。`known-gaps.md` 用 ⚠️ 标记它们，和真正否决的方向分开。

「不是当前瓶颈」和「决定不做」是两件事。前一句是测量结论，会随输入变化；后一句是决策，不会。
把前者写成后者，等于用一个当时成立的数字给一个未做的决定盖章。

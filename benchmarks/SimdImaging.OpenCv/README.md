# OpenCV 算子与执行引擎对照

Windows x64 独立黑盒工具。OpenCvSharp 与 runtime 固定为 4.11.0.20250507，只调用公开 API。
依赖只属于测量程序，发布包、公共 API、默认参数与版本均不变。

## 日常小集 `--engine-small`

用于定位一次完整调用的成本。只比较当前库和 OpenCV 时，无需留存旧版 DLL。在仓库根目录用 PowerShell 执行以下命令，输出目录每轮换新。

~~~powershell
$env:TEMP = $env:TMP = $env:TMPDIR = (New-Item -ItemType Directory -Force -Path ./obj).FullName
dotnet build benchmarks/SimdImaging.OpenCv -c Release -p:PublishAot=false
dotnet benchmarks/SimdImaging.OpenCv/bin/Release/net10.0/SimdImaging.Comparison.dll obj/engine-small --engine-small
python benchmarks/SimdImaging.OpenCv/summarize.py obj/engine-small --engine-small
~~~

比较候选改动时，在第二条 `dotnet` 命令末尾追加 `--against <修改前的 host DLL>`。新 host 采用 `engine-small-v3-350ms-12x30ms-2children`。对照版可用支持这些链和行源的 v2 bridge。请将不同协议的结果分目录存放。
小集与 `--quick` 互斥，独立协议只做诊断。`complete` 表示小集齐全，`accepted` 恒为 `false`。正式 Resize 矩阵与判据见下文。

固定 Rgba8，640×360 和 1920×1080 各跑下表三种配置。每种配置两个独立子进程，第二轮反转配置顺序。
合计 12 个子进程，28 个不同场景，含重复共 56 组。每条路径热身 350 ms，轮换 12 轮，每个样本连续工作至少 30 ms。

| 输入 | 并行度上限 | 每个尺寸的工作负载 |
|---|---|---|
| opaque | 1 和 16 | Gaussian、Box、Bicubic 缩半、点链、滤波链、跨 Resize 链 |
| mixed | 16 | 滤波链、跨 Resize 链 |

Gaussian 固定 σ=3、19×19，Box 固定半径 3、7×7，两者边界均复制。点链为 `Invert → Brightness(16/255)`，OpenCV 依次用两张预建的四通道 LUT，alpha 保持原值。滤波链为 `Gaussian → Box`。跨 Resize 链为 `Gaussian → Bicubic 缩半 → Box`，最后一步在目标尺寸执行。OpenCV 逐步调用公开 API，未测 G-API。`opencv-reuse` 复用所有图像，`opencv-allocate` 每次新建中间图和输出并释放。两者都复用点链的 LUT。

`summary.json` 的 `groups` 按尺寸、并行度、alpha、工作负载分别给出两次中位数的范围。`records` 保留原始样本与诊断。`workloads` 在同一并行度、alpha 和工作负载下汇总两个尺寸 × 两轮的比值几何均值。各比值的分子和分母均为耗时。指定 `--against` 时，`repeatableRegressions` 分路径列出同一配置两次均比旧版慢超过 5% 的情况。小集该字段仅用于排查。

| 字段 | 读法 |
|---|---|
| `stepwiseOverFused` | 同尺寸链的 `plan-stepwise` ÷ `plan-fused`。后者显式启用 `ForceFusion`。>1 表示强制融合较快 |
| `stepwiseOverAuto`、`fusedOverAuto` | 逐步、强制融合分别除以默认的 `plan-auto`。三条路径各自预建相同配方的 `ProcessingPlan` 并独立热身，避免共用单项绑定缓存导致反复编译 |
| `planReports`、`streamSchedule`、`regionSchedule` | 计时外记录实际分组、块高、并行度、成本项和预算。自动与强制可能选择相同布局，二者的计时差可用来观察噪声 |
| `pipeOverDirect` | 新建并执行 `Pipe()` ÷ 按序直调并释放中间结果。包括包装、内核调用方式和参数准备等差异，不能单独推算编译开销 |
| `afterOverCv` | 当前 `Pipe()` ÷ OpenCV 新建输出，<1 表示本库用时较少。另看 `medianMs` 中复用输出的时间。混合 alpha 和缩小时只作工作负载参照 |
| `cvOverPipe`、`cvReuseOverPipe` | OpenCV 新建、复用输出各自的耗时 ÷ 新 `Pipe()`，>1 表示本库用时较少 |
| `directSpeedup` | 指定 `--against` 时为旧 direct ÷ 新 direct，否则为 `null` |
| `speedup` | 指定 `--against` 时为旧 `Pipe()` ÷ 新 `Pipe()`，否则为 `null` |
| `streamSpeedup` | 三条链的旧 Stream ÷ 新 Stream。`beforeStreamBudget` 和 `streamBudget` 保存编译时的活动工作集预算，单位 B |
| `regionSpeedup` | 两条同尺寸链的旧 Region ÷ 新 Region。只写中心矩形，宽高各为原图一半 |
| `beforePlanReport` | 两条同尺寸链修改前的融合报告，可与 `planReports.fused` 逐项对照 |

计时前后，本库各路径与单 worker 逐步直调比对字节，OpenCV 复用路径单独核对输出稳定性。两库间另报 SHA-256、四通道 MAE 与最大绝对误差。
`planReports` 中 `pixelPoolPeakBytes` 只统计穿过计数池的请求，`estimate` 包含输入与声明的 scratch。`WorkerCount` 表示调度记录，不代表实际占用 CPU 核数。

Stream 使用预编译的 `ForwardOnly` → `RowWritable` 配方，复用内存中的行源和目标。Region 通过 `TryExecuteRegion` 执行，复用区域目标，参考值来自单 worker 整图的对应裁剪。两者均不含编解码。OpenCV 处理完整图像，区域用时只与旧版的同一区域比较。含 Resize 的链只测 Frame 和 Stream。

小集不覆盖 4K、深链、实际文件 I/O 和高位深性能。配对结果与限制见[引擎设计分析](../../docs/engine-scheduling.md)。

### 真实照片配对

`--photo` 与合成小集共用对照程序，读取 `tests/Fixtures/.cache` 里与清单 SHA-256 匹配的两张 CC0 原图。原尺寸解码为不透明 `Rgba8`，不含编解码计时。以下命令在仓库根目录执行，`$new` 和 `$old` 是两版 host 的绝对路径。先按下文独立标定设置当前配置。旧版仅支持 `v2` 时，最后一个参数传入保存的 `v2` 配置文件，程序在旧版独立加载上下文初始化时读取它，恢复进程环境后才开始计时。新旧共用配置时省略最后一个参数。

~~~powershell
$photos = (New-Item -ItemType Directory -Path obj/engine-photos -ErrorAction Stop).FullName
foreach ($mode in 'throughput','latency') {
    foreach ($r in 0,1) {
        $ids = if ($r) { 'cc0-architecture','cc0-lights' } else { 'cc0-lights','cc0-architecture' }
        foreach ($id in $ids) {
            dotnet $new --photo $id "$photos/$mode-$id-$r.json" $old $r $mode $oldProfileFile
            if ($LASTEXITCODE) { throw 'Photo comparison failed' }
        }
    }
}
~~~

`throughput` 为 7 组算子与算子链，每条路径预热 350 ms，取 12 个至少 30 ms 窗口的中位数。`latency` 只取 Bicubic、Gaussian → Box r12 和 Gaussian → Resize → Box r3，交错执行 21 次单调用，报告 `minMs`。两者分开解读。`r=0` 时 `before` 是旧版，`r=1` 时 `after` 是旧版。逐组核对 `inputSha256`、`sha256`、`cvSha256` 和对调的两套 DLL 指纹及配置后，才合并两个方向的耗时比。运行中每个版本的区域结果都和串行参考的中心裁片逐字节比较，奇数宽裁片的行字节为 `4 × floor(width/2)`。

### 可选的顺序对照

一次配对小集完成后，可固定并行度 16 和 opaque 输入，交换两版 DLL 的加载和测量顺序。以下命令假设小集目录为 `obj/engine-small`，修改前的完整构建目录为 `obj/resize-before`。追加 4 个独立进程、24 组。将对照写到新的目录，以免覆盖主小集。

~~~powershell
$env:DOTNET_TieredCompilation = '0'
$env:DOTNET_EnableAVX512F = '0'
$old = (Resolve-Path obj/resize-before/SimdImaging.Comparison.dll).Path
$new = (Resolve-Path benchmarks/SimdImaging.OpenCv/bin/Release/net10.0/SimdImaging.Comparison.dll).Path
$control = (New-Item -ItemType Directory -Path obj/engine-reversed -ErrorAction Stop).FullName
foreach ($i in 0,1) {
    $widths = if ($i -eq 0) { 1920,640 } else { 640,1920 }
    foreach ($w in $widths) {
        $h = [int]($w * 9 / 16)
        $path = Join-Path $control "${w}x${h}-d16-opaque-r$i.json"
        dotnet $new --worker $w $h 16 opaque $path $new $old engine-small
        if ($LASTEXITCODE -ne 0) { throw 'Order control failed' }
    }
}
python benchmarks/SimdImaging.OpenCv/summarize.py obj/engine-small --engine-small --reversed $control
~~~

`summary.json` 的 `orderControl.workloads` 记录 `beforeFirst`、`afterFirst` 和两种顺序合并的 `both`。各自按耗时比取几何均值，始终为旧版 ÷ 新版，OpenCV 两项始终为 OpenCV ÷ 新版 `Pipe()`。主小集保持单独汇总。对照进程里的 `plan-*` 测旧版，汇总时跳过这些项。两组的输入、库和 OpenCV 输出哈希以及交换后的二进制指纹必须一致。

### 可选的三种计划独立对照

`--plan-control` 只测当前构建的 `Gaussian(σ=3) → Box`，不在这些轮次穿插 OpenCV 或其他链。每个进程各自预热 350 ms，三个计划的 6 种排列各跑 3 次，每条路径 18 个连续工作至少 50 ms 的样本。重复进程反转排列顺序。每次计时前后与单 worker 逐步直调比较字节。半径 12 用于区分高重叠调度，仍然只调用本库算子。

~~~powershell
$env:DOTNET_TieredCompilation = '0'
$env:DOTNET_EnableAVX512F = '0'
$hostDll = (Resolve-Path benchmarks/SimdImaging.OpenCv/bin/Release/net10.0/SimdImaging.Comparison.dll).Path
foreach ($i in 0,1) {
    $widths = if ($i -eq 0) { 640,1920 } else { 1920,640 }
    foreach ($w in $widths) {
        foreach ($radius in 3,12) {
            dotnet $hostDll --plan-control obj/engine-policies $w opaque $i $radius
            if ($LASTEXITCODE -ne 0) { throw 'Policy control failed' }
        }
    }
}
python benchmarks/SimdImaging.OpenCv/summarize.py obj/engine-small --engine-small --plan-control obj/engine-policies
~~~

`--plan-control` 汇总可与 `--reversed` 同用。与主小集共用同一构建、输入和平台。`planControl` 保存自动组布局、峰值、两次计时与几何均值。每行 `medianMs` 中的三个值依次对应自动、强制融合、逐步。半径 3 还要核对主小集哈希。历史 v2 小集可以单独汇总，不会补造 `plan-auto` 数据。

### 只核对调度模型的配对小集

当只测并行度上限 16 和 opaque 输入时，先按顺序对照中的 `--worker` 命令跑两种加载顺序，正序用 `$old $new`、反序用 `$new $old`。两种顺序的报告分目录保存，每个目录含两个尺寸、各两次独立重复。还可按上节加入独立的三种计划对照。用以下命令带 `--exploratory` 汇总，`complete` 和 `accepted` 均为 `false`。少任一尺寸、顺序或重复都拒绝汇总。普通 `--engine-small` 仍要求全部 12 个主进程。

~~~powershell
python benchmarks/SimdImaging.OpenCv/summarize.py obj/engine-paired --engine-small --exploratory --reversed obj/engine-reversed --plan-control obj/engine-policies
~~~

当前调度器在 `groups` 中输出 `Cost.Price.Work`、`Cost.Price.Words` 和 `PrefixPrices`。价格区间比较固定候选，`Alternatives = 0` 表示无可报告的切法交点。`Upper = null` 表示无上界。独立计划对照还核对两次布局相同，所用价格属于已报告的区间。推导与适用范围见[理论基线 §2](../../docs/theory-baseline.md#2-从算子语义推导调度区间)。

### 独立机器标定和整链小集

`--schedule-probes` 用空调度、独立向量乘加、五种点积访存形态和 1、2、4、8、16、32 MiB 复制测量机器。输入为固定数列和字节数组，校准程序不读取照片或图像算子结果。`schedule-probes-v4` 交错轮换不同 worker 档。每档取 9 个持续窗口的最短时间估计吞吐上限，扣除空调度后换算成每四通道访问或每字时间。小容量复制的净时间若无法分辨，退回同档 32 MiB 的价格。串行归一化在进程内完成，三次独立进程的各项比值取中位数。先冻结这些参数，再运行图像小集。

`calibrate.py` 校验协议、机器、队伍和样本数，输出 `v4`。环境变量未设置时使用可移植估计，生产路径不会运行探针。机器标识包含主机、运行时、处理器数、向量宽度和 JIT 配置，修改运行环境后重新标定。

以下示例中的 `$old` 是按下节方法预先保存的旧版工具 DLL 的绝对路径。旧版需包含 r12 计划对照入口。新目录 `obj/schedule` 存放所有本轮产物。先编译新工具，再在同一 PowerShell 会话顺序运行。

~~~powershell
$root = (New-Item -ItemType Directory -Path obj/schedule -ErrorAction Stop).FullName
$env:TEMP = $env:TMP = $env:TMPDIR = $root
$env:DOTNET_TieredCompilation = '0'
$env:DOTNET_EnableAVX512F = '0'
$env:SIMDIMAGING_SCHEDULE_PROFILE = $null
$tool = 'benchmarks/SimdImaging.OpenCv'
dotnet build $tool -c Release -p:PublishAot=false
if ($LASTEXITCODE) { throw 'Build failed' }
$new = (Resolve-Path "$tool/bin/Release/net10.0/SimdImaging.Comparison.dll").Path
foreach ($i in 1..3) {
    dotnet $new --schedule-probes "$root/probes$i.json"
    if ($LASTEXITCODE) { throw 'Probe failed' }
}
$rates = python "$tool/calibrate.py" "$root/probes1.json" "$root/probes2.json" "$root/probes3.json"
if ($LASTEXITCODE) { throw 'Calibration failed' }
$env:SIMDIMAGING_SCHEDULE_PROFILE = $rates
$rates | Set-Content -Encoding ASCII "$root/rates.txt"
~~~

可选的 `--schedule-locality` 单独测 1、2、4、8、16、32 MiB 的顺序复制，逐轮反转容量顺序。输出报告的比值为同一进程、同一 worker 数下扣除调度耗时后的每字复制时间除以 32 MiB 的值。任一进程的净耗时中位数非正时标为 `null`。此报告用于检验整帧转交的估值假设，单独保存，不输入 `calibrate.py` 的标定模式。请单独运行，避免与图像计时重叠。

~~~powershell
foreach ($i in 1..3) {
    dotnet $new --schedule-locality "$root/locality$i.json"
    if ($LASTEXITCODE) { throw 'Locality probe failed' }
}
python "$tool/calibrate.py" --locality "$root/locality1.json" "$root/locality2.json" "$root/locality3.json"
if ($LASTEXITCODE) { throw 'Locality report failed' }
~~~

`engine-schedule-v1` 在 `engine-small-v3` 的 opaque 配对小集上增加 `blur-wide`，即 `Gaussian(σ=3) → Box(r12)`，OpenCV 使用 25×25 Box。独立计划对照的两个半径都核对哈希。汇总会拒绝混用不同参数、缺少反序或缺少对照的报告。`orderControl.streamBudgets` 逐尺寸保留两版的绝对字节数，同一版跨加载顺序或重复出现预算变化会报错。仅运行 640×360 和 1920×1080，最多 16 个 worker，每种加载顺序重复两次。`complete` 和 `accepted` 保持 `false`。

~~~powershell
$pairs = (New-Item -ItemType Directory -Path "$root/pairs").FullName
$reverse = (New-Item -ItemType Directory -Path "$root/swapped").FullName
foreach ($i in 0,1) {
    $sizes = if ($i) { 1920,640 } else { 640,1920 }
    foreach ($w in $sizes) {
        foreach ($radius in 3,12) {
            dotnet $new --plan-control "$root/policies" $w opaque $i $radius
            if ($LASTEXITCODE) { throw 'Plan control failed' }
        }
    }
}
foreach ($i in 0,1) {
    $sizes = if ($i) { 1920,640 } else { 640,1920 }
    $orders = if ($i) { 1,0 } else { 0,1 }
    foreach ($w in $sizes) {
        $h = [int]($w * 9 / 16)
        foreach ($swap in $orders) {
            $dir, $a, $b = if ($swap) { $reverse,$new,$old } else { $pairs,$old,$new }
            $file = Join-Path $dir "${w}x${h}-d16-opaque-r$i.json"
            dotnet $new --worker $w $h 16 opaque $file $a $b engine-schedule
            if ($LASTEXITCODE) { throw 'Paired measurement failed' }
        }
    }
}
python "$tool/summarize.py" $pairs --engine-small --exploratory --reversed $reverse --plan-control "$root/policies"
if ($LASTEXITCODE) { throw 'Summary failed' }
$env:SIMDIMAGING_SCHEDULE_PROFILE = $null
~~~

价格与适用条件见[理论基线 §2](../../docs/theory-baseline.md#24-代价比较和参数区间)。调度器报告活动预留字节。OpenCV 对照比较整图耗时，Stream 和 Region 比较新旧引擎。OpenCV 的 Bicubic 与本库的缩小滤波和 alpha 处理不同，另报误差。

## 保存修改前程序集

先在修改生产代码前构建此工具，将整个输出目录复制到忽略的 obj/。旧目录必须包含本版
ComparisonBridge；它把实际 Image、PixelView 和内部内核留在自己的 AssemblyLoadContext 中。

~~~powershell
$env:TEMP = "$PWD/obj"
$env:TMP = $env:TEMP
$env:TMPDIR = $env:TEMP
$env:DOTNET_EnableAVX512F = '0'
dotnet build benchmarks/SimdImaging.OpenCv -c Release -p:PublishAot=false
Copy-Item benchmarks/SimdImaging.OpenCv/bin/Release/net10.0 obj/resize-before -Recurse
# 修改生产代码后重新构建：
dotnet build benchmarks/SimdImaging.OpenCv -c Release -p:PublishAot=false
dotnet benchmarks/SimdImaging.OpenCv/bin/Release/net10.0/SimdImaging.Comparison.dll obj/resize-matrix --against obj/resize-before/SimdImaging.Comparison.dll
python benchmarks/SimdImaging.OpenCv/summarize.py obj/resize-matrix
~~~

不要重建一份旧算法充当修改前实现。JSON 对两版 host、Abstractions、Processing、facade 分别记录 SHA-256。
两版 bridge 应各调用自己版本的生产行布局与内核。驱动程序仅在初始化时反射绑定系统委托；计时内不使用
反射，也不传递任何跨程序集的 Image / PixelView。跨上下文的输入、结果与诊断只有 byte[]、string 和 BCL 委托。

## 协议与矩阵

每个配置在一个独立子进程内加载两版真实程序集，关闭 TieredCompilation、关闭 AVX-512，固定完整 JIT。
每条路径连续热身 350 ms，再轮换测量 12 轮，每个样本连续工作至少 30 ms。六条路径为修改前后各自的
direct、Pipe()，以及 OpenCV 的复用输出与新分配输出。direct 和 Pipe() 都包含输出分配与 Dispose；
OpenCV 新输出路径包含 Mat 创建、公开 API 调用与 Dispose。

完整矩阵固定为 640×360、1280×720、1920×1080、3840×2160；1 / 16 线程；不透明 / 混合 alpha；
Bilinear / Bicubic；1/2、2/3、2 倍。每个配置做 3 次独立子进程重复，共 48 个子进程、288 组 Resize 前后对比。每个子进程还轮换测量 Gaussian / Box blur 两个共享基础设施对照，共 96 组前后对照。
固定种子的输入包含 alpha 0 / 255 / 混合和隐藏 RGB。

--quick 只跑 640×360、一次独立重复、不含 blur，用于测量程序自检。它不满足验收条件；汇总必须明确传
--exploratory 才会读取这种报告，且 accepted 始终为 false。正式工具拒绝覆盖已有配置文件。

## 字节与资源记录

每个结果强制比较修改前 direct / Pipe() 与修改后 direct / Pipe() 四份输出，任何字节不同立即失败。
分别保存本库与 OpenCV 的 SHA-256、MAE 和最大误差。OpenCV 不是正确性 oracle：本库使用 scale-aware
抗混叠重建核与预乘 alpha，OpenCV 对 straight 通道滤波，核支撑和系数也不同。时间是相同工作负载下的
完整路径对比，输出差异单独报告。

转换、水平、垂直、打包、权重和租用成本由两个版本各自的生产行内核串行归因，额外核对输出哈希。
这些探针包含逐行计时开销，阶段中位数不能直接相加，性能结论只引用独立计时的完整路径。

每条路径保存 12 份原始样本及进程托管分配；诊断保存 MemoryBudget.Snapshot()、整图工作区估计和流式
ring / staging / worker 行预算。Snapshot 的 float scratch 数字只描述调用线程；workers 是调度数量，
不是实测占用核数。进程托管分配不包含 OpenCV 原生分配，双加载上下文的进程驻留量也不等于单实例
生产成本。资源边界通过独立预算、异常清理和最小预算测试验证。

## 保留门槛

summarize.py 拒绝缺配置、缺重复、缺轮次、样本短于 30 ms、指纹变化和输出变化。只有完整矩阵才可验收：
Bilinear / Bicubic × 1 / 16 线程四个分组各自的 Pipe() 几何均值至少 1.10×，每次独立重复至少 1.05×。
同一配置三次中至少两次出现超过 5% 的耗时回退，就记为可重复回退；Resize 与 blur 都检查。
任何一项未达标时 accepted=false，命令以非零状态退出。不要修改 golden、阈值或矩阵来通过验收。

## 金字塔完整调用对照


tool 的 `--pyramid-pair` 分支对 LocalLaplacian 与两帧曝光融合计时，不调用 OpenCV。两个隔离的
AssemblyLoadContext 分别加载修改前后真正的库，同时加载当前 bridge，只传递 BCL 委托。
保存的 before / after 目录不需要预先包含这个 bridge。反射只发生在初始化，计时内是完整调用、输出分配和 Dispose。

LocalLaplacian 为实际 `Pipe().LocalLaplacian().ToImage()`，默认 L=5、S=32；曝光融合为
`ExposureFusionOps.Fuse` 的两帧公开入口、L=5。两帧由固定种子生成，含任意 alpha 与隐藏 RGB。
每边先完整运行并核对 SHA-256，再轮转 5 轮单次调用，报告中位数；计时后再次核对输出。
因此它是完整调用延迟协议，不能混称为 Resize 的 30 ms 连续吞吐协议。

640×360、1280×720、1920×1080 × 两个算子 × 两次独立子进程，共 12 配置；第二次倒置配置顺序。
固定完整 JIT、关闭 AVX-512，记录 Processing DLL SHA-256、机器、运行时、全部样本和进程托管分配。
分配数是进程观测，不能代替 `PlanStep.Scratch` 的预算。汇总拒绝缺配置、变更二进制或跨重复输出变化。

先保存修改前的完整构建目录，再改内核并重新构建当前工具：

~~~powershell
$env:TEMP = "$PWD/obj"
$env:TMP = $env:TEMP
$env:TMPDIR = $env:TEMP
dotnet build benchmarks/SimdImaging.OpenCv -c Release -p:PublishAot=false
Copy-Item benchmarks/SimdImaging.OpenCv/bin/Release/net10.0 obj/pyramid-before -Recurse
# 修改生产代码后重新构建：
dotnet build benchmarks/SimdImaging.OpenCv -c Release -p:PublishAot=false
benchmarks/SimdImaging.OpenCv/pyramid.ps1 -Before obj/pyramid-before -After benchmarks/SimdImaging.OpenCv/bin/Release/net10.0 -OutputDirectory obj/pyramid-matrix
~~~

## 共享卷积完整调用对照

同一 `--pyramid-pair` 入口还接受 `rl`、`rl.motion`、`gaussian`、`box`、`sharpen`，
并用 `resize`、`grayscale`、`saturation`、`crop` 检查未改路径的运行噪声。所有路径都是实际
`Pipe().…ToImage()`，包含输出分配和 Dispose。这里不调用 OpenCV，也不读取任何第三方实现源码。

这些算子使用 `operator-fullpath-paired-v3-150ms-seven-rounds`：先运行并核对两版输出，
各预热至少 350 ms，再轮转七轮、每边每轮至少 150 ms 连续完整调用。JSON 同时记录每轮调用次数、
总时长、每次调用耗时和进程级平均分配，计时后再次核对输出。它与上面的金字塔单次调用协议分别命名。

`SIMDIMAGING_PAIR_DEGREE` 固定行并行度；`SIMDIMAGING_PAIR_FORMAT` 选择 `Rgba8` / `Rgba16` /
`Rgba32F`。浮点输入为固定种子的有限值，RGB 覆盖负值与 HDR，alpha 保持在 [0,1]。
测试与 AOT 冒烟另覆盖全透明像素的隐藏 RGB。两版输入始终相同。

~~~powershell
$env:DOTNET_TieredCompilation = '0'
$env:DOTNET_EnableAVX512F = '0'
$env:SIMDIMAGING_PAIR_DEGREE = '16'
$env:SIMDIMAGING_PAIR_FORMAT = 'Rgba8'
dotnet benchmarks/SimdImaging.OpenCv/bin/Release/net10.0/SimdImaging.Comparison.dll --pyramid-pair 1920 1080 rl.motion obj/convolution-before obj/convolution-after
~~~

每配置至少两个独立进程，第二次倒置配置与库目录顺序；汇总相应倒置速度比。不能只凭某一轮或某一尺寸
保留候选，也不能把未改路径的波动归功于内核改动。结果与实际覆盖的尺寸、格式、线程数一并记入
[实测结果](../../docs/measurements.md)。

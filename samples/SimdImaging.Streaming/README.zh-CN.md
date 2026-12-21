# SimdImaging.Streaming

[English](README.md) | 简体中文

用 `ImageTranscode` 做文件到文件流式转码的最小控制台示例。它展示流式路径与 `Load → Pipe → Save` 的区别：常驻内存由行窗口与环形缓冲决定，不随图像高度增长。

## 运行

```bash
dotnet run -c Release --project samples/SimdImaging.Streaming
```

不带参数时，程序先生成一张合成的 7680×4320 PNG，再在一个全新子进程里执行转码并打印该子进程的报告。也可以传入路径转码自己的文件：

```bash
dotnet run -c Release --project samples/SimdImaging.Streaming -- input.jpg output.png
```

## 输出含义

| 行 | 含义 |
|---|---|
| `mode` | 计划、解码器与编码器全部按行流执行时为 `Streamed`；某一步或某个 codec 需要整图时为 `Materialized` |
| `engine` | 引擎预留的峰值工作字节（`PeakWorkingBytes`）与运行前的估算值（`PredictedWorkingBytes`） |
| `process` | 子进程完整 GC 后的基线之上的 `WorkingSet64` 峰值增量；这是冷进程读数，不是稳态均值 |
| `managed` | 转码期间托管堆的分配量 |

8K 拷贝场景的记录见 [docs/measurements.md](../../docs/measurements.md)：流式 **21.6 MiB**，同一输入下本库整图路径 **401.4 MiB**。那组读数录制时默认不保留元数据；现在默认保留元数据，会多读一遍压缩文件，合成的 8K 输入实测约 24–27 MiB。数字随机器与负载变化，用自己的文件跑一遍即可看到实际形状。

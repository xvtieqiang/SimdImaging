using System.Diagnostics;
using System.Globalization;
using SimdImaging.Shared;

namespace SimdImaging.Comparison;

/// <summary>
/// Throughput of the frame pump on real decoded video: one frame in from a planar 4:2:0 surface, a fused
/// plan, one frame out to the sink — the same chain the frame test compares byte for byte.
/// <para>
/// There is no "theirs" column. ImageSharp has no streaming frame API, and a stand-in built out of
/// <c>Load</c> plus a loop would measure a different thing (allocation per frame, no bounded in-flight
/// window). These numbers are absolute: milliseconds per frame, and the working memory the pump holds.
/// </para>
/// </summary>
internal static class Video
{
    private const float Contrast = 1.2f;
    private const float Blur = 1f;

    public static void Write(Report report)
    {
        var directory = Environment.GetEnvironmentVariable("SIMDIMAGING_VIDEO_CORPUS");
        var clips = VideoClipSet.Load(directory);

        // The import splits its rows now, so the pump's steady state needs the pool at full width. Left alone,
        // the injection heuristic adds a worker about every 500 ms — inside the first clips of the run — and
        // the same 640x360 clip read 5.4 ms in one run and 1.9 ms in the next. A benchmark says what the
        // machine can do, so the pool is widened before the first frame and the ramp is not part of the number.
        ThreadPool.GetMinThreads(out var workerMin, out var ioMin);
        if (workerMin < Environment.ProcessorCount)
            ThreadPool.SetMinThreads(Environment.ProcessorCount, ioMin);

        report.Heading(2, "C5 真实视频帧流水（解码后的 4:2:0 帧，链：Contrast 1.2 → GaussianBlur 1）");
        if (clips.Count == 0)
        {
            report.Line("> 没有语料：设 `SIMDIMAGING_VIDEO_CORPUS`（绝对路径，或相对仓库根）。");
            report.Line("> 合成片段：`bash tests/Fixtures/make-video.sh`；本地素材：");
            report.Line("> `bash tests/Fixtures/make-video.sh --real <目录>`（只收 8-bit 4:2:0 limited BT.709）。");
            return;
        }

        report.Line("> 素材由 ffmpeg 用 libx264 / libx265 / libaom-av1 编码再解码成 raw yuv420p，测试与这里共用");
        report.Line("> 同一份包装（`src/Shared/VideoClipSet.cs`），所以测速的就是测试逐字节比对的那条路径。");
        report.Line("> 每轮至少 150 ms 连续工作（与 `--perf` 同一口径，避免小片段被调度噪声主导），5 轮取中位，");
        report.Line("> 除的是实际处理过的帧数；机器同 `docs/measurements.md`。");
        report.Line();

        // Tiered JIT promotes after roughly 200 ms of work, so a two-frame warm-up per round leaves the first
        // two clips running tier-0 code: they read 3x the steady-state cost and the run-to-run spread was 2x.
        // Two full passes of the longest clip pay the promotion before any number is taken.
        var warmUp = clips.OrderByDescending(clip => clip.FrameCount).First();
        for (var pass = 0; pass < 2; pass++)
            Run(warmUp);

        var rows = new List<string[]>();
        foreach (var clip in clips)
        {
            var samples = new List<double>();
            long peak = 0;
            for (var round = 0; round < 5; round++)
            {
                var stopwatch = Stopwatch.StartNew();
                long frames = 0;
                do
                {
                    peak = Run(clip);
                    frames += clip.FrameCount;
                }
                while (stopwatch.ElapsedMilliseconds < 150);

                samples.Add(stopwatch.Elapsed.TotalMilliseconds / frames);
            }

            samples.Sort();
            var perFrame = samples[samples.Count / 2];
            rows.Add(
            [
                clip.Id,
                $"{clip.Width}×{clip.Height}",
                clip.FrameCount.ToString(CultureInfo.InvariantCulture),
                perFrame.ToString("F3", CultureInfo.InvariantCulture),
                (1000 / perFrame).ToString("F0", CultureInfo.InvariantCulture),
                (peak / 1048576.0).ToString("F1", CultureInfo.InvariantCulture),
            ]);
        }

        report.Table(["片段", "几何", "帧数", "ms/帧", "帧/秒", "工作区峰值 MiB"], rows);
        report.Line("> 工作区峰值是 `FrameSequenceReport.PeakWorkingBytes`：plan 的临时缓冲 + 在途窗口，");
        report.Line("> 不含调用方的输入帧。它与帧数无关，`RealVideoFrameTests.WorkingMemory_DoesNotGrowWithTheClipLength` 钉住了这一点。");
        report.Line();
    }

    /// <summary>Runs the clip once and returns the pump's peak working bytes; the caller times it.</summary>
    private static long Run(VideoClip clip)
    {
        // A sequence is single-use (RunAsync marks it finished), so the warm-up needs its own. Warming the
        // pools and the JIT on two frames keeps the first measured frame from carrying the setup.
        using (var warmup = FrameSequence.Create())
        {
            warmup.Contrast(Contrast).GaussianBlur(Blur);
            warmup.RunAsync(clip.ReadFrames(2), _ => ValueTask.CompletedTask,
                new FrameSequenceOptions { Import = VideoClipSet.ImportOptions }).GetAwaiter().GetResult();
        }

        using var sequence = FrameSequence.Create();
        sequence.Contrast(Contrast).GaussianBlur(Blur);

        var report = sequence
            .RunAsync(clip.ReadFrames(clip.FrameCount), _ => ValueTask.CompletedTask,
                new FrameSequenceOptions { Import = VideoClipSet.ImportOptions })
            .GetAwaiter().GetResult();

        if (report.Failed != 0 || report.Processed != clip.FrameCount)
            throw new InvalidOperationException(
                $"{clip.Id}: processed {report.Processed} of {clip.FrameCount} frames, {report.Failed} failed");

        return report.PeakWorkingBytes;
    }
}

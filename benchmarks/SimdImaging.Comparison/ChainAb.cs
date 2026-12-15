using System.Diagnostics;
using System.Security.Cryptography;
using SimdImaging.Abstractions;
using SimdImaging.Processing;

namespace SimdImaging.Comparison;

/// <summary>Identical point chains, verified before interleaved throughput and latency measurements.</summary>
internal static class ChainAb
{
    public static void Write(Report report, int width, int height)
    {
        report.Heading(2, $"L 组 · 同一条点链的执行路径（{width}×{height}）");
        using var image = Fixture.Ours(Fixture.Make(width, height), width, height);
        var view = image[0].Pixels.View;
        var adapter = new ProcessingPlan()
            .Add("invert", OpCategory.Point, PlanSteps.Point(v => PointOps.Invert(v)))
            .Add("contrast1", OpCategory.Point, PlanSteps.Point(v => PointOps.Contrast(v, 0.9f)))
            .Add("sepia", OpCategory.Point, PlanSteps.Point(v => PointOps.Sepia(v, 1f)))
            .Add("contrast2", OpCategory.Point, PlanSteps.Point(v => PointOps.Contrast(v, 1.1f)))
            .Add("grayscale", OpCategory.Point, PlanSteps.Point(v => PointOps.Grayscale(v)));
        var standard = new ProcessingPlan().Add(PlanOps.Invert()).Add(PlanOps.Contrast(0.9f))
            .Add(PlanOps.Sepia()).Add(PlanOps.Contrast(1.1f)).Add(PlanOps.Grayscale());
        var unfused = new ExecuteOptions { AllowFusion = false };
        static (IDisposable, PixelView) Own(WorkingBuffer buffer) => (buffer, buffer.View);
        (IDisposable, PixelView) PipelineResult()
        {
            var result = image.Pipe().Invert().Contrast(0.9f).Sepia().Contrast(1.1f).Grayscale().ToImage();
            return (result, result[0].Pixels.View);
        }
        WorkingBuffer Direct()
        {
            using var a = PointOps.Invert(view);
            using var b = PointOps.Contrast(a.View, 0.9f);
            using var c = PointOps.Sepia(b.View);
            using var d = PointOps.Contrast(c.View, 1.1f);
            return PointOps.Grayscale(d.View);
        }
        var paths = new (string Name, Func<(IDisposable Owner, PixelView View)> Run)[]
        {
            ("手工适配融合", () => Own(adapter.Execute(view))),
            ("手工适配逐步", () => Own(adapter.ExecuteWithOptions(view, unfused))),
            ("PlanOps 融合", () => Own(standard.Execute(view))),
            ("Pipe 融合", PipelineResult),
            ("PointOps 直调", () => Own(Direct())),
        };
        var hashes = paths.Select(path =>
        {
            var (owner, pixels) = path.Run();
            using (owner) return Convert.ToHexString(SHA256.HashData(pixels.Span));
        }).ToArray();
        if (hashes.Distinct().Count() != 1)
            throw new InvalidOperationException("Point-chain paths produced different bytes.");
        foreach (var path in paths)
        {
            var warm = Stopwatch.StartNew();
            do { using var owner = path.Run().Owner; } while (warm.ElapsedMilliseconds < 1000);
        }
        var throughput = paths.Select(_ => new List<double>()).ToArray();
        var latency = paths.Select(_ => new List<double>()).ToArray();
        for (var round = 0; round < 9; round++)
        for (var offset = 0; offset < paths.Length; offset++)
        {
            var side = (round + offset) % paths.Length;
            var watch = Stopwatch.StartNew();
            var calls = 0;
            do { using var owner = paths[side].Run().Owner; calls++; }
            while (watch.ElapsedMilliseconds < 100);
            throughput[side].Add(watch.Elapsed.TotalMilliseconds / calls);
        }
        for (var round = 0; round < 21; round++)
        for (var offset = 0; offset < paths.Length; offset++)
        {
            var side = (round + offset) % paths.Length;
            var watch = Stopwatch.StartNew();
            using (paths[side].Run().Owner) { }
            latency[side].Add(watch.Elapsed.TotalMilliseconds);
        }
        report.Table(["路径", "吞吐中位 ms", "单次最小 ms"], paths.Select((path, i) =>
            new[] { path.Name, throughput[i].Order().ElementAt(4).ToString("F3"), latency[i].Min().ToString("F3") }));
        report.Line($"> 五条路径 SHA-256 一致：`{hashes[0]}`。相同算子序列：Invert → Contrast(0.9) → Sepia → Contrast(1.1) → Grayscale。");
        report.Line("> 各路径预热至少 1 秒；吞吐交错 9 轮，每样本连续至少 100 ms 取中位；延迟交错 21 次取最小。直调包含全部中间结果的释放。");
    }
}

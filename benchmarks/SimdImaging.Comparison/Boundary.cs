using System.Diagnostics;
using System.Globalization;
using SimdImaging.Abstractions;

namespace SimdImaging.Comparison;

/// <summary>
/// Throughput of the two packed-surface boundaries: <c>Image.FromSurface</c> in and <c>Image.CopyTo</c> out.
/// <para>
/// There is no "theirs" column. These are absolute numbers: how many bytes per second cross the boundary in
/// each of the layouts a caller actually hands over, next to the <c>memcpy</c> that producing the same output
/// bytes ought to cost. That ratio is the whole point — the boundary used to run at a flat ~500 MiB/s
/// regardless of size, which is the signature of a per-pixel loop, not of memory bandwidth.
/// </para>
/// </summary>
internal static class Boundary
{
    /// <summary>A row is <c>surface → working</c>: import reads left to right, export writes right to left.</summary>
    private sealed record Shape(string Name, PixelFormatDescriptor Surface, WorkingFormat Working);

    private static readonly Shape[] Shapes =
    [
        new("rgba8 → rgba8", PixelFormatDescriptor.Rgba8, WorkingFormat.Rgba8),
        new("bgra8 → rgba8", new(ColorModel.Rgb, ComponentOrder.Bgra, SampleType.UInt8, 8, 8,
            alpha: AlphaSemantics.Straight), WorkingFormat.Rgba8),
        new("rgb8 → rgba8", new(ColorModel.Rgb, ComponentOrder.Rgb, SampleType.UInt8, 8, 8), WorkingFormat.Rgba8),
        new("gray8 → rgba8", PixelFormatDescriptor.Gray8, WorkingFormat.Rgba8),
        new("rgba16 → rgba8", PixelFormatDescriptor.Rgba16, WorkingFormat.Rgba8),
        new("rgba8 → rgba16", PixelFormatDescriptor.Rgba8, WorkingFormat.Rgba16),
        new("rgba16 → rgba16", PixelFormatDescriptor.Rgba16, WorkingFormat.Rgba16),
    ];

    public static void Write(Report report, int width, int height)
    {
        // The import splits its rows across workers, so the pool has to be at full width before the first
        // sample or the ramp is measured as if it were the boundary's cost.
        ThreadPool.GetMinThreads(out var workerMin, out var ioMin);
        if (workerMin < Environment.ProcessorCount)
            ThreadPool.SetMinThreads(Environment.ProcessorCount, ioMin);

        report.Heading(2, "C6 打包表面边界的吞吐（导入 / 导出）");
        report.Line($"> 输入 {width}×{height} 的确定性图案，逐形状各跑一遍；每轮至少 150 ms 连续工作（与 `--perf` 同一口径），");
        report.Line("> 5 轮取中位。行名是 `表面格式 → 工作格式`：导入读左到右，导出写右到左。");
        report.Line("> `memcpy` 是**产出字节数**的 `Buffer.BlockCopy` 中位数，所以比值是「比搬一遍还慢多少」，与形状的扩张倍数无关。");
        report.Line("> 导入按行分给 `RowParallel`；导出在 `Abstractions` 里单线程跑（`RowParallel` 在 `Processing`，");
        report.Line("> 依赖方向不允许反向引用），这是两张表的并行度差别，见 `docs/known-gaps.md`。");
        report.Line();

        var importRows = new List<string[]>();
        var exportRows = new List<string[]>();
        foreach (var shape in Shapes)
        {
            var surfaceBytes = width * height * shape.Surface.BytesPerPixel;
            var workingBytes = width * height * 4 * (shape.Working == WorkingFormat.Rgba8 ? 1 : 2);
            var bytes = new byte[surfaceBytes];
            new Random(20261203).NextBytes(bytes);
            var descriptor = new ImageDescriptor(width, height, ImageLayout.Packed, shape.Surface,
                [new PlaneDescriptor(PlaneRole.Color, shape.Surface, width, height)], MediaColorInfo.Srgb);
            var options = new SurfaceImportOptions
            {
                Format = shape.Working,
                Conversion = ConversionPolicy.BestEffort,
            };

            using var image = Import(descriptor, bytes, options);

            var imported = Median(() =>
            {
                using var surface = PixelSurface.Create(descriptor, PixelLease.Borrow((Memory<byte>)bytes));
                using var copy = Image.FromSurface(surface, options);
            });

            var exported = Median(() =>
            {
                using var surface = PixelSurface.Create(descriptor, PixelLease.Borrow((Memory<byte>)bytes));
                image.CopyTo(surface, ConversionPolicy.BestEffort);
            });

            var importCopy = Memcpy(workingBytes);
            var exportCopy = Memcpy(surfaceBytes);

            importRows.Add([shape.Name, Ms(imported), Rate(workingBytes, imported), Ms(importCopy),
                Ratio(imported, importCopy)]);
            exportRows.Add([shape.Name, Ms(exported), Rate(surfaceBytes, exported), Ms(exportCopy),
                Ratio(exported, exportCopy)]);
        }

        report.Heading(3, "导入：`Image.FromSurface`");
        report.Table(["形状", "ms", "产出 MiB/s", "memcpy ms", "相对 memcpy"], importRows);
        report.Heading(3, "导出：`Image.CopyTo`");
        report.Table(["形状", "ms", "产出 MiB/s", "memcpy ms", "相对 memcpy"], exportRows);
        report.Line();
    }

    private static Image Import(ImageDescriptor descriptor, byte[] bytes, SurfaceImportOptions options)
    {
        using var surface = PixelSurface.Create(descriptor, PixelLease.Borrow((Memory<byte>)bytes));
        return Image.FromSurface(surface, options);
    }

    private static double Memcpy(int bytes)
    {
        var source = new byte[bytes];
        var destination = new byte[bytes];
        return Median(() => Buffer.BlockCopy(source, 0, destination, 0, bytes));
    }

    /// <summary>Warms until tiered JIT has promoted the path, then takes the median of five rounds of at least
    /// 150 ms of continuous work — the protocol <c>--perf</c> and the video mode use, and for the same reason:
    /// a single-shot reading of a sub-millisecond call is scheduling noise, not a number.</summary>
    private static double Median(Action body)
    {
        var warm = Stopwatch.StartNew();
        while (warm.ElapsedMilliseconds < 400)
        {
            for (var i = 0; i < 10; i++)
                body();
        }

        var samples = new List<double>();
        for (var round = 0; round < 5; round++)
        {
            var stopwatch = Stopwatch.StartNew();
            long calls = 0;
            do
            {
                body();
                calls++;
            }
            while (stopwatch.ElapsedMilliseconds < 150);

            samples.Add(stopwatch.Elapsed.TotalMilliseconds / calls);
        }

        samples.Sort();
        return samples[samples.Count / 2];
    }

    private static string Ms(double ms) => ms.ToString("F2", CultureInfo.InvariantCulture);

    private static string Ratio(double ms, double copy) =>
        (ms / copy).ToString("F1", CultureInfo.InvariantCulture) + "×";

    private static string Rate(long bytes, double ms) =>
        (bytes / 1048576.0 / (ms / 1000)).ToString("F0", CultureInfo.InvariantCulture);
}

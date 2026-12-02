using System.Diagnostics;
using System.Globalization;
using SimdImaging.Abstractions;

namespace SimdImaging.Comparison;

/// <summary>
/// Peak working set for the boundary paths that have no oracle: native surface import, export, and the
/// batch/frame orchestrators. Every reading is a fresh process, because an in-process number would include
/// pools the previous scenario warmed.
/// <para>
/// There is no "theirs" column on purpose. The comparison harness exists to compare against ImageSharp, and
/// ImageSharp has no equivalent of <c>Image.FromSurface</c> or <c>FrameSequence</c>; inventing a stand-in
/// would produce a ratio that means nothing. What these numbers answer is absolute: how much memory one
/// boundary call needs, and whether the frame pump's cost is bounded by its in-flight limit.
/// </para>
/// </summary>
internal static class SurfacePeak
{
    private static readonly string[] Cases =
        ["import-rgba8", "import-yuv420", "import-nv12", "export-rgba8", "frames", "batch"];

    public static void Write(Report report, int width, int height)
    {
        report.Heading(2, "C4 边界路径的峰值工作集（独立子进程，冷启动）");
        report.Line("> 每个测量起一个全新进程：建夹具 → GC 收敛 → 记录 `WorkingSet64` 基线 → 每 ~1 ms 采样 → " +
                    "跑**一次**边界调用 → 取峰值增量。3 次取中位数。");
        report.Line("> 没有「对手」列：ImageSharp 没有 `FromSurface` / `FrameSequence` 的对应物，造一个替身得到的比值没有意义。");
        report.Line("> 这些数字回答的是绝对值：一次边界调用要多少内存，帧泵的成本是否被在途上限约束。");
        report.Line();

        var rows = new List<string[]>();
        foreach (var id in Cases)
        {
            var peak = Median(Measure(id, width, height));
            rows.Add([id, MiB(peak), MiB((long)width * height * 4)]);
        }

        report.Table(["场景", "峰值增量 MiB", "输出帧 MiB"], rows);

        report.Line("> `frames` 与 `batch` 的行里包含夹具自身的输入缓冲：帧用例每帧新建一块输入数组（解码器的");
        report.Line("> 真实模型就是「每帧一块外部缓冲」），批量用例一次持有全部输入图。进程峰值因此随帧数增长，");
        report.Line("> 这不是泵的账：泵自己的在途工作区是 `FrameSequenceReport.PeakWorkingBytes`，它只随");
        report.Line("> `MaxInFlightFrames` 与 plan 的临时缓冲变化，与帧数无关（`LongRun_...` 用 40 帧与 400 帧的相等峰值钉住）。");
        report.Line();
    }

    private static string MiB(long bytes) => (bytes / 1048576.0).ToString("F1", CultureInfo.InvariantCulture);

    private static long Median(List<long> values)
    {
        values.Sort();
        return values[values.Count / 2];
    }

    private static List<long> Measure(string caseId, int width, int height, int repeats = 3)
    {
        var values = new List<long>();
        for (var i = 0; i < repeats; i++)
        {
            var psi = new ProcessStartInfo(Environment.ProcessPath!)
            {
                RedirectStandardOutput = true,
                UseShellExecute = false,
            };
            if (!Path.GetFileName(Environment.ProcessPath!)
                    .StartsWith("SimdImaging.Comparison", StringComparison.Ordinal))
                psi.ArgumentList.Add(typeof(SurfacePeak).Assembly.Location);
            psi.ArgumentList.Add("surfacepeak-child");
            psi.ArgumentList.Add(caseId);
            psi.ArgumentList.Add(width.ToString(CultureInfo.InvariantCulture));
            psi.ArgumentList.Add(height.ToString(CultureInfo.InvariantCulture));

            using var process = Process.Start(psi)!;
            var output = process.StandardOutput.ReadToEnd().Trim();
            process.WaitForExit();
            if (process.ExitCode != 0)
                throw new InvalidOperationException($"surfacepeak child failed ({caseId}): {output}");
            values.Add(long.Parse(output.Split('\n').Last().Trim(), CultureInfo.InvariantCulture));
        }

        return values;
    }

    public static void Child(string[] args)
    {
        var caseId = args[1];
        var width = int.Parse(args[2], CultureInfo.InvariantCulture);
        var height = int.Parse(args[3], CultureInfo.InvariantCulture);

        // Build the fixture before the baseline so the pattern itself is not counted as the call's cost.
        Action? run = null;
        var fixture = Build(caseId, width, height, action => run = action);

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        using var process = Process.GetCurrentProcess();
        process.Refresh();
        var baseline = process.WorkingSet64;
        long peak = baseline;
        var gate = new object();
        using var cancel = new CancellationTokenSource();
        var sampler = Task.Run(() =>
        {
            while (!cancel.IsCancellationRequested)
            {
                process.Refresh();
                var current = process.WorkingSet64;
                lock (gate)
                    if (current > peak) peak = current;
                Thread.Sleep(1);
            }
        });

        run!();
        cancel.Cancel();
        sampler.Wait();

        long rise;
        lock (gate) rise = peak - baseline;
        GC.KeepAlive(fixture);
        Console.WriteLine(rise.ToString(CultureInfo.InvariantCulture));
    }

    /// <summary>
    /// Builds the fixture and returns the action that performs the one measured call. The fixture stays alive
    /// until the process exits, so its buffers are not collected mid-measurement.
    /// </summary>
    private static IDisposable? Build(string caseId, int width, int height, Action<Action> setRun)
    {
        if (caseId.StartsWith("frames", StringComparison.Ordinal))
        {
            var count = caseId.Length > "frames-".Length
                ? int.Parse(caseId.AsSpan("frames-".Length), CultureInfo.InvariantCulture)
                : 8;
            setRun(() =>
            {
                using var sequence = FrameSequence.Create();
                sequence.Invert();
                var report = sequence.RunAsync(
                    Frames(count, width, height),
                    frame =>
                    {
                        using (frame) { }
                        return ValueTask.CompletedTask;
                    }).GetAwaiter().GetResult();
                if (report.Processed != count)
                    throw new InvalidOperationException($"frame run processed {report.Processed} of {count}.");
            });
            return null;
        }

        if (caseId == "batch")
        {
            var images = new Image[8];
            for (var i = 0; i < images.Length; i++)
                images[i] = Filled(width, height, i + 1);
            setRun(() =>
            {
                using var batch = ImageBatch.Create(images);
                batch.Invert();
                var result = batch.Run();
                foreach (var image in result.Images)
                    image.Dispose();
            });
            return new Disposer(() =>
            {
                foreach (var image in images)
                    image.Dispose();
            });
        }

        if (caseId == "export-rgba8")
        {
            var image = Filled(width, height, 1);
            var destination = new byte[width * height * 4];
            var format = PixelFormatDescriptor.Rgba8;
            var surface = PixelSurface.Create(
                new ImageDescriptor(width, height, ImageLayout.Packed, format,
                    [new PlaneDescriptor(PlaneRole.Color, format, width, height)],
                    MediaColorInfo.AssumedSrgb),
                PixelLease.Borrow((Memory<byte>)destination));
            setRun(() => image.CopyTo(surface));
            return new Disposer(() =>
            {
                surface.Dispose();
                image.Dispose();
            });
        }

        if (caseId == "import-yuv420" || caseId == "import-nv12")
        {
            var lumaFormat = PixelFormatDescriptor.YCbCr(8);
            var chromaWidth = width / 2;
            var chromaHeight = height / 2;
            var lumaBytes = width * height;
            var chromaBytes = chromaWidth * chromaHeight;
            PixelSurface surface;
            if (caseId == "import-yuv420")
            {
                var planes = lumaBytes + 2 * chromaBytes;
                var bytes = new byte[planes];
                bytes.AsSpan(0, lumaBytes).Fill(0x80);
                surface = PixelSurface.Create(
                    new ImageDescriptor(width, height, ImageLayout.Planar, lumaFormat,
                        [
                            new PlaneDescriptor(PlaneRole.Luma, lumaFormat, width, height),
                            new PlaneDescriptor(PlaneRole.ChromaCb, lumaFormat, chromaWidth, chromaHeight,
                                offset: lumaBytes, subsamplingX: 2, subsamplingY: 2),
                            new PlaneDescriptor(PlaneRole.ChromaCr, lumaFormat, chromaWidth, chromaHeight,
                                offset: lumaBytes + chromaBytes, subsamplingX: 2, subsamplingY: 2),
                        ],
                        YuvColor),
                    PixelLease.Borrow((Memory<byte>)bytes));
            }
            else
            {
                var bytes = new byte[lumaBytes + 2 * chromaBytes];
                bytes.AsSpan(0, lumaBytes).Fill(0x80);
                var interleaved = new PixelFormatDescriptor(
                    ColorModel.YCbCr, ComponentOrder.CbCr, SampleType.UInt8, 8, 8);
                surface = PixelSurface.Create(
                    new ImageDescriptor(width, height, ImageLayout.SemiPlanar, lumaFormat,
                        [
                            new PlaneDescriptor(PlaneRole.Luma, lumaFormat, width, height),
                            new PlaneDescriptor(PlaneRole.ChromaCb, interleaved, chromaWidth, chromaHeight,
                                offset: lumaBytes, subsamplingX: 2, subsamplingY: 2),
                        ],
                        YuvColor),
                    PixelLease.Borrow((Memory<byte>)bytes));
            }

            setRun(() =>
            {
                using var image = Image.FromSurface(surface,
                    new SurfaceImportOptions { Conversion = ConversionPolicy.AllowChromaResample });
            });
            return surface;
        }

        // import-rgba8
        var rgba = new byte[width * height * 4];
        var rgbaFormat = PixelFormatDescriptor.Rgba8;
        var rgbaSurface = PixelSurface.Create(
            new ImageDescriptor(width, height, ImageLayout.Packed, rgbaFormat,
                [new PlaneDescriptor(PlaneRole.Color, rgbaFormat, width, height)],
                MediaColorInfo.AssumedSrgb),
            PixelLease.Borrow((Memory<byte>)rgba));
        setRun(() =>
        {
            using var image = Image.FromSurface(rgbaSurface);
        });
        return rgbaSurface;
    }

    // A YUV surface needs a real matrix: Identity is refused rather than guessed.
    private static readonly MediaColorInfo YuvColor = new(
        ColorSignalling.Signalled, MediaColorPrimaries.Bt709,
        SampleTransferCurve.Srgb, MediaMatrixCoefficients.Bt709, fullRange: true);

    private static Image Filled(int width, int height, int seed)
    {
        var image = Image.Create(width, height, WorkingFormat.Rgba8);
        var span = image.WritablePixels;
        for (var i = 0; i < span.Length; i++)
            span[i] = (byte)((i * 31 + seed * 17) & 0xFF);
        return image;
    }

    private static async IAsyncEnumerable<MediaFrame> Frames(int count, int width, int height)
    {
        var timeBase = new TimeBase(1, 90_000);
        for (var i = 0; i < count; i++)
        {
            var bytes = new byte[width * height * 4];
            Array.Fill(bytes, (byte)((i * 13) & 0xFF));
            var format = PixelFormatDescriptor.Rgba8;
            var surface = PixelSurface.Create(
                new ImageDescriptor(width, height, ImageLayout.Packed, format,
                    [new PlaneDescriptor(PlaneRole.Color, format, width, height)],
                    MediaColorInfo.AssumedSrgb),
                PixelLease.Borrow((Memory<byte>)bytes));
            yield return new MediaFrame(surface, timeBase, i * 3000L, 3000);
            await Task.Yield();
        }
    }

    private sealed class Disposer(Action dispose) : IDisposable
    {
        public void Dispose() => dispose();
    }
}

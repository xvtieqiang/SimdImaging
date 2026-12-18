using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using SimdImaging;
using SimdImaging.Abstractions;
using SimdImaging.Processing;

namespace SimdImaging.Benchmarks;

/// <summary>
/// Auto / stepwise / forced-fusion A/B over a fixed chain matrix. Every mode must produce the same
/// bytes before any timing starts; timings are interleaved medians, never single readings or minima.
/// </summary>
internal static class ScheduleAb
{
    private static readonly (string Name, Func<int, int, ProcessingPlan> Build)[] Cases =
    [
        ("point5", (_, _) => new ProcessingPlan().Add(PlanOps.Invert()).Add(PlanOps.Contrast(1.2f))
            .Add(PlanOps.Saturation(1.5f)).Add(PlanOps.Sepia(0.6f)).Add(PlanOps.Grayscale())),
        ("point12", (_, _) => new ProcessingPlan().Add(PlanOps.Invert()).Add(PlanOps.Brightness(0.03f))
            .Add(PlanOps.Contrast(1.2f)).Add(PlanOps.Levels(0.05f, 0.95f, 1.1f, 0.02f, 0.98f))
            .Add(PlanOps.Gamma(0.9f)).Add(PlanOps.Posterize(6)).Add(PlanOps.Tint(new RgbaColor(200, 100, 50, 255), 0.3f))
            .Add(PlanOps.HueRotate(25f)).Add(PlanOps.Saturation(1.4f)).Add(PlanOps.Grayscale())
            .Add(PlanOps.Sepia(0.5f)).Add(PlanOps.Contrast(1.1f))),
        ("gauss3", (_, _) => new ProcessingPlan().Add(PlanOps.GaussianBlur(1f))
            .Add(PlanOps.GaussianBlur(1.3f)).Add(PlanOps.GaussianBlur(1.7f))),
        ("gaussBox", (_, _) => new ProcessingPlan().Add(PlanOps.GaussianBlur(3f)).Add(PlanOps.BoxBlur(3))),
        ("cut10_23", (_, _) => new ProcessingPlan().Add(PlanOps.GaussianBlur(10f)).Add(PlanOps.BoxBlur(23))),
        ("mixed", (_, _) => new ProcessingPlan().Add(PlanOps.Invert()).Add(PlanOps.GaussianBlur(1.5f))
            .Add(PlanOps.Sharpen(0.5f, 1f)).Add(PlanOps.Saturation(1.2f)).Add(PlanOps.BoxBlur(2))),
        ("sharpen3", (_, _) => new ProcessingPlan().Add(PlanOps.Sharpen(0.5f, 1f))
            .Add(PlanOps.Sharpen(0.5f, 1f)).Add(PlanOps.Sharpen(0.5f, 1f))),
        ("median3", (_, _) => new ProcessingPlan().Add(PlanOps.Median3x3())
            .Add(PlanOps.Emboss(0.6f)).Add(PlanOps.Sobel())),
        ("motion", (_, _) => new ProcessingPlan().Add(PlanOps.MotionBlur(5, 30f)).Add(PlanOps.Invert())),
        ("global", (_, _) => new ProcessingPlan().Add(PlanOps.Invert()).Add(PlanOps.Equalize())
            .Add(PlanOps.GaussianBlur(2f)).Add(PlanOps.Grayscale())),
        ("stepsResize", (w, h) => new ProcessingPlan().Add(PlanOps.Invert()).Add(PlanOps.GaussianBlur(1f))
            .Resize(Math.Max(1, w / 2), Math.Max(1, h / 2), Resampler.Bicubic)),
    ];

    internal static void Run(string[] args)
    {
        var width = args.Length > 0 ? int.Parse(args[0], CultureInfo.InvariantCulture) : 1920;
        var height = args.Length > 1 ? int.Parse(args[1], CultureInfo.InvariantCulture) : 1080;
        var degree = args.Length > 2 ? int.Parse(args[2], CultureInfo.InvariantCulture) : Environment.ProcessorCount;
        var rounds = args.Length > 3 ? int.Parse(args[3], CultureInfo.InvariantCulture) : 5;
        var only = args.Length > 4 ? args[4] : null;
        var formats = args.Length > 5
            ? args[5].Split(',').Select(Enum.Parse<WorkingFormat>).ToArray()
            : [WorkingFormat.Rgba8];

        Console.WriteLine($"machine: {RuntimeInformation.OSDescription}, {RuntimeInformation.ProcessArchitecture}, " +
                          $"{Environment.ProcessorCount} logical processors");
        Console.WriteLine($"runtime: {RuntimeInformation.FrameworkDescription}, AVX2={System.Runtime.Intrinsics.Vector256.IsHardwareAccelerated}");
        Console.WriteLine($"size: {width}x{height}, degree={degree}, rounds={rounds}, formats={string.Join(',', formats)}");
        Console.WriteLine("columns: auto/step/force = median ms per call; step/auto and force/auto > 1 means auto is faster");
        Console.WriteLine();

        foreach (var format in formats)
        using (var image = MakeImage(width, height, format))
        {
            var view = image[0].Pixels.View;
            foreach (var (name, build) in Cases)
            {
                if (only is not null && only != "all" && !name.Contains(only, StringComparison.OrdinalIgnoreCase)) continue;
                var plan = build(width, height);
                var auto = new ExecuteOptions { MaxDegreeOfParallelism = degree };
                var stepwise = auto with { AllowFusion = false };
                var forced = auto with { ForceFusion = true };

                var hashes = new string[3];
                var reports = new PlanReport?[3];
                var modes = new[] { auto, stepwise, forced };
                for (var i = 0; i < modes.Length; i++)
                {
                    using var result = plan.ExecuteWithOptions(view, modes[i] with { Diagnostics = true },
                        out reports[i], null, null);
                    hashes[i] = Hash(result.View.Span);
                }
                if (hashes.Distinct().Count() != 1)
                    throw new InvalidOperationException($"{name}: execution modes disagree ({string.Join(',', hashes)})");

                var runners = new (string Name, Func<IDisposable> Run)[]
                {
                    ("auto", () => plan.ExecuteWithOptions(view, auto)),
                    ("step", () => plan.ExecuteWithOptions(view, stepwise)),
                    ("force", () => plan.ExecuteWithOptions(view, forced)),
                };
                foreach (var runner in runners) Warm(runner.Run);
                var samples = runners.Select(_ => new List<double>(rounds)).ToArray();
                for (var round = 0; round < rounds; round++)
                for (var offset = 0; offset < runners.Length; offset++)
                {
                    var side = (round + offset) % runners.Length;
                    samples[side].Add(Measure(runners[side].Run));
                }
                var medians = samples.Select(Median).ToArray();
                string Shape(PlanReport? report) => report is null
                    ? "-"
                    : $"{report.SegmentCount}/{report.BandCount}/{report.WorkerCount}/{report.PoolRentCount}";
                var line = string.Create(CultureInfo.InvariantCulture,
                    $"{format,-8} {name,-11} auto={medians[0],8:F3} step={medians[1],8:F3} force={medians[2],8:F3} " +
                    $"step/auto={medians[1] / medians[0],6:F3} force/auto={medians[2] / medians[0],6:F3} " +
                    $"shape={Shape(reports[0])}|{Shape(reports[1])}|{Shape(reports[2])} " +
                    $"pred={reports[0]?.Execution?.PredictedWorkingBytes}/{reports[1]?.Execution?.PredictedWorkingBytes}/{reports[2]?.Execution?.PredictedWorkingBytes} " +
                    $"pool={reports[0]?.Execution?.PeakWorkingBytes}/{reports[1]?.Execution?.PeakWorkingBytes}/{reports[2]?.Execution?.PeakWorkingBytes}");
                Console.WriteLine(line);
            }
        }
    }

    private static Image MakeImage(int width, int height, WorkingFormat format)
    {
        var image = Image.Create(width, height, format);
        var span = image.WritablePixels;
        var rng = new Random(1234 + width * 31 + height);
        rng.NextBytes(span);
        if (format == WorkingFormat.Rgba32F)
        {
            var values = MemoryMarshal.Cast<byte, float>(span);
            for (var i = 0; i < values.Length; i++)
                values[i] = i % 4 == 3 ? (i % 17 == 3 ? 0f : 0.75f) : (float)(i % 101) / 100f;
        }
        return image;
    }

    private static string Hash(ReadOnlySpan<byte> bytes) =>
        Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private static double Median(List<double> values)
    {
        values.Sort();
        return values.Count % 2 == 1
            ? values[values.Count / 2]
            : 0.5 * (values[values.Count / 2 - 1] + values[values.Count / 2]);
    }

    private static double Measure(Func<IDisposable> run, int milliseconds = 110)
    {
        var watch = Stopwatch.StartNew();
        var calls = 0;
        while (watch.ElapsedMilliseconds < milliseconds)
        {
            using var owner = run();
            calls++;
        }
        return watch.Elapsed.TotalMilliseconds / calls;
    }

    private static void Warm(Func<IDisposable> run)
    {
        var watch = Stopwatch.StartNew();
        do
        {
            using var owner = run();
        } while (watch.ElapsedMilliseconds < 200);
    }
}

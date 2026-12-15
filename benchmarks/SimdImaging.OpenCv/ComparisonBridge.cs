using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using SimdImaging;
using SimdImaging.Abstractions;
using SimdImaging.Processing;
using SimdImaging.Processing.Geometry;
using SimdImaging.Processing.Compilation;
using SimdImaging.Processing.Internal;

// Loaded separately with each real implementation. Only BCL types cross the context boundary.
public static class ComparisonBridge
{
    public static Dictionary<string, Delegate> Create(byte[] input, int sourceWidth, int sourceHeight,
        int degree, string operation, int width, int height)
    {
        RowParallel.DegreeOverride = degree;
        var image = Image.Create(sourceWidth, sourceHeight, WorkingFormat.Rgba8);
        input.CopyTo(image.WritablePixels);
        var view = image[0].Pixels.View;
        var filter = operation == "resize-bilinear" ? Resampler.Bilinear : Resampler.Bicubic;
        var boxRadius = operation == "blur-wide" ? 12 : 3;
        // Materialise each logical result and release it at its last use in the direct control.
        WorkingBuffer PointPair()
        {
            using var inverted = PointOps.Invert(view);
            return PointOps.Brightness(inverted.View, 16f / 255f);
        }
        WorkingBuffer BlurChain(bool resize)
        {
            using var inputToBox = resize ? Downsample() : FilterOps.GaussianBlur(view, 3f);
            return FilterOps.BoxBlur(inputToBox.View, boxRadius);
        }
        WorkingBuffer Downsample()
        {
            using var blurred = FilterOps.GaussianBlur(view, 3f);
            return Resample.Resize(blurred.View, width, height, filter, null);
        }
        WorkingBuffer Direct() => operation switch
        {
            "gaussian-blur" => FilterOps.GaussianBlur(view, 3f),
            "box-blur" => FilterOps.BoxBlur(view, 3),
            "resize-bilinear" or "resize-bicubic" => Resample.Resize(view, width, height, filter, null),
            "point-pair" => PointPair(),
            "blur-pair" or "blur-wide" => BlurChain(false),
            "blur-resize-blur" => BlurChain(true),
            _ => throw new ArgumentOutOfRangeException(nameof(operation)),
        };
        Image Pipe() => operation switch
        {
            "gaussian-blur" => image.Pipe().GaussianBlur(3f).ToImage(),
            "box-blur" => image.Pipe().BoxBlur(3).ToImage(),
            "resize-bilinear" or "resize-bicubic" => image.Pipe().Resize(width, height, filter).ToImage(),
            "point-pair" => image.Pipe().Invert().Brightness(16f / 255f).ToImage(),
            "blur-pair" or "blur-wide" => image.Pipe().GaussianBlur(3f).BoxBlur(boxRadius).ToImage(),
            "blur-resize-blur" => image.Pipe().GaussianBlur(3f).Resize(width, height, filter).BoxBlur(3).ToImage(),
            _ => throw new ArgumentOutOfRangeException(nameof(operation)),
        };
        byte[] SerialReference()
        {
            var previous = RowParallel.DegreeOverride;
            RowParallel.DegreeOverride = 1;
            try { using var result = Direct(); return result.View.Span.ToArray(); }
            finally { RowParallel.DegreeOverride = previous; }
        }
        var actions = new Dictionary<string, Delegate>
        {
            ["serialBytes"] = (Func<byte[]>)SerialReference,
            ["direct"] = (Action)(() => { using var result = Direct(); }),
            ["pipe"] = (Action)(() => { using var result = Pipe(); }),
            ["directBytes"] = (Func<byte[]>)(() => { using var result = Direct(); return result.View.Span.ToArray(); }),
            ["pipeBytes"] = (Func<byte[]>)(() => { using var result = Pipe(); return result.WritablePixels.ToArray(); }),
            ["profile"] = (Func<string>)(() => operation.StartsWith("resize-", StringComparison.Ordinal)
                ? Profile(view, width, height, filter) : "null"),
            ["diagnostics"] = (Func<string>)(() => JsonSerializer.Serialize(new
            {
                workers = RowParallel.LastWorkerCount,
                memory = MemoryBudget.Snapshot(),
                resizeWorkingBytes = operation.StartsWith("resize-", StringComparison.Ordinal)
                    ? ResizeLayout.Bind(sourceWidth, sourceHeight, view.Format, width, height, filter).Frame(degree).PeakBytes : 0,
                streamingWorkspace = operation.StartsWith("resize-", StringComparison.Ordinal)
                    ? (object)ResizeLayout.Bind(sourceWidth, sourceHeight, view.Format, width, height, filter)
                        .Stream(new ExecuteOptions { MaxDegreeOfParallelism = degree }) : new { },
            })),
            ["dispose"] = (Action)image.Dispose,
        };
        // Keep each policy warm across samples. Pipe and direct also differ in setup and kernel adapters.
        ProcessingPlan? plan = operation switch
        {
            "point-pair" => new ProcessingPlan().Add(PlanOps.Invert()).Add(PlanOps.Brightness(16f / 255f)),
            "blur-pair" or "blur-wide" => new ProcessingPlan().Add(PlanOps.GaussianBlur(3f)).Add(PlanOps.BoxBlur(boxRadius)),
            _ => null,
        };
        if (plan is not null)
        {
            foreach (var path in new[] { "plan-auto", "plan-fused", "plan-stepwise" })
            {
                // The bound-plan cache has one slot. Give each policy its own warm plan.
                var candidate = ProcessingPlan.FromCompiled(plan.Steps, 0);
                var options = new ExecuteOptions { AllowFusion = path != "plan-stepwise",
                    ForceFusion = path == "plan-fused", MaxDegreeOfParallelism = degree };
                actions[path] = (Action)(() => { using var result = candidate.ExecuteWithOptions(view, options); });
                actions[path + "Bytes"] = (Func<byte[]>)(() =>
                {
                    using var result = candidate.ExecuteWithOptions(view, options);
                    return result.View.Span.ToArray();
                });
                actions[path + "Report"] = (Func<string>)(() =>
                {
                    using var result = candidate.ExecuteWithOptions(view, options with { Diagnostics = true }, out var report);
                    if (report is null) throw new InvalidOperationException("Missing plan diagnostics.");
                    return JsonSerializer.Serialize(new
                    {
                        machineRates = SimdImaging.Processing.Fusion.ScheduleMachine.Current,
                        groups = candidate.Bind(view.Width, view.Height, view.Format, options).Segments.ToArray()
                            .Select(s => new { s.First, s.Count, s.Rows, s.Workers, s.Layout.CoreColumns,
                                s.Layout.ReadColumns, s.Layout.WindowBytes, s.Scratch.PeakBytes, s.Cost, s.PrefixPrices }),
                        report.Segments, report.WorkerCount, report.BandCount, report.PoolRentCount,
                        pixelPoolPeakBytes = report.Execution?.PeakWorkingBytes,
                        estimate = MemoryEstimator.Estimate(view, candidate, options),
                    });
                });
            }
        }
        if (plan is not null || operation == "blur-resize-blur")
        {
            var recipe = new PipelineRecipeBuilder();
            if (plan is not null)
                foreach (var step in plan.Steps) recipe.Append(step.Definition);
            else
                recipe.Append(PlanOps.GaussianBlur(3f)).Append(GeometryDescriptor.Resize(width, height, filter))
                    .Append(PlanOps.BoxBlur(3));
            var execute = new ExecuteOptions { MaxDegreeOfParallelism = degree };
            var compiled = PipelineCompiler.Compile(recipe.Build(), new CompileOptions
            {
                SourceWidth = sourceWidth, SourceHeight = sourceHeight, SourceFormat = view.Format,
                Source = SourceCapabilities.ForwardOnly, Sink = SinkCapabilities.RowWritable, Execute = execute,
            });
            var rows = new Raster(view);
            var output = new byte[width * height * 4];
            var sink = new Sink(output, width * 4);
            void Stream()
            {
                rows.Reset();
                sink.Reset();
                var result = StreamingExecutor.Execute(compiled, rows, sink, execute);
                if (result.RowsWritten != height) throw new InvalidDataException("Incomplete stream.");
            }
            actions["stream"] = (Action)Stream;
            actions["streamBytes"] = (Func<byte[]>)(() => { Stream(); return output; });
            actions["streamSchedule"] = (Func<string>)(() => JsonSerializer.Serialize(compiled.Explanation));
            actions["streamBudget"] = (Func<long>)(() => compiled.Workspace.BoundedBytes);
            if (plan is not null)
            {
                var rect = new ImageRect(width / 4, height / 4, width / 2, height / 2);
                var target = WorkingBuffer.Rent(rect.Width, rect.Height, view.Format);
                void Region()
                {
                    if (!plan.TryExecuteRegion(rows, rect, target.View, execute).Succeeded)
                        throw new InvalidDataException("Region refused.");
                }
                actions["regionSchedule"] = (Func<string>)(() => JsonSerializer.Serialize(
                    PhysicalRows.Bind(plan, width, height, view.Format, execute, rect).Segments
                        .Select(s => new { s.First, s.Count, s.Rows, s.Workers, s.Cost, s.PrefixPrices })));
                actions["region"] = (Action)Region;
                actions["regionBytes"] = (Func<byte[]>)(() => { Region(); return target.View.Span.ToArray(); });
                actions["dispose"] = (Action)(() => { target.Dispose(); image.Dispose(); });
            }
        }
        return actions;
    }

    // Serial attribution includes timers and cannot replace the independent whole-path measurements.
    private static string Profile(PixelView source, int width, int height, Resampler filter)
    {
        var readings = new List<double[]>();
        string hash = "";
        for (var repeat = 0; repeat < 4; repeat++)
        {
            var costs = new double[7];
            var total = Stopwatch.GetTimestamp();
            var stamp = total;
            var wx = WeightTable.Build(source.Width, width, filter);
            var wy = WeightTable.Build(source.Height, height, filter);
            costs[0] += Elapsed(stamp);
            stamp = Stopwatch.GetTimestamp();
            using var output = WorkingBuffer.Rent(width, height, source.Format);
            var row = FloatScratch.Rent(source.Width * 4);
            var result = FloatScratch.Rent(width * 4);
            var ringRows = Math.Min(source.Height, wy.Taps + 2);
            var ring = FloatScratch.Rent(width * 4 * ringRows);
            costs[1] += Elapsed(stamp);
            try
            {
                var filled = -1;
                for (var y = 0; y < height; y++)
                {
                    var first = Math.Clamp(wy.Starts[y], 0, source.Height - 1);
                    var last = Math.Clamp(wy.Starts[y] + wy.Taps - 1, 0, source.Height - 1);
                    for (var sy = Math.Max(first, filled + 1); sy <= last; sy++)
                    {
                        stamp = Stopwatch.GetTimestamp();
                        Pixels.ReadRowPremultiplied(source.Row(sy), source.Width, source.Format, row);
                        costs[2] += Elapsed(stamp);
                        stamp = Stopwatch.GetTimestamp();
                        Resample.HorizontalRow(row, source.Width, ring.AsSpan(sy % ringRows * width * 4, width * 4), width, wx, source.Format != WorkingFormat.Rgba32F);
                        costs[3] += Elapsed(stamp);
                        filled = sy;
                    }
                    stamp = Stopwatch.GetTimestamp();
                    Resample.VerticalRow(ring, ringRows, source.Height, width, y, wy, result, null, null);
                    costs[4] += Elapsed(stamp);
                    stamp = Stopwatch.GetTimestamp();
                    Pixels.WriteRowUnpremultiplied(result, width, source.Format, output.View.Row(y));
                    costs[5] += Elapsed(stamp);
                }
            }
            finally
            {
                FloatScratch.Return(row);
                FloatScratch.Return(result);
                FloatScratch.Return(ring);
            }
            costs[6] = Elapsed(total);
            hash = Convert.ToHexString(SHA256.HashData(output.View.Span));
            using var reference = Resample.Resize(source, width, height, filter, null);
            if (hash != Convert.ToHexString(SHA256.HashData(reference.View.Span)))
                throw new InvalidDataException("Attribution probe changed bytes.");
            if (repeat > 0) readings.Add(costs);
        }
        return JsonSerializer.Serialize(new { filter = filter.ToString(), sha256 = hash,
            stages = new[] { "weights", "rent", "conversion", "horizontal", "vertical", "pack", "serial-total" }
                .Select((stage, i) => new { stage, medianMs = readings.Select(r => r[i]).Order().ElementAt(1) }) });
    }

    private static double Elapsed(long timestamp) => Stopwatch.GetElapsedTime(timestamp).TotalMilliseconds;
}

internal sealed class Raster(PixelView view) : IRegionSource, IRowSource
{
    public int Width => view.Width;
    public int Height => view.Height;
    public WorkingFormat Format => view.Format;
    private int _row;
    internal void Reset() => _row = 0;
    public int ReadRows(Span<byte> destination, int stride, int maxRows)
    {
        var count = Math.Min(Height - _row, maxRows);
        for (var i = 0; i < count; i++) view.Row(_row++).CopyTo(destination[(i * stride)..]);
        return count;
    }
    public void ReadRegion(ImageRect region, PixelView destination)
    {
        for (var i = 0; i < region.Height; i++)
            view.Row(region.Y + i).Slice(region.X * 4, region.Width * 4).CopyTo(destination.Row(i));
    }
}

internal sealed class Sink(byte[] data, int rowBytes) : IRowSink
{
    private int _row;
    internal void Reset() => _row = 0;
    public void WriteRows(ReadOnlySpan<byte> rows, int stride, int count)
    {
        for (var i = 0; i < count; i++) rows.Slice(i * stride, rowBytes).CopyTo(data.AsSpan(_row++ * rowBytes));
    }
}

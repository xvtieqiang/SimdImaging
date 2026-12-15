using Sdcb.SimdCodecs.Abstractions;
using SimdImaging.Abstractions;
using SimdImaging.Processing;
using SimdImaging.Processing.Compilation;
using SimdImaging.Processing.Contracts;
using SimdImaging.Processing.Fusion;
using SimdImaging.Processing.Geometry;
using SimdImaging.Processing.Internal;

namespace SimdImaging.Tests;

public sealed class PhysicalPlanTests
{
    private static CompileOptions Frame(int w, int h, int degree = 1) => new()
    {
        SourceWidth = w, SourceHeight = h, SourceFormat = WorkingFormat.Rgba8,
        Execute = new ExecuteOptions { MaxDegreeOfParallelism = degree },
    };

    [Fact]
    public void PremultipliedFilters_RejectHiddenColourAndDescribeTheirActualAlpha()
    {
        using var input = WorkingBuffer.Rent(2, 1, WorkingFormat.Rgba8);
        new byte[] { 255, 0, 0, 0, 0, 0, 255, 255 }.CopyTo(input.View.Span);
        using var box = FilterOps.BoxBlur(input.View, 1);
        using var gaussian = FilterOps.GaussianBlur(input.View, 1);
        using var resize = Resample.Resize(input.View, 1, 1, Resampler.Bilinear, null);
        foreach (var sample in new[] { box, gaussian, resize })
        {
            sample.View.Row(0)[0].ShouldBe((byte)0);
            sample.View.Row(0)[2].ShouldBe((byte)255);
            sample.View.Row(0)[3].ShouldBeInRange((byte)1, (byte)254);
        }
        PlanOps.GaussianBlur(1).Contract.Semantics.Alpha.ShouldBe(AlphaPolicy.Premultiplied);
        PlanOps.BoxBlur(1).Contract.Semantics.Alpha.ShouldBe(AlphaPolicy.Premultiplied);
        PlanOps.BoxBlur(0).Contract.Semantics.Alpha.ShouldBe(AlphaPolicy.Preserve);
        GeometrySteps.Resize(1, 1, Resampler.Bilinear).PixelSemantics.Alpha.ShouldBe(AlphaPolicy.Premultiplied);
    }

    [Fact]
    public void GeometryResize_ChargesTheKernelBeforeAnyPixelRent()
    {
        var options = Frame(1920, 1080, 16);
        var recipe = new PipelineRecipeBuilder().Append(GeometrySteps.Resize(960, 540, Resampler.Bicubic)).Build();
        var compiled = PipelineCompiler.Compile(recipe, options);
        const long expected = 10_368_000 + 16 * 201_728;
        compiled.Workspace.BoundedBytes.ShouldBe(expected);
        Should.Throw<InvalidOperationException>(() => PipelineCompiler.Compile(recipe,
            options with { Execute = options.Execute with { MaxWorkingBytes = 11L << 20 } }));
        using var input = WorkingBuffer.Rent(1920, 1080, WorkingFormat.Rgba8);
        var pool = new SimdImaging.Processing.Fusion.CountingPool(ArrayPixelPool.Shared);
        var manager = new WorkspaceManager(expected - 1);
        Should.Throw<InvalidOperationException>(() => CompiledPlanExecutor.ExecuteFrame(compiled, input.View, pool,
            options.Execute with { Workspace = manager }));
        pool.Rents.ShouldBe(0);
        manager.OutstandingBytes.ShouldBe(0);
    }

    [Fact]
    public void TrailingResize_ReportsAndReservesTheSamePeakAsItsForwardChain()
    {
        using var image = TestImages.Gradient(129, 97, WorkingFormat.Rgba8);
        var input = image[0].Pixels.View;
        var plan = new ProcessingPlan().Add(PlanOps.GaussianBlur(1)).Add(PlanOps.BoxBlur(1))
            .Resize(67, 51, Resampler.Bicubic);
        var account = new WorkspaceManager();
        var options = new ExecuteOptions { Workspace = account, MaxDegreeOfParallelism = 2 };
        using var expected = plan.Execute(input);
        var sink = new Sink(expected.View);
        var result = plan.TryExecuteTo(new Rows(input), sink, options);
        result.Succeeded.ShouldBeTrue();
        result.RowsWritten.ShouldBe(51);
        result.Execution!.PredictedWorkingBytes.ShouldBe(account.PeakBytes);
        account.OutstandingBytes.ShouldBe(0);
        // A fresh request can be rebound to a smaller live set. A precompiled binding cannot.
        var smaller = new WorkspaceManager(account.PeakBytes - 1);
        var tight = plan.TryExecuteTo(new Rows(input), new Sink(expected.View), options with
            { MaxWorkingBytes = account.PeakBytes - 1, Workspace = smaller });
        tight.Succeeded.ShouldBeTrue();
        tight.RowsWritten.ShouldBe(51);
        tight.Execution!.PredictedWorkingBytes.ShouldBe(smaller.PeakBytes);
        smaller.PeakBytes.ShouldBeLessThan(account.PeakBytes);
        smaller.OutstandingBytes.ShouldBe(0);
        var untouched = new Rows(input);
        Should.Throw<InvalidOperationException>(() => plan.TryExecuteTo(untouched, new Sink(expected.View),
            options with { MaxWorkingBytes = 1 }));
        untouched.Position.ShouldBe(0);
        account.OutstandingBytes.ShouldBe(0);
    }

    [Fact]
    public void FoldedTables_BindOnceAndPreserveLogicalIndicesForObservers()
    {
        using var image = TestImages.Gradient(89, 97, WorkingFormat.Rgba8);
        var source = image[0].Pixels.View;
        var lut = Enumerable.Range(0, 1024).Select(i => (byte)(255 - (i & 255))).ToArray();
        var plan = new ProcessingPlan { BandRows = 7 }.AddPointLut("first", lut).AddPointLut("second", lut);
        var builder = new PipelineRecipeBuilder();
        foreach (var step in plan.Steps) builder.Append(step.Definition, step.Lut);
        var options = Frame(89, 97, 3) with { BandRows = 7 };
        var compiled = PipelineCompiler.Compile(builder.Build(), options);
        var run = compiled.Physical.Sections.Single().Run!;
        var bound = plan.Bind(89, 97, source.Format, options.Execute);
        bound.Steps.Count.ShouldBe(1);
        run.Steps.Count.ShouldBe(1);
        run.Estimate.ShouldBe(bound.Estimate);
        compiled.Workspace.BoundedBytes.ShouldBe(bound.Estimate.PeakBytes);
        var manager = new WorkspaceManager(compiled.Workspace.BoundedBytes);
        var execute = options.Execute with { Workspace = manager, Diagnostics = true };
        using var result = plan.ExecuteWithOptions(source, execute, out var report);
        plan.Bind(89, 97, source.Format, execute).ShouldBeSameAs(bound);
        result.View.Span.SequenceEqual(source.Span).ShouldBeTrue();
        report!.Segments.Single().StepCount.ShouldBe(2);
        report.BandCount.ShouldBe(run.BandCount);
        manager.OutstandingBytes.ShouldBe(0);
        var seen = new List<int>();
        using var observed = CompiledPlanExecutor.ExecuteFrame(compiled, source,
            options: new ExecuteOptions { MaxDegreeOfParallelism = 1 }, observe: (i, _, _) => seen.Add(i));
        seen.ShouldBe(new[] { 0, 1 });
        observed.View.Span.SequenceEqual(source.Span).ShouldBeTrue();
        compiled.Physical.Sections.Single().Run.ShouldBeSameAs(run);
        plan.Bind(89, 96, source.Format, execute).ShouldNotBeSameAs(bound);
        run.Binding.Height.ShouldBe(97);
        compiled.Sections.Single().Fused.ShouldBeFalse();
    }

    [Fact]
    public void FrameResize_RetainsTheOriginalAndReleasesTheIntermediateBeforeReporting()
    {
        using var image = TestImages.Gradient(129, 97, WorkingFormat.Rgba8);
        var source = image[0].Pixels.View;
        var options = Frame(129, 97, 2);
        var recipe = new PipelineRecipeBuilder().Append(PlanOps.Invert())
            .Append(GeometrySteps.Resize(67, 51, Resampler.Bicubic)).Build();
        var compiled = PipelineCompiler.Compile(recipe, options);
        var direct = new ProcessingPlan().Add(PlanOps.Invert()).Resize(67, 51, Resampler.Bicubic);
        var peak = MemoryEstimator.Estimate(source, direct, options.Execute).PeakBytes;
        peak.ShouldBe(compiled.Workspace.BoundedBytes);
        var manager = new WorkspaceManager(peak);
        var execute = options.Execute with { Workspace = manager, MaxWorkingBytes = peak, Diagnostics = true };
        var pool = new SimdImaging.Processing.Fusion.CountingPool(ArrayPixelPool.Shared);
        Should.Throw<InvalidOperationException>(() => direct.ExecuteWithOptions(source,
            execute with { MaxWorkingBytes = peak - 1 }, out _, pool));
        pool.Rents.ShouldBe(0);
        using var expected = CompiledPlanExecutor.ExecuteFrame(compiled, source, options: execute);
        using var actual = direct.ExecuteWithOptions(source, execute, out var report, pool);
        actual.View.Span.SequenceEqual(expected.View.Span).ShouldBeTrue();
        manager.PeakBytes.ShouldBe(peak);
        manager.OutstandingBytes.ShouldBe(0);
        report!.Execution!.PredictedWorkingBytes.ShouldBe(peak);
        report.Segments.Last().Name.ShouldBe("Resize");
        report.SegmentCount.ShouldBe(2);
        report.PoolReturnCount.ShouldBe(pool.Returns);
        report.PoolRentCount.ShouldBe(pool.Rents);
    }

    [Fact]
    public void Stream_ReservesAllLiveStagesAndTransferOnceEvenWhenTheSinkFails()
    {
        using var image = TestImages.Gradient(129, 97, WorkingFormat.Rgba8);
        var source = new Rows(image[0].Pixels.View);
        var options = Frame(129, 97, 2) with
        {
            Source = SourceCapabilities.ForwardOnly, Sink = SinkCapabilities.RowWritable,
        };
        var recipe = new PipelineRecipeBuilder().Append(PlanOps.GaussianBlur(1))
            .Append(GeometrySteps.Resize(67, 51, Resampler.Bicubic)).Append(PlanOps.BoxBlur(1)).Build();
        var compiled = PipelineCompiler.Compile(recipe, options);
        var peak = compiled.Workspace.BoundedBytes;
        var pool = new SimdImaging.Processing.Fusion.CountingPool(ArrayPixelPool.Shared);
        var shortAccount = new WorkspaceManager(peak - 1);
        Should.Throw<InvalidOperationException>(() => CompiledPlanExecutor.CreateStreamChain(compiled, source,
            options.Execute with { Workspace = shortAccount }, pool));
        source.Position.ShouldBe(0);
        pool.Rents.ShouldBe(0);
        shortAccount.OutstandingBytes.ShouldBe(0);
        var manager = new WorkspaceManager(peak);
        var execute = options.Execute with { Workspace = manager, MaxWorkingBytes = peak };
        var chain = CompiledPlanExecutor.CreateStreamChain(compiled, source, execute, pool);
        using ((IDisposable)chain)
        {
            manager.OutstandingBytes.ShouldBe(peak);
            Should.Throw<IOException>(() => Pipeline.Copy(chain, new FailingSink(), default, execute));
        }
        manager.PeakBytes.ShouldBe(peak);
        manager.OutstandingBytes.ShouldBe(0);
        pool.OutstandingBytes.ShouldBe(0);
    }

    [Fact]
    public void Region_BorrowsTheDestinationAndClampsOnlyAtImageEdges()
    {
        using var image = TestImages.Gradient(211, 103, WorkingFormat.Rgba8);
        var input = image[0].Pixels.View;
        var source = new Rectangles(input);
        var target = new ImageRect(72, 27, 139, 73);
        var recipe = new PipelineRecipeBuilder().Append(PlanOps.GaussianBlur(1)).Append(PlanOps.BoxBlur(2)).Build();
        var options = Frame(211, 103, 2) with { Source = SourceCapabilities.RandomRegion, Region = target, BandRows = 9 };
        var compiled = PipelineCompiler.Compile(recipe, options);
        var rows = compiled.Physical.Region!;
        rows.SourceWindow.X.ShouldBeLessThan(target.X);
        rows.SourceWindow.Width.ShouldBe(211 - rows.SourceWindow.X);
        compiled.Workspace.BoundedBytes.ShouldBe(rows.Bytes + 4L * target.Width * target.Height);
        using var reference = compiled.WholePlan.ExecuteWithOptions(input,
            new ExecuteOptions { AllowFusion = false, MaxDegreeOfParallelism = 1 }, out _);
        using var destination = WorkingBuffer.Rent(target.Width, target.Height, source.Format);
        var account = new WorkspaceManager(rows.Bytes);
        var execute = options.Execute with { Workspace = account, MaxWorkingBytes = rows.Bytes };
        Should.Throw<InvalidOperationException>(() => CompiledPlanExecutor.ExecuteRegion(compiled, source, target,
            destination.View, execute with { MaxWorkingBytes = rows.Bytes - 1 }));
        source.Reads.ShouldBe(0);
        var result = CompiledPlanExecutor.ExecuteRegion(compiled, source, target, destination.View, execute);
        result.WorkerCount.ShouldBe(rows.Layout.Owners);
        result.BandCount.ShouldBe(1 + (target.Height - 1) / rows.Layout.BlockRows);
        for (var y = 0; y < target.Height; y++)
            destination.View.Row(y).SequenceEqual(reference.View.Row(y + target.Y).Slice(4 * target.X, 4 * target.Width)).ShouldBeTrue();
        account.PeakBytes.ShouldBe(rows.Bytes);
        account.OutstandingBytes.ShouldBe(0);
    }

    [Fact]
    public void Tile_NarrowEdgeReusesThePlannedSourceWindow()
    {
        using var image = TestImages.Gradient(127, 35, WorkingFormat.Rgba8);
        var input = image[0].Pixels.View;
        var source = new Rectangles(input);
        using var destination = WorkingBuffer.Rent(127, 35, input.Format);
        var recipe = new PipelineRecipeBuilder().Append(PlanOps.Invert()).Build();
        var options = Frame(127, 35) with
        {
            Source = SourceCapabilities.RandomRegion, Sink = SinkCapabilities.RandomRegionWrite,
            TileRequested = true, TileWidth = 64, TileHeight = 18, BandRows = 8,
        };
        var compiled = PipelineCompiler.Compile(recipe, options);
        var manager = new WorkspaceManager(compiled.Workspace.BoundedBytes);
        var pool = new SimdImaging.Processing.Fusion.CountingPool(ArrayPixelPool.Shared);
        CompiledPlanExecutor.ExecuteTiles(compiled, source, new Rectangles(destination.View), 64, 18,
            options.Execute with { Workspace = manager }, pool);
        using var expected = compiled.WholePlan.Execute(input);
        destination.View.Span.SequenceEqual(expected.View.Span).ShouldBeTrue();
        pool.Rents.ShouldBe(8, "four tiles each rent one destination and one shared owner slab");
        pool.PeakBytes.ShouldBeLessThanOrEqualTo(compiled.Workspace.BoundedBytes);
        pool.OutstandingBytes.ShouldBe(0);
        manager.OutstandingBytes.ShouldBe(0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void BufferedTileEntry_AdmitsItsFullPeakBeforeReadingOrRenting(bool fallback)
    {
        using var image = TestImages.Gradient(87, 53, WorkingFormat.Rgba8);
        var source = new Rectangles(image[0].Pixels.View);
        var plan = new ProcessingPlan().Add(fallback ? PlanOps.Equalize() : PlanOps.Invert());
        var options = new ExecuteOptions { MaxDegreeOfParallelism = 2 };
        using var actual = Image.ProcessTiles(source, plan, 32, 24, options, null, out var report);
        var bytes = report.PredictedWorkingBytes;
        report.SelectedMode.ShouldBe(fallback ? ExecutionMode.Materialized : ExecutionMode.Tiled);
        var manager = new WorkspaceManager(bytes);
        using var exact = Image.ProcessTiles(source, plan, 32, 24, options with
            { MaxWorkingBytes = bytes, Workspace = manager }, null, out _);
        exact.View.Span.SequenceEqual(actual.View.Span).ShouldBeTrue();
        manager.PeakBytes.ShouldBe(bytes);
        manager.OutstandingBytes.ShouldBe(0);
        var before = source.Reads;
        var pool = new SimdImaging.Processing.Fusion.CountingPool(ArrayPixelPool.Shared);
        Should.Throw<InvalidOperationException>(() => Image.ProcessTiles(source, plan, 32, 24,
            options with { Workspace = new WorkspaceManager(bytes - 1) }, pool, out _));
        source.Reads.ShouldBe(before);
        pool.Rents.ShouldBe(0);
    }

    [Fact]
    public void BandDispatch_HasOneNonEmptyRangePerDeclaredWorker()
    {
        var visits = new int[33];
        var ranges = new System.Collections.Concurrent.ConcurrentBag<int>();
        RowParallel.ForBands(33, (first, last) =>
        {
            ranges.Add(last - first);
            for (var i = first; i < last; i++) Interlocked.Increment(ref visits[i]);
        }, 16, default);
        visits.ShouldAllBe(value => value == 1);
        ranges.Count.ShouldBe(RowParallel.LastWorkerCount);
        ranges.Count.ShouldBe(16);
        ranges.Min().ShouldBe(2);
        ranges.Max().ShouldBe(3);
    }

    [Fact]
    public void ResizeOnlyStream_ReportsTheBatchesItActuallyProduced()
    {
        using var image = TestImages.Gradient(37, 67, WorkingFormat.Rgba8);
        var input = image[0].Pixels.View;
        var plan = new ProcessingPlan().Resize(23, 137, Resampler.Bicubic);
        using var expected = plan.Execute(input);
        var stream = plan.TryExecuteTo(new Rows(input), new Sink(expected.View));
        stream.RowsWritten.ShouldBe(137);
        stream.BandCount.ShouldBe(3);
    }

    [Theory]
    [InlineData(WorkingFormat.Rgba8, AlphaPolicy.Preserve)]
    [InlineData(WorkingFormat.Rgba16, AlphaPolicy.Premultiplied)]
    public void BoundNearest_DescribesTheChosenSamplingKernel(WorkingFormat format, AlphaPolicy alpha)
    {
        var recipe = new PipelineRecipeBuilder().Append(GeometrySteps.Resize(32, 24, Resampler.Nearest))
            .Append(PlanOps.Invert()).Build();
        var options = Frame(64, 48) with { SourceFormat = format };
        foreach (var sink in new[] { SinkCapabilities.None, SinkCapabilities.RowWritable })
        {
            var compiled = PipelineCompiler.Compile(recipe, options with { Sink = sink });
            compiled.StepInfo[0].Requirements.Semantics.Alpha.ShouldBe(alpha);
            compiled.StepInfo[1].Index.ShouldBe(1);
        }
    }

    [Fact]
    public void DisablingFusion_RebindsForwardStagesWithoutMutatingTheCompiledPlan()
    {
        var options = Frame(151, 83, 2) with { Sink = SinkCapabilities.RowWritable, Source = SourceCapabilities.ForwardOnly };
        var recipe = new PipelineRecipeBuilder().Append(PlanOps.GaussianBlur(1)).Append(PlanOps.BoxBlur(1)).Build();
        var fused = PipelineCompiler.Compile(recipe, options);
        var split = options.Execute with { AllowFusion = false };
        var expected = PipelineCompiler.Compile(recipe, options with { Execute = split });
        using var image = TestImages.Gradient(151, 83, WorkingFormat.Rgba8);
        var manager = new WorkspaceManager(expected.Workspace.BoundedBytes);
        using (var chain = (IDisposable)CompiledPlanExecutor.CreateStreamChain(fused, new Rows(image[0].Pixels.View),
            split with { Workspace = manager }))
        {
            manager.OutstandingBytes.ShouldBe(expected.Workspace.BoundedBytes);
            fused.Physical.Sections.Count.ShouldBe(1);
            expected.Physical.Sections.Count.ShouldBe(2);
        }
        manager.OutstandingBytes.ShouldBe(0);
    }

    private sealed class Rectangles(PixelView image) : IRegionSource, IRegionSink
    {
        public int Width => image.Width;
        public int Height => image.Height;
        public WorkingFormat Format => image.Format;
        internal int Reads { get; private set; }
        public void ReadRegion(ImageRect region, PixelView destination)
        {
            Reads++;
            for (var y = 0; y < region.Height; y++)
                image.Row(region.Y + y).Slice(4 * region.X, 4 * region.Width).CopyTo(destination.Row(y));
        }
        public void WriteRegion(ImageRect region, PixelView source)
        {
            for (var y = 0; y < region.Height; y++) source.Row(y).CopyTo(image.Row(region.Y + y)[(4 * region.X)..]);
        }
    }

    private sealed class FailingSink : IRowSink
    {
        public void WriteRows(ReadOnlySpan<byte> rows, int stride, int count) => throw new IOException();
    }

    private sealed class Rows(PixelView source) : IRowSource
    {
        public int Width => source.Width;
        public int Height => source.Height;
        public WorkingFormat Format => source.Format;
        public int Position { get; private set; }
        public int ReadRows(Span<byte> destination, int stride, int maxRows)
        {
            if (Position == Height || maxRows == 0) return 0;
            source.Row(Position++).CopyTo(destination);
            return 1;
        }
    }

    private sealed class Sink(PixelView reference) : IRowSink
    {
        private int _row;
        public void WriteRows(ReadOnlySpan<byte> rows, int stride, int count)
        {
            for (var y = 0; y < count; y++)
                rows.Slice(y * stride, reference.RowBytes).SequenceEqual(reference.Row(_row++)).ShouldBeTrue();
        }
    }
}

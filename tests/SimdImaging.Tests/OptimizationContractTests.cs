using System.Collections.Concurrent;
using System.Buffers;
using System.Reflection;
using SimdImaging.Processing;
using SimdImaging.Processing.Compilation;
using SimdImaging.Processing.Geometry;
using SimdImaging.Processing.Internal;

namespace SimdImaging.Tests;

[Collection(MemoryBudgetCollection.Name)]
public sealed class OptimizationContractTests : IDisposable
{
    public OptimizationContractTests() => MemoryBudget.ResetForTests();
    public void Dispose() => MemoryBudget.ResetForTests();

    [Theory]
    [InlineData(WorkingFormat.Rgba8)]
    [InlineData(WorkingFormat.Rgba16)]
    public void NativeDownscale_KeepsThePlaneAndFitsItsScratch(WorkingFormat working)
    {
        const int width = 3840, height = 2160;
        var format = working == WorkingFormat.Rgba8
            ? PixelFormatDescriptor.Gray8
            : new PixelFormatDescriptor(ColorModel.Gray, ComponentOrder.Gray, SampleType.UInt16, 16, 16);
        var descriptor = new ImageDescriptor(width, height, ImageLayout.Packed, format,
            [new PlaneDescriptor(PlaneRole.Color, format, width, height)], MediaColorInfo.AssumedSrgb);
        using var surface = PixelSurface.Create(descriptor,
            PixelLease.Own(ArrayPixelPool.Shared.Rent(width * height * format.BytesPerComponent)));
        surface.WritableBytes.Fill(80);
        using var image = Image.FromSurface(surface, new SurfaceImportOptions
        {
            Representation = ImageRepresentation.Native, Format = working,
        });

        var plan = new ProcessingPlan().Resize(width / 2, height / 2, Resampler.Bicubic);
        var ringBytes = (long)Math.Min(height, WeightTable.Build(height, height / 2, Resampler.Bicubic).Taps)
            * (width / 2) * sizeof(float);
        var planeBytes = (long)width * height * format.BytesPerComponent;
        var expectedPeak = planeBytes + planeBytes / 4 + ringBytes;
        var workspace = new WorkspaceManager(expectedPeak);
        FloatScratch.Trim();
        FloatScratch.ResetPeak();
        using var resized = image.ApplyWithOptions(plan, new ExecuteOptions
        {
            MaxWorkingBytes = expectedPeak,
            Workspace = workspace,
        });

        resized.Representation.ShouldBe(ImageRepresentation.Native);
        resized.Surface!.Planes[0].Span.ToArray().ShouldAllBe(value => value == 80);
        FloatScratch.PeakLiveBytes.ShouldBe(ringBytes);
        FloatScratch.LiveBytes.ShouldBe(0);
        workspace.PeakBytes.ShouldBe(expectedPeak);
        workspace.OutstandingBytes.ShouldBe(0);
    }

    [Fact]
    public void ZeroCacheBudgets_RetainNothingButStillServeRequests()
    {
        MemoryBudget.SetLimits(scratchRetainedBytes: 0, weightCacheBytes: 0);
        var buffer = FloatScratch.Rent(1024);
        FloatScratch.Return(buffer);
        var weights = WeightTable.Build(1920, 960, Resampler.Bicubic);

        weights.Weights.Length.ShouldBeGreaterThan(0);
        MemoryBudget.Snapshot().Scratch.RetainedBytes.ShouldBe(0);
        MemoryBudget.Snapshot().WeightCache.Bytes.ShouldBe(0);
    }

    [Fact]
    public void AnOversizedWeightTable_IsUsedWithoutBeingRetained()
    {
        MemoryBudget.SetLimits(weightCacheBytes: 16);
        var first = WeightTable.Build(320, 160, Resampler.Lanczos3);
        var second = WeightTable.Build(320, 160, Resampler.Lanczos3);
        first.Weights.ShouldBe(second.Weights);
        MemoryBudget.Snapshot().WeightCache.Bytes.ShouldBeLessThanOrEqualTo(16);
    }

    [Fact]
    public void InvalidLimitChanges_LeaveEveryExistingLimitIntact()
    {
        var before = MemoryBudget.Snapshot();
        Should.Throw<ArgumentException>(() => MemoryBudget.SetLimits(
            scratchRetainedBytes: 1024, scratchBufferBytes: 2048));
        MemoryBudget.Snapshot().Scratch.RetainedBytesLimit.ShouldBe(before.Scratch.RetainedBytesLimit);
        Should.Throw<ArgumentOutOfRangeException>(() => MemoryBudget.SetLimits(
            scratchRetainedBytes: 1024, weightCacheEntries: 0));
        MemoryBudget.Snapshot().Scratch.RetainedBytesLimit.ShouldBe(before.Scratch.RetainedBytesLimit);
        Should.Throw<ArgumentOutOfRangeException>(() => MemoryBudget.SetLimits(
            weightCacheBytes: 0, pixelPoolRetainedBytes: -1));
        MemoryBudget.Snapshot().WeightCache.BudgetBytes.ShouldBe(before.WeightCache.BudgetBytes);
        MemoryBudget.Snapshot().PixelPoolRetainedBytesLimit.ShouldBe(before.PixelPoolRetainedBytesLimit);
    }

    [Fact]
    public void SharedPixelRetention_IsConfiguredAndReportedByMemoryBudget()
    {
        using (ArrayPixelPool.Shared.Rent(5 << 20)) { }
        MemoryBudget.SetLimits(pixelPoolRetainedBytes: 0);
        MemoryBudget.Snapshot().PixelPoolRetainedBytes.ShouldBe(0);
        MemoryBudget.Snapshot().PixelPoolRetainedBytesLimit.ShouldBe(0);
        using (ArrayPixelPool.Shared.Rent(5 << 20)) { }
        MemoryBudget.Snapshot().PixelPoolRetainedBytes.ShouldBe(0);
    }

    [Fact]
    public void ScratchLimits_AreLocalToTheThreadThatOwnsTheBuffers()
    {
        var before = MemoryBudget.Snapshot().Scratch.RetainedBytesLimit;
        var thread = new Thread(() => MemoryBudget.SetLimits(scratchRetainedBytes: 0));
        thread.Start();
        thread.Join();
        MemoryBudget.Snapshot().Scratch.RetainedBytesLimit.ShouldBe(before);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void Batch_AssignsOneSharedParallelBudgetToItsFrames(int imageDegree)
    {
        using var source = Image.Create(640, 480, WorkingFormat.Rgba8);
        var workers = new ConcurrentBag<int>();
        var op = ImageOp.AdHoc("degree-probe", OpCategory.Global, 0, 0,
            (from, to, _, _) =>
            {
                RowParallel.For(from.Width, from.Height, (start, end) =>
                {
                    for (var y = start; y < end; y++)
                        from.Row(y).CopyTo(to.Row(y));
                });
                workers.Add(RowParallel.LastWorkerCount);
            }, (_, _, _, _) => 0L, needsWholeSource: true);
        using var batch = ImageBatch.Create(source, source);
        var recipe = (PipelineRecipeBuilder)typeof(ImageBatch)
            .GetField("_recipe", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(batch)!;
        recipe.Append(op);
        var result = batch.Run(new BatchOptions { MaxDegreeOfParallelism = imageDegree });
        try
        {
            result.Failures.ShouldBeEmpty();
            var outer = Math.Min(imageDegree, Math.Min(2, RowParallel.Degree));
            workers.ShouldAllBe(count => count <= Math.Max(1, RowParallel.Degree / outer));
        }
        finally
        {
            foreach (var image in result.Images) image.Dispose();
        }
    }

    [Fact]
    public void GlobalStep_TransfersOneOwnedOutputAndObservesThatSameBuffer()
    {
        using var source = Image.Create(128, 96, WorkingFormat.Rgba8);
        source.WritablePixels.Fill(80);
        var pool = new SimdImaging.Processing.Fusion.CountingPool(ArrayPixelPool.Shared);
        var plan = new ProcessingPlan().Add(PlanOps.Pixelate(4));
        var observed = false;
        using var result = plan.Execute(source[0].Pixels.View, pool, (_, _, view) =>
        {
            observed = true;
            pool.Rents.ShouldBe(1);
            view.Span.SequenceEqual(source.WritablePixels).ShouldBeTrue();
        });
        observed.ShouldBeTrue();
        pool.Rents.ShouldBe(1);
        var estimate = MemoryEstimator.Estimate(source[0].Pixels.View, plan, new ExecuteOptions());
        estimate.PeakBytes.ShouldBe(2L * source.WritablePixels.Length);
        pool.PeakBytes.ShouldBe(source.WritablePixels.Length);
    }

    [Fact]
    public void NativeSurfaceChain_ChargesTheSourceKeptAliveAcrossSteps()
    {
        const int width = 64, height = 48;
        var format = PixelFormatDescriptor.Gray8;
        var descriptor = new ImageDescriptor(width, height, ImageLayout.Packed, format,
            [new PlaneDescriptor(PlaneRole.Color, format, width, height)], MediaColorInfo.AssumedSrgb);
        using var surface = PixelSurface.Create(descriptor, PixelLease.Borrow(new byte[width * height]));
        using var image = Image.FromSurface(surface, new SurfaceImportOptions
        {
            Representation = ImageRepresentation.Native,
        });
        var recipe = new PipelineRecipeBuilder()
            .Append(GeometrySteps.FlipHorizontal())
            .Append(GeometrySteps.FlipVertical()).Build();
        var compiled = PipelineCompiler.Compile(recipe, new CompileOptions
        {
            SourceWidth = width, SourceHeight = height, SourceFormat = WorkingFormat.Rgba8,
            SourceSurface = descriptor,
        });
        var expectedPeak = 3L * width * height;
        compiled.Workspace.BoundedBytes.ShouldBe(expectedPeak);
        var workspace = new WorkspaceManager(expectedPeak);
        using var result = image.ExecuteCompiledImage(compiled,
            new ExecuteOptions { MaxWorkingBytes = expectedPeak, Workspace = workspace }, null);
        result.Representation.ShouldBe(ImageRepresentation.Native);
        workspace.PeakBytes.ShouldBe(expectedPeak);
        workspace.OutstandingBytes.ShouldBe(0);
    }

    [Fact]
    public void NativeCropImportAndResize_ReserveTheOriginalUntilTheLastSection()
    {
        const int width = 64, height = 48;
        var gray = PixelFormatDescriptor.Gray8;
        var descriptor = new ImageDescriptor(width, height, ImageLayout.Packed, gray,
            [new PlaneDescriptor(PlaneRole.Color, gray, width, height)], MediaColorInfo.AssumedSrgb);
        using var surface = PixelSurface.Create(descriptor, PixelLease.Borrow(new byte[width * height]));
        using var image = Image.FromSurface(surface, new SurfaceImportOptions { Representation = ImageRepresentation.Native });
        var recipe = new PipelineRecipeBuilder().Append(GeometrySteps.Crop(new ImageRect(2, 4, 40, 32)))
            .Append(PlanOps.Invert()).Append(GeometrySteps.Resize(20, 16, Resampler.Bicubic)).Build();
        var compiled = PipelineCompiler.Compile(recipe, new CompileOptions
        {
            SourceWidth = width, SourceHeight = height, SourceFormat = image.Format, SourceSurface = descriptor,
        });
        compiled.Physical.SourceWidth.ShouldBe(40);
        compiled.Physical.SourceHeight.ShouldBe(32);
        var expected = width * height + 40L * 32 * image.Format.BytesPerPixel()
            + compiled.Physical.Sections.Last().FrameResize!.Value.PeakBytes;
        compiled.Workspace.BoundedBytes.ShouldBe(expected);
        var pool = new SimdImaging.Processing.Fusion.CountingPool(ArrayPixelPool.Shared);
        Should.Throw<InvalidOperationException>(() => image.ExecuteCompiledImage(compiled,
            new ExecuteOptions { Workspace = new WorkspaceManager(expected - 1) }, pool));
        pool.Rents.ShouldBe(0);
        var account = new WorkspaceManager(expected);
        using var result = image.ExecuteCompiledImage(compiled, new ExecuteOptions { Workspace = account }, pool);
        result.Width.ShouldBe(20);
        image.Representation.ShouldBe(ImageRepresentation.Native);
        account.PeakBytes.ShouldBe(expected);
        account.OutstandingBytes.ShouldBe(0);
    }

    [Fact]
    public void BatchCancellation_ReleasesOutputsCompletedBeforeTheCancel()
    {
        using var source = Image.Create(32, 24, WorkingFormat.Rgba8);
        using var cancellation = new CancellationTokenSource();
        var pool = new CancelOnRentPool(cancellation);
        using var batch = ImageBatch.Create([source, source, source, source], pool);
        batch.Pixelate(4);
        var workspace = new WorkspaceManager();

        Should.Throw<OperationCanceledException>(() => batch.Run(new BatchOptions
        {
            MaxDegreeOfParallelism = 1, Workspace = workspace, CancellationToken = cancellation.Token,
        }));

        pool.Counted.Rents.ShouldBeGreaterThanOrEqualTo(2);
        pool.Counted.Returns.ShouldBe(pool.Counted.Rents);
        pool.Counted.OutstandingBytes.ShouldBe(0);
        workspace.OutstandingBytes.ShouldBe(0);
    }

    private sealed class CancelOnRentPool(CancellationTokenSource cancellation) : IPixelPool
    {
        internal readonly SimdImaging.Processing.Fusion.CountingPool Counted = new(ArrayPixelPool.Shared);

        public IMemoryOwner<byte> Rent(int length)
        {
            var owner = Counted.Rent(length);
            if (Counted.Rents == 3) cancellation.Cancel();
            return owner;
        }
    }
}

using SimdImaging.Abstractions;
using SimdImaging.Processing;
using SimdImaging.Processing.Compilation;
using SimdImaging.Processing.Fusion;
using SimdImaging.Processing.Geometry;

namespace SimdImaging.Tests;

public sealed class PhysicalOptimizationTests
{
    private static readonly ExecuteOptions Parallel = new() { MaxDegreeOfParallelism = 5 };

    [Fact]
    public void DistinctKernelRatesChangeTeamSelectionWithoutChangingVisitCounts()
    {
        var serial = new KernelRates(2, 4, 6, 7, 8, 1, 2, 4, 8, 16);
        var parallel = new KernelRates(1, 2, 7, 5, 4, 0.5, 1, 2, 4, 8);
        var rates = new ScheduleMachine(2, [new(1, 1, 1, 0, serial), new(4, 0.5, 0.75, 100, parallel)]);
        const int visits = 4096;
        rates.BestTeam(new KernelWork(Uniform: visits), 4).ShouldBe(4);
        rates.BestTeam(new KernelWork(Indexed: visits), 4).ShouldBe(1);
        rates.Price(new KernelWork(Single: 16), 0, 6 << 20, 1, 1).ShouldBe(new SchedulePrice(128, 3 * (6 << 18)));
        var layout = ResizeLayout.Bind(3069, 2653, WorkingFormat.Rgba8, 1534, 1326, Resampler.Bicubic);
        layout.Horizontal.Visits.ShouldBe(1534 * 9);
        layout.Vertical.Visits.ShouldBe(1534 * 9);
        layout.Horizontal.Uniform.ShouldBe(0);
        // Pair-broadcast coefficients require two RGBA pixels in a 256-bit vector. The 128-bit
        // kernel uses independent indexed phases; the scalar tier keeps every visit in Single.
        if (System.Runtime.Intrinsics.Vector256.IsHardwareAccelerated)
        {
            layout.Horizontal.Paired.ShouldBeGreaterThan(0);
            layout.Horizontal.Indexed.ShouldBe(0);
        }
        else
        {
            layout.Horizontal.Paired.ShouldBe(0);
            if (System.Runtime.Intrinsics.Vector128.IsHardwareAccelerated)
                layout.Horizontal.Indexed.ShouldBeGreaterThan(0);
            else
            {
                layout.Horizontal.Indexed.ShouldBe(0);
                layout.Horizontal.Single.ShouldBe(layout.Horizontal.Visits);
            }
        }
        var legacy = new ScheduleMachine(2, rates.Teams!.Select(t => t with { Kernels = null }).ToArray());
        legacy.Price(layout.Horizontal, 0, 0, 4, 1).ShouldBe(legacy.Price(layout.Horizontal.Visits, 0, 0, 4, 1));
    }

    [Fact]
    public void KernelProfile_RoundTripsAllMeasuredTeamsAndRejectsMissingPrices()
    {
        var kernels = new KernelRates(2, 3, 4, 4.5, 5, 0.25, 0.5, 1, 2, 4);
        var teams = new List<TeamCost>();
        for (var p = 1; ; p = Math.Min(2 * p, Environment.ProcessorCount))
        {
            teams.Add(new TeamCost(p, 1, 1, p == 1 ? 0 : 100, kernels));
            if (p == Environment.ProcessorCount) break;
        }
        var text = new ScheduleMachine(2.5, teams.ToArray()).Encode()!;
        var parsed = ScheduleMachine.Parse(text);
        parsed.Encode().ShouldBe(text);
        parsed.Teams!.SequenceEqual(teams).ShouldBeTrue();
        var last = text.LastIndexOf(':');
        Should.Throw<InvalidOperationException>(() => ScheduleMachine.Parse(text[..last]));
        Should.Throw<InvalidOperationException>(() => ScheduleMachine.Parse(text[..last] + ":0"));
        Should.Throw<InvalidOperationException>(() => ScheduleMachine.Parse(text[..last] + ":NaN"));
    }

    [Fact]
    public void CodecExposureUsesEachRasterOnceAndNeverChangesEngineAdmission()
    {
        CodecFootprint.Bind(31, 29, WorkingFormat.Rgba8, true).ShouldBe(default);
        var codec = CodecFootprint.Bind(31, 29, WorkingFormat.Rgba16, false, 17, 11, false);
        codec.Decode.ShouldBe(31L * 29 * 8);
        codec.Encode.ShouldBe(17L * 11 * 8);
        codec.Describe(199).ShouldContain($"{199 + codec.Decode + codec.Encode} B");
    }

    [Fact]
    public void SingleSeparableStep_UsesOwnersWithoutBulkWindowsWhenColumnsExposeMoreWork()
    {
        var options = new ExecuteOptions { MaxDegreeOfParallelism = 16, Diagnostics = true };
        var plan = new ProcessingPlan().Add(PlanOps.GaussianBlur(3));
        using var input = WorkingBuffer.Rent(641, 359, WorkingFormat.Rgba8);
        new Random(9247).NextBytes(input.View.Span);
        using var expected = FilterOps.GaussianBlur(input.View, 3);
        var run = plan.Bind(641, 359, input.Format, options);
        var segment = run.Segments[0];
        segment.Layout.Owners.ShouldBe(10);
        segment.Layout.WindowBytes.ShouldBe(0);
        segment.Layout.ScratchBytes.ShouldBe(run.Estimate.OperatorScratchPeakBytes);
        using var result = plan.ExecuteWithOptions(input.View, options, out var report);
        result.View.Span.SequenceEqual(expected.View.Span).ShouldBeTrue();
        report!.WorkerCount.ShouldBe(segment.Workers);
        report.BandCount.ShouldBe(segment.Bands);
        report.Segments.Single().Fused.ShouldBeFalse();
        plan.Bind(641, 359, input.Format, options with { MaxDegreeOfParallelism = 1 }).Segments[0].Bands.ShouldBe(1);
        plan.Bind(27, 1500, input.Format, options).Segments[0].Layout.Owners.ShouldBe(0);
        var pool = new SimdImaging.Processing.Fusion.CountingPool(ArrayPixelPool.Shared);
        Should.Throw<InvalidOperationException>(() => plan.ExecuteWithOptions(input.View, options, pool,
            (_, _, _) => throw new InvalidOperationException("Observer failed.")));
        pool.Rents.ShouldBe(pool.Returns);
        var fixedRows = new ProcessingPlan { BandRows = 85 }.Add(PlanOps.GaussianBlur(3));
        var explicitBand = fixedRows.Bind(641, 359, input.Format, options).Segments[0];
        explicitBand.Rows.ShouldBe(85);
        explicitBand.Bands.ShouldBe(5);
    }

    [Fact]
    public void RingStride_DoesNotAliasEveryLargePowerOfTwoRowAndBoundsCroppedOwners()
    {
        var previous = 0L;
        for (var width = 1; width <= 1025; width++)
        {
            var bytes = FilterOps.SeparableRingBytes(width, 100, 9);
            bytes.ShouldBeGreaterThanOrEqualTo(previous);
            bytes.ShouldBeGreaterThanOrEqualTo(19L * width * 16);
            if (width % 128 == 0) (bytes / 19 % 2048).ShouldNotBe(0L);
            previous = bytes;
        }
    }

    [Fact]
    public void ByteTables_ComposeAroundChannelMixingAndKeepEveryLogicalIndex()
    {
        using var input = WorkingBuffer.Rent(521, 35, WorkingFormat.Rgba8);
        new Random(384).NextBytes(input.View.Span);
        var lut = Enumerable.Range(0, 1024).Select(i => (byte)((i * 41 + (i >> 8) * 9) & 255)).ToArray();
        var plan = new ProcessingPlan { BandRows = 3 }.Add(PlanOps.Brightness(0.12f)).AddPointLut("map", lut)
            .Add(PlanOps.Posterize(11)).Add(PlanOps.ColorMatrix([0f, 1f, 0f, 0f, 0f, 0f, 1f, 0f, 1f, 0f, 0f, 0f]))
            .Add(PlanOps.Gamma(0.8f)).Add(PlanOps.Invert()).Add(PlanOps.Contrast(1.1f));
        CompareAll(plan, input.View);
        var run = plan.Bind(521, 35, WorkingFormat.Rgba8, Parallel);
        run.FirstOriginal.ShouldBe(new[] { 0, 3, 4 });
        run.OriginalCount.ShouldBe(new[] { 3, 1, 3 });
        var rows = PhysicalRows.Bind(plan, 521, 35, WorkingFormat.Rgba8, Parallel);
        rows.OriginalCount.ShouldBe(run.OriginalCount);
        var pair = new ProcessingPlan().Add(PlanOps.Invert()).Add(PlanOps.Contrast(1.5f));
        foreach (var format in new[] { WorkingFormat.Rgba16, WorkingFormat.Rgba32F })
            pair.Bind(521, 35, format, Parallel).Steps.Count.ShouldBe(2);
        pair.Bind(521, 35, WorkingFormat.Rgba8, Parallel with { AllowFusion = false }).Steps.Count.ShouldBe(2);
        CompareAll(pair, input.View);
    }

    [Theory]
    [InlineData(WorkingFormat.Rgba8, 1031, 77, 5)]
    [InlineData(WorkingFormat.Rgba16, 391, 45, 1)]
    [InlineData(WorkingFormat.Rgba32F, 347, 38, 4)]
    [InlineData(WorkingFormat.Rgba8, 7, 3, 1)]
    public void CroppedRings_MatchSerialAtRealEdgesAndBetweenOwners(WorkingFormat format, int width, int height, int block)
    {
        using var image = TestImages.Gradient(width, height, format);
        var source = image[0].Pixels.View;
        if (format != WorkingFormat.Rgba32F) new Random(845).NextBytes(source.Span);
        var chain = new ProcessingPlan { BandRows = block }.Add(PlanOps.GaussianBlur(3)).Add(PlanOps.BoxBlur(3));
        CompareAll(chain, source);
        var layout = PhysicalRows.Bind(chain, width, height, format, Parallel).Layout;
        layout.WorkspaceRows.ShouldBeLessThanOrEqualTo(Math.Min(height, block + 24) + 1);
        var mixed = new ProcessingPlan { BandRows = block }.Add(PlanOps.Invert()).Add(PlanOps.GaussianBlur(1))
            .Add(PlanOps.Grayscale()).Add(PlanOps.BoxBlur(2)).Add(PlanOps.Contrast(1.15f));
        CompareAll(mixed, source);
    }

    [Theory]
    [InlineData(WorkingFormat.Rgba8, 256, 128, 7)]
    [InlineData(WorkingFormat.Rgba16, 319, 127, 1)]
    [InlineData(WorkingFormat.Rgba32F, 85, 133, 11)]
    public void PlanResizePlan_BorrowsPackedRowsOnlyWithinThePull(WorkingFormat format, int width, int output, int block)
    {
        using var image = TestImages.Gradient(width, 91, format);
        var input = image[0].Pixels.View;
        var recipe = new PipelineRecipeBuilder().Append(PlanOps.GaussianBlur(2))
            .Append(GeometrySteps.Resize(output, 42, Resampler.Bicubic)).Append(PlanOps.BoxBlur(2)).Build();
        var options = new CompileOptions { SourceWidth = width, SourceHeight = 91, SourceFormat = format,
            BandRows = block, Source = SourceCapabilities.ForwardOnly, Sink = SinkCapabilities.RowWritable, Execute = Parallel };
        var plan = PipelineCompiler.Compile(recipe, options);
        using var blurred = FilterOps.GaussianBlur(input, 2);
        using var resized = Resample.Resize(blurred.View, output, 42, Resampler.Bicubic, null);
        using var result = FilterOps.BoxBlur(resized.View, 2);
        var raster = new Raster(input, result.View);
        var manager = new WorkspaceManager(plan.Workspace.BoundedBytes);
        var execute = Parallel with { Workspace = manager };
        var chain = CompiledPlanExecutor.CreateStreamChain(plan, raster, execute);
        using ((IDisposable)chain) Pipeline.Copy(chain, raster, default, execute).ShouldBe(42);
        manager.OutstandingBytes.ShouldBe(0);
        manager.PeakBytes.ShouldBe(plan.Workspace.BoundedBytes);
        var workspace = plan.Physical.Sections[1].StreamResize!.Value;
        workspace.StagingBytes.ShouldBe(0);
        workspace.SourceRowBytes.ShouldBe(0);
        workspace.ChunkRows.ShouldBeLessThanOrEqualTo(block);
        plan.Physical.TransferBytes.ShouldBe(0);
    }

    [Fact]
    public void MachineRates_PreserveTeamSizesAndInterpolateTimeInsteadOfPeakSpeedup()
    {
        // Four-fold throughput needs eight workers on this synthetic machine.
        var rates = new ScheduleMachine(2, [new(1, 1, 1, 0), new(4, 0.5, 0.75, 500), new(8, 0.25, 0.5, 896)]);
        rates.Price(8192, 0, 4096, 8, 1).ShouldBe(new SchedulePrice(2048 + 896, 512));
        rates.Price(8192, 4096, 0, 4, 1).ShouldBe(new SchedulePrice(4096 + 500, 512));
        rates.Price(8192, 0, 4096, 6, 1).ShouldBe(new SchedulePrice(3072 + 698, 640));
        rates.Price(8192, 4096, 0, 1, 1).ShouldBe(new SchedulePrice(8192, 1024));
        rates.BestTeam(8192, 8).ShouldBe(8);
        rates.BestTeam(8192, 6).ShouldBe(6);
        rates.BestTeam(32, 8).ShouldBe(1);
        ScheduleMachine.Parse(null).Calibrated.ShouldBeFalse();
        ScheduleMachine.Parse(ScheduleMachine.Current.Encode()).Calibrated.ShouldBe(ScheduleMachine.Current.Calibrated);
        Should.Throw<InvalidOperationException>(() => ScheduleMachine.Parse("v2:wrong:1:1:1:1:0"));
        Should.Throw<InvalidOperationException>(() => ScheduleMachine.Parse($"v2:{ScheduleMachine.Identity}:NaN:1:1:1:0"));
        Should.Throw<InvalidOperationException>(() => ScheduleMachine.Parse($"v2:{ScheduleMachine.Identity}:1:2:1:1:0"));
    }

    [Theory]
    [InlineData(640, 360)]
    [InlineData(1920, 1080)]
    public void StreamingResize_AccountsForBothNeighboursBeforeChoosingBlocks(int width, int height)
    {
        var options = new CompileOptions { SourceWidth = width, SourceHeight = height, SourceFormat = WorkingFormat.Rgba8,
            Source = SourceCapabilities.ForwardOnly, Sink = SinkCapabilities.RowWritable,
            Execute = new ExecuteOptions { MaxDegreeOfParallelism = 16 } };
        var recipe = new PipelineRecipeBuilder().Append(PlanOps.GaussianBlur(3))
            .Append(GeometrySteps.Resize(width / 2, height / 2, Resampler.Bicubic)).Append(PlanOps.BoxBlur(3)).Build();
        var reference = PipelineCompiler.Compile(recipe, options with { BandRows = ResizeWorkspace.OutputBatchRows });
        var automatic = PipelineCompiler.Compile(recipe, options);
        automatic.Workspace.BoundedBytes.ShouldBeLessThanOrEqualTo(reference.Workspace.BoundedBytes);
        // The complete reference path fits its own envelope. Thinning the cost/space
        // frontier must never leave a strictly more expensive plan as the only choice.
        static double Cost(PhysicalPlan plan)
        {
            var stages = plan.Sections;
            var rowCost = stages.Where(s => s.Rows is not null).Sum(s => s.Rows!.Segments.Sum(g => g.Cost.Score));
            var sampling = stages[1].Sampling!.Value;
            var workspace = stages[1].StreamResize!.Value;
            var block = stages[0].Rows!.Layout.BlockRows;
            var pulls = 0;
            var emits = 0;
            var y = 0;
            var height = sampling.SourceHeight;
            var axis = WeightTable.Build(height, sampling.Height, sampling.Sampler);
            for (var first = 0; first < height; first += block)
            for (var cursor = first; cursor < Math.Min(height, first + block); cursor += workspace.ChunkRows)
            {
                pulls++;
                var available = Math.Min(first + block, cursor + workspace.ChunkRows);
                var start = y;
                while (y < sampling.Height && Math.Min(height, axis.Starts[y] + axis.Taps) <= available) y++;
                emits += (y - start + workspace.ReadyRows - 1) / workspace.ReadyRows;
            }
            workspace.Pulls.ShouldBe(pulls);
            workspace.Emits.ShouldBe(emits);
            var rates = ScheduleMachine.Current;
            return rowCost + rates.Price(sampling.Horizontal * sampling.SourceHeight, 0, 0, workspace.PullDegree, pulls).Score
                + rates.Price(sampling.Vertical * sampling.Height, 0, 0, workspace.EmitDegree, emits).Score;
        }
        Cost(automatic.Physical).ShouldBeLessThanOrEqualTo(Cost(reference.Physical));
        var physical = automatic.Physical;
        var resize = physical.Sections[1].StreamResize!.Value;
        resize.ChunkRows.ShouldBeLessThanOrEqualTo(physical.Sections[0].Rows!.Layout.BlockRows);
        resize.StagingBytes.ShouldBe(0);
        automatic.Workspace.BoundedBytes.ShouldBe(physical.Sections.Sum(s => s.Rows?.Bytes ?? s.Scratch));
        var smaller = PipelineCompiler.Compile(recipe, options with { BandRows = ResizeWorkspace.OutputBatchRows / 2 });
        var tight = PipelineCompiler.Compile(recipe, options with { Execute = options.Execute with
            { MaxWorkingBytes = smaller.Workspace.BoundedBytes } });
        tight.Workspace.BoundedBytes.ShouldBeLessThanOrEqualTo(smaller.Workspace.BoundedBytes);
    }

    [Fact]
    public void StreamingResize_TwoBorrowedRingsShareTheSameAdmissionAndPreserveMixedAlpha()
    {
        using var input = WorkingBuffer.Rent(321, 175, WorkingFormat.Rgba8);
        new Random(114).NextBytes(input.View.Span);
        var recipe = new PipelineRecipeBuilder().Append(PlanOps.GaussianBlur(1.5f))
            .Append(GeometrySteps.Resize(159, 83, Resampler.Bicubic)).Append(PlanOps.BoxBlur(3))
            .Append(GeometrySteps.Resize(235, 117, Resampler.Bilinear)).Append(PlanOps.Invert()).Build();
        var options = new CompileOptions { SourceWidth = input.Width, SourceHeight = input.Height, SourceFormat = input.Format,
            Source = SourceCapabilities.ForwardOnly, Sink = SinkCapabilities.RowWritable, Execute = Parallel };
        var plan = PipelineCompiler.Compile(recipe, options);
        var sections = plan.Physical.Sections;
        sections.Count.ShouldBe(5);
        foreach (var i in new[] { 1, 3 })
        {
            var ring = sections[i].StreamResize!.Value;
            ring.StagingBytes.ShouldBe(0);
            ring.ChunkRows.ShouldBeLessThanOrEqualTo(sections[i - 1].Rows!.Layout.BlockRows);
        }
        var bytes = sections.Sum(s => s.Rows?.Bytes ?? s.Scratch);
        plan.Workspace.BoundedBytes.ShouldBe(bytes);
        bytes.ShouldBeLessThanOrEqualTo(plan.Physical.StreamTarget);
        using var first = FilterOps.GaussianBlur(input.View, 1.5f);
        using var down = Resample.Resize(first.View, 159, 83, Resampler.Bicubic, null);
        using var blurred = FilterOps.BoxBlur(down.View, 3);
        using var up = Resample.Resize(blurred.View, 235, 117, Resampler.Bilinear, null);
        using var expected = PointOps.Invert(up.View);
        var raster = new Raster(input.View, expected.View);
        var manager = new WorkspaceManager(bytes);
        var execute = Parallel with { Workspace = manager };
        var chain = CompiledPlanExecutor.CreateStreamChain(plan, raster, execute);
        using ((IDisposable)chain) Pipeline.Copy(chain, raster, default, execute).ShouldBe(117);
        manager.PeakBytes.ShouldBe(bytes);
        manager.OutstandingBytes.ShouldBe(0);
        raster.Read.ShouldBe(input.Height);
    }

    [Fact]
    public void StreamingResize_InfeasibleProducerDoesNotHideASmallerLegalBlock()
    {
        // A wide input row dominates the horizontal scratch. The native output batch can request
        // more worker rows than the entire pipeline needs with a shorter producer block.
        var recipe = new PipelineRecipeBuilder().Append(PlanOps.Invert())
            .Append(GeometrySteps.Resize(64, 256, Resampler.Bicubic)).Build();
        var options = new CompileOptions { SourceWidth = 8192, SourceHeight = 512, SourceFormat = WorkingFormat.Rgba8,
            Source = SourceCapabilities.ForwardOnly, Sink = SinkCapabilities.RowWritable,
            Execute = new ExecuteOptions { MaxDegreeOfParallelism = 16 } };
        var small = PipelineCompiler.Compile(recipe, options with { BandRows = 4 });
        var budget = small.Workspace.BoundedBytes;
        var automatic = PipelineCompiler.Compile(recipe, options with { Execute = options.Execute with { MaxWorkingBytes = budget } });
        automatic.Workspace.BoundedBytes.ShouldBeLessThanOrEqualTo(budget);
        automatic.Physical.Sections[1].StreamResize!.Value.StagingBytes.ShouldBe(0);
    }

    [Fact]
    public void SparseAndIteratedKernels_PriceTheirVisitsIndependentlyOfTheHaloBox()
    {
        const int w = 128, h = 97;
        double Work(ImageOp op) => new ProcessingPlan().Add(op).Bind(w, h, WorkingFormat.Rgba8, Parallel)
            .Segments[0].Cost.Useful / (w * h);
        Work(PlanOps.MotionBlur(11)).ShouldBe(11);
        Work(PlanOps.Convolve([0, 1, 0, 1, 1, 1, 0, 1, 0], 1)).ShouldBe(5);
        Work(PlanOps.Convolve3x3([0, 1, 0, 1, 1, 1, 0, 1, 0])).ShouldBe(9);
        Work(PlanOps.RichardsonLucy(2, 4)).ShouldBe(4 * Work(PlanOps.RichardsonLucy(2, 1)));
        Work(PlanOps.RichardsonLucyMotion(5, 0, 4)).ShouldBe(4 * Work(PlanOps.RichardsonLucyMotion(5, 0, 1)));
    }

    [Fact]
    public void ACheapOverlap_PreservesTheSingleWindow()
    {
        var plan = new ProcessingPlan().Add(PlanOps.GaussianBlur(3)).Add(PlanOps.BoxBlur(3));
        var parallel = new ExecuteOptions { MaxDegreeOfParallelism = 16 };
        var selected = plan.Bind(1920, 1080, WorkingFormat.Rgba8, parallel);
        var split = plan.Bind(1920, 1080, WorkingFormat.Rgba8, parallel with { AllowFusion = false });
        selected.Segments.Length.ShouldBe(1);
        selected.Estimate.PeakBytes.ShouldBeLessThan(split.Estimate.PeakBytes);
    }

    [Fact]
    public void APartialCut_PreservesTheCheapTrailingGroupAndAccountsForItsHandoff()
    {
        var chain = new ProcessingPlan().Add(PlanOps.GaussianBlur(16)).Add(PlanOps.BoxBlur(36)).Add(PlanOps.Invert());
        var options = new ExecuteOptions { MaxDegreeOfParallelism = 16 };
        var selected = chain.Bind(1920, 1080, WorkingFormat.Rgba8, options);
        selected.Segments.ToArray().Select(s => s.Count).ShouldBe(new[] { 1, 2 });
        selected.Segments[1].Cost.TransferBytes.ShouldBeGreaterThanOrEqualTo(2.0 * selected.Estimate.InputBytes);
        selected.Segments[1].Layout.Storage.DirectLast.ShouldBeTrue();
    }

    [Fact]
    public void CostedFrame_PaysForAnIntermediateOnlyWhenItAvoidsEnoughRepeatedWork()
    {
        var plan = new ProcessingPlan().Add(PlanOps.GaussianBlur(10)).Add(PlanOps.BoxBlur(23));
        var parallel = new ExecuteOptions { MaxDegreeOfParallelism = 16 };
        var forced = plan.Bind(1920, 1080, WorkingFormat.Rgba8, parallel with { ForceFusion = true });
        forced.Segments.Length.ShouldBe(1);
        var selected = plan.Bind(1920, 1080, WorkingFormat.Rgba8, parallel);
        selected.Segments.Length.ShouldBe(2);
        selected.Estimate.PeakBytes.ShouldBeGreaterThan(forced.Estimate.PeakBytes);
        var recipe = new PipelineRecipeBuilder().Append(PlanOps.GaussianBlur(10)).Append(PlanOps.BoxBlur(23)).Build();
        var compiled = PipelineCompiler.Compile(recipe, new CompileOptions
            { SourceWidth = 1920, SourceHeight = 1080, SourceFormat = WorkingFormat.Rgba8, Execute = parallel });
        compiled.Sections.Single().DispatchCount.ShouldBe(2);
        compiled.Sections.Single().Fused.ShouldBeFalse();
        compiled.Explanation.Count(line => line.Contains("tap units")).ShouldBe(2);
        var force = parallel with { ForceFusion = true };
        compiled.Physical.RequiresBinding(force, false).ShouldBeTrue();
        compiled.Physical.Rebind(compiled, force, false).Sections.Single().Run!.Segments.Length.ShouldBe(1);
        compiled.Physical.Sections.Single().Run!.Segments.Length.ShouldBe(2);
        plan.Bind(1920, 1080, WorkingFormat.Rgba8, parallel with { MaxDegreeOfParallelism = 1 })
            .Segments.Length.ShouldBe(1);
        plan.Bind(1920, 1080, WorkingFormat.Rgba8, parallel with { MaxWorkingBytes = forced.Estimate.PeakBytes })
            .Segments.Length.ShouldBe(1);
    }

    [Theory]
    [InlineData(WorkingFormat.Rgba8)]
    [InlineData(WorkingFormat.Rgba16)]
    [InlineData(WorkingFormat.Rgba32F)]
    public void RepartitioningBetweenStages_PreservesTrueImageEdgesAndOnePassReads(WorkingFormat format)
    {
        using var image = TestImages.Gradient(643, 141, format);
        var input = image[0].Pixels.View;
        if (format != WorkingFormat.Rgba32F) new Random(934).NextBytes(input.Span);
        var plan = new ProcessingPlan().Add(PlanOps.GaussianBlur(4)).Add(PlanOps.BoxBlur(18))
            .Add(PlanOps.GaussianBlur(3)).Add(PlanOps.BoxBlur(12));
        CompareAll(plan, input);
    }

    [Fact]
    public void RegionPricing_UsesClippedIntermediateAreasBeforeComparingCuts()
    {
        var chain = new ProcessingPlan().Add(PlanOps.GaussianBlur(3)).Add(PlanOps.BoxBlur(3));
        var force = Parallel with { ForceFusion = true };
        double UsefulAt(int x, int y) => PhysicalRows.Bind(chain, 1000, 501, WorkingFormat.Rgba8, force,
            new ImageRect(x, y, 500, 200)).Segments.Single().Cost.Useful;
        // The horizontal pass runs on all input rows needed by the vertical pass. Only the
        // vertical pass is bounded by the output height. A three-row Box suffix expands both axes.
        static double Expected(int gaussianWidth, int gaussianHeight, int sourceHeight) =>
            19.0 * gaussianWidth * (sourceHeight + gaussianHeight) + 7.0 * 500 * (gaussianHeight + 200);
        UsefulAt(21, 24).ShouldBe(Expected(506, 206, 224));
        UsefulAt(0, 0).ShouldBe(Expected(503, 203, 212));
    }

    [Theory]
    [InlineData(0, 0, 97, 39)]
    [InlineData(21, 24, 643, 219)]
    [InlineData(125, 18, 875, 483)]
    public void RingWork_MatchesPerOwnerRectanglesRegardlessOfPullSize(int x, int y, int width, int height)
    {
        var target = new ImageRect(x, y, width, height);
        var options = Parallel with { ForceFusion = true };
        foreach (var block in new[] { 7, 79 })
        {
            var plan = new ProcessingPlan { BandRows = block }.Add(PlanOps.GaussianBlur(3)).Add(PlanOps.BoxBlur(3));
            var group = PhysicalRows.Bind(plan, 1000, 501, WorkingFormat.Rgba8, options, target).Segments.Single();
            double Work(int left, int right)
            {
                var gaussianColumns = Math.Min(1000, right + 3) - Math.Max(0, left - 3);
                var gaussianRows = Math.Min(501, y + height + 3) - Math.Max(0, y - 3);
                var inputRows = Math.Min(501, y + height + 12) - Math.Max(0, y - 12);
                return 19.0 * gaussianColumns * (inputRows + gaussianRows) + 7.0 * (right - left) * (gaussianRows + height);
            }
            var actual = 0.0;
            for (var i = 0; i < group.Workers; i++)
                actual += Work(x + i * width / group.Workers, x + (i + 1) * width / group.Workers);
            group.Cost.Useful.ShouldBe(Work(x, x + width));
            group.Cost.Repeated.ShouldBe(actual - group.Cost.Useful);
        }
    }

    [Theory]
    [InlineData(3, 5, 9)]
    [InlineData(8, 23, 9)]
    [InlineData(33, 52, 3)]
    public void RowStrips_ChargeOnlyHorizontalRowsReadAgainAtInteriorEdges(int block, int height, int radius)
    {
        var plan = new ProcessingPlan { BandRows = block }.Add(PlanOps.BoxBlur(radius));
        var segment = plan.Bind(371, height, WorkingFormat.Rgba8, Parallel).Segments[0];
        var evaluated = 0;
        for (var y = 0; y < height; y += block)
            evaluated += Math.Min(height, y + block + radius) - Math.Max(0, y - radius);
        segment.Cost.Repeated.ShouldBe((evaluated - height) * 371.0 * (2 * radius + 1));
    }

    [Fact]
    public void StatefulBlocks_DoNotInheritTheStatelessOverlapFloor()
    {
        var force = Parallel with { ForceFusion = true };
        int Rows(int radius) => PhysicalRows.Bind(new ProcessingPlan().Add(PlanOps.BoxBlur(radius)),
            1920, 1080, WorkingFormat.Rgba8, force).Segments.Single().Rows;
        Rows(33).ShouldBeLessThanOrEqualTo(Rows(3));
    }

    [Fact]
    public void PriceInterval_IntersectsBothDirectionsAndLeavesEqualSlopesUnconstrained()
    {
        var chosen = new SchedulePrice(10, 4);
        var range = new PriceInterval().Intersect(chosen, new(8, 8))
            .Intersect(chosen, new(16, 1)).Intersect(chosen, new(11, 4));
        range.ShouldBe(new PriceInterval(0.5, 2, 3));
        chosen.At(0.25).ShouldBeGreaterThan(new SchedulePrice(8, 8).At(0.25));
        chosen.At(3).ShouldBeGreaterThan(new SchedulePrice(16, 1).At(3));
    }

    [Theory]
    [InlineData(3)]
    [InlineData(12)]
    public void CutInterval_MatchesIndependentSupportAndHandoffCounts(int radius)
    {
        const int w = 1920, h = 1080, owners = 16;
        var options = new ExecuteOptions { MaxDegreeOfParallelism = owners };
        var chain = new ProcessingPlan().Add(PlanOps.GaussianBlur(3)).Add(PlanOps.BoxBlur(radius));
        var selected = chain.Bind(w, h, WorkingFormat.Rgba8, options);
        var range = selected.Segments[^1].PrefixPrices;
        range.Alternatives.ShouldBe(1);
        // A frame handoff uses shared sustained bandwidth. The 38-tap overlap is parallel.
        var split = chain.Bind(w, h, WorkingFormat.Rgba8, options with { AllowFusion = false });
        var chosen = selected.Segments[0];
        selected.Segments.Length.ShouldBe(1);
        var other = split.Segments[0].Cost.Price + split.Segments[1].Cost.Price;
        split.Segments[1].Cost.SharedBytes.ShouldBe(2.0 * w * h * 4);
        var crossing = (chosen.Cost.Price.Work - other.Work) / (other.Words - chosen.Cost.Price.Words);
        if (!ScheduleMachine.Current.Calibrated)
        {
            var repeated = 2.0 * radius * (owners - 1) * h * 38;
            var expected = (repeated - (owners - 1) * SimdImaging.Processing.Internal.RowParallel.MinWorkPixels) / (2.0 * w * h * owners);
            crossing.ShouldBe(expected, 1e-9);
        }
        range.Lower.ShouldBe(Math.Max(0, crossing), 1e-9);
        range.Upper.ShouldBeNull();
        chosen.Cost.Score.ShouldBeLessThan(other.Score);
        var forced = chain.Bind(w, h, WorkingFormat.Rgba8, options with { ForceFusion = true });
        var tight = chain.Bind(w, h, WorkingFormat.Rgba8, options with { MaxWorkingBytes = forced.Estimate.PeakBytes });
        tight.Segments.Length.ShouldBe(1);
        tight.Segments[0].PrefixPrices.Alternatives.ShouldBe(0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PumpedCuts_ChargeOneClippedHandoffAndAllPublishedBlocks(bool region)
    {
        const int width = 1920, height = 1080;
        var chain = new ProcessingPlan().Add(PlanOps.GaussianBlur(3)).Add(PlanOps.BoxBlur(3));
        var options = new ExecuteOptions { MaxDegreeOfParallelism = 16 };
        ImageRect? request = region ? new ImageRect(480, 270, 960, 540) : null;
        var fused = PhysicalRows.Bind(chain, width, height, WorkingFormat.Rgba8, options, request).Segments.Single();
        var split = PhysicalRows.Bind(chain, width, height, WorkingFormat.Rgba8,
            options with { AllowFusion = false }, request).Segments;
        split.Count.ShouldBe(2);
        split[0].Workers.ShouldBe(fused.Workers);
        split[1].Workers.ShouldBe(fused.Workers);
        // The centre region expands by the full Box radius. The full raster clips at every edge.
        var handoffWidth = region ? 960 + 6 : width;
        var handoffHeight = region ? 540 + 6 : height;
        var copied = split[0].Cost.TransferBytes + split[1].Cost.TransferBytes - fused.Cost.TransferBytes;
        copied.ShouldBe(4.0 * handoffWidth * handoffHeight);
        var extraStarts = split[0].Cost.Dispatches + split[1].Cost.Dispatches - fused.Cost.Dispatches;
        extraStarts.ShouldBe((handoffHeight + split[0].Rows - 1) / split[0].Rows);
        // The extra publications can pay for some or all of the saved taps. Only the
        // remaining work has to be recovered from the single clipped handoff.
        var team = ScheduleMachine.Current.Team(fused.Workers);
        var difference = fused.Cost.Repeated * team.Tap - extraStarts * team.Launch;
        var crossing = Math.Max(0, difference / (copied / 4 * team.Tap));
        fused.PrefixPrices.Alternatives.ShouldBe(1);
        fused.PrefixPrices.Upper.ShouldBeNull();
        fused.PrefixPrices.Lower.ShouldBe(crossing, 1e-9);
    }

    [Fact]
    public void AConstrainedBinding_ConsidersSmallerTeamsBeforeRefusingTheGroup()
    {
        var chain = new ProcessingPlan { BandRows = 128 }.Add(PlanOps.GaussianBlur(3)).Add(PlanOps.BoxBlur(3));
        var force = Parallel with { ForceFusion = true };
        var layout = chain.Bind(1920, 1080, WorkingFormat.Rgba8, force);
        var limit = layout.Estimate.PeakBytes - 1;
        var smaller = chain.Bind(1920, 1080, WorkingFormat.Rgba8, force with { MaxWorkingBytes = limit });
        smaller.Estimate.PeakBytes.ShouldBeLessThanOrEqualTo(limit);
        smaller.Segments[0].Workers.ShouldBeLessThan(layout.Segments[0].Workers);
    }

    [Fact]
    public void MultiplePumpedGroups_AreBoundOnceAndReleaseTheirCombinedReservation()
    {
        using var image = TestImages.Gradient(643, 147, WorkingFormat.Rgba8);
        var input = image[0].Pixels.View;
        var chain = new ProcessingPlan().Add(PlanOps.GaussianBlur(4)).Add(PlanOps.BoxBlur(18))
            .Add(PlanOps.GaussianBlur(3)).Add(PlanOps.BoxBlur(12));
        var target = new ImageRect(51, 19, 533, 106);
        var rows = PhysicalRows.Bind(chain, input.Width, input.Height, input.Format, Parallel, target);
        rows.Segments.Count.ShouldBeGreaterThan(1);
        rows.Segments.Sum(s => s.Count).ShouldBe(chain.Steps.Count);
        rows.Bytes.ShouldBe(rows.Segments.Sum(s => s.Layout.WindowBytes + s.Scratch.PeakBytes));
        using var reference = chain.ExecuteWithOptions(input, Parallel with { AllowFusion = false });
        var raster = new Raster(input, reference.View);
        var manager = new WorkspaceManager(rows.Bytes);
        using var result = WorkingBuffer.Rent(target.Width, target.Height, input.Format);
        var options = Parallel with { Workspace = manager, MaxWorkingBytes = rows.Bytes };
        RegionExecutor.Execute(chain, raster, target, result.View, options, null, rows).Succeeded.ShouldBeTrue();
        manager.PeakBytes.ShouldBe(rows.Bytes);
        manager.OutstandingBytes.ShouldBe(0);
        for (var y = 0; y < target.Height; y++)
            result.View.Row(y).SequenceEqual(reference.View.Row(target.Y + y).Slice(target.X * 4, target.Width * 4)).ShouldBeTrue();
        var stream = PhysicalRows.Bind(chain, input.Width, input.Height, input.Format, Parallel);
        stream.Segments.Count.ShouldBeGreaterThan(1);
        using var producer = new PlanRowSource(stream, raster, Parallel, null);
        Pipeline.Copy(producer, raster, default, Parallel).ShouldBe(input.Height);
        raster.Read.ShouldBe(input.Height);
    }

    [Fact]
    public void ResizeTeamsChargeEachPassAndRespectTheDegreeLimit()
    {
        var resize = ResizeLayout.Bind(1920, 1080, WorkingFormat.Rgba8, 960, 540, Resampler.Bicubic);
        var workspace = resize.Stream(Parallel, producerRows: 72);
        workspace.PullDegree.ShouldBeInRange(2, 5);
        workspace.EmitDegree.ShouldBeInRange(2, 5);
        workspace.WorkerTapBytes.ShouldBe(2048L * workspace.EmitDegree);
        workspace.WorkerRowBytes.ShouldBe(1920L * 16 * Math.Max(workspace.PullDegree, workspace.EmitDegree));
        resize.Stream(Parallel with { MaxDegreeOfParallelism = 1 }).Workers.ShouldBe(1);
        ResizeLayout.Bind(24, 16, WorkingFormat.Rgba8, 12, 8, Resampler.Bicubic).Frame(16).Workers.ShouldBe(1);
    }

    private static void CompareAll(ProcessingPlan plan, PixelView source)
    {
        using var expected = plan.ExecuteWithOptions(source,
            new ExecuteOptions { MaxDegreeOfParallelism = 1, AllowFusion = false }, out _);
        var manager = new WorkspaceManager();
        var options = Parallel with { Workspace = manager };
        using var frame = plan.ExecuteWithOptions(source, options, out _);
        frame.View.Span.SequenceEqual(expected.View.Span).ShouldBeTrue();
        var rows = new Raster(source, expected.View);
        plan.TryExecuteTo(rows, rows, options).Succeeded.ShouldBeTrue();
        rows.Read.ShouldBe(source.Height);
        rows.Written.ShouldBe(source.Height);
        foreach (var rect in new[] { new ImageRect(2, 1, source.Width - 2, source.Height - 1),
            new ImageRect(1, 1, source.Width / 2, source.Height / 2) })
        {
            var stride = (rect.Width + 1) * source.Format.BytesPerPixel();
            var bytes = new byte[stride * rect.Height];
            var target = new PixelView(bytes, 0, rect.Width, rect.Height, stride, source.Format);
            plan.TryExecuteRegion(rows, rect, target, options).Succeeded.ShouldBeTrue();
            for (var y = 0; y < rect.Height; y++)
            {
                target.Row(y).SequenceEqual(expected.View.Row(y + rect.Y)
                    .Slice(rect.X * source.Format.BytesPerPixel(), target.RowBytes)).ShouldBeTrue();
                bytes.AsSpan(y * stride + target.RowBytes, stride - target.RowBytes).IndexOfAnyExcept((byte)0).ShouldBe(-1);
            }
        }
        manager.OutstandingBytes.ShouldBe(0);
    }

    private sealed class Raster(PixelView source, PixelView expected) : IRowSource, IRowSink, IRegionSource
    {
        public int Width => source.Width;
        public int Height => source.Height;
        public WorkingFormat Format => source.Format;
        internal int Read, Written;
        public int ReadRows(Span<byte> destination, int stride, int maxRows)
        {
            if (maxRows == 0 || Read == Height) return 0;
            source.Row(Read++).CopyTo(destination);
            return 1;
        }
        public void WriteRows(ReadOnlySpan<byte> rows, int stride, int count)
        {
            for (var i = 0; i < count; i++)
                rows.Slice(i * stride, expected.RowBytes).SequenceEqual(expected.Row(Written++)).ShouldBeTrue();
        }
        public void ReadRegion(ImageRect region, PixelView destination)
        {
            for (var i = 0; i < region.Height; i++)
                source.Row(i + region.Y).Slice(region.X * Format.BytesPerPixel(), destination.RowBytes).CopyTo(destination.Row(i));
        }
    }
}

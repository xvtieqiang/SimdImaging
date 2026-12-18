using SimdImaging.Processing;
using SimdImaging.Processing.Fusion;

namespace SimdImaging.Tests;

public sealed class RowChainTests
{
    [Theory]
    [InlineData(2)]
    [InlineData(5)]
    public void IndependentFrameRows_BorrowInputAndUseOneWindow(int stages)
    {
        const int width = 523, height = 137, block = 13, degree = 4;
        const int stride = width * 4 + 19;
        var data = new byte[height * stride + 7];
        new Random(1939).NextBytes(data);
        var original = data.ToArray();
        var source = new PixelView(data, 7, width, height, stride, WorkingFormat.Rgba8);
        var plan = new ProcessingPlan { BandRows = block };
        var calls = 0;
        var fullRows = 0;
        for (var i = 0; i < stages; i++)
        {
            var stage = i;
            plan.Add("point" + i, OpCategory.Point, (input, output, rect, _) =>
            {
                Interlocked.Increment(ref calls);
                if (rect.Width == width && input.Height == rect.Height && output.Height == rect.Height)
                    Interlocked.Add(ref fullRows, rect.Height);
                input.Span.Overlaps(output.Span).ShouldBeFalse();
                for (var y = rect.Y; y < rect.Bottom; y++)
                {
                    var from = input.Row(y);
                    var to = output.Row(y);
                    for (var j = 0; j < from.Length; j++) to[j] = (byte)(from[j] * 3 + stage);
                }
            });
        }
        using var expected = plan.ExecuteWithOptions(source,
            new ExecuteOptions { AllowFusion = false, MaxDegreeOfParallelism = 1 });
        calls = fullRows = 0;
        var options = new ExecuteOptions { MaxDegreeOfParallelism = degree };
        using var actual = plan.ExecuteWithOptions(source, options, new ExactPool());
        actual.View.Span.SequenceEqual(expected.View.Span).ShouldBeTrue();
        data.ShouldBe(original);
        fullRows.ShouldBe(stages * height);
        calls.ShouldBe(stages * ((height + block - 1) / block));
        MemoryEstimator.Estimate(source, plan, options).PlanScratchBytes.ShouldBe((long)width * 4 * block * degree);
    }

    [Fact]
    public void SeparableChain_BudgetsEveryLiveRingBeforeAllocatingTheFrame()
    {
        const int width = 641, height = 361, block = 64, degree = 8;
        var plan = new ProcessingPlan { BandRows = block };
        for (var i = 0; i < 16; i++) plan.Add(PlanOps.GaussianBlur(1)).Add(PlanOps.Invert());
        using var source = WorkingBuffer.Rent(width, height, WorkingFormat.Rgba8);
        // All sixteen rings are simultaneously live only in the unsplit interval.
        var options = new ExecuteOptions { MaxDegreeOfParallelism = degree, ForceFusion = true };
        var estimate = MemoryEstimator.Estimate(source.View, plan, options);
        var layout = FusedExecutor.Schedule(width, height, source.Format, plan.Steps, 0, plan.Steps.Count, block, degree);
        const long ringFloor = 16L * width * (2 * 3 + 1) * 4 * sizeof(float);
        estimate.OperatorScratchPeakBytes.ShouldBeGreaterThanOrEqualTo(ringFloor);
        estimate.OperatorScratchPeakBytes.ShouldBe(layout.ScratchBytes);
        estimate.PeakBytes.ShouldBe(estimate.BufferBytes + layout.ScratchBytes);
        var pool = new SimdImaging.Processing.Fusion.CountingPool(ArrayPixelPool.Shared);
        Should.Throw<InvalidOperationException>(() => plan.ExecuteWithOptions(source.View,
            options with { MaxWorkingBytes = estimate.InputBytes + estimate.OutputBytes + ringFloor - 1 }, pool));
        pool.Rents.ShouldBe(0);
        layout.Owners.ShouldBeGreaterThan(4);
        var split = plan.Bind(width, height, source.Format, options with { ForceFusion = false });
        split.Segments.Length.ShouldBeGreaterThan(1);
        split.Estimate.OperatorScratchPeakBytes.ShouldBe(split.Segments.ToArray().Max(group => group.Scratch.PeakBytes));
        layout.WindowBytes.ShouldBeLessThanOrEqualTo(2L * width * height * 4);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(17)]
    [InlineData(64)]
    public void SeparableAndOrdinaryTails_MatchStepwiseAtUnevenColumnBoundaries(int block)
    {
        using var source = Image.Create(643, 143, WorkingFormat.Rgba8);
        new Random(815).NextBytes(source.WritablePixels);
        var plan = new ProcessingPlan { BandRows = block };
        for (var i = 0; i < 3; i++)
            plan.Add(PlanOps.BoxBlur(2)).Add(PlanOps.Median3x3()).Add(PlanOps.GaussianBlur(1)).Add(PlanOps.Invert());
        var input = source[0].Pixels.View;
        using var expected = plan.ExecuteWithOptions(input,
            new ExecuteOptions { AllowFusion = false, MaxDegreeOfParallelism = 1 });
        var options = new ExecuteOptions { MaxDegreeOfParallelism = 8 };
        using var result = plan.ExecuteWithOptions(input, options, new ExactPool());
        result.View.Span.SequenceEqual(expected.View.Span).ShouldBeTrue();
        using var rows = new PlanRowSource(plan, new ViewRows(input), options, new ExactPool());
        using var streamed = WorkingBuffer.Rent(input.Width, input.Height, input.Format);
        var y = 0;
        while (y < input.Height)
        {
            var read = rows.ReadRows(streamed.View.Span[(y * streamed.View.Stride)..], streamed.View.Stride,
                Math.Min(11, input.Height - y));
            read.ShouldBeGreaterThan(0);
            y += read;
        }
        streamed.View.Span.SequenceEqual(expected.View.Span).ShouldBeTrue();
        var region = new ImageRect(31, 23, 557, 111);
        using var crop = WorkingBuffer.Rent(region.Width, region.Height, input.Format);
        plan.TryExecuteRegion(new RegionExecutorTests.ArrayRegionSource(input), region, crop.View, options,
            new ExactPool()).Succeeded.ShouldBeTrue();
        for (y = 0; y < region.Height; y++)
            crop.View.Row(y).SequenceEqual(expected.View.Row(region.Y + y).Slice(region.X * 4, region.Width * 4)).ShouldBeTrue();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NarrowedColumns_FitExactlySizedWorkspaceSlabs(bool horizontalOnly)
    {
        using var source = TestImages.Gradient(97, 139, WorkingFormat.Rgba8);
        var plan = new ProcessingPlan { BandRows = 7 };
        for (var i = 0; i < 2; i++)
        {
            if (horizontalOnly)
                plan.Add("horizontal-copy", OpCategory.Neighborhood,
                    (input, output, rect, _) =>
                    {
                        for (var y = rect.Y; y < rect.Bottom; y++) input.Row(y).CopyTo(output.Row(y));
                    }, 3, 0);
            else plan.Add(PlanOps.GaussianBlur(1));
            plan.Add(PlanOps.Invert());
        }
        using var expected = plan.ExecuteWithOptions(source[0].Pixels.View,
            new ExecuteOptions { AllowFusion = false, MaxDegreeOfParallelism = 1 });
        using var actual = plan.ExecuteWithOptions(source[0].Pixels.View,
            new ExecuteOptions { MaxDegreeOfParallelism = 4 }, new ExactPool());
        actual.View.Span.ToArray().ShouldBe(expected.View.Span.ToArray());
    }

    [Theory]
    [InlineData(WorkingFormat.Rgba8, 197)]
    [InlineData(WorkingFormat.Rgba8, 331)]
    [InlineData(WorkingFormat.Rgba16, 197)]
    [InlineData(WorkingFormat.Rgba16, 331)]
    [InlineData(WorkingFormat.Rgba32F, 197)]
    [InlineData(WorkingFormat.Rgba32F, 331)]
    public void ColumnAwareGenericAdapters_MatchStepwiseAcrossWidths(WorkingFormat format, int width)
    {
        using var source = TestImages.Gradient(width, 67, format);
        var plan = new ProcessingPlan { BandRows = 13 };
        plan.Add(PlanOps.Sharpen(0.5f, 1f)).Add(PlanOps.Median3x3()).Add(PlanOps.Emboss(0.6f))
            .Add(PlanOps.Sobel()).Add(PlanOps.Saturation(1.2f)).Add(PlanOps.Levels(0.05f, 0.95f, 1.1f, 0.02f, 0.98f))
            .Add(PlanOps.Invert()).Add(PlanOps.Grayscale());
        using var expected = plan.ExecuteWithOptions(source[0].Pixels.View,
            new ExecuteOptions { AllowFusion = false, MaxDegreeOfParallelism = 1 });
        using var actual = plan.ExecuteWithOptions(source[0].Pixels.View,
            new ExecuteOptions { ForceFusion = true, MaxDegreeOfParallelism = 4 });
        actual.View.Span.SequenceEqual(expected.View.Span).ShouldBeTrue();
    }

    [Theory]
    [InlineData(WorkingFormat.Rgba8)]
    [InlineData(WorkingFormat.Rgba16)]
    [InlineData(WorkingFormat.Rgba32F)]
    public void FusedChainWithSharpenLast_WritesBottomRightOwnerDirectly(WorkingFormat format)
    {
        using var source = TestImages.Gradient(331, 67, format);
        var plan = new ProcessingPlan { BandRows = 13 };
        plan.Add(PlanOps.Invert()).Add(PlanOps.Sharpen(0.5f, 1f)).Add(PlanOps.Sharpen(0.5f, 1f));
        using var expected = plan.ExecuteWithOptions(source[0].Pixels.View,
            new ExecuteOptions { AllowFusion = false, MaxDegreeOfParallelism = 1 });
        using var actual = plan.ExecuteWithOptions(source[0].Pixels.View,
            new ExecuteOptions { ForceFusion = true, MaxDegreeOfParallelism = 4 });
        actual.View.Span.SequenceEqual(expected.View.Span).ShouldBeTrue();
    }

    private sealed class ExactPool : IPixelPool
    {
        public System.Buffers.IMemoryOwner<byte> Rent(int length) => new Owner(new byte[length]);
        private sealed class Owner(byte[] bytes) : System.Buffers.IMemoryOwner<byte>
        {
            public Memory<byte> Memory => bytes;
            public void Dispose() { }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ColumnOwners_ProduceExactlyTheSupportRequiredByEachGroup(bool force)
    {
        using var source = TestImages.Gradient(1931, 139, WorkingFormat.Rgba8);
        var pixels = new long[16];
        var plan = new ProcessingPlan { BandRows = 17 };
        for (var i = 0; i < pixels.Length; i++)
        {
            var index = i;
            var halo = i % 2 == 0 ? 3 : 0;
            plan.Add("copy" + i, halo == 0 ? OpCategory.Point : OpCategory.Neighborhood,
                (input, output, rect, _) =>
                {
                    Interlocked.Add(ref pixels[index], (long)rect.Width * rect.Height);
                    for (var y = rect.Y; y < rect.Bottom; y++) input.Row(y).CopyTo(output.Row(y));
                }, halo, halo);
        }
        var options = new ExecuteOptions { MaxDegreeOfParallelism = 4, ForceFusion = force };
        using var actual = plan.ExecuteWithOptions(source[0].Pixels.View, options);
        actual.View.Span.ToArray().ShouldBe(source.WritablePixels.ToArray());
        pixels[^1].ShouldBe((long)source.Width * source.Height);
        // Only support within a physical group shrinks monotonically. The next group starts
        // at its own input and may have a different owner count or a different direction.
        var run = plan.Bind(source.Width, source.Height, WorkingFormat.Rgba8, options);
        if (force) run.Segments.Length.ShouldBe(1);
        foreach (var group in run.Segments)
        {
            long halo = 0;
            for (var i = group.First + group.Count - 1; i >= group.First; i--)
            {
                halo += plan.Steps[i].HaloX;
                var extra = group.Layout.Owners > 1 ? 2 * halo * (group.Layout.Owners - 1) : 0;
                pixels[i].ShouldBe((source.Width + extra) * source.Height);
            }
        }
    }

    [Theory]
    [InlineData(WorkingFormat.Rgba8)]
    [InlineData(WorkingFormat.Rgba16)]
    [InlineData(WorkingFormat.Rgba32F)]
    public void WideStageCache_MatchesIndependentWholeFrameAndRegion(WorkingFormat format)
    {
        using var source = TestImages.Gradient(577, 139, format);
        var plan = new ProcessingPlan { BandRows = 3 };
        for (var i = 0; i < 3; i++)
            plan.Add(PlanOps.GaussianBlur(3)).Add(PlanOps.BoxBlur(5)).Add(PlanOps.Invert());
        using var expected = plan.ExecuteWithOptions(source[0].Pixels.View,
            new ExecuteOptions { AllowFusion = false, MaxDegreeOfParallelism = 1 });
        using var actual = plan.ExecuteWithOptions(source[0].Pixels.View,
            new ExecuteOptions { MaxDegreeOfParallelism = 1 });
        actual.View.Span.ToArray().ShouldBe(expected.View.Span.ToArray());
        var rect = new ImageRect(3, 51, 569, 79);
        using var region = WorkingBuffer.Rent(rect.Width, rect.Height, format);
        plan.TryExecuteRegion(new RegionExecutorTests.ArrayRegionSource(source[0].Pixels.View), rect,
            region.View, new ExecuteOptions { MaxDegreeOfParallelism = 1 }).Succeeded.ShouldBeTrue();
        var reference = expected.View.Slice(rect);
        for (var y = 0; y < rect.Height; y++) region.View.Row(y).ToArray().ShouldBe(reference.Row(y).ToArray());
    }

    [Theory]
    [InlineData(64, 1)]
    [InlineData(64, 8)]
    [InlineData(64, 16)]
    [InlineData(256, 16)]
    public void Startup_BatchesEachStageAtMostOncePerOutputBlock(int block, int filters)
    {
        using var source = TestImages.Gradient(65, 1031, WorkingFormat.Rgba8);
        var calls = new int[filters * 2];
        var produced = new int[calls.Length];
        var plan = new ProcessingPlan { BandRows = block };
        for (var i = 0; i < calls.Length; i++)
        {
            var index = i;
            var halo = i % 2 == 0 ? 3 : 0;
            plan.Add("copy" + i, halo == 0 ? OpCategory.Point : OpCategory.Neighborhood,
                (input, output, rect, _) =>
                {
                    calls[index]++;
                    produced[index] += rect.Height;
                    for (var y = rect.Y; y < rect.Bottom; y++) input.Row(y).CopyTo(output.Row(y));
                }, halo, halo);
        }
        using var result = plan.ExecuteWithOptions(source[0].Pixels.View,
            new ExecuteOptions { MaxDegreeOfParallelism = 1 });
        result.View.Span.ToArray().ShouldBe(source.WritablePixels.ToArray());
        produced.ShouldAllBe(rows => rows == source.Height);
        var blocks = (source.Height + block - 1) / block;
        calls.ShouldAllBe(count => count <= blocks,
            "startup must batch the accumulated support instead of recursively issuing tiny prefix calls");
    }

    [Theory]
    [InlineData(1)]
    [InlineData(7)]
    [InlineData(31)]
    public void SerialChain_ProducesEveryIntermediateRowOnce(int block)
    {
        using var source = TestImages.Gradient(67,137,WorkingFormat.Rgba8);
        var produced = new long[12];
        var plan = new ProcessingPlan { BandRows=block };
        for(var i=0;i<produced.Length;i++)
        {
            var index=i;
            plan.Add("copy"+i,OpCategory.Neighborhood,(input,output,rect,_)=>
            {
                produced[index]+=rect.Height;
                for(var y=rect.Y;y<rect.Bottom;y++) input.Row(y).CopyTo(output.Row(y));
            },2,2);
        }
        using var result=plan.ExecuteWithOptions(source[0].Pixels.View,
            new ExecuteOptions {ForceFusion=true,MaxDegreeOfParallelism=1});
        result.View.Span.ToArray().ShouldBe(source.WritablePixels.ToArray());
        produced.ShouldAllBe(rows=>rows==source.Height,
            "changing the block size must not recompute intermediate output rows");
    }

    [Theory]
    [InlineData(WorkingFormat.Rgba8,1)]
    [InlineData(WorkingFormat.Rgba8,7)]
    [InlineData(WorkingFormat.Rgba16,7)]
    [InlineData(WorkingFormat.Rgba32F,7)]
    public void LongChain_AllSourcesMatchIndependentWholeFrameReference(WorkingFormat format,int block)
    {
        using var source=TestImages.Gradient(91,139,format);
        var plan=new ProcessingPlan {BandRows=block};
        for(var i=0;i<9;i++) plan.Add(PlanOps.GaussianBlur(1)).Add(PlanOps.Invert());
        using var expected=plan.ExecuteWithOptions(source[0].Pixels.View,
            new ExecuteOptions {AllowFusion=false,MaxDegreeOfParallelism=1});
        using var actual=plan.ExecuteWithOptions(source[0].Pixels.View,
            new ExecuteOptions {MaxDegreeOfParallelism=4});
        actual.View.Span.ToArray().ShouldBe(expected.View.Span.ToArray());
        using var streamed=WorkingBuffer.Rent(source.Width,source.Height,format);
        using(var rows=new PlanRowSource(plan,new ViewRows(source[0].Pixels.View),
            new ExecuteOptions {MaxDegreeOfParallelism=4}))
        {
            var y=0;
            while(y<source.Height)
            {
                var count=Math.Min(5,source.Height-y);
                var target=streamed.View.Slice(new ImageRect(0,y,source.Width,count));
                var read=rows.ReadRows(target.Span,target.Stride,count);
                read.ShouldBeGreaterThan(0);
                y+=read;
            }
        }
        streamed.View.Span.ToArray().ShouldBe(expected.View.Span.ToArray());
        var region=new ImageRect(3,5,71,119);
        using var crop=WorkingBuffer.Rent(region.Width,region.Height,format);
        plan.TryExecuteRegion(new RegionExecutorTests.ArrayRegionSource(source[0].Pixels.View),region,crop.View,
            new ExecuteOptions {MaxDegreeOfParallelism=4}).Succeeded.ShouldBeTrue();
        var reference=expected.View.Slice(region);
        for(var y=0;y<region.Height;y++) crop.View.Row(y).ToArray().ShouldBe(reference.Row(y).ToArray());
    }

    [Theory]
    [InlineData(WorkingFormat.Rgba8, 1, false)]
    [InlineData(WorkingFormat.Rgba8, 2, true)]
    [InlineData(WorkingFormat.Rgba8, 17, false)]
    [InlineData(WorkingFormat.Rgba16, 2, true)]
    [InlineData(WorkingFormat.Rgba32F, 2, true)]
    public void BlockTallerThanImage_AllSourcesMatchWholeFrame(WorkingFormat format, int height, bool blur)
    {
        using var source = TestImages.Gradient(8, height, format);
        var plan = new ProcessingPlan { BandRows = 64 };
        for (var i = 0; i < 3; i++)
            plan.Add(blur ? PlanOps.GaussianBlur(1) : PlanOps.Grayscale()).Add(PlanOps.Invert());
        var options = new ExecuteOptions { ForceFusion = true, MaxDegreeOfParallelism = 4 };
        using var expected = plan.ExecuteWithOptions(source[0].Pixels.View,
            new ExecuteOptions { AllowFusion = false, MaxDegreeOfParallelism = 1 });
        using var actual = plan.ExecuteWithOptions(source[0].Pixels.View, options);
        actual.View.Span.ToArray().ShouldBe(expected.View.Span.ToArray());

        using var streamed = WorkingBuffer.Rent(source.Width, height, format);
        using (var rows = new PlanRowSource(plan, new ViewRows(source[0].Pixels.View), options))
        {
            var y = 0;
            while (y < height)
            {
                var target = streamed.View.Slice(new ImageRect(0, y, source.Width, height - y));
                var read = rows.ReadRows(target.Span, target.Stride, target.Height);
                read.ShouldBeGreaterThan(0);
                y += read;
            }
        }
        streamed.View.Span.ToArray().ShouldBe(expected.View.Span.ToArray());

        var region = new ImageRect(2, height - 1, 4, 1);
        using var crop = WorkingBuffer.Rent(region.Width, region.Height, format);
        plan.TryExecuteRegion(new RegionExecutorTests.ArrayRegionSource(source[0].Pixels.View), region,
            crop.View, options).Succeeded.ShouldBeTrue();
        var pixelBytes = format.BytesPerPixel();
        crop.View.Row(0).ToArray().ShouldBe(expected.View.Row(region.Y)
            .Slice(region.X * pixelBytes, region.Width * pixelBytes).ToArray());
    }

    private sealed class ViewRows(PixelView image):IRowSource
    {
        private int row;
        public int Width=>image.Width;
        public int Height=>image.Height;
        public WorkingFormat Format=>image.Format;
        public int ReadRows(Span<byte> destination,int stride,int maxRows)
        {
            var count=Math.Min(maxRows,Height-row);
            if(stride==0) stride=image.RowBytes;
            // A short-read source must be handled by the same core.
            count=Math.Min(count,3);
            for(var y=0;y<count;y++) image.Row(row+y).CopyTo(destination.Slice(y*stride,image.RowBytes));
            row+=count;return count;
        }
    }
}

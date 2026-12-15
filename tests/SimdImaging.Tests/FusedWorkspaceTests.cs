using System.Buffers;
using SimdImaging.Processing;
using SimdImaging.Processing.Fusion;

namespace SimdImaging.Tests;

public class FusedWorkspaceTests
{
    [Fact]
    public void FourKBlurAndPoints_AvoidFullFrameIntermediates()
    {
        var plan = new ProcessingPlan().Add(PlanOps.GaussianBlur(3f))
            .Add(PlanOps.Invert()).Add(PlanOps.Grayscale());
        foreach (var (width, height) in new[] { (3840, 2160), (1920, 1080) })
        {
            var run = plan.Bind(width, height, WorkingFormat.Rgba8, new ExecuteOptions { MaxDegreeOfParallelism = 16 });
            run.Segments.Length.ShouldBe(1);
            run.Segments[0].Count.ShouldBe(3);
        }
    }

    [Fact]
    public void WorkerWindows_SharePoolCapacityWithoutSharingPixels()
    {
        using var source = Image.Create(3840, 512, WorkingFormat.Rgba8);
        new Random(199).NextBytes(source.WritablePixels);
        var pool = new CapacityPool();
        var plan = new ProcessingPlan { BandRows = 136 };
        for (var i = 0; i < 3; i++)
            plan.Add($"copy{i}", OpCategory.Neighborhood, (input, output, rect, _) =>
            {
                for (var y = rect.Y; y < rect.Y + rect.Height; y++)
                    input.Row(y).CopyTo(output.Row(y));
            }, 1, 1);
        using (var output = plan.ExecuteWithOptions(source[0].Pixels.View,
                   new ExecuteOptions { ForceFusion = true, MaxDegreeOfParallelism = 4 }, pool))
        {
            output.View.Span.SequenceEqual(source.WritablePixels).ShouldBeTrue();
            var logical = FusedExecutor.EstimateSegmentBytes(source[0].Pixels.View,
                plan.Steps, 0, 3, 136, 4);
            // Each owner needs just over 1 MiB: separate rentals would round all four to 2 MiB.
            // Their shared slab exceeds ExactThreshold, so it pays less than 1 MiB of rounding once.
            pool.Rents.ShouldBe(2, "one output frame and one shared slab");
            pool.Requested.ShouldBe(logical);
            pool.Capacity.ShouldBeLessThanOrEqualTo(logical + (2L << 20),
                "pool rounding is paid per slab, rather than for every worker window");
        }
        pool.Outstanding.ShouldBe(0);
    }

    [Fact]
    public void EmptyWorkerRanges_DoNotRentWindowSlots()
    {
        using var source = Image.Create(97, 31, WorkingFormat.Rgba8);
        var pool = new CapacityPool();
        var plan = new ProcessingPlan { BandRows = 7 }
            .Add(PlanOps.BoxBlur(1)).Add(PlanOps.BoxBlur(1));
        using var output = plan.ExecuteWithOptions(source[0].Pixels.View,
            new ExecuteOptions { ForceFusion = true, MaxDegreeOfParallelism = 4 }, pool);
        // Five bands are assigned in ranges of two: only three ranges are non-empty.
        pool.Requested.ShouldBeLessThanOrEqualTo(FusedExecutor.EstimateSegmentBytes(97,31,WorkingFormat.Rgba8,plan.Steps,0,2,7,4));
    }

    [Fact]
    public void KernelFailure_ReturnsTheOutputAndWindowSlabs()
    {
        using var source = Image.Create(97, 31, WorkingFormat.Rgba8);
        var pool = new CapacityPool();
        var plan = new ProcessingPlan { BandRows = 7 }
            .Add("throws", OpCategory.Point, (_, _, _, _) => throw new InvalidOperationException("kernel failure"))
            .Add(PlanOps.Invert());
        Should.Throw<InvalidOperationException>(() => plan.ExecuteWithOptions(source[0].Pixels.View,
            new ExecuteOptions { ForceFusion = true, MaxDegreeOfParallelism = 4 }, pool))
            .Message.ShouldBe("kernel failure");
        pool.Outstanding.ShouldBe(0);
    }

    [Theory]
    [InlineData(WorkingFormat.Rgba8)]
    [InlineData(WorkingFormat.Rgba16)]
    [InlineData(WorkingFormat.Rgba32F)]
    public void ParallelHaloChain_BoundsSharedWindowsAndMatchesStepwise(WorkingFormat format)
    {
        using var source = TestImages.Gradient(3840, 1080, format);
        var plan = new ProcessingPlan { BandRows = 48 };
        for (var i = 0; i < 4; i++)
            plan.Add(PlanOps.BoxBlur(2)).Add(PlanOps.Invert()).Add(PlanOps.Grayscale());
        FusedExecutor.Schedule(source.Width,source.Height,format,plan.Steps,0,plan.Steps.Count,plan.BandRows,16)
            .Owners.ShouldBeGreaterThan(1,"this fixture must exercise independent row-chain owners");
        using var expected = plan.ExecuteWithOptions(source[0].Pixels.View,
            new ExecuteOptions { AllowFusion = false, MaxDegreeOfParallelism = 1 });
        var pool = new CapacityPool();
        using (var actual = plan.ExecuteWithOptions(source[0].Pixels.View,
                   new ExecuteOptions { ForceFusion = true, MaxDegreeOfParallelism = 16 }, pool))
        {
            actual.View.Span.ToArray().ShouldBe(expected.View.Span.ToArray());
            var frameBytes = (long)source.Width * source.Height * format.BytesPerPixel();
            var windowBudget = Math.Clamp(frameBytes, 16L << 20, 32L << 20);
            pool.Requested.ShouldBeLessThanOrEqualTo(frameBytes + windowBudget,
                "parallel workers must share a bounded total of halo windows");
        }
        pool.Outstanding.ShouldBe(0);
    }

    [Fact]
    public void SharedWindowKernelFailure_ReturnsAllStorage()
    {
        using var source = Image.Create(1920, 1080, WorkingFormat.Rgba8);
        var pool = new CapacityPool();
        var plan = new ProcessingPlan { BandRows = 32 };
        for (var i = 0; i < 3; i++)
            plan.Add(PlanOps.BoxBlur(8));
        plan.Add("throws", OpCategory.Neighborhood,
            (_, _, _, _) => throw new InvalidDataException("shared worker failure"), 8, 8);
        Should.Throw<InvalidDataException>(() => plan.ExecuteWithOptions(source[0].Pixels.View,
            new ExecuteOptions { ForceFusion = true, MaxDegreeOfParallelism = 16 }, pool))
            .Message.ShouldBe("shared worker failure");
        pool.Outstanding.ShouldBe(0);
    }

    [Fact]
    public void SlabRentFailure_ReturnsAlreadyRentedStorage()
    {
        var pool = new FailingPool();
        Should.Throw<OutOfMemoryException>(() =>
            new FusedWorkspace(1024, 1024, WorkingFormat.Rgba8, 17, pool));
        pool.Outstanding.ShouldBe(0);
    }

    private sealed class FailingPool : IPixelPool
    {
        private int _calls;
        public int Outstanding;
        public IMemoryOwner<byte> Rent(int length)
        {
            if (++_calls == 2) throw new OutOfMemoryException("second slab");
            Outstanding++;
            return new Rental(this, GC.AllocateUninitializedArray<byte>(length));
        }
        private sealed class Rental(FailingPool pool, byte[] bytes) : IMemoryOwner<byte>
        {
            public Memory<byte> Memory => bytes;
            public void Dispose() => pool.Outstanding--;
        }
    }

    private sealed class CapacityPool : IPixelPool
    {
        private long _capacity;
        private long _requested;
        public long Requested => _requested;
        private int _outstanding;
        public int Rents { get; private set; }
        public long Capacity => _capacity;
        public int Outstanding => _outstanding;
        public IMemoryOwner<byte> Rent(int length)
        {
            Rents++;
            Interlocked.Add(ref _requested, length);
            var owner = ArrayPixelPool.Shared.Rent(length);
            Interlocked.Add(ref _capacity, owner.Memory.Length);
            Interlocked.Increment(ref _outstanding);
            return new Rental(this, owner);
        }
        private sealed class Rental(CapacityPool pool, IMemoryOwner<byte> owner) : IMemoryOwner<byte>
        {
            public Memory<byte> Memory => owner.Memory;
            public void Dispose()
            {
                owner.Dispose();
                Interlocked.Decrement(ref pool._outstanding);
            }
        }
    }
}

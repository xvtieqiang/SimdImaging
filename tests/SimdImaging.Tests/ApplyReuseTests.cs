using SimdImaging.Processing;

namespace SimdImaging.Tests;

[Collection(MemoryBudgetCollection.Name)]
public sealed class ApplyReuseTests
{
    [Fact]
    public void RepeatedApplyKeepsCallerAllocationBelowARecompiledSchedule()
    {
        using var image = TestImages.Gradient(640, 360, WorkingFormat.Rgba8);
        var plan = new ProcessingPlan().Add(PlanOps.Invert()).Add(PlanOps.Saturation(1.6f));
        var options = new ExecuteOptions { MaxDegreeOfParallelism = 16 };
        using var expected = image.ApplyWithOptions(plan, options with { AllowFusion = false });
        for (var i = 0; i < 5; i++)
        {
            using var warm = image.ApplyWithOptions(plan, options);
            warm.WritablePixels.SequenceEqual(expected.WritablePixels).ShouldBeTrue();
        }
        const int repeats = 8;
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < repeats; i++)
        {
            using var result = image.ApplyWithOptions(plan, options);
            result.WritablePixels.SequenceEqual(expected.WritablePixels).ShouldBeTrue();
        }
        var perCall = (GC.GetAllocatedBytesForCurrentThread() - before) / repeats;
        perCall.ShouldBeLessThan(32L << 10,
            "repeated Apply should reuse the compilation, not allocate an ~88 KiB schedule each time");
    }

    [Fact]
    public void AddingAStepAndAppendingTrailingResizeInvalidateThePreviousCompilation()
    {
        using var image = TestImages.Gradient(73, 59, WorkingFormat.Rgba8);
        var plan = new ProcessingPlan().Add(PlanOps.Invert());
        using var first = image.Apply(plan);
        plan.Add(PlanOps.Saturation(1.6f));
        using var second = image.Apply(plan);
        using var secondReference = image.ApplyWithOptions(plan, new ExecuteOptions { AllowFusion = false });
        second.WritablePixels.SequenceEqual(secondReference.WritablePixels).ShouldBeTrue();
        second.WritablePixels.SequenceEqual(first.WritablePixels).ShouldBeFalse();
        plan.Resize(31, 27, Resampler.Bicubic);
        using var resized = image.Apply(plan);
        resized.Width.ShouldBe(31); resized.Height.ShouldBe(27);
        Should.Throw<InvalidOperationException>(() => plan.Resize(37, 29, Resampler.Lanczos3));
        using var resizeReference = image.ApplyWithOptions(plan, new ExecuteOptions { AllowFusion = false });
        resized.WritablePixels.SequenceEqual(resizeReference.WritablePixels).ShouldBeTrue();
    }

    [Theory]
    [InlineData(WorkingFormat.Rgba8)]
    [InlineData(WorkingFormat.Rgba16)]
    [InlineData(WorkingFormat.Rgba32F)]
    public void ShapeFormatBandHeightAndObserverRemainExecutionInputs(WorkingFormat format)
    {
        using var first = TestImages.Gradient(67, 51, WorkingFormat.Rgba8);
        using var image = TestImages.Gradient(79, 61, format);
        var plan = new ProcessingPlan { BandRows = 7 }.Add(PlanOps.Invert()).Add(PlanOps.GaussianBlur(1));
        using var warm = first.Apply(plan);
        using var expected = image.ApplyWithOptions(plan, new ExecuteOptions { AllowFusion = false });
        using var actual = image.Apply(plan);
        actual.WritablePixels.SequenceEqual(expected.WritablePixels).ShouldBeTrue();
        var observed = 0;
        using var observedResult = image.Apply(plan, observe: (index, _, view) =>
        {
            index.ShouldBe(observed++);
            view.Width.ShouldBe(image.Width); view.Height.ShouldBe(image.Height);
        });
        observed.ShouldBe(2);
        observedResult.WritablePixels.SequenceEqual(expected.WritablePixels).ShouldBeTrue();
    }

    [Fact]
    public void CachedCompilationStillChecksEachCallsCancellationAndWorkspace()
    {
        using var image = TestImages.Gradient(193, 137, WorkingFormat.Rgba8);
        var plan = new ProcessingPlan().Add(PlanOps.GaussianBlur(1)).Add(PlanOps.BoxBlur(2));
        using var expected = image.Apply(plan);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        Should.Throw<OperationCanceledException>(() => image.ApplyWithOptions(plan,
            new ExecuteOptions { CancellationToken = cancelled.Token }));
        var tooSmall = new WorkspaceManager(1);
        Should.Throw<InvalidOperationException>(() => image.ApplyWithOptions(plan,
            new ExecuteOptions { Workspace = tooSmall }));
        tooSmall.OutstandingBytes.ShouldBe(0);
        using var actual = image.ApplyWithOptions(plan, new ExecuteOptions());
        actual.WritablePixels.SequenceEqual(expected.WritablePixels).ShouldBeTrue();
    }

    [Fact]
    public async Task ConcurrentAppliesShareOnlyImmutableCompilation()
    {
        using var image = TestImages.Gradient(193, 137, WorkingFormat.Rgba8);
        var plan = new ProcessingPlan().Add(PlanOps.Invert()).Add(PlanOps.GaussianBlur(1))
            .Add(PlanOps.Contrast(1.2f));
        using var expected = image.ApplyWithOptions(plan, new ExecuteOptions { AllowFusion = false });
        var bytes = expected.WritablePixels.ToArray();
        await Task.WhenAll(Enumerable.Range(0, 8).Select(index => Task.Run(() =>
        {
            using var result = image.ApplyWithOptions(plan,
                new ExecuteOptions { MaxDegreeOfParallelism = index % 2 == 0 ? 2 : 4 });
            result.WritablePixels.SequenceEqual(bytes).ShouldBeTrue();
        })));
    }
}

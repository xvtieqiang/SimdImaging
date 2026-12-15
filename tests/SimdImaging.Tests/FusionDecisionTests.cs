using SimdImaging.Processing;
using SimdImaging.Processing.Fusion;
using SimdImaging.Processing.Compilation;

namespace SimdImaging.Tests;

public sealed class FusionDecisionTests
{
    [Theory]
    [InlineData(640,360)]
    [InlineData(1920,1080)]
    [InlineData(3840,2160)]
    public void AccumulatedHaloDoesNotRemoveTheFullChainCandidate(int width,int height)
    {
        var plan=new ProcessingPlan();
        for(var i=0;i<16;i++) plan.Add(PlanOps.GaussianBlur(1)).Add(PlanOps.Invert());
        FusionPlanner.Segment(plan.Steps).ShouldBe([(0,32)]);
        var forced = new ExecuteOptions { ForceFusion = true };
        plan.Bind(width, height, WorkingFormat.Rgba8, forced).Segments.Length.ShouldBe(1);
        PhysicalRows.Bind(plan, width, height, WorkingFormat.Rgba8, forced).Segments.Count.ShouldBe(1);
        var disabled = forced with { AllowFusion = false };
        plan.Bind(width, height, WorkingFormat.Rgba8, disabled).Segments.Length.ShouldBe(32);
    }

    [Fact]
    public void WholeImageStepRemainsASemanticBoundary()
    {
        var plan=new ProcessingPlan().Add(PlanOps.GaussianBlur(1)).Add(PlanOps.Invert()).Add(PlanOps.Equalize())
            .Add(PlanOps.GaussianBlur(2)).Add(PlanOps.Grayscale());
        FusionPlanner.Segment(plan.Steps).ShouldBe([(0,2),(2,1),(3,2)]);
    }

    [Theory]
    [InlineData(WorkingFormat.Rgba8)]
    [InlineData(WorkingFormat.Rgba16)]
    [InlineData(WorkingFormat.Rgba32F)]
    public void BlockAndPartitionDecisionsNeverChangeOutput(WorkingFormat format)
    {
        using var source=TestImages.Gradient(193,137,format);
        var plan=new ProcessingPlan().Add(PlanOps.BoxBlur(2)).Add(PlanOps.Invert()).Add(PlanOps.Saturation(1.2f));
        using var expected=plan.ExecuteWithOptions(source[0].Pixels.View,new ExecuteOptions {AllowFusion=false,MaxDegreeOfParallelism=1});
        foreach(var block in new[] {1,7,64})
        {
            var blocked=ProcessingPlan.FromCompiled(plan.Steps,block);
            using var actual=blocked.ExecuteWithOptions(source[0].Pixels.View,new ExecuteOptions {MaxDegreeOfParallelism=7});
            actual.View.Span.ToArray().ShouldBe(expected.View.Span.ToArray());
        }
    }
}

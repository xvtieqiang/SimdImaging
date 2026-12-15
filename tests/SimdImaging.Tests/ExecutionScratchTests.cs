using SimdImaging.Processing;

namespace SimdImaging.Tests;

[Collection(MemoryBudgetCollection.Name)]
public sealed class ExecutionScratchTests : IDisposable
{
    public ExecutionScratchTests()=>MemoryBudget.ResetForTests();
    public void Dispose()=>MemoryBudget.ResetForTests();

    [Theory]
    [InlineData(0)]
    [InlineData(65536)]
    [InlineData(1048576)]
    public void AllWorkersReturnScratchToOneGlobalIdleBudget(long limit)
    {
        MemoryBudget.Trim();MemoryBudget.SetExecutionScratchLimit(limit);
        using var source=TestImages.Gradient(193,137,WorkingFormat.Rgba16);
        var plan=new ProcessingPlan().Add(PlanOps.GaussianBlur(1)).Add(PlanOps.BoxBlur(2));
        using(var result=plan.ExecuteWithOptions(source[0].Pixels.View,new ExecuteOptions {MaxDegreeOfParallelism=7})) {}
        var snapshot=MemoryBudget.Snapshot();
        snapshot.ExecutionScratchActiveLeases.ShouldBe(0);
        snapshot.ExecutionScratchRetainedBytes.ShouldBeLessThanOrEqualTo(limit);
        snapshot.Scratch.RetainedBytes.ShouldBe(0,"row-chain scratch does not escape onto the caller thread");
        MemoryBudget.Trim();
        MemoryBudget.Snapshot().ExecutionScratchRetainedBytes.ShouldBe(0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FailureAndCancellationReleaseEveryScratchLease(bool cancel)
    {
        using var source=TestImages.Gradient(193,137,WorkingFormat.Rgba8);
        using var cancellation=new CancellationTokenSource();
        var plan=new ProcessingPlan {BandRows=7}.Add(PlanOps.GaussianBlur(1))
            .Add("fails",OpCategory.Point,(_,_,_,_)=>
            {
                if(cancel) {cancellation.Cancel();cancellation.Token.ThrowIfCancellationRequested();}
                throw new InvalidDataException("row-chain failure");
            });
        var options=new ExecuteOptions {MaxDegreeOfParallelism=4,CancellationToken=cancellation.Token};
        if(cancel) Should.Throw<OperationCanceledException>(()=>plan.ExecuteWithOptions(source[0].Pixels.View,options));
        else Should.Throw<InvalidDataException>(()=>plan.ExecuteWithOptions(source[0].Pixels.View,options));
        MemoryBudget.Snapshot().ExecutionScratchActiveLeases.ShouldBe(0);
    }

    [Fact]
    public void LoweringTheIdleLimitPreservesAnActiveLease()
    {
        using var lease=SimdImaging.Processing.Internal.FloatScratch.RentExecution();
        using(lease.Enter())
        {
            var buffer=SimdImaging.Processing.Internal.FloatScratch.Rent(100);
            buffer[0]=1.25f;
            MemoryBudget.SetExecutionScratchLimit(0);
            buffer[0].ShouldBe(1.25f);
            SimdImaging.Processing.Internal.FloatScratch.Return(buffer);
        }
        lease.Dispose();
        MemoryBudget.Snapshot().ExecutionScratchRetainedBytes.ShouldBe(0);
        MemoryBudget.Snapshot().ExecutionScratchActiveLeases.ShouldBe(0);
    }
}

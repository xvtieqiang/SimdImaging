using SimdImaging.Abstractions;
using SimdImaging.Processing;
using SimdImaging.Processing.Internal;

namespace SimdImaging.Tests;

/// <summary>
/// The exception a kernel throws has to survive the band split. <c>Parallel.For</c> collects worker failures into
/// an <c>AggregateException</c>, which would hide the type the library promises: untrusted input fails with
/// <see cref="InvalidDataException"/>, a caller mistake with <see cref="ArgumentException"/> /
/// <see cref="NotSupportedException"/>. A caller writing <c>catch (InvalidDataException)</c> would then miss a
/// failure that happened inside a band.
/// <para>
/// The cases run on real band workers (degree 4, sixteen bands over 128 rows), so they fail if the unwrapping is
/// removed — with four workers the exception is raised on a pool thread, not on the caller's.
/// </para>
/// </summary>
public sealed class ExecutionExceptionContractTests
{
    private const int Width = 64;
    private const int Height = 128;

    private static OpKernel Throws(Exception exception) => (_, _, _, _) => throw exception;

    [Fact]
    public void KernelFailureInsideABand_KeepsItsOwnType()
    {
        using var source = WorkingBuffer.Rent(Width, Height, WorkingFormat.Rgba8);
        var plan = new ProcessingPlan { BandRows = 8 }
            .Add("truncated", OpCategory.Point, Throws(new InvalidDataException("truncated input")));

        var thrown = Should.Throw<InvalidDataException>(() =>
            plan.ExecuteWithOptions(source.View, new ExecuteOptions { MaxDegreeOfParallelism = 4 }));

        thrown.Message.ShouldBe("truncated input");
        RowParallel.LastWorkerCount.ShouldBeGreaterThan(1, "the failure has to come from a band worker");
    }

    [Fact]
    public void KernelFailureInsideABand_IsNotWrappedInAggregate()
    {
        using var source = WorkingBuffer.Rent(Width, Height, WorkingFormat.Rgba8);
        var plan = new ProcessingPlan { BandRows = 8 }
            .Add("bad-argument", OpCategory.Point, Throws(new ArgumentException("bad rectangle")));

        var thrown = Record.Exception(() =>
            plan.ExecuteWithOptions(source.View, new ExecuteOptions { MaxDegreeOfParallelism = 4 }));

        thrown.ShouldNotBeNull();
        thrown.ShouldBeOfType<ArgumentException>();
    }
}
